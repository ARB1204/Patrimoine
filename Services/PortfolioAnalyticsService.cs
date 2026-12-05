using Patrimoine.Models;

namespace Patrimoine.Services;

public class PortfolioAnalyticsService
{
    private readonly CurrencyService _currency;

    public PortfolioAnalyticsService(CurrencyService currency)
    {
        _currency = currency;
    }

    /// <summary>
    /// Total value of a snapshot converted to the requested target currency.
    /// Debt accounts are returned as negative values when signed=true.
    /// </summary>
    public decimal GetSnapshotValue(
        StatementSnapshot snapshot,
        Account account,
        string targetCurrency,
        IReadOnlyList<ExchangeRate> rates,
        bool signed = true,
        bool? isDebtOverride = null)
    {
        var cash = _currency.Convert(snapshot.CashBalance, account.Currency, targetCurrency, rates);
        var positions = snapshot.Positions.Sum(p =>
            _currency.Convert(p.MarketValue, string.IsNullOrWhiteSpace(p.Currency) ? account.Currency : p.Currency, targetCurrency, rates));

        var total = cash + positions;
        var isDebt = isDebtOverride ?? (account.Type == AccountType.Debt);
        if (signed && isDebt && total > 0m)
            return -total;
        return total;
    }

    public StatementSnapshot? GetLatestSnapshot(PatrimoineVault vault, string accountId, DateOnly? asOf = null)
    {
        var query = vault.Snapshots.Where(s => s.AccountId == accountId);
        if (asOf.HasValue)
            query = query.Where(s => s.Date <= asOf.Value);

        return query.OrderByDescending(s => s.Date).FirstOrDefault();
    }

    public decimal GetTotalNetWorth(PatrimoineVault vault, DateOnly? asOf = null)
    {
        var baseCurrency = vault.Settings.BaseCurrency;
        decimal total = 0m;
        foreach (var account in vault.Accounts.Where(a => a.IsActive))
        {
            var snap = GetLatestSnapshot(vault, account.Id, asOf);
            if (snap is null) continue;
            total += GetSnapshotValue(snap, account, baseCurrency, vault.ExchangeRates, signed: true, isDebtOverride: vault.IsDebtAccount(account));
        }
        return total;
    }

    public DebtSummary GetDebtSummary(PatrimoineVault vault, DateOnly? asOf = null)
    {
        var baseCurrency = vault.Settings.BaseCurrency;
        decimal totalAssets = 0m;
        decimal totalDebts = 0m;
        decimal annualInterest = 0m;
        decimal monthlyPayments = 0m;
        int debtCount = 0;

        foreach (var account in vault.Accounts.Where(a => a.IsActive))
        {
            var snap = GetLatestSnapshot(vault, account.Id, asOf);
            var isDebt = vault.IsDebtAccount(account);
            if (isDebt)
            {
                debtCount++;
                var absDebt = snap is null
                    ? 0m
                    : Math.Abs(GetSnapshotValue(snap, account, baseCurrency, vault.ExchangeRates, signed: false, isDebtOverride: true));
                totalDebts += absDebt;

                if (account.InterestRate is > 0m)
                    annualInterest += absDebt * (account.InterestRate.Value / 100m);

                if (account.MonthlyPayment is > 0m)
                    monthlyPayments += _currency.Convert(account.MonthlyPayment.Value, account.Currency, baseCurrency, vault.ExchangeRates);
            }
            else if (snap is not null)
            {
                var val = GetSnapshotValue(snap, account, baseCurrency, vault.ExchangeRates, signed: true, isDebtOverride: false);
                if (val > 0m) totalAssets += val;
            }
        }

        var ratio = totalAssets > 0m ? Math.Round((totalDebts / totalAssets) * 100m, 1) : 0m;
        return new DebtSummary(
            TotalAssetsBase: totalAssets,
            TotalDebtsBase: totalDebts,
            NetWorthBase: totalAssets - totalDebts,
            DebtToAssetRatioPercent: ratio,
            EstimatedAnnualInterestBase: annualInterest,
            EstimatedMonthlyPaymentBase: monthlyPayments,
            ActiveDebtCount: debtCount
        );
    }

    public PassiveIncomeSummary GetPassiveIncomeSummary(PatrimoineVault vault, HashSet<string>? includedAccountIds = null)
    {
        var baseCurrency = vault.Settings.BaseCurrency;
        var instMap = vault.Institutions.ToDictionary(i => i.Id, i => i.Name);
        var items = new List<PassiveIncomeItem>();
        decimal totalAssets = 0m;

        foreach (var account in vault.Accounts.Where(a => a.IsActive && !vault.IsDebtAccount(a)))
        {
            if (includedAccountIds is not null && !includedAccountIds.Contains(account.Id))
                continue;

            var snap = GetLatestSnapshot(vault, account.Id);
            if (snap is null) continue;

            var instName = instMap.GetValueOrDefault(account.InstitutionId, "Autre");
            var cashBase = _currency.Convert(snap.CashBalance, account.Currency, baseCurrency, vault.ExchangeRates);
            if (cashBase > 0m)
            {
                totalAssets += cashBase;
                if (account.EstimatedYieldPercent is > 0m)
                {
                    var annual = cashBase * (account.EstimatedYieldPercent.Value / 100m);
                    items.Add(new PassiveIncomeItem(
                        SourceName: snap.Positions.Count > 0 ? $"{account.Name} (liquidités)" : account.Name,
                        AccountName: account.Name,
                        InstitutionName: instName,
                        AssetValueBase: cashBase,
                        YieldPercent: account.EstimatedYieldPercent.Value,
                        AnnualIncomeBase: annual));
                }
            }

            foreach (var pos in snap.Positions)
            {
                var pCurr = string.IsNullOrWhiteSpace(pos.Currency) ? account.Currency : pos.Currency;
                var valBase = _currency.Convert(pos.MarketValue, pCurr, baseCurrency, vault.ExchangeRates);
                if (valBase <= 0m) continue;
                totalAssets += valBase;

                var yieldPct = pos.EstimatedYieldPercent ?? 0m;
                if (yieldPct > 0m)
                {
                    items.Add(new PassiveIncomeItem(
                        SourceName: string.IsNullOrWhiteSpace(pos.Symbol) ? pos.Name : $"{pos.Name} ({pos.Symbol})",
                        AccountName: account.Name,
                        InstitutionName: instName,
                        AssetValueBase: valBase,
                        YieldPercent: yieldPct,
                        AnnualIncomeBase: valBase * (yieldPct / 100m)));
                }
            }
        }

        var annualTotal = items.Sum(i => i.AnnualIncomeBase);
        var weightedYield = totalAssets > 0m ? Math.Round((annualTotal / totalAssets) * 100m, 2) : 0m;
        return new PassiveIncomeSummary(
            AnnualIncomeBase: annualTotal,
            MonthlyIncomeBase: annualTotal / 12m,
            WeightedYieldPercent: weightedYield,
            Items: items.OrderByDescending(i => i.AnnualIncomeBase).ToList()
        );
    }

    public List<AllocationSlice> GetAccountTypeAllocation(PatrimoineVault vault, DateOnly? asOf = null)
    {
        var baseCurrency = vault.Settings.BaseCurrency;
        var totals = new Dictionary<string, (AccountTypeDefinition Def, decimal Amount)>();

        foreach (var account in vault.Accounts.Where(a => a.IsActive && !vault.IsDebtAccount(a)))
        {
            var snap = GetLatestSnapshot(vault, account.Id, asOf);
            if (snap is null) continue;
            var val = GetSnapshotValue(snap, account, baseCurrency, vault.ExchangeRates, signed: true, isDebtOverride: false);
            if (val > 0m)
            {
                var def = vault.GetAccountType(account);
                totals[def.Id] = totals.TryGetValue(def.Id, out var existing)
                    ? (def, existing.Amount + val)
                    : (def, val);
            }
        }

        var sum = totals.Values.Sum(x => x.Amount);
        if (sum <= 0m) return new();

        return totals.Values
            .OrderByDescending(x => x.Amount)
            .Select(x => new AllocationSlice(
                x.Def.Name,
                x.Amount,
                Math.Round(x.Amount / sum * 100m, 1),
                x.Def.Color))
            .ToList();
    }

    public List<AccountTypeSummary> GetAccountTypeSegmentation(PatrimoineVault vault, DateOnly? asOf = null)
    {
        var baseCurrency = vault.Settings.BaseCurrency;
        var activeAccounts = vault.Accounts.Where(a => a.IsActive).ToList();
        var grouped = activeAccounts.GroupBy(a => vault.GetAccountType(a).Id).ToList();

        decimal totalAssets = 0m;
        var raw = new List<(AccountTypeDefinition Def, int Count, decimal Amount)>();

        foreach (var g in grouped)
        {
            var def = vault.GetAccountType(g.First());
            decimal sum = 0m;
            foreach (var acc in g)
            {
                var snap = GetLatestSnapshot(vault, acc.Id, asOf);
                if (snap is null) continue;
                sum += GetSnapshotValue(snap, acc, baseCurrency, vault.ExchangeRates, signed: true, isDebtOverride: def.IsDebt);
            }
            if (!def.IsDebt && sum > 0m) totalAssets += sum;
            raw.Add((def, g.Count(), sum));
        }

        return raw
            .OrderBy(x => x.Def.IsDebt ? 1 : 0)
            .ThenByDescending(x => Math.Abs(x.Amount))
            .Select(x => new AccountTypeSummary(
                TypeId: x.Def.Id,
                Label: x.Def.Name,
                Color: x.Def.Color,
                AccountCount: x.Count,
                AmountBase: x.Amount,
                PercentageOfAssets: totalAssets > 0m ? Math.Round((Math.Abs(x.Amount) / totalAssets) * 100m, 1) : 0m,
                IsDebt: x.Def.IsDebt))
            .ToList();
    }

    public List<WealthPoint> BuildWealthTimeline(PatrimoineVault vault)
    {
        var baseCurrency = vault.Settings.BaseCurrency;
        var activeAccounts = vault.Accounts.Where(a => a.IsActive).ToList();
        var activeIds = activeAccounts.Select(a => a.Id).ToHashSet();

        var dates = vault.Snapshots
            .Where(s => activeIds.Contains(s.AccountId))
            .Select(s => s.Date)
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        var points = new List<WealthPoint>();
        var instMap = vault.Institutions.ToDictionary(i => i.Id, i => i.Name);

        foreach (var date in dates)
        {
            decimal total = 0m;
            var byInst = new Dictionary<string, decimal>();
            var byCurr = new Dictionary<string, decimal>();
            var byClass = new Dictionary<AssetClass, decimal>();

            foreach (var account in activeAccounts)
            {
                var snap = GetLatestSnapshot(vault, account.Id, date);
                if (snap is null) continue;

                var accType = vault.GetAccountType(account);
                var isDebt = accType.IsDebt;
                var sign = isDebt ? -1m : 1m;
                var instName = instMap.GetValueOrDefault(account.InstitutionId, "Autre");

                // Cash / Direct balance part (uses the Account Type's configured AssetClass)
                var cashAbs = Math.Abs(snap.CashBalance);
                var cashSigned = isDebt ? -cashAbs : snap.CashBalance;
                var cashInBase = _currency.Convert(cashSigned, account.Currency, baseCurrency, vault.ExchangeRates);

                total += cashInBase;
                AddTo(byInst, instName, cashInBase);
                if (cashInBase > 0m)
                {
                    AddTo(byCurr, CurrencyService.Normalize(account.Currency), cashInBase);
                    AddTo(byClass, accType.EffectiveAssetClass, cashInBase);
                }

                // Positions part
                foreach (var pos in snap.Positions)
                {
                    var posCurr = string.IsNullOrWhiteSpace(pos.Currency) ? account.Currency : pos.Currency;
                    var posValBase = _currency.Convert(pos.MarketValue, posCurr, baseCurrency, vault.ExchangeRates) * sign;
                    total += posValBase;
                    AddTo(byInst, instName, posValBase);
                    if (posValBase > 0m)
                    {
                        AddTo(byCurr, CurrencyService.Normalize(posCurr), posValBase);
                        AddTo(byClass, pos.AssetClass, posValBase);
                    }
                }
            }

            points.Add(new WealthPoint(date, total, byInst, byCurr, byClass));
        }

        return points;
    }

    public List<AllocationSlice> GetCurrencyAllocation(PatrimoineVault vault)
    {
        var timeline = BuildWealthTimeline(vault);
        if (timeline.Count == 0) return new();
        var latest = timeline[^1].ByCurrency;
        var sum = latest.Values.Where(v => v > 0m).Sum();
        if (sum <= 0m) return new();

        return latest
            .Where(kv => kv.Value > 0m)
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new AllocationSlice(
                kv.Key,
                kv.Value,
                Math.Round(kv.Value / sum * 100m, 1),
                DisplayLabels.CurrencyColor(kv.Key)))
            .ToList();
    }

    public List<AllocationSlice> GetInstitutionAllocation(PatrimoineVault vault)
    {
        var timeline = BuildWealthTimeline(vault);
        if (timeline.Count == 0) return new();
        var latest = timeline[^1].ByInstitution;
        var sum = latest.Values.Where(v => v > 0m).Sum();
        if (sum <= 0m) return new();

        var colorByName = vault.Institutions
            .GroupBy(i => i.Name)
            .ToDictionary(g => g.Key, g => g.First().Color);

        return latest
            .Where(kv => kv.Value > 0m)
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new AllocationSlice(
                kv.Key,
                kv.Value,
                Math.Round(kv.Value / sum * 100m, 1),
                colorByName.GetValueOrDefault(kv.Key, "#007AFF")))
            .ToList();
    }

    public List<AllocationSlice> GetAssetClassAllocation(PatrimoineVault vault)
    {
        var timeline = BuildWealthTimeline(vault);
        if (timeline.Count == 0) return new();
        var latest = timeline[^1].ByAssetClass;
        var sum = latest.Values.Where(v => v > 0m).Sum();
        if (sum <= 0m) return new();

        return latest
            .Where(kv => kv.Value > 0m)
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new AllocationSlice(
                DisplayLabels.AssetClassLabel(kv.Key),
                kv.Value,
                Math.Round(kv.Value / sum * 100m, 1),
                DisplayLabels.AssetClassColor(kv.Key)))
            .ToList();
    }

    public List<int> GetAvailableYears(PatrimoineVault vault)
    {
        var years = vault.Snapshots
            .Select(s => s.Date.Year)
            .Distinct()
            .OrderByDescending(y => y)
            .ToList();

        if (years.Count == 0)
            years.Add(DateTime.Today.Year);

        return years;
    }

    /// <summary>
    /// Computes annual performance per account for a given calendar year using Modified Dietz.
    /// </summary>
    public List<PerformanceRow> GetAccountAnnualPerformance(PatrimoineVault vault, int year)
    {
        var baseCurrency = vault.Settings.BaseCurrency;
        var startCutoff = new DateOnly(year, 1, 1);
        var endCutoff = new DateOnly(year, 12, 31);
        var instMap = vault.Institutions.ToDictionary(i => i.Id, i => i);
        var rows = new List<PerformanceRow>();

        foreach (var account in vault.Accounts.Where(a => a.IsActive))
        {
            var snaps = vault.Snapshots
                .Where(s => s.AccountId == account.Id && s.Date <= endCutoff)
                .OrderBy(s => s.Date)
                .ToList();

            if (snaps.Count == 0) continue;

            // Start snapshot: latest snapshot on or before Jan 1 of year, or first snapshot in that year
            var startSnap = snaps.LastOrDefault(s => s.Date <= startCutoff)
                            ?? snaps.FirstOrDefault(s => s.Date.Year == year);
            var endSnap = snaps.LastOrDefault(s => s.Date <= endCutoff);

            if (startSnap is null || endSnap is null) continue;
            // Skip accounts that only have snapshots strictly before this year and no activity or still carry value
            var isDebt = vault.IsDebtAccount(account);
            var startBase = GetSnapshotValue(startSnap, account, baseCurrency, vault.ExchangeRates, signed: true, isDebtOverride: isDebt);
            var endBase = GetSnapshotValue(endSnap, account, baseCurrency, vault.ExchangeRates, signed: true, isDebtOverride: isDebt);

            var startNative = GetSnapshotValue(startSnap, account, account.Currency, vault.ExchangeRates, signed: true, isDebtOverride: isDebt);
            var endNative = GetSnapshotValue(endSnap, account, account.Currency, vault.ExchangeRates, signed: true, isDebtOverride: isDebt);

            var periodSnaps = snaps.Where(s => s.Date > startSnap.Date && s.Date <= endSnap.Date).ToList();
            var netFlowsNative = periodSnaps.Sum(s => s.NetCashFlow);
            var netFlowsBase = _currency.Convert(netFlowsNative, account.Currency, baseCurrency, vault.ExchangeRates);

            var gainBase = endBase - startBase - netFlowsBase;
            var denomBase = Math.Abs(startBase) + 0.5m * netFlowsBase;
            var returnPctBase = denomBase > 0m ? (gainBase / denomBase) * 100m : 0m;

            var gainNative = endNative - startNative - netFlowsNative;
            var denomNative = Math.Abs(startNative) + 0.5m * netFlowsNative;
            var returnPctNative = denomNative > 0m ? (gainNative / denomNative) * 100m : 0m;

            var inst = instMap.GetValueOrDefault(account.InstitutionId);
            rows.Add(new PerformanceRow(
                Id: account.Id,
                Name: account.Name,
                Subtitle: $"{inst?.Name ?? "Autre"} · {vault.GetAccountType(account).Name}",
                Color: inst?.Color ?? "#007AFF",
                NativeCurrency: account.Currency,
                Year: year,
                StartDate: startSnap.Date,
                EndDate: endSnap.Date,
                StartValueBase: startBase,
                EndValueBase: endBase,
                NetFlowsBase: netFlowsBase,
                GainLossBase: gainBase,
                ReturnPercent: Math.Round(returnPctBase, 2),
                StartValueNative: startNative,
                EndValueNative: endNative,
                ReturnPercentNative: Math.Round(returnPctNative, 2)
            ));
        }

        return rows.OrderByDescending(r => r.EndValueBase).ToList();
    }

    /// <summary>
    /// Aggregates annual performance per Institution for a given calendar year.
    /// </summary>
    public List<PerformanceRow> GetInstitutionAnnualPerformance(PatrimoineVault vault, int year)
    {
        var accountRows = GetAccountAnnualPerformance(vault, year);
        var accountById = vault.Accounts.ToDictionary(a => a.Id, a => a);
        var instById = vault.Institutions.ToDictionary(i => i.Id, i => i);

        var grouped = accountRows
            .GroupBy(r => accountById.TryGetValue(r.Id, out var acc) ? acc.InstitutionId : "")
            .ToList();

        var results = new List<PerformanceRow>();
        foreach (var group in grouped)
        {
            var inst = instById.GetValueOrDefault(group.Key);
            var startBase = group.Sum(x => x.StartValueBase);
            var endBase = group.Sum(x => x.EndValueBase);
            var netFlowsBase = group.Sum(x => x.NetFlowsBase);
            var gainBase = endBase - startBase - netFlowsBase;
            var denom = Math.Abs(startBase) + 0.5m * netFlowsBase;
            var pct = denom > 0m ? (gainBase / denom) * 100m : 0m;

            var count = group.Count();
            results.Add(new PerformanceRow(
                Id: group.Key,
                Name: inst?.Name ?? "Autre",
                Subtitle: $"{count} compte{(count > 1 ? "s" : "")}",
                Color: inst?.Color ?? "#007AFF",
                NativeCurrency: vault.Settings.BaseCurrency,
                Year: year,
                StartDate: group.Min(x => x.StartDate),
                EndDate: group.Max(x => x.EndDate),
                StartValueBase: startBase,
                EndValueBase: endBase,
                NetFlowsBase: netFlowsBase,
                GainLossBase: gainBase,
                ReturnPercent: Math.Round(pct, 2)
            ));
        }

        return results.OrderByDescending(r => r.EndValueBase).ToList();
    }

    public PerformanceRow GetPortfolioAnnualPerformance(PatrimoineVault vault, int year)
    {
        var instRows = GetInstitutionAnnualPerformance(vault, year);
        var startBase = instRows.Sum(r => r.StartValueBase);
        var endBase = instRows.Sum(r => r.EndValueBase);
        var netFlowsBase = instRows.Sum(r => r.NetFlowsBase);
        var gainBase = endBase - startBase - netFlowsBase;
        var denom = Math.Abs(startBase) + 0.5m * netFlowsBase;
        var pct = denom > 0m ? (gainBase / denom) * 100m : 0m;

        return new PerformanceRow(
            Id: "total",
            Name: "Patrimoine consolidé",
            Subtitle: $"{instRows.Count} établissements",
            Color: "#007AFF",
            NativeCurrency: vault.Settings.BaseCurrency,
            Year: year,
            StartDate: instRows.Count > 0 ? instRows.Min(x => x.StartDate) : null,
            EndDate: instRows.Count > 0 ? instRows.Max(x => x.EndDate) : null,
            StartValueBase: startBase,
            EndValueBase: endBase,
            NetFlowsBase: netFlowsBase,
            GainLossBase: gainBase,
            ReturnPercent: Math.Round(pct, 2)
        );
    }

    private static void AddTo<TKey>(Dictionary<TKey, decimal> dict, TKey key, decimal value) where TKey : notnull
    {
        dict[key] = dict.TryGetValue(key, out var existing) ? existing + value : value;
    }
}
