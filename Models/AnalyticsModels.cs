namespace Patrimoine.Models;

public static class DisplayLabels
{
    public static bool IsPrivacyMode { get; set; }

    public static string AccountTypeLabel(AccountType type) => type switch
    {
        AccountType.BankCash => "Compte courant",
        AccountType.Savings => "Épargne",
        AccountType.Brokerage => "Portefeuille titres",
        AccountType.Pillar3a => "3e pilier A",
        AccountType.Crypto => "Crypto",
        AccountType.RealEstate => "Immobilier",
        AccountType.Debt => "Dette / Hypothèque",
        _ => type.ToString()
    };

    public static string AccountTypeColor(AccountType type) => type switch
    {
        AccountType.BankCash => "#34C759",
        AccountType.Savings => "#30B0C7",
        AccountType.Brokerage => "#007AFF",
        AccountType.Pillar3a => "#5856D6",
        AccountType.Crypto => "#FF2D55",
        AccountType.RealEstate => "#FF9500",
        AccountType.Debt => "#FF3B30",
        _ => "#8E8E93"
    };

    public static string AssetClassLabel(AssetClass assetClass) => assetClass switch
    {
        AssetClass.Cash => "Liquidités",
        AssetClass.Equity => "Actions",
        AssetClass.Etf => "ETF",
        AssetClass.Bond => "Obligations",
        AssetClass.Fund => "Fonds",
        AssetClass.Commodity => "Matières premières",
        AssetClass.Crypto => "Crypto",
        AssetClass.RealEstate => "Immobilier",
        AssetClass.Other => "Autre",
        _ => assetClass.ToString()
    };

    public static string AssetClassColor(AssetClass assetClass) => assetClass switch
    {
        AssetClass.Cash => "#34C759",
        AssetClass.Equity => "#007AFF",
        AssetClass.Etf => "#5856D6",
        AssetClass.Bond => "#FF9500",
        AssetClass.Fund => "#AF52DE",
        AssetClass.Commodity => "#FFCC00",
        AssetClass.Crypto => "#FF2D55",
        AssetClass.RealEstate => "#30B0C7",
        _ => "#8E8E93"
    };

    public static string CurrencyColor(string currency) => currency.ToUpperInvariant() switch
    {
        "CHF" => "#FF3B30",
        "EUR" => "#007AFF",
        "USD" => "#34C759",
        "GBP" => "#5856D6",
        "JPY" => "#FF9500",
        "CAD" => "#AF52DE",
        "AUD" => "#30B0C7",
        _ => "#8E8E93"
    };

    public static string FormatMoney(decimal amount, string currency = "CHF", bool showSign = false)
    {
        if (IsPrivacyMode)
            return $"•••••• {currency}";

        var sign = showSign && amount > 0 ? "+" : "";
        // Swiss-style apostrophe thousands separator for readability
        var abs = Math.Abs(amount);
        var formatted = abs.ToString("N2", System.Globalization.CultureInfo.InvariantCulture)
            .Replace(",", "'");
        var prefix = amount < 0 ? "-" : sign;
        return $"{prefix}{formatted} {currency}";
    }

    public static string FormatCompactMoney(decimal amount, string currency = "CHF")
    {
        if (IsPrivacyMode)
            return "••••";

        var abs = Math.Abs(amount);
        var sign = amount < 0 ? "-" : "";
        if (abs >= 1_000_000m)
            return $"{sign}{(abs / 1_000_000m):0.##}M {currency}";
        if (abs >= 1_000m)
            return $"{sign}{(abs / 1_000m):0.#}k {currency}";
        return $"{sign}{abs:0} {currency}";
    }

    public static string FormatPercent(decimal pct, bool showSign = true)
    {
        var sign = showSign && pct > 0 ? "+" : "";
        return $"{sign}{pct:0.00}%";
    }
}

public record WealthPoint(
    DateOnly Date,
    decimal TotalNetWorth,
    Dictionary<string, decimal> ByInstitution,
    Dictionary<string, decimal> ByCurrency,
    Dictionary<AssetClass, decimal> ByAssetClass
);

public record AllocationSlice(
    string Label,
    decimal Amount,
    decimal Percentage,
    string Color
);

public record AccountTypeSummary(
    string TypeId,
    string Label,
    string Color,
    int AccountCount,
    decimal AmountBase,
    decimal PercentageOfAssets,
    bool IsDebt
);

public record DebtSummary(
    decimal TotalAssetsBase,
    decimal TotalDebtsBase,
    decimal NetWorthBase,
    decimal DebtToAssetRatioPercent,
    decimal EstimatedAnnualInterestBase,
    decimal EstimatedMonthlyPaymentBase,
    int ActiveDebtCount
);

public record PassiveIncomeItem(
    string SourceName,
    string AccountName,
    string InstitutionName,
    decimal AssetValueBase,
    decimal YieldPercent,
    decimal AnnualIncomeBase
);

public record PassiveIncomeSummary(
    decimal AnnualIncomeBase,
    decimal MonthlyIncomeBase,
    decimal WeightedYieldPercent,
    List<PassiveIncomeItem> Items
);

public record PerformanceRow(
    string Id,
    string Name,
    string Subtitle,
    string Color,
    string NativeCurrency,
    int Year,
    DateOnly? StartDate,
    DateOnly? EndDate,
    decimal StartValueBase,
    decimal EndValueBase,
    decimal NetFlowsBase,
    decimal GainLossBase,
    decimal ReturnPercent,
    decimal? StartValueNative = null,
    decimal? EndValueNative = null,
    decimal? ReturnPercentNative = null
);

public record ExtractedStatementResult
{
    public string InstitutionName { get; set; } = string.Empty;
    public string AccountName { get; set; } = string.Empty;
    public string AccountNumber { get; set; } = string.Empty;
    public DateOnly StatementDate { get; set; } = DateOnly.FromDateTime(DateTime.Today);
    public string AccountCurrency { get; set; } = "CHF";
    public decimal CashBalance { get; set; }
    public List<Position> Positions { get; set; } = new();
    public string EngineUsed { get; set; } = string.Empty;
    public List<string> Warnings { get; set; } = new();
}
