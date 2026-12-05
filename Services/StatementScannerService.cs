using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.JSInterop;
using Patrimoine.Models;

namespace Patrimoine.Services;

public class StatementScannerService
{
    private readonly HttpClient _http;
    private readonly IJSRuntime _js;

    private const string ExtractionPrompt = """
        Tu es un expert en analyse de relevés bancaires et de portefeuilles titres (Suisse, Europe, US).
        Extrais les informations suivantes du document fourni et réponds UNIQUEMENT en JSON valide respectant strictement ce schéma :
        {
          "institutionName": "string (ex: UBS, Swissquote, Interactive Brokers, PostFinance)",
          "accountName": "string (ex: Compte privé CHF, Portefeuille Titres)",
          "accountNumber": "string (masqué si souhaité, ex: CH93...4821)",
          "statementDate": "YYYY-MM-DD",
          "accountCurrency": "CHF|EUR|USD|GBP|...",
          "cashBalance": 0.0,
          "positions": [
            {
              "symbol": "string (ticker si connu, sinon vide)",
              "isin": "string (code ISIN 12 caractères si présent)",
              "name": "string (nom du titre)",
              "assetClass": "Equity|Etf|Bond|Fund|Commodity|Crypto|Cash|Other",
              "quantity": 0.0,
              "unitPrice": 0.0,
              "currency": "CHF|EUR|USD|...",
              "marketValue": 0.0
            }
          ]
        }
        Règles :
        - Nombres décimaux au format JSON standard (point décimal, sans apostrophe ni espace).
        - Ne duplique pas les liquidités (cash) à la fois dans cashBalance et dans positions.
        - Si unitPrice est absent mais quantity et marketValue sont présents, calcule unitPrice = marketValue / quantity.
        - Si la date est absente, utilise la date du jour.
        """;

    public StatementScannerService(HttpClient http, IJSRuntime js)
    {
        _http = http;
        _js = js;
    }

    public async Task<ExtractedStatementResult> AnalyzeFileAsync(
        string fileName,
        string contentType,
        byte[] fileBytes,
        AppSettings settings)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var isPdf = ext == ".pdf" || contentType.Contains("pdf");
        var isImage = contentType.StartsWith("image/") || ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".heic";

        // 0. Always parse SWIFT MT571 / MT535 locally (100% offline, exact, instant)
        if (!isPdf && !isImage)
        {
            var textPreview = Encoding.UTF8.GetString(fileBytes);
            if (SwiftMt571Parser.LooksLikeSwiftHoldings(fileName, textPreview))
            {
                return SwiftMt571Parser.Parse(textPreview, fileName);
            }
        }

        var isCsv = ext is ".csv" or ".tsv" or ".txt" || contentType.Contains("csv") || contentType.Contains("text/plain");

        // 1. Try AI engine if configured (and not CSV when user wants instant local or if AI key is present)
        if (!string.IsNullOrWhiteSpace(settings.AiApiKey) && settings.AiProvider != "None")
        {
            try
            {
                if (settings.AiProvider == "Gemini")
                {
                    var mime = isPdf ? "application/pdf"
                        : isCsv ? "text/plain"
                        : string.IsNullOrWhiteSpace(contentType) ? "image/jpeg" : contentType;

                    return await AnalyzeWithGeminiAsync(fileBytes, mime, settings);
                }

                if (settings.AiProvider == "OpenAI")
                {
                    if (isImage)
                    {
                        var mime = string.IsNullOrWhiteSpace(contentType) ? "image/jpeg" : contentType;
                        return await AnalyzeImageWithOpenAiAsync(fileBytes, mime, settings);
                    }

                    // For PDF or CSV with OpenAI, extract text locally first then send to OpenAI
                    var text = isCsv
                        ? Encoding.UTF8.GetString(fileBytes)
                        : await _js.InvokeAsync<string>("patrimoineInterop.extractBasicPdfText", Convert.ToBase64String(fileBytes));

                    if (!string.IsNullOrWhiteSpace(text))
                        return await AnalyzeTextWithOpenAiAsync(text, settings);
                }
            }
            catch (Exception ex)
            {
                // Graceful fallback to local parser with warning
                var fallback = await RunLocalFallbackAsync(fileName, isCsv, isPdf, isImage, fileBytes);
                fallback.Warnings.Insert(0, $"Extraction IA indisponible ({ex.Message}). Bascule sur le parseur local.");
                return fallback;
            }
        }

        // 2. Local offline fallback
        return await RunLocalFallbackAsync(fileName, isCsv, isPdf, isImage, fileBytes);
    }

    private async Task<ExtractedStatementResult> AnalyzeWithGeminiAsync(
        byte[] fileBytes, string mimeType, AppSettings settings)
    {
        var model = string.IsNullOrWhiteSpace(settings.AiModel) ? "gemini-3.5-flash-lite" : settings.AiModel.Trim();
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(settings.AiApiKey.Trim())}";

        object payload;
        if (mimeType == "text/plain")
        {
            var textContent = Encoding.UTF8.GetString(fileBytes);
            payload = new
            {
                contents = new[]
                {
                    new
                    {
                        parts = new object[]
                        {
                            new { text = ExtractionPrompt + "\n\nContenu du relevé :\n" + textContent }
                        }
                    }
                },
                generationConfig = new { responseMimeType = "application/json", temperature = 0.1 }
            };
        }
        else
        {
            payload = new
            {
                contents = new[]
                {
                    new
                    {
                        parts = new object[]
                        {
                            new { text = ExtractionPrompt },
                            new { inline_data = new { mime_type = mimeType, data = Convert.ToBase64String(fileBytes) } }
                        }
                    }
                },
                generationConfig = new { responseMimeType = "application/json", temperature = 0.1 }
            };
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Gemini HTTP {(int)resp.StatusCode}: {Truncate(body, 220)}");

        using var doc = JsonDocument.Parse(body);
        var rawText = doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString() ?? "{}";

        var result = ParseAiJson(rawText);
        result.EngineUsed = $"Gemini ({model})";
        return result;
    }

    private async Task<ExtractedStatementResult> AnalyzeImageWithOpenAiAsync(
        byte[] imageBytes, string mimeType, AppSettings settings)
    {
        var model = string.IsNullOrWhiteSpace(settings.AiModel) || settings.AiModel.StartsWith("gemini")
            ? "gpt-4o-mini"
            : settings.AiModel.Trim();

        var dataUri = $"data:{mimeType};base64,{Convert.ToBase64String(imageBytes)}";
        var payload = new
        {
            model,
            temperature = 0.1,
            response_format = new { type = "json_object" },
            messages = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = ExtractionPrompt },
                        new { type = "image_url", image_url = new { url = dataUri } }
                    }
                }
            }
        };

        return await SendOpenAiAsync(payload, model, settings.AiApiKey);
    }

    private async Task<ExtractedStatementResult> AnalyzeTextWithOpenAiAsync(string text, AppSettings settings)
    {
        var model = string.IsNullOrWhiteSpace(settings.AiModel) || settings.AiModel.StartsWith("gemini")
            ? "gpt-4o-mini"
            : settings.AiModel.Trim();

        var payload = new
        {
            model,
            temperature = 0.1,
            response_format = new { type = "json_object" },
            messages = new object[]
            {
                new { role = "user", content = ExtractionPrompt + "\n\nContenu du relevé :\n" + Truncate(text, 24000) }
            }
        };

        return await SendOpenAiAsync(payload, model, settings.AiApiKey);
    }

    private async Task<ExtractedStatementResult> SendOpenAiAsync(object payload, string model, string apiKey)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

        using var resp = await _http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"OpenAI HTTP {(int)resp.StatusCode}: {Truncate(body, 220)}");

        using var doc = JsonDocument.Parse(body);
        var rawText = doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? "{}";

        var result = ParseAiJson(rawText);
        result.EngineUsed = $"OpenAI ({model})";
        return result;
    }

    private static ExtractedStatementResult ParseAiJson(string rawText)
    {
        var clean = rawText.Trim();
        if (clean.StartsWith("```"))
        {
            var firstNewline = clean.IndexOf('\n');
            if (firstNewline > 0) clean = clean[(firstNewline + 1)..];
            if (clean.EndsWith("```")) clean = clean[..^3];
            clean = clean.Trim();
        }

        using var doc = JsonDocument.Parse(clean);
        var root = doc.RootElement;

        var result = new ExtractedStatementResult
        {
            InstitutionName = GetStr(root, "institutionName"),
            AccountName = GetStr(root, "accountName"),
            AccountNumber = GetStr(root, "accountNumber"),
            AccountCurrency = CurrencyService.Normalize(GetStr(root, "accountCurrency")),
            CashBalance = GetDec(root, "cashBalance")
        };

        var dateStr = GetStr(root, "statementDate");
        if (DateOnly.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
            result.StatementDate = parsedDate;

        if (root.TryGetProperty("positions", out var posArray) && posArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in posArray.EnumerateArray())
            {
                var qty = GetDec(item, "quantity");
                var price = GetDec(item, "unitPrice");
                var mktVal = GetDec(item, "marketValue");
                if (price == 0m && qty != 0m && mktVal != 0m)
                    price = Math.Round(mktVal / qty, 4);

                var pos = new Position
                {
                    Symbol = GetStr(item, "symbol"),
                    Isin = GetStr(item, "isin"),
                    Name = GetStr(item, "name"),
                    AssetClass = ParseAssetClass(GetStr(item, "assetClass")),
                    Quantity = qty,
                    UnitPrice = price,
                    Currency = CurrencyService.Normalize(GetStr(item, "currency", result.AccountCurrency)),
                    MarketValueOverride = qty == 0m && mktVal != 0m ? mktVal : null
                };

                if (!string.IsNullOrWhiteSpace(pos.Name) || !string.IsNullOrWhiteSpace(pos.Symbol) || !string.IsNullOrWhiteSpace(pos.Isin))
                    result.Positions.Add(pos);
            }
        }

        return result;
    }

    private async Task<ExtractedStatementResult> RunLocalFallbackAsync(
        string fileName, bool isCsv, bool isPdf, bool isImage, byte[] fileBytes)
    {
        if (isCsv)
            return ParseCsvLocally(Encoding.UTF8.GetString(fileBytes), fileName);

        if (isPdf)
        {
            var text = await _js.InvokeAsync<string>(
                "patrimoineInterop.extractBasicPdfText", Convert.ToBase64String(fileBytes));

            var res = ParseUnstructuredTextLocally(text, fileName);
            res.EngineUsed = "Parseur PDF local (hors-ligne)";
            if (string.IsNullOrWhiteSpace(text))
            {
                res.Warnings.Add("Ce PDF semble être une image scannée ou chiffrée. Configurez une clé API Gemini (gratuite ou payante) dans Réglages pour une extraction IA Vision complète.");
            }
            return res;
        }

        var empty = new ExtractedStatementResult
        {
            EngineUsed = "Saisie manuelle (photo sans clé IA)",
            StatementDate = DateOnly.FromDateTime(DateTime.Today)
        };
        if (isImage)
        {
            empty.Warnings.Add("L'analyse automatique d'une photo nécessite une clé API Gemini ou OpenAI dans Réglages. Vous pouvez compléter ou saisir les positions ci-dessous.");
        }
        return empty;
    }

    public ExtractedStatementResult ParseCsvLocally(string csvContent, string fileName)
    {
        var result = new ExtractedStatementResult
        {
            EngineUsed = "Parseur CSV local (hors-ligne)",
            StatementDate = ExtractDateFromText(fileName) ?? DateOnly.FromDateTime(DateTime.Today),
            InstitutionName = DetectInstitution(fileName + " " + Truncate(csvContent, 500))
        };

        var lines = csvContent
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        if (lines.Count < 2)
        {
            result.Warnings.Add("Fichier CSV vide ou incomplet.");
            return result;
        }

        // Detect delimiter
        var headerIdx = 0;
        char delimiter = ';';
        for (int i = 0; i < Math.Min(lines.Count, 10); i++)
        {
            var l = lines[i];
            var semis = l.Count(c => c == ';');
            var commas = l.Count(c => c == ',');
            var tabs = l.Count(c => c == '\t');
            if (Math.Max(semis, Math.Max(commas, tabs)) >= 2)
            {
                headerIdx = i;
                delimiter = semis >= commas && semis >= tabs ? ';' : (tabs >= commas ? '\t' : ',');
                break;
            }
        }

        var headers = SplitCsvLine(lines[headerIdx], delimiter)
            .Select(h => h.Trim().ToLowerInvariant())
            .ToList();

        int colSymbol = FindCol(headers, "symbol", "symbole", "ticker", "code");
        int colIsin = FindCol(headers, "isin");
        int colName = FindCol(headers, "name", "nom", "titre", "libell", "description", "security", "instrument", "designation");
        int colQty = FindCol(headers, "quantit", "qty", "nombre", "units", "shares", "nb");
        int colPrice = FindCol(headers, "price", "prix", "cours", "nav", "unit", "last");
        int colCurr = FindCol(headers, "currency", "devise", "ccy", "monnaie", "curr");
        int colValue = FindCol(headers, "value", "valeur", "montant", "amount", "total", "market", "solde", "balance");
        int colClass = FindCol(headers, "class", "type", "catégor", "categor", "asset");

        for (int i = headerIdx + 1; i < lines.Count; i++)
        {
            var cols = SplitCsvLine(lines[i], delimiter);
            if (cols.Count < 2) continue;

            var name = GetCol(cols, colName);
            var symbol = GetCol(cols, colSymbol);
            var isin = GetCol(cols, colIsin);
            var curr = CurrencyService.Normalize(GetCol(cols, colCurr));
            var qty = ParseFlexibleDecimal(GetCol(cols, colQty));
            var price = ParseFlexibleDecimal(GetCol(cols, colPrice));
            var val = ParseFlexibleDecimal(GetCol(cols, colValue));
            var cls = GetCol(cols, colClass);

            var labelCheck = (name + " " + symbol + " " + cls).ToLowerInvariant();
            if (labelCheck.Contains("cash") || labelCheck.Contains("liquidit") || labelCheck.Contains("espèce") || labelCheck.Contains("solde"))
            {
                var cashVal = val != 0m ? val : (qty * price);
                result.CashBalance += cashVal;
                if (!string.IsNullOrWhiteSpace(GetCol(cols, colCurr)))
                    result.AccountCurrency = curr;
                continue;
            }

            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(symbol) && string.IsNullOrWhiteSpace(isin))
                continue;

            if (price == 0m && qty != 0m && val != 0m)
                price = Math.Round(val / qty, 4);

            result.Positions.Add(new Position
            {
                Symbol = symbol,
                Isin = isin,
                Name = string.IsNullOrWhiteSpace(name) ? (symbol.Length > 0 ? symbol : isin) : name,
                AssetClass = ParseAssetClass(cls),
                Quantity = qty,
                UnitPrice = price,
                Currency = string.IsNullOrWhiteSpace(GetCol(cols, colCurr)) ? result.AccountCurrency : curr,
                MarketValueOverride = qty == 0m && val != 0m ? val : null
            });
        }

        if (result.Positions.Count == 0 && result.CashBalance == 0m)
            result.Warnings.Add("Aucune position détectée automatiquement dans ce CSV. Vérifiez les colonnes ou utilisez l'extraction IA.");

        return result;
    }

    private static ExtractedStatementResult ParseUnstructuredTextLocally(string text, string fileName)
    {
        var result = new ExtractedStatementResult
        {
            InstitutionName = DetectInstitution(fileName + "\n" + text),
            StatementDate = ExtractDateFromText(text) ?? ExtractDateFromText(fileName) ?? DateOnly.FromDateTime(DateTime.Today)
        };

        if (string.IsNullOrWhiteSpace(text)) return result;

        // Detect main currency
        foreach (var curr in new[] { "CHF", "EUR", "USD", "GBP" })
        {
            if (Regex.IsMatch(text, $@"\b{curr}\b"))
            {
                result.AccountCurrency = curr;
                break;
            }
        }

        // Detect cash balance lines
        var cashMatch = Regex.Match(
            text,
            @"(?:solde|balance|liquidit[ée]s?|total\s+esp[èe]ces?)[^\d\-]{0,30}(CHF|EUR|USD|GBP)?\s*([\d'\s.,]+)",
            RegexOptions.IgnoreCase);
        if (cashMatch.Success)
        {
            if (!string.IsNullOrWhiteSpace(cashMatch.Groups[1].Value))
                result.AccountCurrency = cashMatch.Groups[1].Value.ToUpperInvariant();
            result.CashBalance = ParseFlexibleDecimal(cashMatch.Groups[2].Value);
        }

        // Detect ISINs in text
        var isinMatches = Regex.Matches(text, @"\b([A-Z]{2}[A-Z0-9]{9}\d)\b");
        var seenIsins = new HashSet<string>();
        foreach (Match m in isinMatches)
        {
            var isin = m.Groups[1].Value;
            if (!seenIsins.Add(isin)) continue;

            // Look at surrounding line for name & numbers
            var start = Math.Max(0, m.Index - 80);
            var len = Math.Min(text.Length - start, 180);
            var snippet = text.Substring(start, len).Replace('\n', ' ');
            var nums = Regex.Matches(snippet, @"\b\d{1,3}(?:['\s]\d{3})*(?:[.,]\d{1,4})?\b")
                .Select(n => ParseFlexibleDecimal(n.Value))
                .Where(n => n > 0m)
                .ToList();

            var marketVal = nums.Count > 0 ? nums.Max() : 0m;
            result.Positions.Add(new Position
            {
                Isin = isin,
                Name = $"Titre {isin}",
                AssetClass = AssetClass.Equity,
                Currency = result.AccountCurrency,
                Quantity = 1,
                UnitPrice = marketVal
            });
        }

        if (result.Positions.Count == 0 && result.CashBalance == 0m)
            result.Warnings.Add("Extraction locale limitée sur ce PDF. Vérifiez ou complétez les montants ci-dessous, ou activez l'IA Gemini/OpenAI dans Réglages.");

        return result;
    }

    private static string DetectInstitution(string text)
    {
        var candidates = new[]
        {
            "UBS", "Swissquote", "Interactive Brokers", "PostFinance", "BCV", "BCGE",
            "Raiffeisen", "Migros Bank", "Banque Migros", "Degiro", "Yuh", "Neon",
            "Revolut", "Boursorama", "BoursoBank", "BNP Paribas", "Crédit Agricole",
            "Société Générale", "Fortuneo", "Saxo", "Lombard Odier", "Pictet", "Julius Baer"
        };
        foreach (var c in candidates)
        {
            if (text.Contains(c, StringComparison.OrdinalIgnoreCase))
                return c;
        }
        return string.Empty;
    }

    private static DateOnly? ExtractDateFromText(string text)
    {
        var iso = Regex.Match(text, @"\b(20\d{2})[-/.](0?[1-9]|1[0-2])[-/.](0?[1-9]|[12]\d|3[01])\b");
        if (iso.Success && int.TryParse(iso.Groups[1].Value, out var y) &&
            int.TryParse(iso.Groups[2].Value, out var m) && int.TryParse(iso.Groups[3].Value, out var d))
        {
            try { return new DateOnly(y, m, d); } catch { }
        }

        var eu = Regex.Match(text, @"\b(0?[1-9]|[12]\d|3[01])[./-](0?[1-9]|1[0-2])[./-](20\d{2})\b");
        if (eu.Success && int.TryParse(eu.Groups[3].Value, out var ey) &&
            int.TryParse(eu.Groups[2].Value, out var em) && int.TryParse(eu.Groups[1].Value, out var ed))
        {
            try { return new DateOnly(ey, em, ed); } catch { }
        }

        return null;
    }

    public static decimal ParseFlexibleDecimal(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return 0m;
        var s = input.Trim()
            .Replace("'", "")
            .Replace("\u00A0", "")
            .Replace(" ", "")
            .Replace("CHF", "", StringComparison.OrdinalIgnoreCase)
            .Replace("EUR", "", StringComparison.OrdinalIgnoreCase)
            .Replace("USD", "", StringComparison.OrdinalIgnoreCase);

        // Handle European format "1.234,56" vs US/Swiss "1,234.56"
        if (s.Contains(',') && s.Contains('.'))
        {
            if (s.LastIndexOf(',') > s.LastIndexOf('.'))
                s = s.Replace(".", "").Replace(',', '.');
            else
                s = s.Replace(",", "");
        }
        else if (s.Contains(','))
        {
            var parts = s.Split(',');
            s = parts[^1].Length <= 2 ? s.Replace(',', '.') : s.Replace(",", "");
        }

        return decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var result) ? result : 0m;
    }

    private static List<string> SplitCsvLine(string line, char delimiter)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false;
        foreach (var ch in line)
        {
            if (ch == '"') { inQuotes = !inQuotes; continue; }
            if (ch == delimiter && !inQuotes) { result.Add(sb.ToString().Trim()); sb.Clear(); continue; }
            sb.Append(ch);
        }
        result.Add(sb.ToString().Trim());
        return result;
    }

    private static int FindCol(List<string> headers, params string[] keywords)
    {
        for (int i = 0; i < headers.Count; i++)
        {
            foreach (var kw in keywords)
                if (headers[i].Contains(kw, StringComparison.OrdinalIgnoreCase))
                    return i;
        }
        return -1;
    }

    private static string GetCol(List<string> cols, int index)
        => index >= 0 && index < cols.Count ? cols[index].Trim() : string.Empty;

    private static string GetStr(JsonElement el, string prop, string fallback = "")
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    private static decimal GetDec(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return 0m;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String) return ParseFlexibleDecimal(v.GetString());
        return 0m;
    }

    private static AssetClass ParseAssetClass(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "equity" or "stock" or "action" or "actions" => AssetClass.Equity,
        "etf" or "tracker" => AssetClass.Etf,
        "bond" or "obligation" or "obligations" => AssetClass.Bond,
        "fund" or "fonds" => AssetClass.Fund,
        "commodity" or "or" or "gold" => AssetClass.Commodity,
        "crypto" or "bitcoin" => AssetClass.Crypto,
        "cash" or "liquidité" => AssetClass.Cash,
        "realestate" or "immobilier" => AssetClass.RealEstate,
        _ => AssetClass.Equity
    };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
