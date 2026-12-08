using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Patrimoine.Models;

namespace Patrimoine.Services;

public record GenevaTaxBreakdown(
    decimal GrossIncome,
    decimal TaxableIncomeIcc,
    decimal TaxableIncomeIfd,
    decimal CantonalIncomeTax,
    decimal CommunalIncomeTax,
    decimal TotalIccIncomeTax,
    decimal FederalIncomeTaxIfd,
    decimal TaxableWealth,
    decimal CantonalWealthTaxBeforeShield,
    decimal CommunalWealthTaxBeforeShield,
    decimal SupplementaryWealthTax,
    decimal TotalIccWealthTaxBeforeShield,
    decimal ShieldReferenceIncome,
    decimal ShieldIccCeiling,
    decimal FiscalShieldReduction,
    decimal TotalIccWealthTaxAfterShield,
    decimal TotalIccFinal,
    decimal TotalTaxFinal,
    decimal EffectiveIncomeTaxRate,
    decimal EffectiveGlobalRateOnIncome,
    decimal MarginalIccIncomeRate,
    decimal MarginalIfdIncomeRate,
    decimal MarginalTotalIncomeRate
);

public class GenevaTaxService
{
    private readonly HttpClient _http;

    public GenevaTaxService(HttpClient http)
    {
        _http = http;
    }

    public static readonly IReadOnlyList<(string Name, decimal Centimes)> OfficialMunicipalities2026 =
    [
        ("Genève (Ville)", 45.5m),
        ("Anières", 31.0m),
        ("Bellevue", 31.0m),
        ("Bernex", 44.0m),
        ("Carouge", 40.0m),
        ("Chêne-Bougeries", 32.0m),
        ("Chêne-Bourg", 43.0m),
        ("Choulex", 34.0m),
        ("Collonge-Bellerive", 29.0m),
        ("Cologny", 25.0m),
        ("Confignon", 43.0m),
        ("Corsier", 32.0m),
        ("Genthod", 25.0m),
        ("Grand-Saconnex", 41.0m),
        ("Hermance", 35.0m),
        ("Lancy", 47.0m),
        ("Meinier", 33.0m),
        ("Meyrin", 42.0m),
        ("Onex", 50.0m),
        ("Plan-les-Ouates", 37.0m),
        ("Pregny-Chambésy", 30.0m),
        ("Puplinge", 43.0m),
        ("Satigny", 38.0m),
        ("Thônex", 42.0m),
        ("Troinex", 35.0m),
        ("Vandoeuvres", 27.0m),
        ("Vernier", 50.0m),
        ("Versoix", 44.0m),
        ("Veyrier", 37.0m)
    ];

    public GenevaTaxBreakdown Calculate(GenevaTaxSimulation s)
    {
        var grossIncome = Math.Max(0m, s.SalaryOrPensionIncome + s.WealthYieldIncome + s.OtherTaxableIncome);

        // Child deductions (approx. ICC GE 13'000 CHF/child, IFD 6'700 CHF/child)
        var iccChildDed = s.ChildrenCount * 13_000m;
        var ifdChildDed = s.ChildrenCount * 6_700m;

        var taxableIcc = Math.Max(0m, grossIncome - Math.Max(0m, s.Deductions) - iccChildDed);
        var taxableIfd = Math.Max(0m, grossIncome - Math.Max(0m, s.Deductions) - ifdChildDed);

        // 1. ICC Income Tax (LIPP Art. 41 — splitting 2.0 for married)
        var baseIncomeTax = ComputeGenevaBaseIncomeTax(taxableIcc, s.IsMarried);
        var cantonalMult = 1m + (s.CantonalCentimes / 100m) + (s.HomeCareCentimes / 100m);
        var communalMult = Math.Max(0m, s.CommunalCentimes) / 100m;

        var cantonalIncTax = baseIncomeTax * cantonalMult;
        var communalIncTax = baseIncomeTax * communalMult;
        var totalIccIncTax = cantonalIncTax + communalIncTax;

        // 2. Federal Direct Income Tax (IFD — LIFD Art. 36)
        var ifdTax = ComputeFederalIncomeTaxIfd(taxableIfd, s.IsMarried);

        // 3. ICC Wealth Tax (LIPP Art. 58 & 59)
        var socialWealthDed = (s.IsMarried ? 177_596m : 88_798m) + (s.ChildrenCount * 44_399m);
        var taxableWealth = Math.Max(0m, s.NetTaxableWealth - socialWealthDed);
        var (baseWealthTax, suppWealthTax) = ComputeGenevaWealthTaxParts(taxableWealth);

        var cantonalWealthTax = baseWealthTax * cantonalMult;
        var communalWealthTax = baseWealthTax * communalMult;
        var totalIccWealthBeforeShield = cantonalWealthTax + communalWealthTax + suppWealthTax;

        // 4. Bouclier fiscal genevois (LIPP Art. 60)
        // - Applies ONLY to ICC (cantonal + communal income + wealth); IFD is excluded.
        // - Minimum net wealth yield floor = 1% of net wealth (anti-abuse rule).
        // - ICC total capped at 60% of shield reference income; reduction is deducted from ICC wealth tax only.
        var minWealthYield = Math.Max(0m, s.NetTaxableWealth) * (Math.Max(0m, s.MinimumWealthYieldPercent) / 100m);
        var yieldShortfallAddback = Math.Max(0m, minWealthYield - Math.Max(0m, s.WealthYieldIncome));
        var shieldRefIncome = taxableIcc + yieldShortfallAddback;
        var shieldCeiling = shieldRefIncome * (Math.Clamp(s.FiscalShieldCapPercent, 10m, 100m) / 100m);

        var totalIccBeforeShield = totalIccIncTax + totalIccWealthBeforeShield;
        decimal shieldReduction = 0m;
        if (s.EnableFiscalShield && totalIccBeforeShield > shieldCeiling)
        {
            var excess = totalIccBeforeShield - shieldCeiling;
            // Reduction applies strictly to ICC wealth tax (income tax is never reduced by Art. 60)
            shieldReduction = Math.Min(totalIccWealthBeforeShield, excess);
        }

        var totalIccWealthAfterShield = Math.Max(0m, totalIccWealthBeforeShield - shieldReduction);
        var totalIccFinal = totalIccIncTax + totalIccWealthAfterShield;
        var totalFinal = totalIccFinal + ifdTax;

        var effIncRate = grossIncome > 0m ? ((totalIccIncTax + ifdTax) / grossIncome) * 100m : 0m;
        var effGlobalRate = grossIncome > 0m ? (totalFinal / grossIncome) * 100m : 0m;

        // Exact marginal income tax rate on +1'000 CHF of additional taxable income (ICC + IFD)
        const decimal step = 1_000m;
        var baseIncPlus = ComputeGenevaBaseIncomeTax(taxableIcc + step, s.IsMarried);
        var marginalIccIncRate = ((baseIncPlus - baseIncomeTax) * (cantonalMult + communalMult) / step) * 100m;
        var ifdPlus = ComputeFederalIncomeTaxIfd(taxableIfd + step, s.IsMarried);
        var marginalIfdIncRate = ((ifdPlus - ifdTax) / step) * 100m;
        var marginalTotalIncRate = marginalIccIncRate + marginalIfdIncRate;

        return new GenevaTaxBreakdown(
            GrossIncome: Math.Round(grossIncome, 0),
            TaxableIncomeIcc: Math.Round(taxableIcc, 0),
            TaxableIncomeIfd: Math.Round(taxableIfd, 0),
            CantonalIncomeTax: Math.Round(cantonalIncTax, 0),
            CommunalIncomeTax: Math.Round(communalIncTax, 0),
            TotalIccIncomeTax: Math.Round(totalIccIncTax, 0),
            FederalIncomeTaxIfd: Math.Round(ifdTax, 0),
            TaxableWealth: Math.Round(taxableWealth, 0),
            CantonalWealthTaxBeforeShield: Math.Round(cantonalWealthTax, 0),
            CommunalWealthTaxBeforeShield: Math.Round(communalWealthTax, 0),
            SupplementaryWealthTax: Math.Round(suppWealthTax, 0),
            TotalIccWealthTaxBeforeShield: Math.Round(totalIccWealthBeforeShield, 0),
            ShieldReferenceIncome: Math.Round(shieldRefIncome, 0),
            ShieldIccCeiling: Math.Round(shieldCeiling, 0),
            FiscalShieldReduction: Math.Round(shieldReduction, 0),
            TotalIccWealthTaxAfterShield: Math.Round(totalIccWealthAfterShield, 0),
            TotalIccFinal: Math.Round(totalIccFinal, 0),
            TotalTaxFinal: Math.Round(totalFinal, 0),
            EffectiveIncomeTaxRate: Math.Round(effIncRate, 2),
            EffectiveGlobalRateOnIncome: Math.Round(effGlobalRate, 2),
            MarginalIccIncomeRate: Math.Round(marginalIccIncRate, 2),
            MarginalIfdIncomeRate: Math.Round(marginalIfdIncRate, 2),
            MarginalTotalIncomeRate: Math.Round(marginalTotalIncRate, 2)
        );
    }

    /// <summary>
    /// Refreshes latest cantonal, municipal and federal tax rates for the selected Geneva municipality
    /// via Gemini + Google Search Grounding (if configured) or official built-in 2025/2026 Geneva tables.
    /// </summary>
    public async Task<(bool Success, string Message)> RefreshLatestRatesAsync(GenevaTaxSimulation sim, AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.AiApiKey) && settings.AiProvider == "Gemini")
        {
            try
            {
                var model = string.IsNullOrWhiteSpace(settings.AiModel) ? "gemini-3.5-flash-lite" : settings.AiModel.Trim();
                var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(settings.AiApiKey.Trim())}";

                var prompt = $$"""
                    Recherche les taux fiscaux officiels les plus récents ({{sim.TaxYear}}) pour le Canton de Genève et la commune de "{{sim.Municipality}}" :
                    - centimes additionnels communaux (ex: 45.5 pour Ville de Genève, 25 pour Cologny, 40 pour Carouge)
                    - centimes additionnels cantonaux (47.5)
                    - centime aide à domicile (1.0)
                    - plafond bouclier fiscal LIPP art. 60 (60.0)
                    Réponds UNIQUEMENT en JSON valide sans texte autour :
                    { "communalCentimes": 45.5, "cantonalCentimes": 47.5, "homeCareCentimes": 1.0, "shieldCapPercent": 60.0, "year": 2026 }
                    """;

                var payload = new
                {
                    contents = new[] { new { parts = new object[] { new { text = prompt } } } },
                    tools = new object[] { new { google_search = new { } } },
                    generationConfig = new { temperature = 0.0 }
                };

                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };
                using var resp = await _http.SendAsync(req);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(body);
                    var raw = string.Join("\n", doc.RootElement
                        .GetProperty("candidates")[0]
                        .GetProperty("content")
                        .GetProperty("parts")
                        .EnumerateArray()
                        .Where(p => p.TryGetProperty("text", out _))
                        .Select(p => p.GetProperty("text").GetString() ?? ""));

                    var match = Regex.Match(raw, @"\{[\s\S]*\}");
                    if (match.Success)
                    {
                        using var rateDoc = JsonDocument.Parse(match.Value);
                        var root = rateDoc.RootElement;
                        if (root.TryGetProperty("communalCentimes", out var cc) && cc.TryGetDecimal(out var cVal) && cVal is >= 15m and <= 70m)
                            sim.CommunalCentimes = cVal;
                        if (root.TryGetProperty("cantonalCentimes", out var cant) && cant.TryGetDecimal(out var cantVal) && cantVal is >= 30m and <= 65m)
                            sim.CantonalCentimes = cantVal;
                        if (root.TryGetProperty("homeCareCentimes", out var hc) && hc.TryGetDecimal(out var hcVal) && hcVal is >= 0m and <= 5m)
                            sim.HomeCareCentimes = hcVal;
                        if (root.TryGetProperty("shieldCapPercent", out var sc) && sc.TryGetDecimal(out var scVal) && scVal is >= 40m and <= 80m)
                            sim.FiscalShieldCapPercent = scVal;

                        sim.RatesSourceNote = $"Taux actualisés en ligne (AFC Genève {sim.TaxYear} · {sim.Municipality})";
                        return (true, $"Taux officiels actualisés pour {sim.Municipality} : {sim.CommunalCentimes:0.#} centimes communaux, {sim.CantonalCentimes:0.#}% cantonal.");
                    }
                }
            }
            catch
            {
                // Fall back cleanly to built-in official 2025/2026 table
            }
        }

        // Official built-in 2025/2026 Geneva tables
        var found = OfficialMunicipalities2026.FirstOrDefault(m => m.Name.Equals(sim.Municipality, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(found.Name))
            sim.CommunalCentimes = found.Centimes;
        sim.CantonalCentimes = 47.5m;
        sim.HomeCareCentimes = 1.0m;
        sim.FiscalShieldCapPercent = 60.0m;
        sim.MinimumWealthYieldPercent = 1.0m;
        sim.RatesSourceNote = $"Barèmes officiels Genève 2025/2026 ({sim.Municipality} : {sim.CommunalCentimes:0.#} centimes)";
        return (true, $"Barèmes officiels Genève 2025/2026 chargés pour {sim.Municipality} ({sim.CommunalCentimes:0.#} centimes communaux, 47.5% cantonal, barème LIFD fédéral).");
    }

    /// <summary>
    /// Geneva LIPP Art. 41 base income tax (before cantonal/communal centimes), with splitting 2.0 for married couples.
    /// </summary>
    private static decimal ComputeGenevaBaseIncomeTax(decimal taxableIncome, bool isMarried)
    {
        if (taxableIncome <= 0m) return 0m;
        var splitBase = isMarried ? taxableIncome / 2.0m : taxableIncome;

        // LIPP Art. 41 indexed base brackets (approx. 2025/2026 RCEPF)
        (decimal Upper, decimal Rate)[] brackets =
        [
            (18_549m,  0.000m),
            (22_362m,  0.0704m),
            (24_598m,  0.0792m),
            (26_835m,  0.0880m),
            (29_071m,  0.0968m),
            (34_662m,  0.1056m),
            (39_135m,  0.1144m),
            (43_607m,  0.1232m),
            (48_079m,  0.1276m),
            (77_150m,  0.1320m),
            (126_346m, 0.1364m),
            (170_000m, 0.1452m),
            (275_000m, 0.1540m),
            (412_000m, 0.1628m),
            (645_000m, 0.1672m)
        ];

        decimal tax = 0m;
        decimal prev = 0m;
        foreach (var b in brackets)
        {
            if (splitBase <= prev) break;
            var slice = Math.Min(splitBase, b.Upper) - prev;
            tax += slice * b.Rate;
            prev = b.Upper;
        }
        if (splitBase > prev)
            tax += (splitBase - prev) * 0.1672m;

        return isMarried ? tax * 2.0m : tax;
    }

    /// <summary>
    /// Official Swiss Federal Direct Tax (IFD — LIFD Art. 36) progressive brackets (single vs married).
    /// </summary>
    private static decimal ComputeFederalIncomeTaxIfd(decimal taxableIncome, bool isMarried)
    {
        if (taxableIncome <= 0m) return 0m;

        (decimal Upper, decimal Rate)[] brackets = isMarried
            ? [
                (29_300m,  0.00m),
                (52_500m,  0.01m),
                (60_200m,  0.02m),
                (77_600m,  0.03m),
                (93_100m,  0.04m),
                (106_600m, 0.05m),
                (118_300m, 0.06m),
                (128_000m, 0.07m),
                (135_700m, 0.08m),
                (141_500m, 0.09m),
                (145_500m, 0.10m),
                (147_500m, 0.11m),
                (149_500m, 0.12m),
                (928_700m, 0.13m)
            ]
            : [
                (15_000m,  0.00m),
                (32_800m,  0.0077m),
                (42_900m,  0.0088m),
                (57_200m,  0.0264m),
                (75_200m,  0.0297m),
                (81_000m,  0.0594m),
                (107_400m, 0.0660m),
                (139_600m, 0.0880m),
                (182_600m, 0.1100m),
                (783_200m, 0.1320m)
            ];

        decimal tax = 0m;
        decimal prev = 0m;
        foreach (var b in brackets)
        {
            if (taxableIncome <= prev) break;
            var slice = Math.Min(taxableIncome, b.Upper) - prev;
            tax += slice * b.Rate;
            prev = b.Upper;
        }
        if (taxableIncome > prev)
            tax += (taxableIncome - prev) * 0.115m;

        // Federal direct tax cap at 11.5% of total taxable income
        return Math.Min(tax, taxableIncome * 0.115m);
    }

    private static (decimal BaseTax, decimal SuppTax) ComputeGenevaWealthTaxParts(decimal taxableWealth)
    {
        if (taxableWealth <= 0m) return (0m, 0m);

        (decimal Upper, decimal BasePermille, decimal SuppPermille)[] brackets =
        [
            (118_398m,   1.4875m, 0.0000m),
            (236_795m,   1.9125m, 0.0956m),
            (355_193m,   2.3375m, 0.1169m),
            (473_591m,   2.5500m, 0.2550m),
            (710_387m,   2.7625m, 0.2763m),
            (947_182m,   2.9750m, 0.4463m),
            (1_183_977m, 3.1875m, 0.4781m),
            (1_420_773m, 3.4000m, 0.6800m),
            (1_775_966m, 3.6125m, 0.7225m),
            (3_551_932m, 3.8250m, 0.9563m)
        ];

        decimal baseTax = 0m;
        decimal suppTax = 0m;
        decimal prevUpper = 0m;

        foreach (var b in brackets)
        {
            if (taxableWealth <= prevUpper) break;
            var slice = Math.Min(taxableWealth, b.Upper) - prevUpper;
            baseTax += slice * (b.BasePermille / 1000m);
            suppTax += slice * (b.SuppPermille / 1000m);
            prevUpper = b.Upper;
        }

        if (taxableWealth > prevUpper)
        {
            var topSlice = taxableWealth - prevUpper;
            baseTax += topSlice * (3.8250m / 1000m);
            suppTax += topSlice * (1.1475m / 1000m);
        }

        return (baseTax, suppTax);
    }
}
