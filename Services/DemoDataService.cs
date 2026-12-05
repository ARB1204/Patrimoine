using Patrimoine.Models;

namespace Patrimoine.Services;

public static class DemoDataService
{
    public static PatrimoineVault CreateDemoVault()
    {
        var ubs = new Institution { Id = "inst-ubs", Name = "UBS", Country = "CH", Color = "#E60000", Notes = "Banque principale Suisse" };
        var sq = new Institution { Id = "inst-sq", Name = "Swissquote", Country = "CH", Color = "#FF6B00", Notes = "Courtier actions & ETF" };
        var ibkr = new Institution { Id = "inst-ibkr", Name = "Interactive Brokers", Country = "US", Color = "#007AFF", Notes = "Portefeuille USD / EUR" };
        var pf = new Institution { Id = "inst-pf", Name = "PostFinance", Country = "CH", Color = "#FFCC00", Notes = "Épargne & 3e pilier" };

        var ubsChf = new Account { Id = "acc-ubs-chf", InstitutionId = ubs.Id, Name = "Compte privé CHF", AccountNumber = "CH93 •••• 4821", Type = AccountType.BankCash, Currency = "CHF" };
        var ubsEur = new Account { Id = "acc-ubs-eur", InstitutionId = ubs.Id, Name = "Compte EUR", AccountNumber = "CH41 •••• 1092", Type = AccountType.Savings, Currency = "EUR" };
        var ubsImmo = new Account { Id = "acc-ubs-immo", InstitutionId = ubs.Id, Name = "Résidence principale", AccountNumber = "IMMO-VD-01", Type = AccountType.RealEstate, Currency = "CHF" };
        var ubsHypo = new Account
        {
            Id = "acc-ubs-hypo",
            InstitutionId = ubs.Id,
            Name = "Tranche 1 — Fixe 10 ans",
            AccountNumber = "HYPO-8821-T1",
            Type = AccountType.Debt,
            Currency = "CHF",
            DebtCategory = "Hypothèque taux fixe",
            InterestRate = 1.55m,
            MaturityDate = new DateOnly(2031, 6, 30),
            MonthlyPayment = 980m
        };
        var ubsHypo2 = new Account
        {
            Id = "acc-ubs-hypo-2",
            InstitutionId = ubs.Id,
            Name = "Tranche 2 — Fixe 5 ans",
            AccountNumber = "HYPO-8821-T2",
            Type = AccountType.Debt,
            Currency = "CHF",
            DebtCategory = "Hypothèque taux fixe",
            InterestRate = 1.85m,
            MaturityDate = new DateOnly(2028, 12, 31),
            MonthlyPayment = 560m
        };
        var sqPort = new Account { Id = "acc-sq-chf", InstitutionId = sq.Id, Name = "Portefeuille Titres CH", AccountNumber = "SQ-88412", Type = AccountType.Brokerage, Currency = "CHF" };
        var ibkrUsd = new Account { Id = "acc-ibkr-usd", InstitutionId = ibkr.Id, Name = "Compte Titres USD", AccountNumber = "U9182734", Type = AccountType.Brokerage, Currency = "USD" };
        var pf3a = new Account { Id = "acc-pf-3a", InstitutionId = pf.Id, Name = "Prévoyance 3a", AccountNumber = "PF-3A-01", Type = AccountType.Pillar3a, Currency = "CHF" };

        var snapshots = new List<StatementSnapshot>
        {
            // --- Fin 2023 (Base pour 2024) ---
            new() { AccountId = ubsChf.Id, Date = new(2023, 12, 31), CashBalance = 24500m },
            new() { AccountId = ubsEur.Id, Date = new(2023, 12, 31), CashBalance = 14000m },
            new() { AccountId = ubsImmo.Id, Date = new(2023, 12, 31), CashBalance = 820000m },
            new() { AccountId = ubsHypo.Id, Date = new(2023, 12, 31), CashBalance = 330000m },
            new() { AccountId = ubsHypo2.Id, Date = new(2023, 12, 31), CashBalance = 210000m },
            new()
            {
                AccountId = sqPort.Id, Date = new(2023, 12, 31), CashBalance = 3200m,
                Positions =
                [
                    new() { Symbol = "NESN.SW", Isin = "CH0038863350", Name = "Nestlé SA", AssetClass = AssetClass.Equity, Quantity = 120, UnitPrice = 97.50m, Currency = "CHF" },
                    new() { Symbol = "NOVN.SW", Isin = "CH0012005267", Name = "Novartis AG", AssetClass = AssetClass.Equity, Quantity = 150, UnitPrice = 84.80m, Currency = "CHF" },
                    new() { Symbol = "VWRL.SW", Isin = "IE00B3RBWM25", Name = "Vanguard FTSE All-World ETF", AssetClass = AssetClass.Etf, Quantity = 340, UnitPrice = 104.20m, Currency = "CHF" }
                ]
            },
            new()
            {
                AccountId = ibkrUsd.Id, Date = new(2023, 12, 31), CashBalance = 4100m,
                Positions =
                [
                    new() { Symbol = "VT", Isin = "US9220427424", Name = "Vanguard Total World Stock ETF", AssetClass = AssetClass.Etf, Quantity = 420, UnitPrice = 102.40m, Currency = "USD" },
                    new() { Symbol = "MSFT", Isin = "US5949181045", Name = "Microsoft Corp.", AssetClass = AssetClass.Equity, Quantity = 45, UnitPrice = 376.00m, Currency = "USD" }
                ]
            },
            new()
            {
                AccountId = pf3a.Id, Date = new(2023, 12, 31), CashBalance = 1200m,
                Positions =
                [
                    new() { Symbol = "PF-75", Isin = "CH0006869215", Name = "PostFinance Pension 75", AssetClass = AssetClass.Fund, Quantity = 180, UnitPrice = 162.00m, Currency = "CHF" }
                ]
            },

            // --- Juin 2024 ---
            new() { AccountId = ubsChf.Id, Date = new(2024, 6, 30), CashBalance = 27800m, NetCashFlow = 3200m },
            new() { AccountId = ubsEur.Id, Date = new(2024, 6, 30), CashBalance = 16200m, NetCashFlow = 2000m },
            new()
            {
                AccountId = sqPort.Id, Date = new(2024, 6, 30), CashBalance = 2400m, NetCashFlow = 4000m,
                Positions =
                [
                    new() { Symbol = "NESN.SW", Isin = "CH0038863350", Name = "Nestlé SA", AssetClass = AssetClass.Equity, Quantity = 120, UnitPrice = 91.80m, Currency = "CHF" },
                    new() { Symbol = "NOVN.SW", Isin = "CH0012005267", Name = "Novartis AG", AssetClass = AssetClass.Equity, Quantity = 150, UnitPrice = 96.20m, Currency = "CHF" },
                    new() { Symbol = "VWRL.SW", Isin = "IE00B3RBWM25", Name = "Vanguard FTSE All-World ETF", AssetClass = AssetClass.Etf, Quantity = 380, UnitPrice = 116.50m, Currency = "CHF" }
                ]
            },
            new()
            {
                AccountId = ibkrUsd.Id, Date = new(2024, 6, 30), CashBalance = 3500m, NetCashFlow = 5000m,
                Positions =
                [
                    new() { Symbol = "VT", Isin = "US9220427424", Name = "Vanguard Total World Stock ETF", AssetClass = AssetClass.Etf, Quantity = 465, UnitPrice = 112.80m, Currency = "USD" },
                    new() { Symbol = "MSFT", Isin = "US5949181045", Name = "Microsoft Corp.", AssetClass = AssetClass.Equity, Quantity = 45, UnitPrice = 446.90m, Currency = "USD" }
                ]
            },

            // --- Décembre 2024 ---
            new() { AccountId = ubsChf.Id, Date = new(2024, 12, 31), CashBalance = 31200m, NetCashFlow = 3300m },
            new() { AccountId = ubsEur.Id, Date = new(2024, 12, 31), CashBalance = 18500m, NetCashFlow = 2000m },
            new() { AccountId = ubsImmo.Id, Date = new(2024, 12, 31), CashBalance = 835000m },
            new() { AccountId = ubsHypo.Id, Date = new(2024, 12, 31), CashBalance = 326000m, NetCashFlow = 4000m },
            new() { AccountId = ubsHypo2.Id, Date = new(2024, 12, 31), CashBalance = 206000m, NetCashFlow = 4000m },
            new()
            {
                AccountId = sqPort.Id, Date = new(2024, 12, 31), CashBalance = 4150m, NetCashFlow = 5000m,
                Positions =
                [
                    new() { Symbol = "NESN.SW", Isin = "CH0038863350", Name = "Nestlé SA", AssetClass = AssetClass.Equity, Quantity = 120, UnitPrice = 75.20m, Currency = "CHF" },
                    new() { Symbol = "NOVN.SW", Isin = "CH0012005267", Name = "Novartis AG", AssetClass = AssetClass.Equity, Quantity = 150, UnitPrice = 89.40m, Currency = "CHF" },
                    new() { Symbol = "VWRL.SW", Isin = "IE00B3RBWM25", Name = "Vanguard FTSE All-World ETF", AssetClass = AssetClass.Etf, Quantity = 420, UnitPrice = 124.80m, Currency = "CHF" },
                    new() { Symbol = "CHSPI.SW", Isin = "CH0237935652", Name = "iShares Core SPI ETF", AssetClass = AssetClass.Etf, Quantity = 60, UnitPrice = 142.30m, Currency = "CHF" }
                ]
            },
            new()
            {
                AccountId = ibkrUsd.Id, Date = new(2024, 12, 31), CashBalance = 5200m, NetCashFlow = 6000m,
                Positions =
                [
                    new() { Symbol = "VT", Isin = "US9220427424", Name = "Vanguard Total World Stock ETF", AssetClass = AssetClass.Etf, Quantity = 510, UnitPrice = 120.10m, Currency = "USD" },
                    new() { Symbol = "MSFT", Isin = "US5949181045", Name = "Microsoft Corp.", AssetClass = AssetClass.Equity, Quantity = 50, UnitPrice = 425.00m, Currency = "USD" },
                    new() { Symbol = "BND", Isin = "US9219378356", Name = "Vanguard Total Bond Market ETF", AssetClass = AssetClass.Bond, Quantity = 140, UnitPrice = 72.50m, Currency = "USD" }
                ]
            },
            new()
            {
                AccountId = pf3a.Id, Date = new(2024, 12, 31), CashBalance = 800m, NetCashFlow = 7056m,
                Positions =
                [
                    new() { Symbol = "PF-75", Isin = "CH0006869215", Name = "PostFinance Pension 75", AssetClass = AssetClass.Fund, Quantity = 225, UnitPrice = 179.40m, Currency = "CHF" }
                ]
            },

            // --- Décembre 2025 ---
            new() { AccountId = ubsChf.Id, Date = new(2025, 12, 31), CashBalance = 34900m, NetCashFlow = 3500m },
            new() { AccountId = ubsEur.Id, Date = new(2025, 12, 31), CashBalance = 21400m, NetCashFlow = 2500m },
            new() { AccountId = ubsImmo.Id, Date = new(2025, 12, 31), CashBalance = 845000m },
            new() { AccountId = ubsHypo.Id, Date = new(2025, 12, 31), CashBalance = 323000m, NetCashFlow = 3000m },
            new() { AccountId = ubsHypo2.Id, Date = new(2025, 12, 31), CashBalance = 201000m, NetCashFlow = 5000m },
            new()
            {
                AccountId = sqPort.Id, Date = new(2025, 12, 31), CashBalance = 5100m, NetCashFlow = 8000m,
                Positions =
                [
                    new() { Symbol = "NESN.SW", Isin = "CH0038863350", Name = "Nestlé SA", AssetClass = AssetClass.Equity, Quantity = 120, UnitPrice = 84.50m, Currency = "CHF" },
                    new() { Symbol = "NOVN.SW", Isin = "CH0012005267", Name = "Novartis AG", AssetClass = AssetClass.Equity, Quantity = 150, UnitPrice = 98.10m, Currency = "CHF" },
                    new() { Symbol = "VWRL.SW", Isin = "IE00B3RBWM25", Name = "Vanguard FTSE All-World ETF", AssetClass = AssetClass.Etf, Quantity = 475, UnitPrice = 138.60m, Currency = "CHF" },
                    new() { Symbol = "CHSPI.SW", Isin = "CH0237935652", Name = "iShares Core SPI ETF", AssetClass = AssetClass.Etf, Quantity = 80, UnitPrice = 154.90m, Currency = "CHF" }
                ]
            },
            new()
            {
                AccountId = ibkrUsd.Id, Date = new(2025, 12, 31), CashBalance = 6400m, NetCashFlow = 8000m,
                Positions =
                [
                    new() { Symbol = "VT", Isin = "US9220427424", Name = "Vanguard Total World Stock ETF", AssetClass = AssetClass.Etf, Quantity = 565, UnitPrice = 132.40m, Currency = "USD" },
                    new() { Symbol = "MSFT", Isin = "US5949181045", Name = "Microsoft Corp.", AssetClass = AssetClass.Equity, Quantity = 55, UnitPrice = 478.20m, Currency = "USD" },
                    new() { Symbol = "BND", Isin = "US9219378356", Name = "Vanguard Total Bond Market ETF", AssetClass = AssetClass.Bond, Quantity = 160, UnitPrice = 74.10m, Currency = "USD" }
                ]
            },
            new()
            {
                AccountId = pf3a.Id, Date = new(2025, 12, 31), CashBalance = 1100m, NetCashFlow = 7258m,
                Positions =
                [
                    new() { Symbol = "PF-75", Isin = "CH0006869215", Name = "PostFinance Pension 75", AssetClass = AssetClass.Fund, Quantity = 266, UnitPrice = 194.20m, Currency = "CHF" }
                ]
            },

            // --- Novembre 2026 (Situation actuelle) ---
            new() { AccountId = ubsChf.Id, Date = new(2026, 11, 30), CashBalance = 38400m, NetCashFlow = 3200m, SourceFileName = "UBS_Releve_2026-11.pdf" },
            new() { AccountId = ubsEur.Id, Date = new(2026, 11, 30), CashBalance = 23800m, NetCashFlow = 2000m, SourceFileName = "UBS_EUR_2026-11.pdf" },
            new() { AccountId = ubsImmo.Id, Date = new(2026, 11, 30), CashBalance = 850000m, SourceFileName = "Estimation_Immo_2026.pdf" },
            new() { AccountId = ubsHypo.Id, Date = new(2026, 11, 30), CashBalance = 320000m, NetCashFlow = 3000m, SourceFileName = "UBS_Hypotheque_T1_2026.pdf" },
            new() { AccountId = ubsHypo2.Id, Date = new(2026, 11, 30), CashBalance = 196000m, NetCashFlow = 5000m, SourceFileName = "UBS_Hypotheque_T2_2026.pdf" },
            new()
            {
                AccountId = sqPort.Id, Date = new(2026, 11, 30), CashBalance = 4650m, NetCashFlow = 9000m, SourceFileName = "Swissquote_Positions_2026-11.pdf",
                Positions =
                [
                    new() { Symbol = "NESN.SW", Isin = "CH0038863350", Name = "Nestlé SA", AssetClass = AssetClass.Equity, Quantity = 120, UnitPrice = 89.20m, Currency = "CHF" },
                    new() { Symbol = "NOVN.SW", Isin = "CH0012005267", Name = "Novartis AG", AssetClass = AssetClass.Equity, Quantity = 150, UnitPrice = 104.60m, Currency = "CHF" },
                    new() { Symbol = "VWRL.SW", Isin = "IE00B3RBWM25", Name = "Vanguard FTSE All-World ETF", AssetClass = AssetClass.Etf, Quantity = 530, UnitPrice = 149.80m, Currency = "CHF" },
                    new() { Symbol = "CHSPI.SW", Isin = "CH0237935652", Name = "iShares Core SPI ETF", AssetClass = AssetClass.Etf, Quantity = 95, UnitPrice = 166.40m, Currency = "CHF" }
                ]
            },
            new()
            {
                AccountId = ibkrUsd.Id, Date = new(2026, 11, 30), CashBalance = 7100m, NetCashFlow = 7500m, SourceFileName = "IBKR_Activity_2026-11.csv",
                Positions =
                [
                    new() { Symbol = "VT", Isin = "US9220427424", Name = "Vanguard Total World Stock ETF", AssetClass = AssetClass.Etf, Quantity = 615, UnitPrice = 144.90m, Currency = "USD" },
                    new() { Symbol = "MSFT", Isin = "US5949181045", Name = "Microsoft Corp.", AssetClass = AssetClass.Equity, Quantity = 60, UnitPrice = 518.50m, Currency = "USD" },
                    new() { Symbol = "BND", Isin = "US9219378356", Name = "Vanguard Total Bond Market ETF", AssetClass = AssetClass.Bond, Quantity = 175, UnitPrice = 75.80m, Currency = "USD" }
                ]
            },
            new()
            {
                AccountId = pf3a.Id, Date = new(2026, 11, 30), CashBalance = 950m, NetCashFlow = 7258m, SourceFileName = "PostFinance_3a_2026.pdf",
                Positions =
                [
                    new() { Symbol = "PF-75", Isin = "CH0006869215", Name = "PostFinance Pension 75", AssetClass = AssetClass.Fund, Quantity = 304, UnitPrice = 208.50m, Currency = "CHF" }
                ]
            }
        };

        return new PatrimoineVault
        {
            Version = 1,
            UpdatedAt = DateTimeOffset.UtcNow,
            Settings = new AppSettings { BaseCurrency = "CHF", AiProvider = "Gemini", AiModel = "gemini-3.5-flash-lite" },
            Institutions = [ubs, sq, ibkr, pf],
            Accounts = [ubsChf, ubsEur, ubsImmo, ubsHypo, ubsHypo2, sqPort, ibkrUsd, pf3a],
            Snapshots = snapshots,
            ExchangeRates = PatrimoineVault.DefaultExchangeRates()
        };
    }
}
