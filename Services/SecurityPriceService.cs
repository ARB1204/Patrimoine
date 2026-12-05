using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Patrimoine.Models;

namespace Patrimoine.Services;

public class IsinPriceRow
{
    public string Isin { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Currency { get; set; } = "CHF";
    public decimal PreviousPrice { get; set; }
    public decimal NewPrice { get; set; }
    public DateOnly LastDate { get; set; }
    public string Status { get; set; } = "En attente";
    public bool Updated { get; set; }
}

public class SecurityPriceService
{
    private readonly HttpClient _http;
    private readonly PortfolioAnalyticsService _analytics;

    public SecurityPriceService(HttpClient http, PortfolioAnalyticsService analytics)
    {
        _http = http;
        _analytics = analytics;
    }

    /// <summary>
    /// Collects all unique securities with an ISIN from the latest snapshot of each active account.
    /// </summary>
    public List<IsinPriceRow> GetTrackedIsins(PatrimoineVault vault)
    {
        var map = new Dictionary<string, IsinPriceRow>(StringComparer.OrdinalIgnoreCase);

        foreach (var account in vault.Accounts.Where(a => a.IsActive && !vault.IsDebtAccount(a)))
        {
            var snap = _analytics.GetLatestSnapshot(vault, account.Id);
            if (snap is null) continue;

            foreach (var pos in snap.Positions)
            {
                var isin = pos.Isin?.Trim().ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(isin)) continue;

                var currency = CurrencyService.Normalize(string.IsNullOrWhiteSpace(pos.Currency) ? account.Currency : pos.Currency);
                if (!map.TryGetValue(isin, out var existing) || snap.Date >= existing.LastDate)
                {
                    map[isin] = new IsinPriceRow
                    {
                        Isin = isin,
                        Symbol = pos.Symbol,
                        Name = pos.Name,
                        Currency = currency,
                        PreviousPrice = pos.UnitPrice,
                        NewPrice = pos.UnitPrice,
                        LastDate = snap.Date,
                        Status = "Cours actuel",
                        Updated = false
                    };
                }
            }
        }

        return map.Values.OrderBy(r => r.Name).ToList();
    }

    /// <summary>
    /// Refreshes prices for the given ISIN rows.
    /// If a price cannot be found, strictly keeps the previous price untouched.
    /// </summary>
    public async Task<(int UpdatedCount, string SummaryMessage)> RefreshPricesAsync(
        List<IsinPriceRow> rows,
        AppSettings settings)
    {
        if (rows.Count == 0)
            return (0, "Aucun titre avec code ISIN n'est présent dans vos comptes.");

        // 1. Preferred: Google Gemini with Google Search Grounding (works natively in browser CORS for any Swiss/EU/US ISIN)
        if (!string.IsNullOrWhiteSpace(settings.AiApiKey) && settings.AiProvider == "Gemini")
        {
            try
            {
                return await FetchViaGeminiSearchAsync(rows, settings);
            }
            catch (Exception ex)
            {
                foreach (var r in rows)
                {
                    r.NewPrice = r.PreviousPrice;
                    r.Updated = false;
                    r.Status = "Cours précédent conservé";
                }
                return (0, $"Actualisation Gemini indisponible ({ex.Message}). Cours précédents conservés.");
            }
        }

        // 2. No Gemini key configured: keep previous prices and inform user clearly
        foreach (var r in rows)
        {
            r.NewPrice = r.PreviousPrice;
            r.Updated = false;
            r.Status = "Cours précédent conservé";
        }
        return (0, "Configurez votre clé API Gemini ci-dessus pour l'actualisation automatique par ISIN, ou saisissez directement les nouveaux cours dans le tableau.");
    }

    private async Task<(int UpdatedCount, string SummaryMessage)> FetchViaGeminiSearchAsync(
        List<IsinPriceRow> rows,
        AppSettings settings)
    {
        var model = string.IsNullOrWhiteSpace(settings.AiModel) ? "gemini-3.5-flash-lite" : settings.AiModel.Trim();
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(settings.AiApiKey.Trim())}";

        var listBuilder = new StringBuilder();
        foreach (var r in rows)
        {
            listBuilder.AppendLine($"- ISIN: {r.Isin} | Symbole: {r.Symbol} | Nom: {r.Name} | Devise attendue: {r.Currency}");
        }

        var prompt = $$"""
            Recherche le dernier cours de marché (prix unitaire de clôture ou actuel) pour chacun des titres financiers suivants, dans la devise attendue.
            Titres :
            {{listBuilder}}

            Réponds UNIQUEMENT par un objet JSON valide (sans texte autour, sans bloc markdown) au format exact :
            {
              "prices": [
                { "isin": "CH0038863350", "price": 89.20, "currency": "CHF", "found": true }
              ]
            }
            Règles strictes :
            - Si tu ne trouves pas de cours fiable pour un ISIN, mets "found": false et "price": null.
            - Ne devine jamais un prix.
            - Utilise le point décimal standard JSON.
            """;

        var payload = new
        {
            contents = new[]
            {
                new { parts = new object[] { new { text = prompt } } }
            },
            tools = new object[]
            {
                new { google_search = new { } }
            },
            generationConfig = new { temperature = 0.0 }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}");

        using var doc = JsonDocument.Parse(body);
        var textParts = doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")
            .EnumerateArray()
            .Where(p => p.TryGetProperty("text", out _))
            .Select(p => p.GetProperty("text").GetString() ?? "");

        var rawText = string.Join("\n", textParts).Trim();
        var jsonSlice = ExtractJsonObject(rawText);

        var foundPrices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        using (var priceDoc = JsonDocument.Parse(jsonSlice))
        {
            if (priceDoc.RootElement.TryGetProperty("prices", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var isin = item.TryGetProperty("isin", out var iEl) ? iEl.GetString()?.Trim().ToUpperInvariant() : null;
                    var found = !item.TryGetProperty("found", out var fEl) || fEl.ValueKind != JsonValueKind.False;
                    if (string.IsNullOrWhiteSpace(isin) || !found) continue;

                    decimal price = 0m;
                    if (item.TryGetProperty("price", out var pEl))
                    {
                        if (pEl.ValueKind == JsonValueKind.Number && pEl.TryGetDecimal(out var d))
                            price = d;
                        else if (pEl.ValueKind == JsonValueKind.String)
                            price = StatementScannerService.ParseFlexibleDecimal(pEl.GetString());
                    }

                    if (price > 0m)
                        foundPrices[isin] = price;
                }
            }
        }

        int updatedCount = 0;
        foreach (var r in rows)
        {
            if (foundPrices.TryGetValue(r.Isin, out var newPrice) && newPrice > 0m)
            {
                r.NewPrice = newPrice;
                r.Updated = newPrice != r.PreviousPrice;
                r.Status = r.Updated ? "Nouveau cours trouvé" : "Inchangé";
                if (r.Updated) updatedCount++;
            }
            else
            {
                r.NewPrice = r.PreviousPrice;
                r.Updated = false;
                r.Status = "Non trouvé (précédent conservé)";
            }
        }

        var msg = updatedCount > 0
            ? $"{updatedCount} titre(s) actualisé(s) sur {rows.Count}. Les titres non trouvés conservent leur cours précédent."
            : $"Aucun nouveau cours trouvé sur {rows.Count} titre(s). Les cours précédents ont été conservés.";
        return (updatedCount, msg);
    }

    /// <summary>
    /// Applies the updated ISIN prices to the vault's active accounts.
    /// If createTodaySnapshot is true, creates/updates a snapshot dated today so historical dates remain intact.
    /// </summary>
    public int ApplyPricesToVault(PatrimoineVault vault, IReadOnlyList<IsinPriceRow> rows, bool createTodaySnapshot)
    {
        var priceMap = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Isin) && r.NewPrice > 0m && r.NewPrice != r.PreviousPrice)
            .ToDictionary(r => r.Isin.Trim().ToUpperInvariant(), r => r.NewPrice, StringComparer.OrdinalIgnoreCase);

        if (priceMap.Count == 0) return 0;

        var today = DateOnly.FromDateTime(DateTime.Today);
        int affectedAccounts = 0;

        foreach (var account in vault.Accounts.Where(a => a.IsActive && !vault.IsDebtAccount(a)))
        {
            var latest = _analytics.GetLatestSnapshot(vault, account.Id);
            if (latest is null || latest.Positions.Count == 0) continue;

            var hasMatch = latest.Positions.Any(p =>
                !string.IsNullOrWhiteSpace(p.Isin) && priceMap.ContainsKey(p.Isin.Trim().ToUpperInvariant()));
            if (!hasMatch) continue;

            if (createTodaySnapshot && latest.Date < today)
            {
                var clonedPositions = latest.Positions.Select(p =>
                {
                    var key = p.Isin?.Trim().ToUpperInvariant() ?? "";
                    var newUnitPrice = priceMap.TryGetValue(key, out var np) ? np : p.UnitPrice;
                    return new Position
                    {
                        Symbol = p.Symbol,
                        Isin = p.Isin ?? string.Empty,
                        Name = p.Name,
                        AssetClass = p.AssetClass,
                        Quantity = p.Quantity,
                        UnitPrice = newUnitPrice,
                        Currency = p.Currency,
                        AverageCost = p.AverageCost,
                        MarketValueOverride = p.Quantity == 0m ? p.MarketValueOverride : null,
                        EstimatedYieldPercent = p.EstimatedYieldPercent
                    };
                }).ToList();

                vault.Snapshots.Add(new StatementSnapshot
                {
                    AccountId = account.Id,
                    Date = today,
                    CashBalance = latest.CashBalance,
                    NetCashFlow = 0m,
                    SourceFileName = "Actualisation cours ISIN",
                    Notes = $"Mise à jour des cours au {today:dd.MM.yyyy}",
                    Positions = clonedPositions
                });
            }
            else
            {
                foreach (var p in latest.Positions)
                {
                    var key = p.Isin?.Trim().ToUpperInvariant() ?? "";
                    if (priceMap.TryGetValue(key, out var np))
                    {
                        p.UnitPrice = np;
                        if (p.Quantity != 0m) p.MarketValueOverride = null;
                    }
                }
            }

            affectedAccounts++;
        }

        return affectedAccounts;
    }

    private static string ExtractJsonObject(string raw)
    {
        var s = raw.Trim();
        var fenceMatch = Regex.Match(s, @"```(?:json)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase);
        if (fenceMatch.Success) s = fenceMatch.Groups[1].Value.Trim();

        var start = s.IndexOf('{');
        var end = s.LastIndexOf('}');
        if (start >= 0 && end > start)
            return s[start..(end + 1)];
        return "{\"prices\":[]}";
    }
}
