using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Patrimoine.Models;

namespace Patrimoine.Services;

public enum TrackedAssetKind
{
    Isin,
    Bitcoin,
    Gold
}

public class IsinPriceRow
{
    public string Key { get; set; } = string.Empty;
    public TrackedAssetKind Kind { get; set; } = TrackedAssetKind.Isin;
    public string Isin { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string TickerOverride { get; set; } = string.Empty; // e.g. TRI:TSX, TRI.TO, NESN:SIX
    public string Name { get; set; } = string.Empty;
    public string Currency { get; set; } = "CHF";
    public decimal GramsPerUnit { get; set; } = 31.1034768m; // For Gold (1000g = 1kg bar, 31.1034768g = 1 troy oz)
    public string UnitLabel { get; set; } = string.Empty;
    public decimal PreviousPrice { get; set; }
    public decimal NewPrice { get; set; }
    public DateOnly LastDate { get; set; }
    public string Source { get; set; } = "Gemini"; // Gemini (default for ISIN), Finnhub, TwelveData, Spot (default for BTC/Gold)
    public string Status { get; set; } = "En attente";
    public bool Updated { get; set; }
}

public record MarketRefreshResult(
    bool FxUpdated,
    int AssetsUpdatedCount,
    int AccountsAffected,
    DateTimeOffset RefreshedAt,
    string SummaryMessage,
    List<IsinPriceRow> Rows
);

public class SecurityPriceService
{
    private const decimal TroyOunceGrams = 31.1034768m;
    private readonly HttpClient _http;
    private readonly PortfolioAnalyticsService _analytics;
    private readonly CurrencyService _currency;

    public SecurityPriceService(HttpClient http, PortfolioAnalyticsService analytics, CurrencyService currency)
    {
        _http = http;
        _analytics = analytics;
        _currency = currency;
    }

    /// <summary>
    /// Collects all unique tracked market assets (ISIN securities, Bitcoin/XBT, and Gold/XAU/1kg)
    /// from the latest snapshot of each active account.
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
                var currency = CurrencyService.Normalize(string.IsNullOrWhiteSpace(pos.Currency) ? account.Currency : pos.Currency);
                var (kind, key, gramsPerUnit, unitLabel) = ClassifyPosition(pos, currency);
                if (string.IsNullOrWhiteSpace(key)) continue;

                if (!map.TryGetValue(key, out var existing) || snap.Date >= existing.LastDate)
                {
                    var defaultSource = kind == TrackedAssetKind.Isin ? "Gemini" : "Spot";
                    var savedSource = vault.Settings.InstrumentPriceSources is not null
                        && vault.Settings.InstrumentPriceSources.TryGetValue(key, out var src)
                        && !string.IsNullOrWhiteSpace(src)
                            ? src
                            : defaultSource;
                    var savedTicker = vault.Settings.InstrumentTickers is not null
                        && vault.Settings.InstrumentTickers.TryGetValue(key, out var tkr)
                            ? tkr
                            : string.Empty;

                    map[key] = new IsinPriceRow
                    {
                        Key = key,
                        Kind = kind,
                        Isin = pos.Isin?.Trim().ToUpperInvariant() ?? string.Empty,
                        Symbol = pos.Symbol,
                        TickerOverride = savedTicker,
                        Name = pos.Name,
                        Currency = currency,
                        GramsPerUnit = gramsPerUnit,
                        UnitLabel = unitLabel,
                        PreviousPrice = pos.UnitPrice,
                        NewPrice = pos.UnitPrice,
                        LastDate = snap.Date,
                        Source = savedSource,
                        Status = "Cours actuel",
                        Updated = false
                    };
                }
            }
        }

        return map.Values
            .OrderBy(r => r.Kind == TrackedAssetKind.Isin ? 2 : (r.Kind == TrackedAssetKind.Bitcoin ? 0 : 1))
            .ThenBy(r => r.Name)
            .ToList();
    }

    private static (TrackedAssetKind Kind, string Key, decimal GramsPerUnit, string UnitLabel) ClassifyPosition(Position pos, string currency)
    {
        var sym = (pos.Symbol ?? string.Empty).Trim().ToUpperInvariant();
        var name = (pos.Name ?? string.Empty).Trim();
        var nameLower = name.ToLowerInvariant();
        var isin = (pos.Isin ?? string.Empty).Trim().ToUpperInvariant();

        // 1. Bitcoin (BTC / XBT) — prioritize over ISIN if clearly spot BTC/XBT
        if (sym is "BTC" or "XBT" or "XXBT" or "BTCUSD" or "BTCCHF" or "BTCEUR"
            || (string.IsNullOrWhiteSpace(isin) && (pos.AssetClass == AssetClass.Crypto || nameLower.Contains("bitcoin") || Regex.IsMatch(nameLower, @"\b(btc|xbt)\b"))))
        {
            if (sym is "BTC" or "XBT" or "XXBT" or "BTCUSD" or "BTCCHF" or "BTCEUR"
                || nameLower.Contains("bitcoin")
                || Regex.IsMatch(nameLower, @"\b(btc|xbt)\b"))
            {
                return (TrackedAssetKind.Bitcoin, $"BTC:{currency}", 1m, "1 BTC (XBT)");
            }
        }

        // 2. Physical Gold / XAU (1kg bar, 100g, 50g, 1g, or troy oz)
        var isGoldSymbol = sym is "XAU" or "GOLD" or "OR" or "XAUKG" or "XAUUSD" or "XAUCHF" or "XAUEUR" or "GC=F";
        var isGoldName = Regex.IsMatch(nameLower, @"\b(gold|xau|lingot|lingotin|vreneli|or\s+physique|or\s+fin|or\s+1\s*kg)\b")
                         || (pos.AssetClass == AssetClass.Commodity && (nameLower.Contains("gold") || Regex.IsMatch(nameLower, @"\bor\b")));

        if (isGoldSymbol || (string.IsNullOrWhiteSpace(isin) && isGoldName))
        {
            var (grams, label) = DetectGoldUnit(nameLower, sym, pos.UnitPrice);
            return (TrackedAssetKind.Gold, $"GOLD:{grams.ToString("0.####", CultureInfo.InvariantCulture)}:{currency}", grams, label);
        }

        // 3. Standard securities with ISIN (stocks, ETFs, funds, bonds)
        if (!string.IsNullOrWhiteSpace(isin))
            return (TrackedAssetKind.Isin, $"ISIN:{isin}", 0m, isin);

        // 4. Fallback: positions without ISIN that have a valid ticker Symbol (excluding plain cash currencies)
        if (!string.IsNullOrWhiteSpace(sym)
            && pos.AssetClass != AssetClass.Cash
            && sym is not ("CASH" or "CHF" or "EUR" or "USD" or "GBP" or "CAD" or "JPY"))
        {
            return (TrackedAssetKind.Isin, $"SYM:{sym}:{currency}", 0m, sym);
        }

        return (TrackedAssetKind.Isin, string.Empty, 0m, string.Empty);
    }

    private static (decimal Grams, string Label) DetectGoldUnit(string nameLower, string symUpper, decimal currentUnitPrice)
    {
        if (symUpper.Contains("KG") || Regex.IsMatch(nameLower, @"\b(1\s*kg|kg|kilo|kilogram|lingot)\b"))
            return (1000m, "Or 1 kg");

        var gramMatch = Regex.Match(nameLower, @"\b(\d+(?:[.,]\d+)?)\s*(?:g|gr|gram|gramme|grammes)\b");
        if (gramMatch.Success)
        {
            var g = StatementScannerService.ParseFlexibleDecimal(gramMatch.Groups[1].Value);
            if (g > 0m) return (g, $"Or {g:0.##} g");
        }

        // Heuristic: if unit price is clearly in the 1kg bar range (> 25'000 CHF/EUR/USD), treat as 1kg
        if (currentUnitPrice >= 25_000m)
            return (1000m, "Or 1 kg");

        return (TroyOunceGrams, "Or 1 oz");
    }

    /// <summary>
    /// Unified 1-click refresh: updates ECB FX rates, Bitcoin (XBT), Gold (XAU / 1kg), and ISIN securities,
    /// applies changes to the vault, and records LastMarketRefreshAt.
    /// </summary>
    public async Task<MarketRefreshResult> RefreshAllMarketsAsync(PatrimoineVault vault, bool createTodaySnapshot = true)
    {
        var summaryParts = new List<string>();
        bool fxUpdated = false;

        // 1. Refresh ECB FX rates first so crypto/gold currency conversions use fresh FX
        var (fxOk, fxMsg, updatedRates) = await _currency.FetchLiveRatesAsync(vault.ExchangeRates);
        if (fxOk && updatedRates is not null)
        {
            vault.ExchangeRates = updatedRates;
            fxUpdated = true;
            summaryParts.Add($"Devises BCE ✓");
        }
        else
        {
            summaryParts.Add("Devises : taux locaux conservés");
        }

        // 2. Refresh Bitcoin, Gold, and ISIN securities
        var rows = GetTrackedIsins(vault);
        int updatedAssets = 0;
        int affectedAccounts = 0;

        if (rows.Count > 0)
        {
            var (count, priceMsg) = await RefreshPricesAsync(rows, vault.Settings, vault.ExchangeRates);
            updatedAssets = count;
            affectedAccounts = ApplyPricesToVault(vault, rows, createTodaySnapshot);

            var btcCount = rows.Count(r => r.Kind == TrackedAssetKind.Bitcoin && r.Updated);
            var goldCount = rows.Count(r => r.Kind == TrackedAssetKind.Gold && r.Updated);
            var isinCount = rows.Count(r => r.Kind == TrackedAssetKind.Isin && r.Updated);

            if (btcCount > 0) summaryParts.Add("Bitcoin ✓");
            if (goldCount > 0) summaryParts.Add("Or ✓");
            if (isinCount > 0) summaryParts.Add($"{isinCount} titre(s) ISIN ✓");
            if (updatedAssets == 0) summaryParts.Add(priceMsg);
        }

        var now = DateTimeOffset.UtcNow;
        vault.Settings.LastMarketRefreshAt = now;

        var fullMessage = $"Actualisation terminée ({now.ToLocalTime():dd.MM.yyyy HH:mm}) : {string.Join(" · ", summaryParts)}.";
        return new MarketRefreshResult(fxUpdated, updatedAssets, affectedAccounts, now, fullMessage, rows);
    }

    /// <summary>
    /// Refreshes prices for all tracked rows (Bitcoin, Gold, and ISIN securities).
    /// If a price cannot be found, strictly keeps the previous price untouched.
    /// </summary>
    public async Task<(int UpdatedCount, string SummaryMessage)> RefreshPricesAsync(
        List<IsinPriceRow> rows,
        AppSettings settings,
        IReadOnlyList<ExchangeRate>? rates = null)
    {
        if (rows.Count == 0)
            return (0, "Aucun titre (ISIN, Bitcoin ou Or) n'est présent dans vos comptes.");

        var effectiveRates = rates ?? PatrimoineVault.DefaultExchangeRates();
        int totalUpdated = 0;
        var notes = new List<string>();

        // Group instruments by their selected per-instrument source (default: Gemini for ISIN, Spot for BTC/Gold)
        var spotRows = rows.Where(r => r.Source.Equals("Spot", StringComparison.OrdinalIgnoreCase)).ToList();
        var finnhubRows = rows.Where(r => r.Source.Equals("Finnhub", StringComparison.OrdinalIgnoreCase)).ToList();
        var twelveRows = rows.Where(r => r.Source.Equals("TwelveData", StringComparison.OrdinalIgnoreCase)).ToList();
        var eodhdRows = rows.Where(r => r.Source.Equals("Eodhd", StringComparison.OrdinalIgnoreCase)).ToList();
        var yahooRows = rows.Where(r => r.Source.Equals("Yahoo", StringComparison.OrdinalIgnoreCase)).ToList();
        var geminiRows = rows.Where(r => r.Source.Equals("Gemini", StringComparison.OrdinalIgnoreCase)
            || (!r.Source.Equals("Spot", StringComparison.OrdinalIgnoreCase)
                && !r.Source.Equals("Finnhub", StringComparison.OrdinalIgnoreCase)
                && !r.Source.Equals("TwelveData", StringComparison.OrdinalIgnoreCase)
                && !r.Source.Equals("Eodhd", StringComparison.OrdinalIgnoreCase)
                && !r.Source.Equals("Yahoo", StringComparison.OrdinalIgnoreCase))).ToList();

        // 1. Free Spot APIs (Bitcoin: CoinGecko/Coinbase, Gold: GoldPrice.org/PAXG)
        var btcRows = spotRows.Where(r => r.Kind == TrackedAssetKind.Bitcoin).ToList();
        var goldRows = spotRows.Where(r => r.Kind == TrackedAssetKind.Gold).ToList();

        if (btcRows.Count > 0 || goldRows.Count > 0)
        {
            var (cgBtc, cgGoldOz) = await FetchCoinGeckoSpotAsync();

            if (btcRows.Count > 0)
            {
                if (cgBtc.Count == 0)
                {
                    var cbUsd = await FetchCoinbaseBtcUsdAsync();
                    if (cbUsd > 0m) cgBtc["USD"] = cbUsd;
                }

                foreach (var r in btcRows)
                {
                    var price = ResolveCurrencySpot(cgBtc, r.Currency, effectiveRates);
                    if (price > 0m)
                    {
                        r.NewPrice = Math.Round(price, 2);
                        r.Updated = r.NewPrice != r.PreviousPrice;
                        r.Status = r.Updated ? "Spot BTC ✓" : "Spot BTC inchangé";
                        if (r.Updated) totalUpdated++;
                    }
                    else
                    {
                        r.NewPrice = r.PreviousPrice;
                        r.Updated = false;
                        r.Status = "Cours précédent conservé";
                    }
                }
            }

            if (goldRows.Count > 0)
            {
                var goldOzMap = await FetchGoldPriceOrgOzAsync();
                if (goldOzMap.Count == 0 && cgGoldOz.Count > 0)
                    goldOzMap = cgGoldOz;

                foreach (var r in goldRows)
                {
                    var pricePerOz = ResolveCurrencySpot(goldOzMap, r.Currency, effectiveRates);
                    if (pricePerOz > 0m)
                    {
                        var scaledPrice = pricePerOz * (r.GramsPerUnit / TroyOunceGrams);
                        r.NewPrice = Math.Round(scaledPrice, 2);
                        r.Updated = r.NewPrice != r.PreviousPrice;
                        r.Status = r.Updated ? $"Spot {r.UnitLabel} ✓" : $"Spot {r.UnitLabel} inchangé";
                        if (r.Updated) totalUpdated++;
                    }
                    else
                    {
                        r.NewPrice = r.PreviousPrice;
                        r.Updated = false;
                        r.Status = "Cours précédent conservé";
                    }
                }
            }
        }

        // 2. Finnhub (per-instrument selection)
        if (finnhubRows.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(settings.FinnhubApiKey))
            {
                try
                {
                    var (fhUpdated, unresolved) = await FetchViaFinnhubAsync(finnhubRows, settings.FinnhubApiKey.Trim());
                    totalUpdated += fhUpdated;
                    foreach (var r in unresolved)
                    {
                        r.NewPrice = r.PreviousPrice;
                        r.Updated = false;
                        if (string.IsNullOrWhiteSpace(r.Status) || r.Status == "Cours actuel")
                            r.Status = "Finnhub : non trouvé (vérifiez Ticker/Place)";
                    }
                }
                catch (Exception ex)
                {
                    foreach (var r in finnhubRows)
                    {
                        r.NewPrice = r.PreviousPrice;
                        r.Updated = false;
                        r.Status = "Finnhub indisponible";
                    }
                    notes.Add($"Finnhub indisponible ({ex.Message})");
                }
            }
            else
            {
                foreach (var r in finnhubRows)
                {
                    r.NewPrice = r.PreviousPrice;
                    r.Updated = false;
                    r.Status = "Clé Finnhub requise";
                }
                notes.Add("Clé Finnhub manquante");
            }
        }

        // 3. Twelve Data (per-instrument selection)
        if (twelveRows.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(settings.TwelveDataApiKey))
            {
                try
                {
                    var (tdUpdated, unresolved) = await FetchViaTwelveDataAsync(twelveRows, settings.TwelveDataApiKey.Trim(), effectiveRates);
                    totalUpdated += tdUpdated;
                    foreach (var r in unresolved)
                    {
                        r.NewPrice = r.PreviousPrice;
                        r.Updated = false;
                        if (string.IsNullOrWhiteSpace(r.Status) || r.Status == "Cours actuel")
                            r.Status = "Twelve Data : non trouvé (essayez ex. TRI:TSX)";
                    }
                }
                catch (Exception ex)
                {
                    foreach (var r in twelveRows)
                    {
                        r.NewPrice = r.PreviousPrice;
                        r.Updated = false;
                        r.Status = "Twelve Data indisponible";
                    }
                    notes.Add($"Twelve Data indisponible ({ex.Message})");
                }
            }
            else
            {
                foreach (var r in twelveRows)
                {
                    r.NewPrice = r.PreviousPrice;
                    r.Updated = false;
                    r.Status = "Clé Twelve Data requise";
                }
                notes.Add("Clé Twelve Data manquante");
            }
        }

        // 4. EODHD (per-instrument selection — native CORS + ISIN/TSX/SIX/EU/US)
        if (eodhdRows.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(settings.EodhdApiKey))
            {
                try
                {
                    var (eodUpdated, unresolved) = await FetchViaEodhdAsync(eodhdRows, settings.EodhdApiKey.Trim(), effectiveRates);
                    totalUpdated += eodUpdated;
                    foreach (var r in unresolved)
                    {
                        r.NewPrice = r.PreviousPrice;
                        r.Updated = false;
                        if (string.IsNullOrWhiteSpace(r.Status) || r.Status == "Cours actuel")
                            r.Status = "EODHD : non trouvé (essayez ex. TRI.TO)";
                    }
                }
                catch (Exception ex)
                {
                    foreach (var r in eodhdRows)
                    {
                        r.NewPrice = r.PreviousPrice;
                        r.Updated = false;
                        r.Status = "EODHD indisponible";
                    }
                    notes.Add($"EODHD indisponible ({ex.Message})");
                }
            }
            else
            {
                foreach (var r in eodhdRows)
                {
                    r.NewPrice = r.PreviousPrice;
                    r.Updated = false;
                    r.Status = "Clé EODHD requise";
                }
                notes.Add("Clé EODHD manquante");
            }
        }

        // 5. Yahoo Finance via personal Cloudflare Worker proxy
        if (yahooRows.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(settings.YahooProxyUrl))
            {
                try
                {
                    var (yhUpdated, unresolved) = await FetchViaYahooProxyAsync(yahooRows, settings.YahooProxyUrl.Trim().TrimEnd('/'), effectiveRates);
                    totalUpdated += yhUpdated;
                    foreach (var r in unresolved)
                    {
                        r.NewPrice = r.PreviousPrice;
                        r.Updated = false;
                        if (string.IsNullOrWhiteSpace(r.Status) || r.Status == "Cours actuel")
                            r.Status = "Yahoo : non trouvé (essayez ex. TRI.TO)";
                    }
                }
                catch (Exception ex)
                {
                    foreach (var r in yahooRows)
                    {
                        r.NewPrice = r.PreviousPrice;
                        r.Updated = false;
                        r.Status = "Proxy Yahoo indisponible";
                    }
                    notes.Add($"Proxy Yahoo indisponible ({ex.Message})");
                }
            }
            else
            {
                foreach (var r in yahooRows)
                {
                    r.NewPrice = r.PreviousPrice;
                    r.Updated = false;
                    r.Status = "URL Proxy Yahoo requise";
                }
                notes.Add("URL Proxy Yahoo manquante");
            }
        }

        // 6. Gemini Search Grounding (default for ISIN securities)
        if (geminiRows.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(settings.AiApiKey) && settings.AiProvider == "Gemini")
            {
                try
                {
                    var (gemUpdated, _) = await FetchViaGeminiSearchAsync(geminiRows, settings);
                    totalUpdated += gemUpdated;
                }
                catch (Exception ex)
                {
                    foreach (var r in geminiRows)
                    {
                        r.NewPrice = r.PreviousPrice;
                        r.Updated = false;
                        r.Status = $"Gemini : {ex.Message}";
                    }
                    notes.Add($"Gemini : {ex.Message}");
                }
            }
            else
            {
                foreach (var r in geminiRows)
                {
                    r.NewPrice = r.PreviousPrice;
                    r.Updated = false;
                    r.Status = "Clé Gemini requise";
                }
                notes.Add("Configurez votre clé Gemini");
            }
        }

        var msg = totalUpdated > 0
            ? $"{totalUpdated} actif(s) actualisé(s) sur {rows.Count}."
            : $"Aucun nouveau cours trouvé sur {rows.Count} actif(s). Cours précédents conservés.";
        if (notes.Count > 0)
            msg += " " + string.Join(" · ", notes) + ".";

        return (totalUpdated, msg);
    }

    private decimal ResolveCurrencySpot(Dictionary<string, decimal> spotMap, string targetCurrency, IReadOnlyList<ExchangeRate> rates)
    {
        if (spotMap.Count == 0) return 0m;
        var target = CurrencyService.Normalize(targetCurrency);
        if (spotMap.TryGetValue(target, out var direct) && direct > 0m)
            return direct;

        // Convert from CHF or USD or EUR using live FX rates
        foreach (var pivot in new[] { "CHF", "USD", "EUR" })
        {
            if (spotMap.TryGetValue(pivot, out var pivotVal) && pivotVal > 0m)
                return _currency.Convert(pivotVal, pivot, target, rates);
        }

        var first = spotMap.First();
        return _currency.Convert(first.Value, first.Key, target, rates);
    }

    /// <summary>
    /// Fetches Bitcoin (BTC) and PAX Gold (1 PAXG = 1 fine troy oz LBMA Gold) spot prices from CoinGecko (CORS-friendly, no key).
    /// </summary>
    private async Task<(Dictionary<string, decimal> Btc, Dictionary<string, decimal> GoldOz)> FetchCoinGeckoSpotAsync()
    {
        var btc = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var gold = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var url = "https://api.coingecko.com/api/v3/simple/price?ids=bitcoin,pax-gold&vs_currencies=chf,eur,usd,gbp";
            using var resp = await _http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return (btc, gold);

            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);

            if (doc.RootElement.TryGetProperty("bitcoin", out var btcEl) && btcEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in btcEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDecimal(out var v) && v > 0m)
                        btc[prop.Name.ToUpperInvariant()] = v;
                }
            }

            if (doc.RootElement.TryGetProperty("pax-gold", out var goldEl) && goldEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in goldEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDecimal(out var v) && v > 0m)
                        gold[prop.Name.ToUpperInvariant()] = v;
                }
            }
        }
        catch { /* fallback handled by caller */ }

        return (btc, gold);
    }

    private async Task<decimal> FetchCoinbaseBtcUsdAsync()
    {
        try
        {
            using var resp = await _http.GetAsync("https://api.coinbase.com/v2/prices/BTC-USD/spot");
            if (!resp.IsSuccessStatusCode) return 0m;
            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("amount", out var amt))
            {
                return StatementScannerService.ParseFlexibleDecimal(amt.GetString());
            }
        }
        catch { }
        return 0m;
    }

    /// <summary>
    /// Fetches live Gold spot price per troy oz from GoldPrice.org (CORS-friendly public endpoint).
    /// </summary>
    private async Task<Dictionary<string, decimal>> FetchGoldPriceOrgOzAsync()
    {
        var map = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var resp = await _http.GetAsync("https://data-asg.goldprice.org/dbXRates/CHF,EUR,USD");
            if (!resp.IsSuccessStatusCode) return map;

            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    var curr = item.TryGetProperty("curr", out var cEl) ? cEl.GetString()?.Trim().ToUpperInvariant() : null;
                    if (!string.IsNullOrWhiteSpace(curr)
                        && item.TryGetProperty("xauPrice", out var pEl)
                        && pEl.ValueKind == JsonValueKind.Number
                        && pEl.TryGetDecimal(out var price)
                        && price > 0m)
                    {
                        map[curr] = price;
                    }
                }
            }
        }
        catch { /* fallback to CoinGecko PAXG */ }

        return map;
    }

    /// <summary>
    /// Fetches stock/ETF quotes via Finnhub (direct CORS-friendly API).
    /// Resolves ISIN -> symbol via /api/v1/search (or uses position Symbol), then calls /api/v1/quote.
    /// Returns updated count and the list of rows that Finnhub could not quote (so Gemini can handle them).
    /// </summary>
    private async Task<(int UpdatedCount, List<IsinPriceRow> Unresolved)> FetchViaFinnhubAsync(
        List<IsinPriceRow> rows,
        string apiKey)
    {
        int updatedCount = 0;
        var unresolved = new List<IsinPriceRow>();

        foreach (var r in rows)
        {
            var candidates = new List<string>();
            var ov = r.TickerOverride?.Trim().ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(ov))
            {
                // Convert TwelveData syntax TRI:TSX -> TRI.TO for Finnhub if user typed :TSX
                if (ov.EndsWith(":TSX", StringComparison.OrdinalIgnoreCase))
                    candidates.Add(ov[..^4] + ".TO");
                else if (ov.EndsWith(":SIX", StringComparison.OrdinalIgnoreCase))
                    candidates.Add(ov[..^4] + ".SW");
                candidates.Add(ov);
            }

            var rawSym = r.Symbol?.Trim().ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(rawSym))
            {
                var curr = CurrencyService.Normalize(r.Currency);
                if (curr == "CAD" && !rawSym.Contains('.')) candidates.Add($"{rawSym}.TO");
                if (curr == "CHF" && !rawSym.Contains('.')) candidates.Add($"{rawSym}.SW");
                if (!candidates.Contains(rawSym, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(rawSym);
            }

            if (candidates.Count == 0 && !string.IsNullOrWhiteSpace(r.Isin))
            {
                var foundSym = await SearchFinnhubSymbolAsync(r.Isin, r.Currency, apiKey);
                if (!string.IsNullOrWhiteSpace(foundSym))
                    candidates.Add(foundSym);
            }

            decimal quote = 0m;
            string matchedSymbol = string.Empty;
            string? lastErr = null;

            foreach (var sym in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var (q, err) = await FetchFinnhubQuoteAsync(sym, apiKey);
                if (q > 0m)
                {
                    quote = q;
                    matchedSymbol = sym;
                    break;
                }
                if (!string.IsNullOrWhiteSpace(err)) lastErr = err;
            }

            if (quote > 0m)
            {
                r.NewPrice = Math.Round(quote, 4);
                r.Updated = r.NewPrice != r.PreviousPrice;
                r.Status = r.Updated ? $"Finnhub ({matchedSymbol}) ✓" : $"Finnhub ({matchedSymbol}) inchangé";
                if (r.Updated) updatedCount++;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(lastErr))
                    r.Status = $"Finnhub : {lastErr}";
                unresolved.Add(r);
            }
        }

        return (updatedCount, unresolved);
    }

    private async Task<string?> SearchFinnhubSymbolAsync(string query, string expectedCurrency, string apiKey)
    {
        try
        {
            var url = $"https://finnhub.io/api/v1/search?q={Uri.EscapeDataString(query)}&token={Uri.EscapeDataString(apiKey)}";
            using var resp = await _http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("result", out var results) || results.ValueKind != JsonValueKind.Array)
                return null;

            var symbols = new List<string>();
            foreach (var item in results.EnumerateArray())
            {
                if (item.TryGetProperty("symbol", out var sEl))
                {
                    var s = sEl.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(s)) symbols.Add(s);
                }
            }

            if (symbols.Count == 0) return null;

            // Prefer exchange suffix matching expected currency (e.g., USD -> no dot, CHF -> .SW, EUR -> .PA/.DE/.AS, GBP -> .L)
            var curr = CurrencyService.Normalize(expectedCurrency);
            var preferred = curr switch
            {
                "USD" => symbols.FirstOrDefault(s => !s.Contains('.')),
                "CAD" => symbols.FirstOrDefault(s => s.EndsWith(".TO", StringComparison.OrdinalIgnoreCase)),
                "CHF" => symbols.FirstOrDefault(s => s.EndsWith(".SW", StringComparison.OrdinalIgnoreCase)),
                "EUR" => symbols.FirstOrDefault(s => s.EndsWith(".PA", StringComparison.OrdinalIgnoreCase)
                                                  || s.EndsWith(".DE", StringComparison.OrdinalIgnoreCase)
                                                  || s.EndsWith(".AS", StringComparison.OrdinalIgnoreCase)
                                                  || s.EndsWith(".MI", StringComparison.OrdinalIgnoreCase)),
                "GBP" => symbols.FirstOrDefault(s => s.EndsWith(".L", StringComparison.OrdinalIgnoreCase)),
                _ => null
            };

            return preferred ?? symbols.FirstOrDefault(s => !s.Contains('.')) ?? symbols[0];
        }
        catch
        {
            return null;
        }
    }

    private async Task<(decimal Price, string? Error)> FetchFinnhubQuoteAsync(string symbol, string apiKey)
    {
        try
        {
            var url = $"https://finnhub.io/api/v1/quote?symbol={Uri.EscapeDataString(symbol)}&token={Uri.EscapeDataString(apiKey)}";
            using var resp = await _http.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode == 403) return (0m, "Accès refusé (place non incluse en gratuit)");
                if ((int)resp.StatusCode == 401) return (0m, "Clé API invalide");
                if ((int)resp.StatusCode == 429) return (0m, "Quota dépassé");
                return (0m, $"HTTP {(int)resp.StatusCode}");
            }

            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);

            if (doc.RootElement.TryGetProperty("c", out var cEl)
                && cEl.ValueKind == JsonValueKind.Number
                && cEl.TryGetDecimal(out var cVal)
                && cVal > 0m)
            {
                return (cVal, null);
            }
            if (doc.RootElement.TryGetProperty("pc", out var pcEl)
                && pcEl.ValueKind == JsonValueKind.Number
                && pcEl.TryGetDecimal(out var pcVal)
                && pcVal > 0m)
            {
                return (pcVal, null);
            }
        }
        catch (Exception ex)
        {
            return (0m, ex.Message);
        }

        return (0m, null);
    }

    /// <summary>
    /// Fetches live prices via Twelve Data API (https://api.twelvedata.com, CORS-friendly).
    /// Supports stocks/ETFs (by ISIN lookup or Symbol), Bitcoin (BTC/CHF, BTC/USD), and Gold (XAU/USD scaled to unit).
    /// </summary>
    private async Task<(int UpdatedCount, List<IsinPriceRow> Unresolved)> FetchViaTwelveDataAsync(
        List<IsinPriceRow> rows,
        string apiKey,
        IReadOnlyList<ExchangeRate> rates)
    {
        int updatedCount = 0;
        var unresolved = new List<IsinPriceRow>();

        foreach (var r in rows)
        {
            decimal price = 0m;
            string matchedSymbol = string.Empty;
            string? lastErr = null;

            if (r.Kind == TrackedAssetKind.Bitcoin)
            {
                var curr = CurrencyService.Normalize(r.Currency);
                var directSym = !string.IsNullOrWhiteSpace(r.TickerOverride) ? r.TickerOverride.Trim() : $"BTC/{curr}";
                (price, lastErr) = await FetchTwelveDataPriceAsync(directSym, apiKey);
                if (price > 0m)
                {
                    matchedSymbol = directSym;
                }
                else
                {
                    var (usd, err2) = await FetchTwelveDataPriceAsync("BTC/USD", apiKey);
                    if (usd > 0m)
                    {
                        price = _currency.Convert(usd, "USD", curr, rates);
                        matchedSymbol = "BTC/USD";
                    }
                    else if (!string.IsNullOrWhiteSpace(err2)) lastErr = err2;
                }
            }
            else if (r.Kind == TrackedAssetKind.Gold)
            {
                var curr = CurrencyService.Normalize(r.Currency);
                var (ozUsd, err) = await FetchTwelveDataPriceAsync("XAU/USD", apiKey);
                if (ozUsd > 0m)
                {
                    var ozInCurr = _currency.Convert(ozUsd, "USD", curr, rates);
                    price = ozInCurr * (r.GramsPerUnit / TroyOunceGrams);
                    matchedSymbol = "XAU/USD";
                }
                else lastErr = err;
            }
            else
            {
                var candidates = new List<string>();
                var ov = r.TickerOverride?.Trim().ToUpperInvariant();
                if (!string.IsNullOrWhiteSpace(ov))
                {
                    // Accept both TRI:TSX and TRI.TO
                    if (ov.EndsWith(".TO", StringComparison.OrdinalIgnoreCase))
                        candidates.Add(ov[..^3] + ":TSX");
                    else if (ov.EndsWith(".SW", StringComparison.OrdinalIgnoreCase))
                        candidates.Add(ov[..^3] + ":SIX");
                    candidates.Add(ov);
                }

                var rawSym = r.Symbol?.Trim().ToUpperInvariant();
                var curr = CurrencyService.Normalize(r.Currency);
                if (!string.IsNullOrWhiteSpace(rawSym))
                {
                    if (!rawSym.Contains(':'))
                    {
                        if (curr == "CAD") candidates.Add($"{rawSym}:TSX");
                        else if (curr == "CHF") candidates.Add($"{rawSym}:SIX");
                        else if (curr == "GBP") candidates.Add($"{rawSym}:LSE");
                    }
                    candidates.Add(rawSym);
                }

                // Only call Twelve Data symbol_search with Symbol or Name (Twelve Data does NOT index ISINs)
                if (candidates.Count == 0 && !string.IsNullOrWhiteSpace(r.Name))
                {
                    var foundSym = await SearchTwelveDataSymbolAsync(r.Name, r.Currency, apiKey);
                    if (!string.IsNullOrWhiteSpace(foundSym))
                        candidates.Add(foundSym);
                }

                foreach (var sym in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var (pVal, err) = await FetchTwelveDataPriceAsync(sym, apiKey);
                    if (pVal > 0m)
                    {
                        price = pVal;
                        matchedSymbol = sym;
                        break;
                    }
                    if (!string.IsNullOrWhiteSpace(err)) lastErr = err;
                }
            }

            if (price > 0m)
            {
                r.NewPrice = Math.Round(price, r.Kind == TrackedAssetKind.Isin ? 4 : 2);
                r.Updated = r.NewPrice != r.PreviousPrice;
                r.Status = r.Updated ? $"Twelve Data ({matchedSymbol}) ✓" : $"Twelve Data ({matchedSymbol}) inchangé";
                if (r.Updated) updatedCount++;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(lastErr))
                    r.Status = $"Twelve Data : {lastErr}";
                unresolved.Add(r);
            }
        }

        return (updatedCount, unresolved);
    }

    private async Task<string?> SearchTwelveDataSymbolAsync(string query, string expectedCurrency, string apiKey)
    {
        try
        {
            var url = $"https://api.twelvedata.com/symbol_search?symbol={Uri.EscapeDataString(query)}&apikey={Uri.EscapeDataString(apiKey)}";
            using var resp = await _http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return null;

            var targetCurr = CurrencyService.Normalize(expectedCurrency);
            string? fallback = null;

            foreach (var item in data.EnumerateArray())
            {
                var sym = item.TryGetProperty("symbol", out var sEl) ? sEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(sym)) continue;
                var exch = item.TryGetProperty("exchange", out var eEl) ? eEl.GetString()?.Trim() : null;
                var curr = item.TryGetProperty("currency", out var cEl) ? cEl.GetString()?.Trim().ToUpperInvariant() : null;
                var qualified = !string.IsNullOrWhiteSpace(exch) && !sym.Contains(':') ? $"{sym}:{exch}" : sym;

                fallback ??= qualified;
                if (curr == targetCurr)
                    return qualified;
            }

            return fallback;
        }
        catch
        {
            return null;
        }
    }

    private async Task<(decimal Price, string? Error)> FetchTwelveDataPriceAsync(string symbol, string apiKey)
    {
        try
        {
            string query;
            var colonIdx = symbol.IndexOf(':');
            if (colonIdx > 0 && colonIdx < symbol.Length - 1)
            {
                var symPart = symbol[..colonIdx].Trim();
                var exchPart = symbol[(colonIdx + 1)..].Trim();
                query = $"symbol={Uri.EscapeDataString(symPart)}&exchange={Uri.EscapeDataString(exchPart)}";
            }
            else
            {
                query = $"symbol={Uri.EscapeDataString(symbol)}";
            }

            var url = $"https://api.twelvedata.com/price?{query}&apikey={Uri.EscapeDataString(apiKey)}";
            using var resp = await _http.GetAsync(url);
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                return (0m, $"HTTP {(int)resp.StatusCode}");

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("status", out var st) && st.GetString() == "error")
            {
                var msg = doc.RootElement.TryGetProperty("message", out var mEl) ? mEl.GetString() : "Erreur";
                if (msg is not null && msg.Length > 75) msg = msg[..75] + "…";
                return (0m, msg);
            }
            if (doc.RootElement.TryGetProperty("price", out var pEl))
            {
                if (pEl.ValueKind == JsonValueKind.Number && pEl.TryGetDecimal(out var d))
                    return (d, null);
                if (pEl.ValueKind == JsonValueKind.String)
                    return (StatementScannerService.ParseFlexibleDecimal(pEl.GetString()), null);
            }
        }
        catch (Exception ex)
        {
            return (0m, ex.Message);
        }
        return (0m, null);
    }

    /// <summary>
    /// Fetches live/EOD prices via EODHD (https://eodhd.com, CORS-friendly, supports TSX .TO, SIX .SW, Euronext .PA, US .US, and ISIN search).
    /// </summary>
    private async Task<(int UpdatedCount, List<IsinPriceRow> Unresolved)> FetchViaEodhdAsync(
        List<IsinPriceRow> rows,
        string apiKey,
        IReadOnlyList<ExchangeRate> rates)
    {
        int updatedCount = 0;
        var unresolved = new List<IsinPriceRow>();

        foreach (var r in rows)
        {
            decimal price = 0m;
            string matchedSymbol = string.Empty;
            string? lastErr = null;
            var curr = CurrencyService.Normalize(r.Currency);

            if (r.Kind == TrackedAssetKind.Bitcoin)
            {
                var (usd, err) = await FetchEodhdQuoteAsync("BTC-USD.CC", apiKey);
                if (usd > 0m)
                {
                    price = _currency.Convert(usd, "USD", curr, rates);
                    matchedSymbol = "BTC-USD.CC";
                }
                else lastErr = err;
            }
            else if (r.Kind == TrackedAssetKind.Gold)
            {
                var (ozUsd, err) = await FetchEodhdQuoteAsync("XAUUSD.FOREX", apiKey);
                if (ozUsd > 0m)
                {
                    var ozCurr = _currency.Convert(ozUsd, "USD", curr, rates);
                    price = ozCurr * (r.GramsPerUnit / TroyOunceGrams);
                    matchedSymbol = "XAUUSD.FOREX";
                }
                else lastErr = err;
            }
            else
            {
                var candidates = BuildDotExchangeCandidates(r, defaultUsSuffix: ".US");

                // Native ISIN lookup via EODHD /api/search/{ISIN}
                if (!string.IsNullOrWhiteSpace(r.Isin))
                {
                    var found = await SearchEodhdSymbolAsync(r.Isin, curr, apiKey);
                    if (!string.IsNullOrWhiteSpace(found) && !candidates.Contains(found, StringComparer.OrdinalIgnoreCase))
                        candidates.Add(found);
                }

                foreach (var code in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var (q, err) = await FetchEodhdQuoteAsync(code, apiKey);
                    if (q > 0m)
                    {
                        price = q;
                        matchedSymbol = code;
                        break;
                    }
                    if (!string.IsNullOrWhiteSpace(err)) lastErr = err;
                }
            }

            if (price > 0m)
            {
                r.NewPrice = Math.Round(price, r.Kind == TrackedAssetKind.Isin ? 4 : 2);
                r.Updated = r.NewPrice != r.PreviousPrice;
                r.Status = r.Updated ? $"EODHD ({matchedSymbol}) ✓" : $"EODHD ({matchedSymbol}) inchangé";
                if (r.Updated) updatedCount++;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(lastErr))
                    r.Status = $"EODHD : {lastErr}";
                unresolved.Add(r);
            }
        }

        return (updatedCount, unresolved);
    }

    private async Task<string?> SearchEodhdSymbolAsync(string query, string expectedCurrency, string apiKey)
    {
        try
        {
            var url = $"https://eodhd.com/api/search/{Uri.EscapeDataString(query)}?api_token={Uri.EscapeDataString(apiKey)}&fmt=json&limit=8";
            using var resp = await _http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            string? fallback = null;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var code = item.TryGetProperty("Code", out var cEl) ? cEl.GetString()?.Trim() : null;
                var exch = item.TryGetProperty("Exchange", out var eEl) ? eEl.GetString()?.Trim() : null;
                var itemCurr = item.TryGetProperty("Currency", out var cuEl) ? cuEl.GetString()?.Trim().ToUpperInvariant() : null;
                if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(exch)) continue;

                var full = $"{code}.{exch}";
                fallback ??= full;
                if (itemCurr == expectedCurrency)
                    return full;
            }
            return fallback;
        }
        catch { return null; }
    }

    private async Task<(decimal Price, string? Error)> FetchEodhdQuoteAsync(string code, string apiKey)
    {
        try
        {
            // 1. Try real-time endpoint first
            var rtUrl = $"https://eodhd.com/api/real-time/{Uri.EscapeDataString(code)}?api_token={Uri.EscapeDataString(apiKey)}&fmt=json";
            using var rtResp = await _http.GetAsync(rtUrl);
            if ((int)rtResp.StatusCode == 401 || (int)rtResp.StatusCode == 403)
                return (0m, "Clé API invalide ou quota dépassé");
            if ((int)rtResp.StatusCode == 402)
                return (0m, "Limite quotidienne atteinte");

            if (rtResp.IsSuccessStatusCode)
            {
                var body = await rtResp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var closeVal = TryReadFlexibleDecimal(doc.RootElement, "close");
                    if (closeVal > 0m) return (closeVal, null);
                    var prevVal = TryReadFlexibleDecimal(doc.RootElement, "previousClose");
                    if (prevVal > 0m) return (prevVal, null);
                }
            }

            // 2. Fallback to latest EOD close (works on free tier for all global exchanges!)
            var eodUrl = $"https://eodhd.com/api/eod/{Uri.EscapeDataString(code)}?api_token={Uri.EscapeDataString(apiKey)}&fmt=json&order=d&limit=1";
            using var eodResp = await _http.GetAsync(eodUrl);
            if (eodResp.IsSuccessStatusCode)
            {
                var body = await eodResp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                {
                    var first = doc.RootElement[0];
                    var closeVal = TryReadFlexibleDecimal(first, "close");
                    if (closeVal > 0m) return (closeVal, null);
                }
            }
            else
            {
                return (0m, $"HTTP {(int)eodResp.StatusCode}");
            }
        }
        catch (Exception ex)
        {
            return (0m, ex.Message);
        }
        return (0m, null);
    }

    /// <summary>
    /// Fetches live prices via Yahoo Finance through the user's personal Cloudflare Worker CORS proxy.
    /// Supports worldwide exchanges (TSX .TO, SIX .SW, Euronext .PA, US, ETFs, BTC-CHF, GC=F Gold) for free.
    /// </summary>
    private async Task<(int UpdatedCount, List<IsinPriceRow> Unresolved)> FetchViaYahooProxyAsync(
        List<IsinPriceRow> rows,
        string proxyBaseUrl,
        IReadOnlyList<ExchangeRate> rates)
    {
        int updatedCount = 0;
        var unresolved = new List<IsinPriceRow>();

        foreach (var r in rows)
        {
            decimal price = 0m;
            string matchedSymbol = string.Empty;
            string? lastErr = null;
            var curr = CurrencyService.Normalize(r.Currency);

            if (r.Kind == TrackedAssetKind.Bitcoin)
            {
                var directSym = !string.IsNullOrWhiteSpace(r.TickerOverride) ? r.TickerOverride.Trim() : $"BTC-{curr}";
                var (q, err) = await FetchYahooProxyQuoteAsync(proxyBaseUrl, directSym);
                if (q > 0m)
                {
                    price = q;
                    matchedSymbol = directSym;
                }
                else
                {
                    var (usd, err2) = await FetchYahooProxyQuoteAsync(proxyBaseUrl, "BTC-USD");
                    if (usd > 0m)
                    {
                        price = _currency.Convert(usd, "USD", curr, rates);
                        matchedSymbol = "BTC-USD";
                    }
                    else lastErr = err2 ?? err;
                }
            }
            else if (r.Kind == TrackedAssetKind.Gold)
            {
                var (ozUsd, err) = await FetchYahooProxyQuoteAsync(proxyBaseUrl, "GC=F");
                if (ozUsd > 0m)
                {
                    var ozCurr = _currency.Convert(ozUsd, "USD", curr, rates);
                    price = ozCurr * (r.GramsPerUnit / TroyOunceGrams);
                    matchedSymbol = "GC=F";
                }
                else lastErr = err;
            }
            else
            {
                var candidates = BuildDotExchangeCandidates(r, defaultUsSuffix: "");

                if (!string.IsNullOrWhiteSpace(r.Isin))
                {
                    var found = await SearchYahooProxySymbolAsync(proxyBaseUrl, r.Isin, curr);
                    if (!string.IsNullOrWhiteSpace(found) && !candidates.Contains(found, StringComparer.OrdinalIgnoreCase))
                        candidates.Add(found);
                }

                foreach (var sym in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var (q, err) = await FetchYahooProxyQuoteAsync(proxyBaseUrl, sym);
                    if (q > 0m)
                    {
                        price = q;
                        matchedSymbol = sym;
                        break;
                    }
                    if (!string.IsNullOrWhiteSpace(err)) lastErr = err;
                }
            }

            if (price > 0m)
            {
                r.NewPrice = Math.Round(price, r.Kind == TrackedAssetKind.Isin ? 4 : 2);
                r.Updated = r.NewPrice != r.PreviousPrice;
                r.Status = r.Updated ? $"Yahoo ({matchedSymbol}) ✓" : $"Yahoo ({matchedSymbol}) inchangé";
                if (r.Updated) updatedCount++;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(lastErr))
                    r.Status = $"Yahoo : {lastErr}";
                unresolved.Add(r);
            }
        }

        return (updatedCount, unresolved);
    }

    private async Task<string?> SearchYahooProxySymbolAsync(string proxyBaseUrl, string query, string expectedCurrency)
    {
        try
        {
            var url = $"{proxyBaseUrl}/search?q={Uri.EscapeDataString(query)}";
            using var resp = await _http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("quotes", out var quotes) || quotes.ValueKind != JsonValueKind.Array)
                return null;

            var symbols = new List<string>();
            foreach (var item in quotes.EnumerateArray())
            {
                var sym = item.TryGetProperty("symbol", out var sEl) ? sEl.GetString()?.Trim() : null;
                if (!string.IsNullOrWhiteSpace(sym)) symbols.Add(sym);
            }
            if (symbols.Count == 0) return null;

            var preferred = expectedCurrency switch
            {
                "CAD" => symbols.FirstOrDefault(s => s.EndsWith(".TO", StringComparison.OrdinalIgnoreCase)),
                "CHF" => symbols.FirstOrDefault(s => s.EndsWith(".SW", StringComparison.OrdinalIgnoreCase)),
                "EUR" => symbols.FirstOrDefault(s => s.EndsWith(".PA", StringComparison.OrdinalIgnoreCase)
                                                  || s.EndsWith(".DE", StringComparison.OrdinalIgnoreCase)
                                                  || s.EndsWith(".AS", StringComparison.OrdinalIgnoreCase)),
                "GBP" => symbols.FirstOrDefault(s => s.EndsWith(".L", StringComparison.OrdinalIgnoreCase)),
                "USD" => symbols.FirstOrDefault(s => !s.Contains('.')),
                _ => null
            };
            return preferred ?? symbols[0];
        }
        catch { return null; }
    }

    private async Task<(decimal Price, string? Error)> FetchYahooProxyQuoteAsync(string proxyBaseUrl, string symbol)
    {
        try
        {
            var url = $"{proxyBaseUrl}/quote?symbol={Uri.EscapeDataString(symbol)}";
            using var resp = await _http.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
                return (0m, $"HTTP {(int)resp.StatusCode}");

            var body = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("chart", out var chart)
                && chart.TryGetProperty("result", out var results)
                && results.ValueKind == JsonValueKind.Array
                && results.GetArrayLength() > 0
                && results[0].TryGetProperty("meta", out var meta))
            {
                var reg = TryReadFlexibleDecimal(meta, "regularMarketPrice");
                if (reg > 0m) return (reg, null);
                var prev = TryReadFlexibleDecimal(meta, "chartPreviousClose");
                if (prev > 0m) return (prev, null);
            }
        }
        catch (Exception ex)
        {
            return (0m, ex.Message);
        }
        return (0m, null);
    }

    private static List<string> BuildDotExchangeCandidates(IsinPriceRow r, string defaultUsSuffix)
    {
        var candidates = new List<string>();
        var ov = r.TickerOverride?.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(ov))
        {
            if (ov.EndsWith(":TSX", StringComparison.OrdinalIgnoreCase)) candidates.Add(ov[..^4] + ".TO");
            else if (ov.EndsWith(":SIX", StringComparison.OrdinalIgnoreCase)) candidates.Add(ov[..^4] + ".SW");
            else if (ov.EndsWith(":EPA", StringComparison.OrdinalIgnoreCase)) candidates.Add(ov[..^4] + ".PA");
            else if (ov.EndsWith(":LSE", StringComparison.OrdinalIgnoreCase)) candidates.Add(ov[..^4] + ".L");
            else if (!ov.Contains('.') && !string.IsNullOrEmpty(defaultUsSuffix)) candidates.Add(ov + defaultUsSuffix);
            candidates.Add(ov);
        }

        var rawSym = r.Symbol?.Trim().ToUpperInvariant();
        var curr = CurrencyService.Normalize(r.Currency);
        if (!string.IsNullOrWhiteSpace(rawSym))
        {
            if (!rawSym.Contains('.'))
            {
                if (curr == "CAD") candidates.Add($"{rawSym}.TO");
                else if (curr == "CHF") candidates.Add($"{rawSym}.SW");
                else if (curr == "GBP") candidates.Add($"{rawSym}.L");
                else if (curr == "USD" && !string.IsNullOrEmpty(defaultUsSuffix)) candidates.Add($"{rawSym}{defaultUsSuffix}");
            }
            candidates.Add(rawSym);
        }

        return candidates;
    }

    private static decimal TryReadFlexibleDecimal(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var el)) return 0m;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var d)) return d;
        if (el.ValueKind == JsonValueKind.String) return StatementScannerService.ParseFlexibleDecimal(el.GetString());
        return 0m;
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
            var tickerHint = !string.IsNullOrWhiteSpace(r.TickerOverride) ? r.TickerOverride.Trim() : r.Symbol;
            listBuilder.AppendLine($"- KEY: {r.Key} | Ticker/Place: {tickerHint} | ISIN: {r.Isin} | Nom: {r.Name} | Devise attendue: {r.Currency}");
        }

        var prompt = $$"""
            Recherche le dernier cours de marché (prix unitaire de clôture ou actuel) pour chacun des instruments financiers suivants, dans la devise attendue et sur la place boursière indiquée dans Ticker/Place (ex: TRI:TSX = Toronto Stock Exchange en CAD, NESN:SIX = SIX Swiss Exchange en CHF).
            Instruments :
            {{listBuilder}}

            Réponds UNIQUEMENT par un objet JSON valide (sans texte autour, sans bloc markdown) au format exact :
            {
              "prices": [
                { "key": "ISIN:CA8849038085", "isin": "CA8849038085", "symbol": "TRI:TSX", "price": 245.50, "currency": "CAD", "found": true }
              ]
            }
            Règles strictes :
            - Recopie exactement la valeur "key" fournie pour chaque instrument.
            - Si tu ne trouves pas de cours fiable, mets "found": false et "price": null.
            - Ne devine jamais un prix. Utilise le point décimal standard JSON.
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
        {
            string detail = $"HTTP {(int)resp.StatusCode}";
            try
            {
                using var errDoc = JsonDocument.Parse(body);
                if (errDoc.RootElement.TryGetProperty("error", out var errObj)
                    && errObj.TryGetProperty("message", out var msgEl))
                {
                    var m = msgEl.GetString();
                    if (!string.IsNullOrWhiteSpace(m))
                        detail = m.Length > 80 ? m[..80] + "…" : m;
                }
            }
            catch { }
            throw new InvalidOperationException(detail);
        }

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
                    var found = !item.TryGetProperty("found", out var fEl) || fEl.ValueKind != JsonValueKind.False;
                    if (!found) continue;

                    decimal price = 0m;
                    if (item.TryGetProperty("price", out var pEl))
                    {
                        if (pEl.ValueKind == JsonValueKind.Number && pEl.TryGetDecimal(out var d))
                            price = d;
                        else if (pEl.ValueKind == JsonValueKind.String)
                            price = StatementScannerService.ParseFlexibleDecimal(pEl.GetString());
                    }
                    if (price <= 0m) continue;

                    if (item.TryGetProperty("key", out var kEl) && !string.IsNullOrWhiteSpace(kEl.GetString()))
                        foundPrices[kEl.GetString()!.Trim()] = price;
                    if (item.TryGetProperty("isin", out var iEl) && !string.IsNullOrWhiteSpace(iEl.GetString()))
                        foundPrices[iEl.GetString()!.Trim().ToUpperInvariant()] = price;
                    if (item.TryGetProperty("symbol", out var sEl) && !string.IsNullOrWhiteSpace(sEl.GetString()))
                        foundPrices[sEl.GetString()!.Trim().ToUpperInvariant()] = price;
                }
            }
        }

        int updatedCount = 0;
        foreach (var r in rows)
        {
            decimal newPrice = 0m;
            if (!foundPrices.TryGetValue(r.Key, out newPrice)
                && (string.IsNullOrWhiteSpace(r.Isin) || !foundPrices.TryGetValue(r.Isin, out newPrice))
                && (string.IsNullOrWhiteSpace(r.TickerOverride) || !foundPrices.TryGetValue(r.TickerOverride.Trim(), out newPrice))
                && (string.IsNullOrWhiteSpace(r.Symbol) || !foundPrices.TryGetValue(r.Symbol.Trim(), out newPrice)))
            {
                newPrice = 0m;
            }

            if (newPrice > 0m)
            {
                r.NewPrice = newPrice;
                r.Updated = newPrice != r.PreviousPrice;
                r.Status = r.Updated ? "Gemini ✓" : "Gemini inchangé";
                if (r.Updated) updatedCount++;
            }
            else
            {
                r.NewPrice = r.PreviousPrice;
                r.Updated = false;
                r.Status = "Gemini : non trouvé (précédent conservé)";
            }
        }

        var msg = updatedCount > 0
            ? $"{updatedCount} titre(s) actualisé(s) sur {rows.Count}."
            : $"Aucun nouveau cours trouvé sur {rows.Count} titre(s).";
        return (updatedCount, msg);
    }

    /// <summary>
    /// Applies updated prices (ISIN, Bitcoin, Gold) to the vault's active accounts.
    /// If createTodaySnapshot is true, creates/updates a snapshot dated today so historical dates remain intact.
    /// </summary>
    public int ApplyPricesToVault(PatrimoineVault vault, IReadOnlyList<IsinPriceRow> rows, bool createTodaySnapshot)
    {
        var priceMap = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Key) && r.NewPrice > 0m && r.NewPrice != r.PreviousPrice)
            .ToDictionary(r => r.Key, r => r.NewPrice, StringComparer.OrdinalIgnoreCase);

        if (priceMap.Count == 0) return 0;

        var today = DateOnly.FromDateTime(DateTime.Today);
        int affectedAccounts = 0;

        foreach (var account in vault.Accounts.Where(a => a.IsActive && !vault.IsDebtAccount(a)))
        {
            var latest = _analytics.GetLatestSnapshot(vault, account.Id);
            if (latest is null || latest.Positions.Count == 0) continue;

            bool Matches(Position p, out decimal newPrice)
            {
                var curr = CurrencyService.Normalize(string.IsNullOrWhiteSpace(p.Currency) ? account.Currency : p.Currency);
                var (_, key, _, _) = ClassifyPosition(p, curr);
                if (!string.IsNullOrWhiteSpace(key) && priceMap.TryGetValue(key, out newPrice))
                    return true;
                newPrice = 0m;
                return false;
            }

            var hasMatch = latest.Positions.Any(p => Matches(p, out _));
            if (!hasMatch) continue;

            if (createTodaySnapshot && latest.Date < today)
            {
                var clonedPositions = latest.Positions.Select(p =>
                {
                    var newUnitPrice = Matches(p, out var np) ? np : p.UnitPrice;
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
                    SourceFileName = "Actualisation marchés (FX/Titres/BTC/Or)",
                    Notes = $"Mise à jour des cours au {today:dd.MM.yyyy}",
                    Positions = clonedPositions
                });
            }
            else
            {
                foreach (var p in latest.Positions)
                {
                    if (Matches(p, out var np))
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
