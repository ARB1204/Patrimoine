using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Patrimoine.Models;

namespace Patrimoine.Services;

/// <summary>
/// Local offline parser for SWIFT MT571 (ISO 7775 Statement of Holdings)
/// and MT535 (ISO 15022 Statement of Holdings) securities files (.sta, .mt571, .571, .fin, .swift, .txt).
/// </summary>
public static class SwiftMt571Parser
{
    public static bool LooksLikeSwiftHoldings(string fileName, string content)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext is ".sta" or ".mt571" or ".571" or ".mt535" or ".535" or ".fin" or ".swi" or ".swift")
            return true;

        if (string.IsNullOrWhiteSpace(content)) return false;

        return content.Contains(":35B:", StringComparison.OrdinalIgnoreCase)
               || content.Contains("{2:O571", StringComparison.OrdinalIgnoreCase)
               || content.Contains("{2:I571", StringComparison.OrdinalIgnoreCase)
               || content.Contains("{2:O535", StringComparison.OrdinalIgnoreCase)
               || content.Contains("{2:I535", StringComparison.OrdinalIgnoreCase)
               || (content.Contains(":35A:", StringComparison.OrdinalIgnoreCase) && content.Contains(":83", StringComparison.OrdinalIgnoreCase));
    }

    public static ExtractedStatementResult Parse(string content, string fileName)
    {
        // Strip null bytes / SWIFT SOH/ETX framing characters
        var cleanContent = content
            .Replace("\0", "")
            .Replace("\u0001", "\n")
            .Replace("\u0003", "\n")
            .Replace("\r\n", "\n")
            .Replace('\r', '\n');

        var isMt535 = cleanContent.Contains(":16R:FIN", StringComparison.OrdinalIgnoreCase)
                      || cleanContent.Contains("{2:O535", StringComparison.OrdinalIgnoreCase)
                      || cleanContent.Contains("{2:I535", StringComparison.OrdinalIgnoreCase);

        var result = new ExtractedStatementResult
        {
            EngineUsed = isMt535 ? "Parseur SWIFT MT535 local" : "Parseur SWIFT MT571 local",
            StatementDate = DateOnly.FromDateTime(DateTime.Today),
            AccountCurrency = "CHF"
        };

        result.InstitutionName = DetectInstitutionFromBic(cleanContent);

        var blocks = ExtractMessageBodies(cleanContent);
        if (blocks.Count == 0)
            blocks.Add(cleanContent);

        DateOnly? detectedDate = null;
        string detectedAccount = string.Empty;
        var allFields = new List<(string Tag, string Value)>();

        foreach (var body in blocks)
        {
            var fields = ParseSwiftFields(body);
            allFields.AddRange(fields);
        }

        if (isMt535)
        {
            ParseMt535Fields(allFields, result, ref detectedDate, ref detectedAccount);
            // If strict :16R:FIN parsing found nothing, fall back to flexible tag-stream parsing
            if (result.Positions.Count == 0)
                ParseMt571Fields(allFields, result, ref detectedDate, ref detectedAccount);
        }
        else
        {
            ParseMt571Fields(allFields, result, ref detectedDate, ref detectedAccount);
        }

        if (detectedDate.HasValue)
            result.StatementDate = detectedDate.Value;

        if (!string.IsNullOrWhiteSpace(detectedAccount))
        {
            result.AccountNumber = detectedAccount;
            result.AccountName = $"Dépôt titres {detectedAccount}";
        }
        else if (string.IsNullOrWhiteSpace(result.AccountName))
        {
            result.AccountName = "Portefeuille titres";
        }

        var posCurrencies = result.Positions
            .Select(p => p.Currency)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct()
            .ToList();
        if (posCurrencies.Count == 1)
            result.AccountCurrency = posCurrencies[0];

        if (result.Positions.Count == 0)
        {
            var sampleTags = allFields.Select(f => $":{f.Tag}:").Distinct().Take(15).ToList();
            var tagHint = sampleTags.Count > 0
                ? $" Tags SWIFT détectés : {string.Join(" ", sampleTags)}."
                : " Aucun tag SWIFT (:XX:) détecté dans ce fichier.";
            result.Warnings.Add($"Aucune position titre détectée dans « {fileName} ».{tagHint}");
        }
        else if (result.Positions.Any(p => p.UnitPrice == 0m && p.MarketValue == 0m))
        {
            result.Warnings.Add("Certaines positions MT571 ne contiennent pas de cours de marché (norme SWIFT MT571 standard). Complétez le cours unitaire dans le tableau ci-dessous avant d'enregistrer.");
        }

        return result;
    }

    private static void ParseMt571Fields(
        List<(string Tag, string Value)> fields,
        ExtractedStatementResult result,
        ref DateOnly? detectedDate,
        ref string detectedAccount)
    {
        Position? current = null;
        decimal currentUnitPrice = 0m;
        decimal currentMarketVal = 0m;
        string? currentPriceCurrency = null;
        bool isBondQuantity = false;

        void FlushCurrent()
        {
            if (current is null) return;
            if (!string.IsNullOrWhiteSpace(currentPriceCurrency))
                current.Currency = CurrencyService.Normalize(currentPriceCurrency);

            if (currentUnitPrice > 0m)
            {
                current.UnitPrice = isBondQuantity && currentUnitPrice <= 200m && currentMarketVal > 0m && current.Quantity > 0m
                    ? Math.Round(currentMarketVal / current.Quantity, 4)
                    : currentUnitPrice;
            }
            else if (currentMarketVal > 0m && current.Quantity != 0m)
            {
                current.UnitPrice = Math.Round(currentMarketVal / current.Quantity, 4);
            }
            else if (currentMarketVal > 0m && current.Quantity == 0m)
            {
                current.MarketValueOverride = currentMarketVal;
            }

            if (!string.IsNullOrWhiteSpace(current.Name) || !string.IsNullOrWhiteSpace(current.Isin) || current.Quantity != 0m)
                result.Positions.Add(current);

            current = null;
            currentUnitPrice = 0m;
            currentMarketVal = 0m;
            currentPriceCurrency = null;
            isBondQuantity = false;
        }

        foreach (var (tag, val) in fields)
        {
            switch (tag)
            {
                case "83A":
                case "83C":
                case "83D":
                    if (string.IsNullOrWhiteSpace(detectedAccount))
                        detectedAccount = CleanAccountNumber(val);
                    break;

                case "97A":
                    if (string.IsNullOrWhiteSpace(detectedAccount) && val.Contains("//"))
                        detectedAccount = val.Split("//").Last().Trim();
                    break;

                case "67A":
                case "30":
                case "31C":
                case "98A":
                case "98C":
                    var d = ParseSwiftDate(val);
                    if (d.HasValue) detectedDate = d.Value;
                    break;

                case "35A":
                case "35H":
                    // Starts a new holding block if we already populated 35B or quantity on current
                    if (current is not null && (!string.IsNullOrWhiteSpace(current.Isin) || !string.IsNullOrWhiteSpace(current.Name) || current.Quantity != 0m))
                        FlushCurrent();

                    current ??= new Position { Currency = result.AccountCurrency, AssetClass = AssetClass.Equity };
                    var (qtyType, qtyVal) = ParseSwiftQuantity35A(val);
                    current.Quantity = qtyVal;
                    if (qtyType is "FAM" or "BON")
                    {
                        isBondQuantity = true;
                        current.AssetClass = AssetClass.Bond;
                    }
                    break;

                case "93B":
                    if (current is not null)
                    {
                        var after = val.Contains("//") ? val.Split("//").Last() : val;
                        var parts = after.Split('/');
                        if (parts.Length >= 2)
                        {
                            if (parts[0].Equals("FAMT", StringComparison.OrdinalIgnoreCase))
                            {
                                isBondQuantity = true;
                                current.AssetClass = AssetClass.Bond;
                            }
                            var q = ParseSwiftDecimal(parts[1]);
                            if (q != 0m && (val.Contains("AGGR", StringComparison.OrdinalIgnoreCase) || current.Quantity == 0m))
                                current.Quantity = q;
                        }
                    }
                    break;

                case "35B":
                    if (current is not null && (!string.IsNullOrWhiteSpace(current.Isin) || !string.IsNullOrWhiteSpace(current.Name)))
                        FlushCurrent();

                    current ??= new Position { Currency = result.AccountCurrency, AssetClass = AssetClass.Equity };
                    Parse35B(val, current);
                    if (!isBondQuantity)
                        current.AssetClass = InferAssetClass(current.Name, current.Isin, current.AssetClass);
                    break;

                case "33B":
                case "33T":
                    if (current is not null)
                    {
                        var (ccy, amount) = ParseSwiftCurrencyAmount(val);
                        if (!string.IsNullOrWhiteSpace(ccy)) currentPriceCurrency = ccy;
                        if (amount > 0m) currentUnitPrice = amount;
                    }
                    break;

                case "32B":
                case "34B":
                    if (current is not null)
                    {
                        var (ccy, amount) = ParseSwiftCurrencyAmount(val);
                        if (!string.IsNullOrWhiteSpace(ccy)) currentPriceCurrency = ccy;
                        if (amount > 0m) currentMarketVal = amount;
                    }
                    break;

                case "90B":
                    if (current is not null)
                    {
                        var (ccy, amount) = ParseMt535Price90B(val);
                        if (!string.IsNullOrWhiteSpace(ccy)) currentPriceCurrency = ccy;
                        if (amount > 0m) currentUnitPrice = amount;
                    }
                    break;

                case "90A":
                    if (current is not null)
                    {
                        isBondQuantity = true;
                        current.AssetClass = AssetClass.Bond;
                    }
                    break;

                case "19A":
                    if (current is not null)
                    {
                        var (ccy, amount) = ParseMt535Amount19A(val);
                        if (!string.IsNullOrWhiteSpace(ccy)) currentPriceCurrency = ccy;
                        if (amount > 0m) currentMarketVal = amount;
                    }
                    break;
            }
        }

        FlushCurrent();
    }

    private static void ParseMt535Fields(
        List<(string Tag, string Value)> fields,
        ExtractedStatementResult result,
        ref DateOnly? detectedDate,
        ref string detectedAccount)
    {
        bool inFin = false;
        Position? current = null;
        decimal marketVal = 0m;
        bool isPctPrice = false;

        void FlushCurrent()
        {
            if (current is null) return;
            if (isPctPrice && marketVal > 0m && current.Quantity > 0m)
                current.UnitPrice = Math.Round(marketVal / current.Quantity, 4);
            else if (current.UnitPrice == 0m && marketVal > 0m && current.Quantity != 0m)
                current.UnitPrice = Math.Round(marketVal / current.Quantity, 4);

            if (!string.IsNullOrWhiteSpace(current.Name) || !string.IsNullOrWhiteSpace(current.Isin))
                result.Positions.Add(current);

            current = null;
            marketVal = 0m;
            isPctPrice = false;
        }

        foreach (var (tag, val) in fields)
        {
            if (tag == "16R" && val.Trim().Equals("FIN", StringComparison.OrdinalIgnoreCase))
            {
                inFin = true;
                current = new Position { Currency = result.AccountCurrency, AssetClass = AssetClass.Equity };
                continue;
            }
            if (tag == "16S" && val.Trim().Equals("FIN", StringComparison.OrdinalIgnoreCase))
            {
                FlushCurrent();
                inFin = false;
                continue;
            }

            if (!inFin)
            {
                if (tag == "97A" && val.Contains("SAFE//", StringComparison.OrdinalIgnoreCase))
                    detectedAccount = val.Split("//").Last().Trim();
                else if (tag is "98A" or "98C" && val.Contains("STAT//", StringComparison.OrdinalIgnoreCase))
                {
                    var d = ParseSwiftDate(val.Split("//").Last().Trim());
                    if (d.HasValue) detectedDate = d.Value;
                }
                continue;
            }

            if (current is null) continue;

            switch (tag)
            {
                case "35B":
                    Parse35B(val, current);
                    current.AssetClass = InferAssetClass(current.Name, current.Isin, current.AssetClass);
                    break;
                case "93B":
                    if (val.Contains("AGGR//", StringComparison.OrdinalIgnoreCase) || current.Quantity == 0m)
                    {
                        var after = val.Contains("//") ? val.Split("//").Last() : val;
                        var parts = after.Split('/');
                        if (parts.Length >= 2)
                        {
                            if (parts[0].Equals("FAMT", StringComparison.OrdinalIgnoreCase))
                                current.AssetClass = AssetClass.Bond;
                            current.Quantity = ParseSwiftDecimal(parts[1]);
                        }
                    }
                    break;
                case "90B":
                    var (pCcy, pAmt) = ParseMt535Price90B(val);
                    if (!string.IsNullOrWhiteSpace(pCcy)) current.Currency = CurrencyService.Normalize(pCcy);
                    if (pAmt > 0m) current.UnitPrice = pAmt;
                    break;
                case "90A":
                    isPctPrice = true;
                    current.AssetClass = AssetClass.Bond;
                    break;
                case "19A":
                    if (val.Contains("HOLD//", StringComparison.OrdinalIgnoreCase) || marketVal == 0m)
                    {
                        var (hCcy, hAmt) = ParseMt535Amount19A(val);
                        if (!string.IsNullOrWhiteSpace(hCcy)) current.Currency = CurrencyService.Normalize(hCcy);
                        if (hAmt > 0m) marketVal = hAmt;
                    }
                    break;
            }
        }

        FlushCurrent();
    }

    private static List<string> ExtractMessageBodies(string content)
    {
        var bodies = new List<string>();
        // Match {4: ... -} (allows optional spaces or immediate newline)
        var matches = Regex.Matches(content, @"\{4:\s*([\s\S]*?)(?:\n\s*-\}|-\})");
        foreach (Match m in matches)
            bodies.Add(m.Groups[1].Value);
        return bodies;
    }

    private static List<(string Tag, string Value)> ParseSwiftFields(string body)
    {
        var fields = new List<(string Tag, string Value)>();
        var lines = body.Split('\n');

        string? currentTag = null;
        var currentVal = new StringBuilder();
        var tagRegex = new Regex(@"^:(\d{2}[A-Z]?):(.*)$", RegexOptions.IgnoreCase);

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim('\uFEFF', ' ', '\t', '\r');

            // Message terminator in multi-message .sta files: flush current field and continue (NEVER break!)
            if (trimmed is "-" or "-}" || trimmed.StartsWith("-}{", StringComparison.Ordinal) || trimmed.StartsWith("{1:", StringComparison.Ordinal))
            {
                if (currentTag is not null)
                {
                    fields.Add((currentTag, currentVal.ToString().Trim()));
                    currentTag = null;
                    currentVal.Clear();
                }
                continue;
            }

            var m = tagRegex.Match(trimmed);
            if (m.Success)
            {
                if (currentTag is not null)
                    fields.Add((currentTag, currentVal.ToString().Trim()));

                currentTag = m.Groups[1].Value.ToUpperInvariant();
                currentVal.Clear();
                currentVal.Append(m.Groups[2].Value);
            }
            else if (currentTag is not null && !string.IsNullOrWhiteSpace(trimmed))
            {
                if (currentVal.Length > 0) currentVal.Append('\n');
                currentVal.Append(trimmed);
            }
        }

        if (currentTag is not null)
            fields.Add((currentTag, currentVal.ToString().Trim()));

        return fields;
    }

    private static void Parse35B(string val, Position pos)
    {
        var lines = val.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .ToList();
        if (lines.Count == 0) return;

        var nameParts = new List<string>();
        foreach (var line in lines)
        {
            var isinMatch = Regex.Match(line, @"^(?:ISIN\s+)?([A-Z]{2}[A-Z0-9]{9}\d)\b(.*)$", RegexOptions.IgnoreCase);
            if (isinMatch.Success && string.IsNullOrWhiteSpace(pos.Isin))
            {
                pos.Isin = isinMatch.Groups[1].Value.ToUpperInvariant();
                var rest = isinMatch.Groups[2].Value.Trim();
                if (!string.IsNullOrWhiteSpace(rest))
                    nameParts.Add(rest);
                continue;
            }

            if (line.StartsWith("/CH/", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("/XS/", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("/XX/", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(pos.Symbol))
                    pos.Symbol = line.Split('/').Last().Trim();
                continue;
            }

            nameParts.Add(line);
        }

        pos.Name = nameParts.Count > 0
            ? string.Join(" ", nameParts)
            : (!string.IsNullOrWhiteSpace(pos.Isin) ? $"Titre {pos.Isin}" : "Position");
    }

    private static (string TypeCode, decimal Qty) ParseSwiftQuantity35A(string val)
    {
        var clean = val.Trim().Replace(" ", "");
        var m = Regex.Match(clean, @"^([A-Z]{3})([+-]?[\d,.' ]+)$", RegexOptions.IgnoreCase);
        if (m.Success)
            return (m.Groups[1].Value.ToUpperInvariant(), ParseSwiftDecimal(m.Groups[2].Value));

        return ("UNIT", ParseSwiftDecimal(clean));
    }

    private static (string Currency, decimal Amount) ParseSwiftCurrencyAmount(string val)
    {
        var m = Regex.Match(val.Trim(), @"([A-Z]{3})\s*([+-]?[\d,.' ]+)");
        if (m.Success)
            return (m.Groups[1].Value.ToUpperInvariant(), ParseSwiftDecimal(m.Groups[2].Value));
        return (string.Empty, 0m);
    }

    private static (string Currency, decimal Amount) ParseMt535Price90B(string val)
    {
        var m = Regex.Match(val, @"/([A-Z]{3})([\d,]+)");
        if (m.Success)
            return (m.Groups[1].Value.ToUpperInvariant(), ParseSwiftDecimal(m.Groups[2].Value));
        return ParseSwiftCurrencyAmount(val);
    }

    private static (string Currency, decimal Amount) ParseMt535Amount19A(string val)
    {
        var m = Regex.Match(val, @"//(N)?([A-Z]{3})([\d,]+)");
        if (m.Success)
        {
            var amt = ParseSwiftDecimal(m.Groups[3].Value);
            if (m.Groups[1].Value == "N") amt = -amt;
            return (m.Groups[2].Value.ToUpperInvariant(), amt);
        }
        return ParseSwiftCurrencyAmount(val);
    }

    private static decimal ParseSwiftDecimal(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0m;
        var s = raw.Trim().Replace(" ", "").Replace("'", "").Replace(',', '.');
        if (s.EndsWith('.')) s = s[..^1];
        return decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0m;
    }

    private static DateOnly? ParseSwiftDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var part = raw.Split('/').Last().Trim();
        var digits = Regex.Match(part, @"(\d{6,8})").Groups[1].Value;
        if (digits.Length == 8 && DateOnly.TryParseExact(digits, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d8))
            return d8;
        if (digits.Length == 6 && DateOnly.TryParseExact(digits, "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d6))
            return d6;
        return null;
    }

    private static string CleanAccountNumber(string val)
    {
        var firstLine = val.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return firstLine.TrimStart('/').Trim();
    }

    private static string DetectInstitutionFromBic(string content)
    {
        var upper = content.ToUpperInvariant();
        if (upper.Contains("UBSW")) return "UBS";
        if (upper.Contains("SWQB")) return "Swissquote";
        if (upper.Contains("POFI")) return "PostFinance";
        if (upper.Contains("BCVL")) return "BCV";
        if (upper.Contains("BCGE")) return "BCGE";
        if (upper.Contains("PICT")) return "Pictet";
        if (upper.Contains("LOCY")) return "Lombard Odier";
        if (upper.Contains("BAER")) return "Julius Baer";
        if (upper.Contains("RAIF")) return "Raiffeisen";
        if (upper.Contains("ZKBK")) return "ZKB";
        if (upper.Contains("CRES")) return "Credit Suisse";
        if (upper.Contains("BNPA")) return "BNP Paribas";
        if (upper.Contains("SOGE")) return "Société Générale";
        return string.Empty;
    }

    private static AssetClass InferAssetClass(string name, string isin, AssetClass current)
    {
        if (current == AssetClass.Bond) return AssetClass.Bond;
        var u = name.ToUpperInvariant();
        if (u.Contains("ETF") || u.Contains("ISHARES") || u.Contains("VANGUARD") || u.Contains("TRACKER") || u.Contains("SPDR") || u.Contains("LYXOR"))
            return AssetClass.Etf;
        if (u.Contains("BOND") || u.Contains("OBLIG") || u.Contains("NOTE") || u.Contains("TREASURY") || Regex.IsMatch(u, @"\d+[.,]\d+%"))
            return AssetClass.Bond;
        if (u.Contains("FUND") || u.Contains("FONDS") || u.Contains("SICAV") || u.Contains("PENSION"))
            return AssetClass.Fund;
        if (u.Contains("GOLD") || u.Contains("SILVER") || u.Contains("ZKB GOLD"))
            return AssetClass.Commodity;
        return AssetClass.Equity;
    }
}
