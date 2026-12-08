using System.Globalization;
using System.Text;
using System.Text.Json;
using Patrimoine.Models;

namespace Patrimoine.Services;

public class OptimizationInputs
{
    public int SafetyBufferMonths { get; set; } = 6;
    public decimal CashOpportunityReturnPercent { get; set; } = 3.5m;
    public decimal LppBuybackTestChf { get; set; } = 50_000m;
    public decimal SciShareSaleDiscountPercent { get; set; } = 10.0m;
}

public record AdvisorRecommendation(
    string Category,        // Placements, SCI, Fiscalité GE, Héritage
    string Severity,        // high, medium, info, good
    string Title,
    string Detail,
    decimal EstimatedAnnualImpactChf,
    string ActionLink,
    string ActionLabel
);

public record SciExitStrategyComparison(
    decimal AssetSaleNetTotalEur,
    decimal AssetSaleNetChEur,
    decimal AssetSaleNetFrEur,
    decimal AssetSaleTotalTaxEur,
    decimal ShareSaleNetTotalEur,
    decimal ShareSaleNetChEur,
    decimal ShareSaleNetFrEur,
    decimal ShareSaleDiscountEur,
    decimal BreakEvenDiscountPercent,
    decimal? BreakEvenDiscountFrPercent,
    decimal? BreakEvenDiscountChPercent,
    decimal DeltaTotalEur,
    decimal DeltaFrEur,
    decimal DeltaChEur,
    decimal DeltaChChf,
    decimal CcaTaxFreeEur,
    bool ShareSaleIsBetter
);

public record MunicipalityComparisonRow(
    string Name,
    decimal Centimes,
    decimal TotalTaxChf,
    decimal AnnualSavingsVsCurrentChf,
    bool IsCurrent
);

public record OptimizationReport(
    int HealthScore,
    decimal TotalPotentialAnnualGainChf,
    decimal MarginalTaxRatePercent,
    decimal ExcessCashChf,
    decimal TopPositionWeightPercent,
    string TopPositionName,
    decimal NonChfWeightPercent,
    decimal NetMortgageRatePercent,
    decimal LppImmediateTaxSavingsChf,
    decimal LppAnnualWealthTaxSavingsChf,
    List<AdvisorRecommendation> Recommendations,
    SciExitStrategyComparison SciComparison,
    List<MunicipalityComparisonRow> MunicipalityComparison,
    GenevaTaxBreakdown TaxBreakdown
);

public class OptimizationAdvisorService
{
    private readonly PortfolioAnalyticsService _analytics;
    private readonly CurrencyService _currency;
    private readonly GenevaTaxService _genevaTax;
    private readonly HttpClient _http;

    public OptimizationAdvisorService(
        PortfolioAnalyticsService analytics,
        CurrencyService currency,
        GenevaTaxService genevaTax,
        HttpClient http)
    {
        _analytics = analytics;
        _currency = currency;
        _genevaTax = genevaTax;
        _http = http;
    }

    public OptimizationReport Analyze(PatrimoineVault vault, OptimizationInputs inputs)
    {
        var baseCurr = vault.Settings.BaseCurrency;
        var debtSummary = _analytics.GetDebtSummary(vault);
        var passiveSummary = _analytics.GetPassiveIncomeSummary(vault);
        var taxSim = vault.GenevaTax ?? new GenevaTaxSimulation();
        var taxBreakdown = _genevaTax.Calculate(taxSim);
        var prevSim = vault.PrevoyanceExit ?? new PrevoyanceExitSimulation();
        var projSim = vault.Projection ?? new WealthProjectionSimulation();
        var sciSim = vault.SciExit ?? new SciExitSimulation();
        var inhSim = vault.Inheritance ?? new InheritanceSimulation();

        var recs = new List<AdvisorRecommendation>();
        int score = 88;

        // --- 1. PLACEMENTS & PORTEFEUILLE TITRES ---
        var totalAssetsChf = _currency.Convert(debtSummary.TotalAssetsBase, baseCurr, "CHF", vault.ExchangeRates);
        decimal totalCashChf = 0m;
        decimal totalFinancialChf = 0m;
        var positionTotalsChf = new Dictionary<string, (string Name, decimal ValueChf)>(StringComparer.OrdinalIgnoreCase);
        var institutionTotalsChf = new Dictionary<string, (string Name, decimal ValueChf)>(StringComparer.OrdinalIgnoreCase);
        decimal nonChfChf = 0m;

        foreach (var acc in vault.Accounts.Where(a => a.IsActive && !vault.IsDebtAccount(a)))
        {
            var snap = _analytics.GetLatestSnapshot(vault, acc.Id);
            if (snap is null) continue;
            var def = vault.GetAccountType(acc);
            var accValChf = _analytics.GetSnapshotValue(snap, acc, "CHF", vault.ExchangeRates, signed: true, isDebtOverride: false);
            if (accValChf <= 0m) continue;

            var instName = vault.Institutions.FirstOrDefault(i => i.Id == acc.InstitutionId)?.Name ?? "Autre";
            institutionTotalsChf[acc.InstitutionId] = institutionTotalsChf.TryGetValue(acc.InstitutionId, out var iv)
                ? (iv.Name, iv.ValueChf + accValChf)
                : (instName, accValChf);

            var cashChf = _currency.Convert(snap.CashBalance, acc.Currency, "CHF", vault.ExchangeRates);
            if (cashChf > 0m)
            {
                if (CurrencyService.Normalize(acc.Currency) != "CHF") nonChfChf += cashChf;

                // Only count checking / current accounts (Comptes courants) as available idle cash
                var typeNameLower = (def.Name ?? string.Empty).ToLowerInvariant();
                var isCheckingAccount = acc.EffectiveTypeId.Equals(nameof(AccountType.BankCash), StringComparison.OrdinalIgnoreCase)
                                        || typeNameLower.Contains("courant")
                                        || typeNameLower.Contains("checking");
                if (isCheckingAccount)
                    totalCashChf += cashChf;
            }

            if (def.EffectiveAssetClass != AssetClass.RealEstate)
                totalFinancialChf += accValChf;

            foreach (var pos in snap.Positions)
            {
                var pCurr = string.IsNullOrWhiteSpace(pos.Currency) ? acc.Currency : pos.Currency;
                var valChf = _currency.Convert(pos.MarketValue, pCurr, "CHF", vault.ExchangeRates);
                if (valChf <= 0m) continue;
                if (CurrencyService.Normalize(pCurr) != "CHF") nonChfChf += valChf;

                var pKey = !string.IsNullOrWhiteSpace(pos.Isin) ? pos.Isin : (!string.IsNullOrWhiteSpace(pos.Symbol) ? pos.Symbol : pos.Name);
                positionTotalsChf[pKey] = positionTotalsChf.TryGetValue(pKey, out var pv)
                    ? (pv.Name, pv.ValueChf + valChf)
                    : (pos.Name, valChf);
            }
        }

        // 1a. Concentration sur un titre unique
        decimal topPosPct = 0m;
        string topPosName = "—";
        if (totalFinancialChf > 0m && positionTotalsChf.Count > 0)
        {
            var top = positionTotalsChf.Values.OrderByDescending(x => x.ValueChf).First();
            topPosName = top.Name;
            topPosPct = Math.Round((top.ValueChf / totalFinancialChf) * 100m, 1);
            if (topPosPct >= 18m)
            {
                score -= 8;
                recs.Add(new AdvisorRecommendation(
                    "Placements",
                    topPosPct >= 30m ? "high" : "medium",
                    $"Concentration élevée sur {topPosName} ({topPosPct:0.0}%)",
                    $"Cette position représente {topPosPct:0.0}% de votre portefeuille financier. Envisagez un allègement progressif (en franchise d'impôt sur les gains en capital privés en Suisse) vers des ETF diversifiés monde/Suisse.",
                    0m,
                    "comptes",
                    "Voir Comptes & Titres"
                ));
            }
        }

        // 1b. Concentration par établissement
        if (totalAssetsChf > 0m && institutionTotalsChf.Count > 1)
        {
            var topInst = institutionTotalsChf.Values.OrderByDescending(x => x.ValueChf).First();
            var topInstPct = Math.Round((topInst.ValueChf / totalAssetsChf) * 100m, 1);
            if (topInstPct >= 55m)
            {
                score -= 5;
                recs.Add(new AdvisorRecommendation(
                    "Placements",
                    "medium",
                    $"Forte concentration chez {topInst.Name} ({topInstPct:0.0}%)",
                    $"Plus de la moitié de vos actifs bruts sont logés dans un seul établissement. Répartir liquidités (garantie esisuisse limitée à 100'000 CHF/banque) et titres sur 2–3 établissements réduit le risque opérationnel.",
                    0m,
                    "comptes",
                    "Répartir mes comptes"
                ));
            }
        }

        // 1c. Exposition devises hors CHF
        var nonChfPct = totalAssetsChf > 0m ? Math.Round((nonChfChf / totalAssetsChf) * 100m, 1) : 0m;
        if (nonChfPct >= 55m)
        {
            score -= 4;
            recs.Add(new AdvisorRecommendation(
                "Placements",
                "info",
                $"Exposition élevée aux devises étrangères ({nonChfPct:0.0}% hors CHF)",
                $"Vos dépenses de retraite étant principalement en CHF, une part majoritaire en USD/EUR/CAD expose votre pouvoir d'achat au risque de change (le CHF s'appréciant historiquement). Envisagez des ETF couverts CHF (hedged) ou des actifs suisses.",
                0m,
                "",
                "Voir répartition devises"
            ));
        }

        // 1d. Liquidités dormantes (Cash drag)
        var monthlyNeedChf = Math.Max(3_000m, prevSim.TargetMonthlyNetNeed);
        var targetBufferChf = monthlyNeedChf * Math.Clamp(inputs.SafetyBufferMonths, 1, 24);
        var excessCashChf = Math.Max(0m, totalCashChf - targetBufferChf);
        if (excessCashChf >= 25_000m)
        {
            var oppGain = Math.Round(excessCashChf * (inputs.CashOpportunityReturnPercent / 100m), 0);
            score -= 6;
            recs.Add(new AdvisorRecommendation(
                "Placements",
                excessCashChf >= 100_000m ? "high" : "medium",
                $"Liquidités excédentaires (comptes courants) : {DisplayLabels.FormatCompactMoney(excessCashChf, "CHF")}",
                $"Sur vos comptes courants uniquement, au-delà de votre matelas de sécurité ({inputs.SafetyBufferMonths} mois = {DisplayLabels.FormatCompactMoney(targetBufferChf, "CHF")}), ce cash subit l'inflation. Déployé à {inputs.CashOpportunityReturnPercent:0.0}%/an (ETF/obligations/rachat LPP), il générerait ~{DisplayLabels.FormatMoney(oppGain, "CHF")}/an.",
                oppGain,
                "comptes",
                "Optimiser liquidités"
            ));
        }

        // 1e. Fiscalité dividendes vs gains en capital à Genève
        var passiveChf = _currency.Convert(passiveSummary.AnnualIncomeBase, baseCurr, "CHF", vault.ExchangeRates);
        var marginalRate = taxBreakdown.MarginalTotalIncomeRate;
        if (passiveChf >= 10_000m && marginalRate >= 30m)
        {
            var estDivTax = Math.Round(passiveChf * (marginalRate / 100m), 0);
            var potentialSaving = Math.Round(estDivTax * 0.35m, 0);
            recs.Add(new AdvisorRecommendation(
                "Placements",
                "info",
                $"Efficacité fiscale des revenus passifs (taux marginal {marginalRate:0.0}%)",
                $"Vos revenus passifs estimés ({DisplayLabels.FormatCompactMoney(passiveChf, "CHF")}/an) subissent ~{DisplayLabels.FormatCompactMoney(estDivTax, "CHF")}/an d'impôt sur le revenu. En Suisse, privilégier des titres orientés croissance / gains en capital (0% d'impôt privé) ou réserves d'apports en capital (RAC exonérées) améliore nettement le rendement net.",
                potentialSaving,
                "impots-geneve",
                "Simuler Impôts"
            ));
        }

        // 1f. Arbitrage Hypothèque vs Investissement
        decimal avgDebtRate = 0m;
        decimal netMortgageRate = 0m;
        if (debtSummary.TotalDebtsBase > 0m)
        {
            avgDebtRate = debtSummary.EstimatedAnnualInterestBase > 0m
                ? Math.Round((debtSummary.EstimatedAnnualInterestBase / debtSummary.TotalDebtsBase) * 100m, 2)
                : 1.75m;
            netMortgageRate = Math.Round(avgDebtRate * (1m - (marginalRate / 100m)), 2);
            var expectedInvestNet = Math.Max(0m, projSim.FinancialReturnPercent - projSim.FinancialTaxDragPercent);

            if (expectedInvestNet > netMortgageRate + 1.0m)
            {
                recs.Add(new AdvisorRecommendation(
                    "Placements",
                    "good",
                    $"Effet de levier hypothécaire favorable (coût net {netMortgageRate:0.00}% vs {expectedInvestNet:0.00}%)",
                    $"Après déduction fiscale des intérêts au taux marginal ({marginalRate:0.0}%), votre dette vous coûte ~{netMortgageRate:0.00}% net/an, contre ~{expectedInvestNet:0.00}% net attendu sur vos placements. Maintenir la dette (et amortir indirectement via 3a/LPP) reste mathématiquement avantageux.",
                    0m,
                    "hypotheques",
                    "Voir Hypothèques"
                ));
            }
            else
            {
                var debtChf = _currency.Convert(debtSummary.TotalDebtsBase, baseCurr, "CHF", vault.ExchangeRates);
                var saveInt = Math.Round(debtChf * Math.Max(0m, netMortgageRate - expectedInvestNet) / 100m, 0);
                recs.Add(new AdvisorRecommendation(
                    "Placements",
                    "medium",
                    $"Amortissement hypothécaire à envisager (coût net {netMortgageRate:0.00}%)",
                    $"Le coût net de votre dette ({netMortgageRate:0.00}%) est proche ou supérieur au rendement net attendu ({expectedInvestNet:0.00}%). Un remboursement partiel réduit votre risque sans sacrifier le rendement.",
                    saveInt,
                    "projection",
                    "Simuler remboursement"
                ));
            }
        }

        // --- 2. STRATÉGIES DE SORTIE SCI (IS FRANCE · FR / CH) ---
        var sciComp = CompareSciExitStrategies(sciSim, inputs.SciShareSaleDiscountPercent, vault.ExchangeRates);
        if (sciComp.ShareSaleIsBetter)
        {
            var diffEur = sciComp.DeltaTotalEur;
            var diffChf = _currency.Convert(diffEur, "EUR", "CHF", vault.ExchangeRates);
            var frSign = sciComp.DeltaFrEur >= 0m ? "+" : "";
            var chSign = sciComp.DeltaChEur >= 0m ? "+" : "";
            var beParts = new List<string>();
            if (sciComp.BreakEvenDiscountFrPercent.HasValue) beParts.Add($"{sciComp.BreakEvenDiscountFrPercent.Value:0.1}% FR");
            if (sciComp.BreakEvenDiscountChPercent.HasValue) beParts.Add($"{sciComp.BreakEvenDiscountChPercent.Value:0.1}% GE");
            var beDetail = beParts.Count > 0 ? $" ({string.Join(" / ", beParts)})" : "";
            recs.Add(new AdvisorRecommendation(
                "SCI",
                "high",
                $"Cession des parts SCI plus rentable (+{DisplayLabels.FormatCompactMoney(diffEur, "EUR")})",
                $"Avec une décote acheteur de {inputs.SciShareSaleDiscountPercent:0.#}% : impact 🇫🇷 Associé France {frSign}{DisplayLabels.FormatCompactMoney(sciComp.DeltaFrEur, "EUR")} · 🇨🇭 Associé Genève {chSign}{DisplayLabels.FormatCompactMoney(sciComp.DeltaChEur, "EUR")} (≈ {chSign}{DisplayLabels.FormatCompactMoney(sciComp.DeltaChChf, "CHF")}). Point mort décote : {sciComp.BreakEvenDiscountPercent:0.1}% global{beDetail}.",
                Math.Round(diffChf / 5m, 0),
                "sci-exit",
                "Ajuster simulation SCI"
            ));
        }
        else
        {
            var frSign = sciComp.DeltaFrEur >= 0m ? "+" : "";
            var chSign = sciComp.DeltaChEur >= 0m ? "+" : "";
            recs.Add(new AdvisorRecommendation(
                "SCI",
                "info",
                $"Vente de l'immeuble préférable si la décote parts dépasse {sciComp.BreakEvenDiscountPercent:0.1}%",
                $"À {inputs.SciShareSaleDiscountPercent:0.#}% de décote, la cession de parts varie de {frSign}{DisplayLabels.FormatCompactMoney(sciComp.DeltaFrEur, "EUR")} (🇫🇷 FR) et {chSign}{DisplayLabels.FormatCompactMoney(sciComp.DeltaChEur, "EUR")} (🇨🇭 GE). La vente directe + remboursement des CCA à 0% ({DisplayLabels.FormatCompactMoney(sciComp.CcaTaxFreeEur, "EUR")}) est préférable au-delà de {sciComp.BreakEvenDiscountPercent:0.1}% de décote.",
                0m,
                "sci-exit",
                "Ouvrir simulateur SCI"
            ));
        }

        if (!sciSim.ChQualifiedParticipation && (100m - sciSim.ShareholderFrPercent) >= 10m)
        {
            recs.Add(new AdvisorRecommendation(
                "SCI",
                "high",
                "Activez l'imposition partielle Suisse (participation qualifiée ≥ 10%)",
                $"L'associé suisse détient {100m - sciSim.ShareholderFrPercent:0.#}% de la SCI (≥ 10%). Il est éligible à l'imposition partielle des dividendes/bonis en Suisse (60–70% imposable seulement).",
                0m,
                "sci-exit",
                "Vérifier dans SCI"
            ));
        }

        // --- 3. OPTIMISATIONS FISCALES GENÈVE (LPP, COMMUNES, BOUCLIER) ---
        var buyback = Math.Max(0m, inputs.LppBuybackTestChf);
        var lppImmediateSave = Math.Round(buyback * (marginalRate / 100m), 0);
        var lppWealthSave = Math.Round(buyback * 0.0065m, 0); // ~0.65% avg marginal GE wealth tax
        if (buyback > 0m && marginalRate > 15m)
        {
            recs.Add(new AdvisorRecommendation(
                "Fiscalité GE",
                "high",
                $"Rachat LPP ({DisplayLabels.FormatCompactMoney(buyback, "CHF")}) : -{DisplayLabels.FormatCompactMoney(lppImmediateSave, "CHF")} d'impôt immédiat",
                $"À votre taux marginal de {marginalRate:0.0}%, un rachat 2e pilier génère ~{DisplayLabels.FormatMoney(lppImmediateSave, "CHF")} d'économie d'impôt sur le revenu + ~{DisplayLabels.FormatMoney(lppWealthSave, "CHF")}/an d'ISF économisé. Attention : respecter le délai légal de blocage de 3 ans avant tout retrait en capital.",
                lppImmediateSave,
                "prevoyance-exit",
                "Simuler Prévoyance"
            ));
        }

        if (prevSim.CapitalWithdrawTranches < 2 && prevSim.CapitalWithdrawPercent > 0m)
        {
            recs.Add(new AdvisorRecommendation(
                "Fiscalité GE",
                "medium",
                "Échelonner le retrait en capital LPP / 3a sur 2 à 3 années fiscales",
                "Votre simulation Prévoyance prévoit un retrait en 1 seule tranche. Scinder les retraits (3e pilier A + retraite partielle LPP + conjoint) sur 2–3 exercices casse la progressivité de l'impôt sur les prestations en capital.",
                0m,
                "prevoyance-exit",
                "Tester échelonnement"
            ));
        }

        // Comparateur de communes genevoises
        var muniComp = CompareGenevaMunicipalities(taxSim, taxBreakdown.TotalTaxFinal);
        var bestMuni = muniComp.OrderBy(m => m.TotalTaxChf).FirstOrDefault();
        if (bestMuni is not null && !bestMuni.IsCurrent && bestMuni.AnnualSavingsVsCurrentChf >= 3_000m)
        {
            recs.Add(new AdvisorRecommendation(
                "Fiscalité GE",
                bestMuni.AnnualSavingsVsCurrentChf >= 10_000m ? "high" : "info",
                $"Arbitrage communal GE : jusqu'à -{DisplayLabels.FormatCompactMoney(bestMuni.AnnualSavingsVsCurrentChf, "CHF")}/an",
                $"Passer de {taxSim.Municipality} ({taxSim.CommunalCentimes:0.#} centimes) à {bestMuni.Name} ({bestMuni.Centimes:0.#} centimes) réduirait votre charge fiscale annuelle d'environ {DisplayLabels.FormatMoney(bestMuni.AnnualSavingsVsCurrentChf, "CHF")}/an (soit {DisplayLabels.FormatCompactMoney(bestMuni.AnnualSavingsVsCurrentChf * 10m, "CHF")} sur 10 ans).",
                bestMuni.AnnualSavingsVsCurrentChf,
                "impots-geneve",
                "Comparer dans Impôts"
            ));
        }

        // Diagnostic Bouclier fiscal (Art. 60 LIPP)
        var minYield1Pct = taxSim.NetTaxableWealth * 0.01m;
        if (taxSim.EnableFiscalShield && taxBreakdown.FiscalShieldReduction > 0m)
        {
            recs.Add(new AdvisorRecommendation(
                "Fiscalité GE",
                "good",
                $"Bouclier fiscal Art. 60 LIPP actif (-{DisplayLabels.FormatCompactMoney(taxBreakdown.FiscalShieldReduction, "CHF")}/an)",
                $"Votre impôt sur la fortune est plafonné. Attention : chaque franc de revenu imposable supplémentaire augmente le plafond ICC de 60 centimes (+IFD). Privilégiez les gains en capital exonérés plutôt que les dividendes.",
                0m,
                "impots-geneve",
                "Voir calcul bouclier"
            ));
        }
        else if (taxSim.NetTaxableWealth >= 1_500_000m && taxSim.WealthYieldIncome < minYield1Pct)
        {
            recs.Add(new AdvisorRecommendation(
                "Fiscalité GE",
                "info",
                "Plancher de rendement 1% du Bouclier fiscal (Art. 60 LIPP)",
                $"Votre rendement fortune déclaré ({DisplayLabels.FormatCompactMoney(taxSim.WealthYieldIncome, "CHF")}) est inférieur au plancher légal de 1% ({DisplayLabels.FormatCompactMoney(minYield1Pct, "CHF")}). En cas de déclenchement du bouclier, l'AFC Genève retient au minimum ce rendement de 1%.",
                0m,
                "impots-geneve",
                "Vérifier dans Impôts"
            ));
        }

        // --- 4. HÉRITAGE & TRANSMISSION FR–CH ---
        if (inhSim.Assets.Count > 0)
        {
            var frAssetsForYounger = inhSim.Assets
                .Where(a => a.Location == "FR" && a.ElderPercent < 100m)
                .Sum(a => a.NetValueChf * ((100m - a.ElderPercent) / 100m));
            var chAssetsForElder = inhSim.Assets
                .Where(a => a.Location == "CH" && a.ElderPercent > 0m)
                .Sum(a => a.NetValueChf * (a.ElderPercent / 100m));

            if (inhSim.ElderFranceSixYearsRule && chAssetsForElder > 150_000m)
            {
                recs.Add(new AdvisorRecommendation(
                    "Héritage",
                    "medium",
                    "Optimiser l'allocation des biens CH vs FR entre vos enfants",
                    $"En raison de l'art. 750 ter CGI (résidence FR ≥ 6 ans), l'aîné en France est taxé sur les biens mondiaux reçus, alors que la cadette à Genève bénéficie de 0% en ligne directe sur les biens suisses. Envisagez des donations graduelles utilisant l'abattement FR de 100'000 €/15 ans et l'assurance-vie (Art. 990 I : 152'500 €).",
                    0m,
                    "heritage",
                    "Optimiser Héritage"
                ));
            }
            else if (frAssetsForYounger > 100_000m)
            {
                recs.Add(new AdvisorRecommendation(
                    "Héritage",
                    "info",
                    "Biens français légués à l'héritière à Genève : droits FR applicables",
                    "Les biens situés en France restent taxables en France même pour un héritier résidant à Genève (après abattement de 100'000 €). Utilisez la simulation Héritage pour équilibrer la répartition nette après impôt.",
                    0m,
                    "heritage",
                    "Ouvrir Héritage"
                ));
            }
        }

        var orderedRecs = recs
            .OrderByDescending(r => r.Severity == "high" ? 3 : r.Severity == "medium" ? 2 : r.Severity == "info" ? 1 : 0)
            .ThenByDescending(r => r.EstimatedAnnualImpactChf)
            .ToList();

        var potentialGain = orderedRecs.Sum(r => Math.Max(0m, r.EstimatedAnnualImpactChf));
        score = Math.Clamp(score, 45, 98);

        return new OptimizationReport(
            HealthScore: score,
            TotalPotentialAnnualGainChf: Math.Round(potentialGain, 0),
            MarginalTaxRatePercent: marginalRate,
            ExcessCashChf: Math.Round(excessCashChf, 0),
            TopPositionWeightPercent: topPosPct,
            TopPositionName: topPosName,
            NonChfWeightPercent: nonChfPct,
            NetMortgageRatePercent: netMortgageRate,
            LppImmediateTaxSavingsChf: lppImmediateSave,
            LppAnnualWealthTaxSavingsChf: lppWealthSave,
            Recommendations: orderedRecs,
            SciComparison: sciComp,
            MunicipalityComparison: muniComp,
            TaxBreakdown: taxBreakdown
        );
    }

    private SciExitStrategyComparison CompareSciExitStrategies(SciExitSimulation s, decimal shareDiscountPct, IReadOnlyList<ExchangeRate> rates)
    {
        // Scenario 1: Asset sale + liquidation (exact SciExit formula)
        var vnc = Math.Max(0m, (s.PurchasePrice + s.AcquisitionAndWorks) - s.AccumulatedDepreciation);
        var netSale = Math.Max(0m, s.SalePrice - s.SellingCosts);
        var taxable = Math.Max(0m, (netSale - vnc) - s.TaxLossCarryForward);
        decimal isTax = s.EligibleReducedIsRate && s.ReducedIsThreshold > 0m
            ? Math.Min(taxable, s.ReducedIsThreshold) * (s.ReducedIsRate / 100m) + Math.Max(0m, taxable - s.ReducedIsThreshold) * (s.NormalIsRate / 100m)
            : taxable * (s.NormalIsRate / 100m);

        var cash = netSale - s.RemainingBankLoan - isTax + s.ExistingSciCash;
        var totalCca = s.ShareholderFrCca + s.ShareholderChCca;
        var grossBoni = Math.Max(0m, cash - totalCca - s.ShareCapital - s.DissolutionCosts);
        var partTax = grossBoni * (s.PartitionTaxRate / 100m);
        var distBoni = Math.Max(0m, grossBoni - partTax);

        var frPct = Math.Clamp(s.ShareholderFrPercent, 0m, 100m) / 100m;
        var chPct = 1m - frPct;

        var frBoni = distBoni * frPct;
        var frTax = frBoni * (s.FrDividendTaxRate / 100m);
        var frNet = s.ShareholderFrCca + s.ShareCapital * frPct + (frBoni - frTax);

        var chBoni = distBoni * chPct;
        var chWh = chBoni * (s.FrWithholdingRateForCh / 100m);
        var chDom = chBoni * (s.ChQualifiedParticipation ? s.ChTaxableDividendPercent / 100m : 1m) * (s.ChMarginalTaxRate / 100m);
        var chTax = chWh + Math.Max(0m, chDom - (s.ChApplyTaxCredit ? Math.Min(chWh, chDom) : 0m));
        var chNet = s.ShareholderChCca + s.ShareCapital * chPct + (chBoni - chTax);

        var assetNetTotal = frNet + chNet;
        var assetTotalTax = isTax + partTax + frTax + chTax;

        // Scenario 2: Direct sale of SCI shares (buyer takes latent IS -> negotiates discount on property value)
        // Net equity value of shares = SalePrice*(1 - discount) - SellingCosts - RemainingLoan + ExistingCash - TotalCCA
        decimal ComputeShareSaleNet(decimal discPct, out decimal sFrNet, out decimal sChNet)
        {
            var discountedProperty = s.SalePrice * (1m - Math.Clamp(discPct, 0m, 50m) / 100m);
            var equityPrice = Math.Max(0m, discountedProperty - s.SellingCosts - s.RemainingBankLoan + s.ExistingSciCash - totalCca);
            var frGain = Math.Max(0m, equityPrice * frPct - s.ShareCapital * frPct);
            // FR resident: PFU 30% on share capital gain; CH resident: 0% private capital gain in CH (note: FR SPI real-estate predominance tax may apply ~19%+7.5% PS if applicable — modeled conservatively at 19% for CH SPI)
            var frShareTax = frGain * (s.FrDividendTaxRate / 100m);
            var chGain = Math.Max(0m, equityPrice * chPct - s.ShareCapital * chPct);
            var chShareTax = chGain * 0.265m; // Art. 244 bis A CGI (19% + 7.5% prélèvement solidarité résident CH/EEE sur SCI à prépondérance immo)

            sFrNet = s.ShareholderFrCca + (equityPrice * frPct) - frShareTax;
            sChNet = s.ShareholderChCca + (equityPrice * chPct) - chShareTax;
            return sFrNet + sChNet;
        }

        var shareNetTotal = ComputeShareSaleNet(shareDiscountPct, out var shareFrNet, out var shareChNet);

        // Find break-even discount percentages (Total, FR, CH) via binary search (0%..60%)
        decimal FindBreakEven(Func<decimal, decimal> getter, decimal target)
        {
            // If even at 0% discount the share sale yields less than asset sale, break-even is 0%
            if (getter(0m) <= target) return 0m;

            decimal lo = 0m, hi = 60m;
            for (int iter = 0; iter < 20; iter++)
            {
                var mid = (lo + hi) / 2m;
                if (getter(mid) >= target) lo = mid;
                else hi = mid;
            }
            return Math.Round((lo + hi) / 2m, 1);
        }

        var breakEven = FindBreakEven(d => ComputeShareSaleNet(d, out _, out _), assetNetTotal);
        decimal? breakEvenFr = frPct > 0m
            ? FindBreakEven(d => { ComputeShareSaleNet(d, out var f, out _); return f; }, frNet)
            : null;
        decimal? breakEvenCh = chPct > 0m
            ? FindBreakEven(d => { ComputeShareSaleNet(d, out _, out var c); return c; }, chNet)
            : null;

        var deltaTotal = Math.Round(shareNetTotal - assetNetTotal, 0);
        var deltaFr = Math.Round(shareFrNet - frNet, 0);
        var deltaCh = Math.Round(shareChNet - chNet, 0);
        var deltaChChf = Math.Round(_currency.Convert(deltaCh, "EUR", "CHF", rates), 0);

        return new SciExitStrategyComparison(
            AssetSaleNetTotalEur: Math.Round(assetNetTotal, 0),
            AssetSaleNetChEur: Math.Round(chNet, 0),
            AssetSaleNetFrEur: Math.Round(frNet, 0),
            AssetSaleTotalTaxEur: Math.Round(assetTotalTax, 0),
            ShareSaleNetTotalEur: Math.Round(shareNetTotal, 0),
            ShareSaleNetChEur: Math.Round(shareChNet, 0),
            ShareSaleNetFrEur: Math.Round(shareFrNet, 0),
            ShareSaleDiscountEur: Math.Round(s.SalePrice * (Math.Clamp(shareDiscountPct, 0m, 50m) / 100m), 0),
            BreakEvenDiscountPercent: breakEven,
            BreakEvenDiscountFrPercent: breakEvenFr,
            BreakEvenDiscountChPercent: breakEvenCh,
            DeltaTotalEur: deltaTotal,
            DeltaFrEur: deltaFr,
            DeltaChEur: deltaCh,
            DeltaChChf: deltaChChf,
            CcaTaxFreeEur: Math.Round(totalCca, 0),
            ShareSaleIsBetter: shareNetTotal > assetNetTotal
        );
    }

    private List<MunicipalityComparisonRow> CompareGenevaMunicipalities(GenevaTaxSimulation baseSim, decimal currentTotalTax)
    {
        string[] benchmarkNames = ["Cologny", "Vandoeuvres", "Collonge-Bellerive", "Chêne-Bougeries", "Veyrier", "Carouge", "Genève (Ville)", "Lancy"];
        var list = new List<MunicipalityComparisonRow>();

        foreach (var name in benchmarkNames)
        {
            var found = GenevaTaxService.OfficialMunicipalities2026.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(found.Name)) continue;

            var clone = new GenevaTaxSimulation
            {
                TaxYear = baseSim.TaxYear,
                Municipality = found.Name,
                CommunalCentimes = found.Centimes,
                CantonalCentimes = baseSim.CantonalCentimes,
                HomeCareCentimes = baseSim.HomeCareCentimes,
                IsMarried = baseSim.IsMarried,
                ChildrenCount = baseSim.ChildrenCount,
                SalaryOrPensionIncome = baseSim.SalaryOrPensionIncome,
                WealthYieldIncome = baseSim.WealthYieldIncome,
                OtherTaxableIncome = baseSim.OtherTaxableIncome,
                Deductions = baseSim.Deductions,
                NetTaxableWealth = baseSim.NetTaxableWealth,
                EnableFiscalShield = baseSim.EnableFiscalShield,
                FiscalShieldCapPercent = baseSim.FiscalShieldCapPercent,
                MinimumWealthYieldPercent = baseSim.MinimumWealthYieldPercent
            };

            var calc = _genevaTax.Calculate(clone);
            var isCurr = found.Name.Equals(baseSim.Municipality, StringComparison.OrdinalIgnoreCase);
            list.Add(new MunicipalityComparisonRow(
                Name: found.Name,
                Centimes: found.Centimes,
                TotalTaxChf: calc.TotalTaxFinal,
                AnnualSavingsVsCurrentChf: Math.Round(currentTotalTax - calc.TotalTaxFinal, 0),
                IsCurrent: isCurr
            ));
        }

        // Ensure current municipality is included even if not in benchmarkNames
        if (!list.Any(m => m.IsCurrent))
        {
            list.Add(new MunicipalityComparisonRow(
                Name: baseSim.Municipality,
                Centimes: baseSim.CommunalCentimes,
                TotalTaxChf: currentTotalTax,
                AnnualSavingsVsCurrentChf: 0m,
                IsCurrent: true
            ));
        }

        return list.OrderBy(m => m.TotalTaxChf).ToList();
    }

    /// <summary>
    /// Option 2: On-demand anonymized Gemini AI 12–36 month action plan.
    /// Sends ONLY aggregated ratios and rounded figures (zero bank names, zero IBANs, zero personal names).
    /// </summary>
    public async Task<(bool Success, string PlanMarkdown)> GenerateAiActionPlanAsync(
        PatrimoineVault vault,
        OptimizationReport report)
    {
        var settings = vault.Settings;
        if (string.IsNullOrWhiteSpace(settings.AiApiKey) || settings.AiProvider != "Gemini")
            return (false, "Configurez votre clé API Gemini dans Réglages & Sync pour activer la synthèse IA personnalisée.");

        try
        {
            var model = string.IsNullOrWhiteSpace(settings.AiModel) ? "gemini-3.5-flash-lite" : settings.AiModel.Trim();
            var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(settings.AiApiKey.Trim())}";

            var debt = _analytics.GetDebtSummary(vault);
            var netWorthChf = Math.Round(_currency.Convert(debt.NetWorthBase, settings.BaseCurrency, "CHF", vault.ExchangeRates) / 10_000m, 0) * 10_000m;
            var debtChf = Math.Round(_currency.Convert(debt.TotalDebtsBase, settings.BaseCurrency, "CHF", vault.ExchangeRates) / 10_000m, 0) * 10_000m;
            var proj = vault.Projection ?? new WealthProjectionSimulation();
            var tax = vault.GenevaTax ?? new GenevaTaxSimulation();

            var summaryPoints = string.Join("\n", report.Recommendations.Take(8).Select(r => $"- [{r.Category}] {r.Title} : {r.Detail}"));

            var prompt = $$"""
                Tu es un conseiller patrimonial indépendant spécialisé en fiscalité franco-suisse (résident Canton de Genève, SCI à l'IS en France, 2e pilier suisse LPP, succession FR/CH).
                Voici un profil STRICTEMENT ANONYMISÉ (montants arrondis) :
                - Âge actuel : {{proj.CurrentAge}} ans · Retraite cible : {{proj.RetirementAge}} ans
                - Fortune nette consolidée : ~{{netWorthChf:N0}} CHF · Dettes hypothécaires : ~{{debtChf:N0}} CHF (coût net après impôt : {{report.NetMortgageRatePercent:0.00}}%)
                - Commune GE : {{tax.Municipality}} ({{tax.CommunalCentimes:0.#}} centimes) · Taux marginal revenu : {{report.MarginalTaxRatePercent:0.0}}% · Bouclier fiscal Art. 60 LIPP : {{(report.TaxBreakdown.FiscalShieldReduction > 0 ? "Actif" : "Non déclenché")}}
                - Cash excédentaire estimé : ~{{report.ExcessCashChf:N0}} CHF · Poids position #1 : {{report.TopPositionWeightPercent:0.0}}% · Exposition hors CHF : {{report.NonChfWeightPercent:0.0}}%
                - SCI IS France : Vente immeuble net = {{report.SciComparison.AssetSaleNetTotalEur:N0}} € vs Cession parts net = {{report.SciComparison.ShareSaleNetTotalEur:N0}} € (point mort décote = {{report.SciComparison.BreakEvenDiscountPercent:0.1}}%)

                Constats chiffrés détectés localement :
                {{summaryPoints}}

                Rédige en français un plan d'action concret, concis et priorisé structuré exactement en 3 horizons :
                1. **Court terme (0–6 mois)** — 3 actions rapides à fort impact (placements, fiscalité GE, rachats LPP)
                2. **Moyen terme (6–18 mois)** — stratégie optimale de sortie de la SCI (FR/CH) et arbitrages
                3. **Long terme (18–36 mois & Retraite)** — préparation retraite LPP/échelonnement, commune/bouclier et transmission FR–CH

                Reste pragmatique, chiffré et synthétique (max 350 mots). Termine par une courte mention de validation auprès d'un fiscaliste/notaire.
                """;

            var payload = new
            {
                contents = new[] { new { parts = new object[] { new { text = prompt } } } },
                generationConfig = new { temperature = 0.2 }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            using var resp = await _http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
                return (false, $"Erreur Gemini HTTP {(int)resp.StatusCode}. Vérifiez votre clé API et le modèle dans Réglages.");

            using var doc = JsonDocument.Parse(body);
            var text = string.Join("\n", doc.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")
                .EnumerateArray()
                .Where(p => p.TryGetProperty("text", out _))
                .Select(p => p.GetProperty("text").GetString() ?? "")).Trim();

            return string.IsNullOrWhiteSpace(text)
                ? (false, "Réponse IA vide.")
                : (true, text);
        }
        catch (Exception ex)
        {
            return (false, $"Erreur lors de la génération IA : {ex.Message}");
        }
    }
}
