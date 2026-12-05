using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Patrimoine.Models;

namespace Patrimoine.Services;

public class CurrencyService
{
    private readonly HttpClient _http;

    public CurrencyService(HttpClient http)
    {
        _http = http;
    }

    public decimal Convert(decimal amount, string fromCurrency, string toCurrency, IReadOnlyList<ExchangeRate> rates)
    {
        if (amount == 0m) return 0m;
        var from = Normalize(fromCurrency);
        var to = Normalize(toCurrency);
        if (from == to) return amount;

        var fromToChf = GetRateToChf(from, rates);
        var toToChf = GetRateToChf(to, rates);
        if (toToChf == 0m) return amount;

        var inChf = amount * fromToChf;
        return inChf / toToChf;
    }

    public decimal GetRateToChf(string currency, IReadOnlyList<ExchangeRate> rates)
    {
        var code = Normalize(currency);
        if (code == "CHF") return 1m;
        var found = rates.FirstOrDefault(r => Normalize(r.Currency) == code);
        if (found is not null && found.RateToChf > 0m) return found.RateToChf;

        var fallback = PatrimoineVault.DefaultExchangeRates()
            .FirstOrDefault(r => Normalize(r.Currency) == code);
        return fallback?.RateToChf ?? 1m;
    }

    public decimal GetRate(string fromCurrency, string toCurrency, IReadOnlyList<ExchangeRate> rates)
        => Convert(1m, fromCurrency, toCurrency, rates);

    public async Task<(bool Success, string Message, List<ExchangeRate>? UpdatedRates)> FetchLiveRatesAsync(
        IReadOnlyList<ExchangeRate> currentRates)
    {
        try
        {
            // Frankfurter API (ECB rates, free, CORS-friendly, no API key required)
            var response = await _http.GetFromJsonAsync<FrankfurterResponse>(
                "https://api.frankfurter.dev/v1/latest?base=CHF");

            if (response?.Rates is null || response.Rates.Count == 0)
                return (false, "Aucun taux reçu depuis l'API ECB.", null);

            var updated = new List<ExchangeRate>
            {
                new() { Currency = "CHF", RateToChf = 1m, UpdatedAt = DateTimeOffset.UtcNow, IsManual = false }
            };

            var tracked = currentRates
                .Select(r => Normalize(r.Currency))
                .Concat(["EUR", "USD", "GBP", "CAD", "JPY", "AUD", "SEK", "NOK"])
                .Distinct()
                .Where(c => c != "CHF");

            foreach (var code in tracked)
            {
                var existing = currentRates.FirstOrDefault(r => Normalize(r.Currency) == code);
                if (existing is { IsManual: true })
                {
                    updated.Add(existing);
                    continue;
                }

                if (response.Rates.TryGetValue(code, out var chfToForeign) && chfToForeign > 0m)
                {
                    updated.Add(new ExchangeRate
                    {
                        Currency = code,
                        RateToChf = Math.Round(1m / chfToForeign, 6),
                        UpdatedAt = DateTimeOffset.UtcNow,
                        IsManual = false
                    });
                }
                else if (existing is not null)
                {
                    updated.Add(existing);
                }
            }

            return (true, $"Taux mis à jour (BCE {response.Date}).", updated);
        }
        catch (Exception ex)
        {
            return (false, $"Mode hors-ligne ou erreur réseau ({ex.Message}). Taux locaux conservés.", null);
        }
    }

    public static string Normalize(string? currency)
        => string.IsNullOrWhiteSpace(currency) ? "CHF" : currency.Trim().ToUpperInvariant();

    private sealed class FrankfurterResponse
    {
        [JsonPropertyName("date")]
        public string Date { get; set; } = string.Empty;

        [JsonPropertyName("rates")]
        public Dictionary<string, decimal> Rates { get; set; } = new();
    }
}
