using System.Text.Json.Serialization;

namespace Patrimoine.Models;

public enum AccountType
{
    BankCash,
    Savings,
    Brokerage,
    Pillar3a,
    Crypto,
    RealEstate,
    Debt
}

public enum AssetClass
{
    Cash,
    Equity,
    Etf,
    Bond,
    Fund,
    Commodity,
    Crypto,
    RealEstate,
    Other
}

public class Institution
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Country { get; set; } = "CH";
    public string Color { get; set; } = "#007AFF";
    public string Notes { get; set; } = string.Empty;
}

public class AccountTypeDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Color { get; set; } = "#007AFF";
    public bool IsDebt { get; set; }
    public AssetClass? DefaultAssetClass { get; set; }

    [JsonIgnore]
    public AssetClass EffectiveAssetClass => DefaultAssetClass ?? Id switch
    {
        nameof(AccountType.RealEstate) => AssetClass.RealEstate,
        nameof(AccountType.Crypto) => AssetClass.Crypto,
        nameof(AccountType.Pillar3a) => AssetClass.Fund,
        nameof(AccountType.Debt) => AssetClass.Other,
        _ => AssetClass.Cash
    };
}

public class Account
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string InstitutionId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string AccountNumber { get; set; } = string.Empty;
    public AccountType Type { get; set; } = AccountType.BankCash;
    public string? TypeId { get; set; }
    public string Currency { get; set; } = "CHF";
    public bool IsActive { get; set; } = true;
    public string Notes { get; set; } = string.Empty;

    // Debt & Mortgage specific metadata (used when account type has IsDebt == true)
    public string DebtCategory { get; set; } = string.Empty;
    public decimal? InterestRate { get; set; }
    public DateOnly? MaturityDate { get; set; }
    public decimal? MonthlyPayment { get; set; }

    // Passive income estimate (annual yield % on cash / direct balance, e.g. rental yield or savings interest)
    public decimal? EstimatedYieldPercent { get; set; }

    [JsonIgnore]
    public string EffectiveTypeId => string.IsNullOrWhiteSpace(TypeId) ? Type.ToString() : TypeId;
}

public class Position
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Symbol { get; set; } = string.Empty;
    public string Isin { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public AssetClass AssetClass { get; set; } = AssetClass.Equity;
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public string Currency { get; set; } = "CHF";
    public decimal? AverageCost { get; set; }
    public decimal? MarketValueOverride { get; set; }
    public decimal? EstimatedYieldPercent { get; set; }

    [JsonIgnore]
    public decimal MarketValue => MarketValueOverride ?? (Quantity * UnitPrice);
}

public class StatementSnapshot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string AccountId { get; set; } = string.Empty;
    public DateOnly Date { get; set; } = DateOnly.FromDateTime(DateTime.Today);
    public decimal CashBalance { get; set; }
    public decimal NetCashFlow { get; set; }
    public string SourceFileName { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public List<Position> Positions { get; set; } = new();
}

public class ExchangeRate
{
    public string Currency { get; set; } = "CHF";
    /// <summary>
    /// Value of 1 unit of Currency in CHF (e.g. 1 EUR = 0.94 CHF).
    /// </summary>
    public decimal RateToChf { get; set; } = 1m;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool IsManual { get; set; }
}

public class AppSettings
{
    public string BaseCurrency { get; set; } = "CHF";
    public string AiProvider { get; set; } = "Gemini"; // Gemini, OpenAI, None
    public string AiApiKey { get; set; } = string.Empty;
    public string AiModel { get; set; } = "gemini-3.5-flash-lite";
    public string FinnhubApiKey { get; set; } = string.Empty;
    public string TwelveDataApiKey { get; set; } = string.Empty;
    public string EodhdApiKey { get; set; } = string.Empty;
    public string YahooProxyUrl { get; set; } = string.Empty;
    public Dictionary<string, string> InstrumentPriceSources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> InstrumentTickers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string Theme { get; set; } = "auto"; // auto, light, dark
    public DateTimeOffset? LastSyncAt { get; set; }
    public string LastSyncFileName { get; set; } = string.Empty;
    public DateTimeOffset? LastMarketRefreshAt { get; set; }
}

public class SciExitSimulation
{
    public string Name { get; set; } = "SCI Familiale (IS)";

    // Bien immobilier & Comptabilité SCI IS (EUR)
    public decimal PurchasePrice { get; set; } = 450_000m;
    public decimal AcquisitionAndWorks { get; set; } = 35_000m;
    public decimal AccumulatedDepreciation { get; set; } = 120_000m;
    public decimal SalePrice { get; set; } = 620_000m;
    public decimal SellingCosts { get; set; } = 28_000m;
    public decimal RemainingBankLoan { get; set; } = 150_000m;
    public decimal ExistingSciCash { get; set; } = 15_000m;
    public decimal TaxLossCarryForward { get; set; } = 0m;

    // Capital & Comptes courants d'associés (EUR)
    public decimal ShareCapital { get; set; } = 1_000m;
    public decimal ShareholderFrCca { get; set; } = 60_000m;
    public decimal ShareholderChCca { get; set; } = 60_000m;

    // Répartition capital
    public decimal ShareholderFrPercent { get; set; } = 50m;

    // Fiscalité SCI IS & Dissolution (France)
    public bool EligibleReducedIsRate { get; set; } = true;
    public decimal ReducedIsThreshold { get; set; } = 42_500m;
    public decimal ReducedIsRate { get; set; } = 15m;
    public decimal NormalIsRate { get; set; } = 25m;
    public decimal DissolutionCosts { get; set; } = 3_000m;
    public decimal PartitionTaxRate { get; set; } = 2.5m;

    // Fiscalité Associé France
    public decimal FrDividendTaxRate { get; set; } = 30m; // PFU 12.8% IR + 17.2% PS

    // Fiscalité Associé Suisse (Convention Franco-Suisse)
    public decimal FrWithholdingRateForCh { get; set; } = 15m; // Art. 11 conv. FR-CH
    public decimal ChMarginalTaxRate { get; set; } = 30m;
    public bool ChQualifiedParticipation { get; set; } = true; // >= 10% du capital
    public decimal ChTaxableDividendPercent { get; set; } = 70m; // ex. 70% IFD/canton
    public bool ChApplyTaxCredit { get; set; } = true; // Imputation retenue FR
}

public class PrevoyanceExitSimulation
{
    public decimal LppTotalCapital { get; set; } = 800_000m;
    public decimal CapitalWithdrawPercent { get; set; } = 50m;
    public decimal ConversionRatePercent { get; set; } = 5.60m;
    public decimal AvsMonthlyGross { get; set; } = 2_520m;
    public decimal OtherAnnualIncome { get; set; } = 12_000m;
    public decimal TargetMonthlyNetNeed { get; set; } = 6_500m;
    public bool IsMarried { get; set; } = true;
    public int CapitalWithdrawTranches { get; set; } = 1; // 1, 2 or 3 fiscal years
    public decimal CapitalNetYieldPercent { get; set; } = 3.0m;
    public int RetirementHorizonYears { get; set; } = 25;
    public decimal ExistingTaxableWealth { get; set; } = 300_000m;
    public decimal GenevaCommunalCentimes { get; set; } = 45.5m; // Ville de Genève = 45.5
    public decimal? CustomCapitalTaxRateOverride { get; set; }
    public decimal? CustomIncomeTaxRateOverride { get; set; }
    public decimal? CustomWealthTaxRateOverride { get; set; }
}

public class WealthProjectionSimulation
{
    public int CurrentAge { get; set; } = 52;
    public int RetirementAge { get; set; } = 65;
    public int EndAge { get; set; } = 90;
    public decimal AnnualSavingsBeforeRetirement { get; set; } = 36_000m;
    public decimal AnnualLppContribution { get; set; } = 20_000m;
    public decimal LppReturnPercent { get; set; } = 2.0m;
    public bool IndexSavingsToInflation { get; set; } = true;
    public decimal FinancialReturnPercent { get; set; } = 4.5m;
    public decimal RealEstateReturnPercent { get; set; } = 1.5m;
    public decimal AnnualMortgageAmortization { get; set; } = 8_000m;
    public decimal InflationPercent { get; set; } = 1.2m;
    public bool ShowInRealTerms { get; set; }
    public bool IncludeSciExit { get; set; } = true;
    public int SciExitYear { get; set; } = DateTime.Today.Year + 4;
    public string SciExitShareholder { get; set; } = "CH"; // CH, FR, Both
    public bool IncludePrevoyanceExit { get; set; } = true;
    public string? LppAccountId { get; set; }

    // Coût fiscal & Remboursement dettes
    public bool IncludeAnnualTaxes { get; set; } = true;
    public decimal FinancialTaxDragPercent { get; set; } = 0.60m; // Impôt annuel sur dividendes/intérêts (% de l'encours financier)
    public bool IncludeMortgageInterest { get; set; } = true;
    public bool RepayDebtsEnabled { get; set; }
    public int DebtRepaymentYear { get; set; } = DateTime.Today.Year + 8;
    public decimal DebtRepaymentPercent { get; set; } = 100m;
}

public class InheritanceAssetItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public decimal NetValueChf { get; set; }
    /// <summary>
    /// "CH" (Suisse / hors France) or "FR" (Bien situé en France : immobilier FR, parts SCI FR, comptes FR).
    /// </summary>
    public string Location { get; set; } = "CH";
    /// <summary>
    /// "Standard" or "AssuranceVie990I"
    /// </summary>
    public string TaxRegime { get; set; } = "Standard";
    /// <summary>
    /// Percentage bequeathed to Child 1 (Aîné résident en France). Child 2 (Cadette Genève) gets 100 - ElderPercent.
    /// </summary>
    public decimal ElderPercent { get; set; } = 50m;
}

public class InheritanceSimulation
{
    public string ElderName { get; set; } = "Aîné (France)";
    public string YoungerName { get; set; } = "Cadette (Genève)";
    /// <summary>
    /// Art. 750 ter CGI: if heir lived in France >= 6 of the last 10 years, France taxes worldwide assets received.
    /// </summary>
    public bool ElderFranceSixYearsRule { get; set; } = true;
    public decimal ElderUsedAllowanceEur { get; set; } = 0m;
    public decimal YoungerUsedFrAllowanceEur { get; set; } = 0m;
    public decimal GenevaDirectLineRatePercent { get; set; } = 0m; // 0% en ligne directe à Genève
    public List<InheritanceAssetItem> Assets { get; set; } = new();
}

public class PdfReportConfig
{
    public string ReportTitle { get; set; } = "Bilan Patrimonial Consolidé";
    public string ReportNote { get; set; } = "Document confidentiel — Situation patrimoniale multi-devises";
    public bool IncludeSummary { get; set; } = true;
    public bool IncludeAllocation { get; set; } = true;
    public bool IncludeAccounts { get; set; } = true;
    public bool IncludePositions { get; set; } = true;
    public bool IncludePassive { get; set; } = true;
    public bool IncludeMortgages { get; set; } = true;
    public bool IncludePerformance { get; set; } = true;
    public bool IncludeSimulators { get; set; } = false;
    public int? PerformanceYear { get; set; }
    public List<string> ExcludedAccountIds { get; set; } = new();
}

public class GenevaTaxSimulation
{
    public int TaxYear { get; set; } = 2026;
    public string Municipality { get; set; } = "Genève (Ville)";
    public decimal CommunalCentimes { get; set; } = 45.5m;
    public decimal CantonalCentimes { get; set; } = 47.5m;
    public decimal HomeCareCentimes { get; set; } = 1.0m;
    public string RatesSourceNote { get; set; } = "Barèmes officiels Genève 2025/2026 (LIPP & LIFD)";

    public bool IsMarried { get; set; } = true;
    public int ChildrenCount { get; set; } = 0;

    // Revenus (CHF/an)
    public decimal SalaryOrPensionIncome { get; set; } = 140_000m;
    public decimal WealthYieldIncome { get; set; } = 18_000m;
    public decimal OtherTaxableIncome { get; set; } = 0m;
    public decimal Deductions { get; set; } = 24_000m;

    // Fortune nette (CHF)
    public decimal NetTaxableWealth { get; set; } = 1_200_000m;

    // Bouclier fiscal genevois (LIPP Art. 60)
    public bool EnableFiscalShield { get; set; } = true;
    public decimal FiscalShieldCapPercent { get; set; } = 60.0m;
    public decimal MinimumWealthYieldPercent { get; set; } = 1.0m;
}

public class PatrimoineVault
{
    public int Version { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public AppSettings Settings { get; set; } = new();
    public List<Institution> Institutions { get; set; } = new();
    public List<Account> Accounts { get; set; } = new();
    public List<StatementSnapshot> Snapshots { get; set; } = new();
    public List<ExchangeRate> ExchangeRates { get; set; } = DefaultExchangeRates();
    public List<AccountTypeDefinition> AccountTypes { get; set; } = DefaultAccountTypes();
    public SciExitSimulation SciExit { get; set; } = new();
    public PrevoyanceExitSimulation PrevoyanceExit { get; set; } = new();
    public WealthProjectionSimulation Projection { get; set; } = new();
    public InheritanceSimulation Inheritance { get; set; } = new();
    public PdfReportConfig ReportConfig { get; set; } = new();
    public GenevaTaxSimulation GenevaTax { get; set; } = new();

    public AccountTypeDefinition GetAccountType(Account account)
    {
        var key = account.EffectiveTypeId;
        var found = AccountTypes.FirstOrDefault(t => t.Id.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (found is not null) return found;

        return new AccountTypeDefinition
        {
            Id = account.Type.ToString(),
            Name = DisplayLabels.AccountTypeLabel(account.Type),
            Color = DisplayLabels.AccountTypeColor(account.Type),
            IsDebt = account.Type == AccountType.Debt
        };
    }

    public bool IsDebtAccount(Account account) => GetAccountType(account).IsDebt;

    public static List<AccountTypeDefinition> DefaultAccountTypes() =>
    [
        new() { Id = nameof(AccountType.BankCash), Name = "Compte courant", Color = "#34C759", IsDebt = false, DefaultAssetClass = AssetClass.Cash },
        new() { Id = nameof(AccountType.Savings), Name = "Épargne", Color = "#30B0C7", IsDebt = false, DefaultAssetClass = AssetClass.Cash },
        new() { Id = nameof(AccountType.Brokerage), Name = "Portefeuille titres", Color = "#007AFF", IsDebt = false, DefaultAssetClass = AssetClass.Cash },
        new() { Id = nameof(AccountType.Pillar3a), Name = "3e pilier A", Color = "#5856D6", IsDebt = false, DefaultAssetClass = AssetClass.Fund },
        new() { Id = nameof(AccountType.Crypto), Name = "Crypto", Color = "#FF2D55", IsDebt = false, DefaultAssetClass = AssetClass.Crypto },
        new() { Id = nameof(AccountType.RealEstate), Name = "Immobilier", Color = "#FF9500", IsDebt = false, DefaultAssetClass = AssetClass.RealEstate },
        new() { Id = nameof(AccountType.Debt), Name = "Dette / Hypothèque", Color = "#FF3B30", IsDebt = true, DefaultAssetClass = AssetClass.Other }
    ];

    public static List<ExchangeRate> DefaultExchangeRates() =>
    [
        new() { Currency = "CHF", RateToChf = 1.0000m },
        new() { Currency = "EUR", RateToChf = 0.9350m },
        new() { Currency = "USD", RateToChf = 0.8800m },
        new() { Currency = "GBP", RateToChf = 1.1150m },
        new() { Currency = "CAD", RateToChf = 0.6300m },
        new() { Currency = "JPY", RateToChf = 0.0058m },
        new() { Currency = "AUD", RateToChf = 0.5700m },
        new() { Currency = "SEK", RateToChf = 0.0815m },
        new() { Currency = "NOK", RateToChf = 0.0800m }
    ];
}
