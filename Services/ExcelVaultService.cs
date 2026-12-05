using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Patrimoine.Models;

namespace Patrimoine.Services;

public record ExcelImportPreview(
    int NewInstitutionsCount,
    int NewAccountsCount,
    int NewAccountTypesCount,
    int SnapshotsCount,
    int PositionsCount,
    int ExchangeRatesCount,
    List<string> Warnings,
    ExcelParsedData ParsedData
);

public class ExcelParsedData
{
    public List<AccountTypeRow> AccountTypes { get; set; } = new();
    public List<InstitutionRow> Institutions { get; set; } = new();
    public List<SnapshotRow> Snapshots { get; set; } = new();
    public List<PositionRow> Positions { get; set; } = new();
    public List<ExchangeRate> ExchangeRates { get; set; } = new();
    public SciExitSimulation? SciExit { get; set; }
    public PrevoyanceExitSimulation? PrevoyanceExit { get; set; }
    public WealthProjectionSimulation? Projection { get; set; }
    public InheritanceSimulation? Inheritance { get; set; }

    public record AccountTypeRow(string Name, bool IsDebt, AssetClass DefaultAssetClass, string Color);
    public record InstitutionRow(string Name, string Country, string Color, string Notes);
    public record SnapshotRow(
        string InstitutionName,
        string Country,
        string AccountName,
        AccountType AccountType,
        string AccountTypeName,
        string AccountNumber,
        string Currency,
        DateOnly Date,
        decimal CashBalance,
        decimal Inflows,
        decimal Outflows,
        decimal? ExplicitNetFlow,
        string Notes,
        string DebtCategory = "",
        decimal? InterestRate = null,
        DateOnly? MaturityDate = null,
        decimal? MonthlyPayment = null);
    public record PositionRow(
        string InstitutionName,
        string AccountName,
        DateOnly Date,
        string Symbol,
        string Isin,
        string Name,
        AssetClass AssetClass,
        decimal Quantity,
        decimal UnitPrice,
        string Currency,
        decimal? MarketValue);
}

public class ExcelVaultService
{
    private static readonly XNamespace MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace CtNs = "http://schemas.openxmlformats.org/package/2006/content-types";

    private static readonly string[] AutoPalette =
    [
        "#007AFF", "#34C759", "#FF9500", "#5856D6", "#FF2D55", "#30B0C7", "#AF52DE", "#E60000"
    ];

    /// <summary>
    /// Exports the entire vault (Institutions, Accounts, Currencies, Snapshots with Inflows/Outflows, Positions, Exchange Rates)
    /// into a standard unencrypted .xlsx Excel workbook.
    /// </summary>
    public byte[] ExportToXlsx(PatrimoineVault vault)
    {
        var instById = vault.Institutions.ToDictionary(i => i.Id, i => i);
        var accById = vault.Accounts.ToDictionary(a => a.Id, a => a);

        // Sheet 1: Relevés (Institutions, Accounts, Currencies, Balances at Date, Inflows, Outflows)
        var relevesRows = new List<List<object?>>
        {
            new()
            {
                "Établissement", "Pays", "Compte", "Type de compte", "Numéro / IBAN",
                "Devise", "Date", "Solde liquidités", "Entrées (+)", "Sorties (-)", "Flux net", "Notes",
                "Catégorie dette", "Taux (%)", "Échéance", "Mensualité"
            }
        };

        var orderedSnaps = vault.Snapshots
            .OrderBy(s => s.Date)
            .ThenBy(s => accById.TryGetValue(s.AccountId, out var a) ? a.Name : "")
            .ToList();

        // Also include accounts that have no snapshots yet so they are never lost in export
        var exportedAccountIds = new HashSet<string>();

        foreach (var snap in orderedSnaps)
        {
            if (!accById.TryGetValue(snap.AccountId, out var acc)) continue;
            exportedAccountIds.Add(acc.Id);
            instById.TryGetValue(acc.InstitutionId, out var inst);

            var inflows = snap.NetCashFlow > 0m ? snap.NetCashFlow : 0m;
            var outflows = snap.NetCashFlow < 0m ? Math.Abs(snap.NetCashFlow) : 0m;

            relevesRows.Add(
            [
                inst?.Name ?? "Autre",
                inst?.Country ?? "CH",
                acc.Name,
                vault.GetAccountType(acc).Name,
                acc.AccountNumber,
                acc.Currency,
                snap.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                snap.CashBalance,
                inflows,
                outflows,
                snap.NetCashFlow,
                snap.Notes,
                acc.DebtCategory,
                acc.InterestRate,
                acc.MaturityDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
                acc.MonthlyPayment
            ]);
        }

        foreach (var acc in vault.Accounts.Where(a => !exportedAccountIds.Contains(a.Id)))
        {
            instById.TryGetValue(acc.InstitutionId, out var inst);
            relevesRows.Add(
            [
                inst?.Name ?? "Autre",
                inst?.Country ?? "CH",
                acc.Name,
                vault.GetAccountType(acc).Name,
                acc.AccountNumber,
                acc.Currency,
                DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                0m,
                0m,
                0m,
                0m,
                acc.Notes,
                acc.DebtCategory,
                acc.InterestRate,
                acc.MaturityDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
                acc.MonthlyPayment
            ]);
        }

        // Sheet 2: Positions
        var positionsRows = new List<List<object?>>
        {
            new()
            {
                "Établissement", "Compte", "Date", "Symbole", "ISIN", "Nom du titre",
                "Classe d'actifs", "Quantité", "Cours", "Devise", "Valeur de marché"
            }
        };

        foreach (var snap in orderedSnaps)
        {
            if (!accById.TryGetValue(snap.AccountId, out var acc)) continue;
            instById.TryGetValue(acc.InstitutionId, out var inst);

            foreach (var pos in snap.Positions)
            {
                positionsRows.Add(
                [
                    inst?.Name ?? "Autre",
                    acc.Name,
                    snap.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    pos.Symbol,
                    pos.Isin,
                    pos.Name,
                    DisplayLabels.AssetClassLabel(pos.AssetClass),
                    pos.Quantity,
                    pos.UnitPrice,
                    string.IsNullOrWhiteSpace(pos.Currency) ? acc.Currency : pos.Currency,
                    pos.MarketValue
                ]);
            }
        }

        // Sheet 3: Types de compte
        var typeRows = new List<List<object?>>
        {
            new() { "Nom", "Nature", "Classe d'actifs", "Couleur" }
        };
        foreach (var t in vault.AccountTypes)
        {
            typeRows.Add([t.Name, t.IsDebt ? "Dette" : "Actif", DisplayLabels.AssetClassLabel(t.EffectiveAssetClass), t.Color]);
        }

        // Sheet 4: Établissements
        var instRows = new List<List<object?>>
        {
            new() { "Établissement", "Pays", "Couleur", "Notes" }
        };
        foreach (var inst in vault.Institutions)
        {
            instRows.Add([inst.Name, inst.Country, inst.Color, inst.Notes]);
        }

        // Sheet 5: Taux de change
        var rateRows = new List<List<object?>>
        {
            new() { "Devise", "Taux vers CHF", "Manuel" }
        };
        foreach (var r in vault.ExchangeRates)
        {
            rateRows.Add([r.Currency, r.RateToChf, r.IsManual ? "Oui" : "Non"]);
        }

        // Sheet 6: SCI Exit
        var sci = vault.SciExit ?? new SciExitSimulation();
        var sciRows = new List<List<object?>>
        {
            new() { "Paramètre", "Valeur" },
            new() { "Nom", sci.Name },
            new() { "Prix d'achat (€)", sci.PurchasePrice },
            new() { "Frais acquisition & travaux (€)", sci.AcquisitionAndWorks },
            new() { "Amortissements cumulés (€)", sci.AccumulatedDepreciation },
            new() { "Prix de revente (€)", sci.SalePrice },
            new() { "Frais de cession (€)", sci.SellingCosts },
            new() { "Emprunt bancaire restant dû (€)", sci.RemainingBankLoan },
            new() { "Trésorerie SCI (€)", sci.ExistingSciCash },
            new() { "Déficits reportables IS (€)", sci.TaxLossCarryForward },
            new() { "Capital social (€)", sci.ShareCapital },
            new() { "CCA Associé France (€)", sci.ShareholderFrCca },
            new() { "CCA Associé Suisse (€)", sci.ShareholderChCca },
            new() { "Part Associé France (%)", sci.ShareholderFrPercent },
            new() { "Éligible taux réduit IS", sci.EligibleReducedIsRate ? "Oui" : "Non" },
            new() { "Seuil taux réduit IS (€)", sci.ReducedIsThreshold },
            new() { "Taux réduit IS (%)", sci.ReducedIsRate },
            new() { "Taux normal IS (%)", sci.NormalIsRate },
            new() { "Frais de dissolution (€)", sci.DissolutionCosts },
            new() { "Droit de partage (%)", sci.PartitionTaxRate },
            new() { "Impôt Associé FR PFU (%)", sci.FrDividendTaxRate },
            new() { "Retenue source FR pour CH (%)", sci.FrWithholdingRateForCh },
            new() { "Taux marginal Suisse (%)", sci.ChMarginalTaxRate },
            new() { "Participation qualifiée CH", sci.ChQualifiedParticipation ? "Oui" : "Non" },
            new() { "Quote-part imposable CH (%)", sci.ChTaxableDividendPercent },
            new() { "Crédit impôt convention FR-CH", sci.ChApplyTaxCredit ? "Oui" : "Non" }
        };

        // Sheet 7: Prévoyance Exit
        var prev = vault.PrevoyanceExit ?? new PrevoyanceExitSimulation();
        var prevRows = new List<List<object?>>
        {
            new() { "Paramètre", "Valeur" },
            new() { "Avoir 2e pilier LPP (CHF)", prev.LppTotalCapital },
            new() { "Part retirée en capital (%)", prev.CapitalWithdrawPercent },
            new() { "Taux de conversion LPP (%)", prev.ConversionRatePercent },
            new() { "Rente 1er pilier AVS mensuelle (CHF)", prev.AvsMonthlyGross },
            new() { "Autres revenus annuels imposables (CHF)", prev.OtherAnnualIncome },
            new() { "Besoin net mensuel (CHF)", prev.TargetMonthlyNetNeed },
            new() { "Marié / Splitting GE", prev.IsMarried ? "Oui" : "Non" },
            new() { "Nombre de tranches de retrait", prev.CapitalWithdrawTranches },
            new() { "Rendement net annuel du capital (%)", prev.CapitalNetYieldPercent },
            new() { "Horizon retraite (ans)", prev.RetirementHorizonYears },
            new() { "Fortune imposable existante hors LPP (CHF)", prev.ExistingTaxableWealth },
            new() { "Centimes additionnels communaux GE", prev.GenevaCommunalCentimes }
        };

        // Sheet 8: Projection
        var proj = vault.Projection ?? new WealthProjectionSimulation();
        var projRows = new List<List<object?>>
        {
            new() { "Paramètre", "Valeur" },
            new() { "Âge actuel", proj.CurrentAge },
            new() { "Âge retraite", proj.RetirementAge },
            new() { "Âge fin d'horizon", proj.EndAge },
            new() { "Épargne annuelle avant retraite (CHF)", proj.AnnualSavingsBeforeRetirement },
            new() { "Contribution annuelle 2e pilier (CHF)", proj.AnnualLppContribution },
            new() { "Rendement annuel 2e pilier (%)", proj.LppReturnPercent },
            new() { "Indexer épargne et LPP à l'inflation", proj.IndexSavingsToInflation ? "Oui" : "Non" },
            new() { "Rendement actifs financiers (%)", proj.FinancialReturnPercent },
            new() { "Revalorisation immobilier (%)", proj.RealEstateReturnPercent },
            new() { "Amortissement hypothécaire annuel (CHF)", proj.AnnualMortgageAmortization },
            new() { "Inflation annuelle (%)", proj.InflationPercent },
            new() { "Inclure SCI Exit", proj.IncludeSciExit ? "Oui" : "Non" },
            new() { "Année SCI Exit", proj.SciExitYear },
            new() { "Associé SCI Exit", proj.SciExitShareholder },
            new() { "Inclure Prévoyance Exit", proj.IncludePrevoyanceExit ? "Oui" : "Non" },
            new() { "Inclure coût fiscal annuel", proj.IncludeAnnualTaxes ? "Oui" : "Non" },
            new() { "Prélèvement fiscal rendement financier (%)", proj.FinancialTaxDragPercent },
            new() { "Remboursement dettes activé", proj.RepayDebtsEnabled ? "Oui" : "Non" },
            new() { "Année remboursement dettes", proj.DebtRepaymentYear },
            new() { "Part dettes remboursée (%)", proj.DebtRepaymentPercent }
        };

        // Sheet 9: Héritage
        var inh = vault.Inheritance ?? new InheritanceSimulation();
        var inhRows = new List<List<object?>>
        {
            new() { "Bien", "Valeur nette (CHF)", "Localisation", "Régime fiscal", "Part Aîné FR (%)", "Part Cadette GE (%)" }
        };
        foreach (var item in inh.Assets)
        {
            inhRows.Add([item.Name, item.NetValueChf, item.Location, item.TaxRegime, item.ElderPercent, 100m - item.ElderPercent]);
        }

        var sheets = new List<(string Name, List<List<object?>> Rows)>
        {
            ("Relevés", relevesRows),
            ("Positions", positionsRows),
            ("Types de compte", typeRows),
            ("Établissements", instRows),
            ("Taux de change", rateRows),
            ("SCI Exit", sciRows),
            ("Prévoyance Exit", prevRows),
            ("Projection", projRows),
            ("Héritage", inhRows)
        };

        return BuildXlsxArchive(sheets);
    }

    /// <summary>
    /// Parses an .xlsx workbook and computes a preview against the current vault.
    /// </summary>
    public ExcelImportPreview ParseXlsxPreview(byte[] xlsxBytes, PatrimoineVault currentVault)
    {
        var parsed = new ExcelParsedData();
        var warnings = new List<string>();

        using var ms = new MemoryStream(xlsxBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        var sharedStrings = ReadSharedStrings(zip);
        var sheetEntries = ReadWorkbookSheets(zip);

        if (sheetEntries.Count == 0)
            throw new InvalidOperationException("Le fichier Excel ne contient aucune feuille lisible.");

        foreach (var (sheetName, entryPath) in sheetEntries)
        {
            var entry = FindZipEntry(zip, entryPath);
            if (entry is null) continue;

            var rows = ReadSheetRows(entry, sharedStrings);
            if (rows.Count < 2) continue;

            var normalizedName = NormalizeKey(sheetName);
            var headers = rows[0].Select(NormalizeKey).ToList();

            // 1. Route by explicit sheet name first (prevents header collisions like "Taux (%)" in Relevés)
            if (normalizedName.Contains("relev") || normalizedName.Contains("solde"))
            {
                ParseSnapshotsSheet(rows, headers, parsed, warnings);
            }
            else if (normalizedName.Contains("position") || normalizedName.Contains("titre"))
            {
                ParsePositionsSheet(rows, headers, parsed);
            }
            else if (normalizedName.Contains("type"))
            {
                ParseAccountTypesSheet(rows, headers, parsed);
            }
            else if (normalizedName.Contains("etablissement") || normalizedName.Contains("banque"))
            {
                ParseInstitutionsSheet(rows, headers, parsed);
            }
            else if (normalizedName.Contains("sci"))
            {
                ParseSciExitSheet(rows, parsed);
            }
            else if (normalizedName.Contains("prevoyance"))
            {
                ParsePrevoyanceExitSheet(rows, parsed);
            }
            else if (normalizedName.Contains("projection"))
            {
                ParseProjectionSheet(rows, parsed);
            }
            else if (normalizedName.Contains("herit"))
            {
                ParseInheritanceSheet(rows, parsed);
            }
            else if (normalizedName.Contains("taux") || normalizedName.Contains("change") || normalizedName.Contains("rate"))
            {
                ParseRatesSheet(rows, headers, parsed);
            }
            // 2. Fallback to header heuristics for custom / single-sheet workbooks
            else if (headers.Any(h => h.Contains("isin") || h.Contains("quantit")))
            {
                ParsePositionsSheet(rows, headers, parsed);
            }
            else if (headers.Any(h => h.Contains("compte") || h.Contains("solde") || h.Contains("balance")))
            {
                ParseSnapshotsSheet(rows, headers, parsed, warnings);
            }
            else if (headers.Any(h => h.Contains("nature")) && headers.Any(h => h.Contains("classe")))
            {
                ParseAccountTypesSheet(rows, headers, parsed);
            }
            else if (headers.Any(h => h.Contains("taux") || h.Contains("rate")) && headers.Any(h => h.Contains("devise") || h.Contains("currency")))
            {
                ParseRatesSheet(rows, headers, parsed);
            }
            else if (headers.Contains("couleur") && !headers.Any(h => h.Contains("compte")))
            {
                ParseInstitutionsSheet(rows, headers, parsed);
            }
            else
            {
                ParseSnapshotsSheet(rows, headers, parsed, warnings);
            }
        }

        // Compute how many new institutions, accounts, and account types would be auto-created
        var existingTypeNames = currentVault.AccountTypes
            .Select(t => NormalizeKey(t.Name))
            .ToHashSet();

        var incomingTypeNames = parsed.AccountTypes.Select(t => t.Name)
            .Concat(parsed.Snapshots.Select(s => s.AccountTypeName))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(NormalizeKey)
            .Distinct()
            .ToList();

        var newTypeCount = incomingTypeNames.Count(n => !existingTypeNames.Contains(n));

        var existingInstNames = currentVault.Institutions
            .Select(i => i.Name.Trim().ToLowerInvariant())
            .ToHashSet();

        var existingAccKeys = currentVault.Accounts
            .Select(a =>
            {
                var instName = currentVault.Institutions.FirstOrDefault(i => i.Id == a.InstitutionId)?.Name ?? "";
                return $"{instName.Trim().ToLowerInvariant()}|{a.Name.Trim().ToLowerInvariant()}";
            })
            .ToHashSet();

        var incomingInstNames = parsed.Institutions.Select(i => i.Name)
            .Concat(parsed.Snapshots.Select(s => s.InstitutionName))
            .Concat(parsed.Positions.Select(p => p.InstitutionName))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();

        var incomingAccKeys = parsed.Snapshots.Select(s => $"{s.InstitutionName.Trim().ToLowerInvariant()}|{s.AccountName.Trim().ToLowerInvariant()}")
            .Concat(parsed.Positions.Select(p => $"{p.InstitutionName.Trim().ToLowerInvariant()}|{p.AccountName.Trim().ToLowerInvariant()}"))
            .Distinct()
            .ToList();

        var newInstCount = incomingInstNames.Count(n => !existingInstNames.Contains(n));
        var newAccCount = incomingAccKeys.Count(k => !existingAccKeys.Contains(k));

        if (parsed.Snapshots.Count == 0 && parsed.Positions.Count == 0 && parsed.Institutions.Count == 0 && parsed.AccountTypes.Count == 0)
        {
            warnings.Add("Aucune ligne de relevé ou de position n'a été reconnue. Vérifiez les en-têtes de colonnes (Établissement, Compte, Type de compte, Devise, Date, Solde liquidités, Entrées, Sorties).");
        }

        return new ExcelImportPreview(
            NewInstitutionsCount: newInstCount,
            NewAccountsCount: newAccCount,
            NewAccountTypesCount: newTypeCount,
            SnapshotsCount: parsed.Snapshots.Count,
            PositionsCount: parsed.Positions.Count,
            ExchangeRatesCount: parsed.ExchangeRates.Count,
            Warnings: warnings,
            ParsedData: parsed
        );
    }

    /// <summary>
    /// Applies parsed Excel data into the vault, automatically creating any missing institutions and accounts.
    /// </summary>
    public PatrimoineVault ApplyExcelImport(PatrimoineVault currentVault, ExcelParsedData data, bool replaceAll)
    {
        var target = replaceAll
            ? new PatrimoineVault
            {
                Settings = currentVault.Settings,
                ExchangeRates = currentVault.ExchangeRates.Count > 0
                    ? currentVault.ExchangeRates
                    : PatrimoineVault.DefaultExchangeRates(),
                AccountTypes = currentVault.AccountTypes.Count > 0
                    ? currentVault.AccountTypes
                    : PatrimoineVault.DefaultAccountTypes(),
                SciExit = currentVault.SciExit ?? new SciExitSimulation(),
                PrevoyanceExit = currentVault.PrevoyanceExit ?? new PrevoyanceExitSimulation(),
                Projection = currentVault.Projection ?? new WealthProjectionSimulation(),
                Inheritance = currentVault.Inheritance ?? new InheritanceSimulation(),
                ReportConfig = currentVault.ReportConfig ?? new PdfReportConfig(),
                GenevaTax = currentVault.GenevaTax ?? new GenevaTaxSimulation()
            }
            : currentVault;

        if (data.SciExit is not null) target.SciExit = data.SciExit;
        if (data.PrevoyanceExit is not null) target.PrevoyanceExit = data.PrevoyanceExit;
        if (data.Projection is not null) target.Projection = data.Projection;
        if (data.Inheritance is not null) target.Inheritance = data.Inheritance;

        // 1. Apply Exchange Rates if present
        foreach (var rate in data.ExchangeRates)
        {
            var code = CurrencyService.Normalize(rate.Currency);
            if (code == "CHF" || rate.RateToChf <= 0m) continue;
            var existing = target.ExchangeRates.FirstOrDefault(r => CurrencyService.Normalize(r.Currency) == code);
            if (existing is not null)
            {
                existing.RateToChf = rate.RateToChf;
                existing.IsManual = rate.IsManual;
                existing.UpdatedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                target.ExchangeRates.Add(new ExchangeRate
                {
                    Currency = code,
                    RateToChf = rate.RateToChf,
                    IsManual = rate.IsManual,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            }
        }

        // Helper: find or auto-create AccountTypeDefinition
        AccountTypeDefinition EnsureAccountType(string? typeName, AccountType fallbackEnum, bool? isDebt = null, AssetClass? assetClass = null, string? color = null)
        {
            var cleanName = string.IsNullOrWhiteSpace(typeName) ? DisplayLabels.AccountTypeLabel(fallbackEnum) : typeName.Trim();
            var norm = NormalizeKey(cleanName);

            var existing = target.AccountTypes.FirstOrDefault(t => NormalizeKey(t.Name) == norm)
                           ?? target.AccountTypes.FirstOrDefault(t => t.Id.Equals(cleanName, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                if (isDebt.HasValue) existing.IsDebt = isDebt.Value;
                if (assetClass.HasValue) existing.DefaultAssetClass = assetClass.Value;
                if (!string.IsNullOrWhiteSpace(color) && color.StartsWith('#')) existing.Color = color.Trim();
                return existing;
            }

            // If it matches a built-in enum default by fallback when name is empty
            if (string.IsNullOrWhiteSpace(typeName))
            {
                var byEnum = target.AccountTypes.FirstOrDefault(t => t.Id == fallbackEnum.ToString());
                if (byEnum is not null) return byEnum;
            }

            var inferredDebt = isDebt ?? (fallbackEnum == AccountType.Debt);
            var created = new AccountTypeDefinition
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = cleanName,
                IsDebt = inferredDebt,
                DefaultAssetClass = assetClass ?? (inferredDebt ? AssetClass.Other : AssetClass.Cash),
                Color = !string.IsNullOrWhiteSpace(color) && color.StartsWith('#')
                    ? color.Trim()
                    : AutoPalette[target.AccountTypes.Count % AutoPalette.Length]
            };
            target.AccountTypes.Add(created);
            return created;
        }

        // 1b. Apply AccountTypes sheet
        foreach (var typeRow in data.AccountTypes)
        {
            var fallback = ParseAccountType(typeRow.Name);
            EnsureAccountType(typeRow.Name, fallback, typeRow.IsDebt, typeRow.DefaultAssetClass, typeRow.Color);
        }

        // Helper: find or auto-create Institution
        Institution EnsureInstitution(string name, string? country = null, string? color = null, string? notes = null)
        {
            var clean = string.IsNullOrWhiteSpace(name) ? "Autre établissement" : name.Trim();
            var existing = target.Institutions.FirstOrDefault(i =>
                i.Name.Equals(clean, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (!string.IsNullOrWhiteSpace(country)) existing.Country = country.Trim();
                if (!string.IsNullOrWhiteSpace(color) && color.StartsWith('#')) existing.Color = color.Trim();
                if (!string.IsNullOrWhiteSpace(notes)) existing.Notes = notes.Trim();
                return existing;
            }

            var created = new Institution
            {
                Name = clean,
                Country = string.IsNullOrWhiteSpace(country) ? "CH" : country.Trim(),
                Color = !string.IsNullOrWhiteSpace(color) && color.StartsWith('#')
                    ? color.Trim()
                    : AutoPalette[target.Institutions.Count % AutoPalette.Length],
                Notes = notes?.Trim() ?? string.Empty
            };
            target.Institutions.Add(created);
            return created;
        }

        // Helper: find or auto-create Account
        Account EnsureAccount(Institution inst, string accountName, AccountType? type = null, string? typeName = null, string? currency = null, string? accountNumber = null)
        {
            var clean = string.IsNullOrWhiteSpace(accountName) ? $"Compte {CurrencyService.Normalize(currency)}" : accountName.Trim();
            AccountTypeDefinition? resolvedType = null;
            if (!string.IsNullOrWhiteSpace(typeName) || type.HasValue)
            {
                resolvedType = EnsureAccountType(typeName, type ?? AccountType.BankCash);
            }

            var existing = target.Accounts.FirstOrDefault(a =>
                a.InstitutionId == inst.Id &&
                a.Name.Equals(clean, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (!string.IsNullOrWhiteSpace(accountNumber)) existing.AccountNumber = accountNumber.Trim();
                if (!string.IsNullOrWhiteSpace(currency)) existing.Currency = CurrencyService.Normalize(currency);
                if (resolvedType is not null && !string.IsNullOrWhiteSpace(typeName))
                {
                    existing.TypeId = resolvedType.Id;
                    existing.Type = Enum.TryParse<AccountType>(resolvedType.Id, out var pe)
                        ? pe
                        : (resolvedType.IsDebt ? AccountType.Debt : (type ?? existing.Type));
                }
                return existing;
            }

            var curr = CurrencyService.Normalize(currency);
            EnsureCurrencyExists(target, curr);
            resolvedType ??= EnsureAccountType(null, type ?? AccountType.BankCash);

            var enumVal = Enum.TryParse<AccountType>(resolvedType.Id, out var parsedEnum)
                ? parsedEnum
                : (resolvedType.IsDebt ? AccountType.Debt : (type ?? AccountType.BankCash));

            var created = new Account
            {
                InstitutionId = inst.Id,
                Name = clean,
                Type = enumVal,
                TypeId = resolvedType.Id,
                Currency = curr,
                AccountNumber = accountNumber?.Trim() ?? string.Empty,
                IsActive = true
            };
            target.Accounts.Add(created);
            return created;
        }

        // 2. Institutions sheet
        foreach (var row in data.Institutions)
        {
            EnsureInstitution(row.Name, row.Country, row.Color, row.Notes);
        }

        // 3. Snapshots sheet (Relevés)
        var snapshotLookup = new Dictionary<(string AccountId, DateOnly Date), StatementSnapshot>();
        foreach (var existingSnap in target.Snapshots)
        {
            snapshotLookup[(existingSnap.AccountId, existingSnap.Date)] = existingSnap;
        }

        var replacedPositionsForSnap = new HashSet<string>();

        foreach (var row in data.Snapshots)
        {
            var inst = EnsureInstitution(row.InstitutionName, row.Country);
            var acc = EnsureAccount(inst, row.AccountName, row.AccountType, row.AccountTypeName, row.Currency, row.AccountNumber);
            if (!string.IsNullOrWhiteSpace(row.DebtCategory)) acc.DebtCategory = row.DebtCategory;
            if (row.InterestRate.HasValue) acc.InterestRate = row.InterestRate;
            if (row.MaturityDate.HasValue) acc.MaturityDate = row.MaturityDate;
            if (row.MonthlyPayment.HasValue) acc.MonthlyPayment = row.MonthlyPayment;

            decimal netFlow = (row.Inflows != 0m || row.Outflows != 0m)
                ? Math.Abs(row.Inflows) - Math.Abs(row.Outflows)
                : (row.ExplicitNetFlow ?? 0m);

            if (snapshotLookup.TryGetValue((acc.Id, row.Date), out var existing))
            {
                existing.CashBalance = row.CashBalance;
                existing.NetCashFlow = netFlow;
                if (!string.IsNullOrWhiteSpace(row.Notes)) existing.Notes = row.Notes;
                existing.SourceFileName = "Import Excel";
            }
            else
            {
                var snap = new StatementSnapshot
                {
                    AccountId = acc.Id,
                    Date = row.Date,
                    CashBalance = row.CashBalance,
                    NetCashFlow = netFlow,
                    Notes = row.Notes,
                    SourceFileName = "Import Excel"
                };
                target.Snapshots.Add(snap);
                snapshotLookup[(acc.Id, row.Date)] = snap;
            }
        }

        // 4. Positions sheet
        foreach (var posRow in data.Positions)
        {
            var inst = EnsureInstitution(posRow.InstitutionName);
            var acc = EnsureAccount(inst, posRow.AccountName, AccountType.Brokerage, null, posRow.Currency);
            EnsureCurrencyExists(target, CurrencyService.Normalize(posRow.Currency));

            if (!snapshotLookup.TryGetValue((acc.Id, posRow.Date), out var snap))
            {
                snap = new StatementSnapshot
                {
                    AccountId = acc.Id,
                    Date = posRow.Date,
                    CashBalance = 0m,
                    SourceFileName = "Import Excel"
                };
                target.Snapshots.Add(snap);
                snapshotLookup[(acc.Id, posRow.Date)] = snap;
            }

            // On first position imported for an existing snapshot, clear old positions to avoid duplicates on re-import
            if (replacedPositionsForSnap.Add(snap.Id))
            {
                snap.Positions.Clear();
            }

            var unitPrice = posRow.UnitPrice;
            if (unitPrice == 0m && posRow.Quantity != 0m && posRow.MarketValue.HasValue && posRow.MarketValue.Value != 0m)
                unitPrice = Math.Round(posRow.MarketValue.Value / posRow.Quantity, 4);

            snap.Positions.Add(new Position
            {
                Symbol = posRow.Symbol,
                Isin = posRow.Isin,
                Name = string.IsNullOrWhiteSpace(posRow.Name) ? (posRow.Symbol.Length > 0 ? posRow.Symbol : posRow.Isin) : posRow.Name,
                AssetClass = posRow.AssetClass,
                Quantity = posRow.Quantity,
                UnitPrice = unitPrice,
                Currency = CurrencyService.Normalize(posRow.Currency),
                MarketValueOverride = posRow.Quantity == 0m && posRow.MarketValue.HasValue ? posRow.MarketValue : null
            });
        }

        return target;
    }

    private static void EnsureCurrencyExists(PatrimoineVault vault, string currency)
    {
        if (vault.ExchangeRates.Any(r => CurrencyService.Normalize(r.Currency) == currency))
            return;
        vault.ExchangeRates.Add(new ExchangeRate
        {
            Currency = currency,
            RateToChf = 1m,
            IsManual = true,
            UpdatedAt = DateTimeOffset.UtcNow
        });
    }

    // ==================== Sheet Parsers ====================

    private static void ParseInheritanceSheet(List<List<string>> rows, ExcelParsedData parsed)
    {
        var inh = new InheritanceSimulation();
        for (int i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.Count < 2 || string.IsNullOrWhiteSpace(r[0])) continue;
            var loc = r.Count > 2 && r[2].Trim().Equals("FR", StringComparison.OrdinalIgnoreCase) ? "FR" : "CH";
            var regime = r.Count > 3 && r[3].Contains("990", StringComparison.OrdinalIgnoreCase) ? "AssuranceVie990I" : "Standard";
            var elderPct = r.Count > 4 ? Math.Clamp(StatementScannerService.ParseFlexibleDecimal(r[4]), 0m, 100m) : 50m;
            inh.Assets.Add(new InheritanceAssetItem
            {
                Name = r[0].Trim(),
                NetValueChf = StatementScannerService.ParseFlexibleDecimal(r[1]),
                Location = loc,
                TaxRegime = regime,
                ElderPercent = elderPct
            });
        }
        if (inh.Assets.Count > 0) parsed.Inheritance = inh;
    }

    private static void ParseProjectionSheet(List<List<string>> rows, ExcelParsedData parsed)
    {
        var p = new WealthProjectionSimulation();
        bool any = false;

        for (int i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.Count < 2) continue;
            var key = NormalizeKey(r[0]);
            var val = r[1].Trim();
            if (string.IsNullOrWhiteSpace(key)) continue;

            if (key.Contains("age actuel")) { p.CurrentAge = Math.Clamp((int)StatementScannerService.ParseFlexibleDecimal(val), 18, 95); any = true; }
            else if (key.Contains("age retraite")) { p.RetirementAge = Math.Clamp((int)StatementScannerService.ParseFlexibleDecimal(val), 40, 85); any = true; }
            else if (key.Contains("fin d'horizon") || key.Contains("fin d horizon")) { p.EndAge = Math.Clamp((int)StatementScannerService.ParseFlexibleDecimal(val), 55, 105); any = true; }
            else if (key.Contains("contribution") && (key.Contains("pilier") || key.Contains("lpp"))) { p.AnnualLppContribution = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("rendement") && (key.Contains("pilier") || key.Contains("lpp"))) { p.LppReturnPercent = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("indexer") && key.Contains("inflation")) { p.IndexSavingsToInflation = NormalizeKey(val) is "oui" or "yes" or "true" or "1"; any = true; }
            else if (key.Contains("epargne")) { p.AnnualSavingsBeforeRetirement = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("financiers")) { p.FinancialReturnPercent = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("immobilier")) { p.RealEstateReturnPercent = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("amortissement")) { p.AnnualMortgageAmortization = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("inflation")) { p.InflationPercent = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("inclure sci")) { p.IncludeSciExit = NormalizeKey(val) is "oui" or "yes" or "true" or "1"; any = true; }
            else if (key.Contains("annee sci")) { p.SciExitYear = (int)StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("associe sci")) { p.SciExitShareholder = val; any = true; }
            else if (key.Contains("inclure prevoyance")) { p.IncludePrevoyanceExit = NormalizeKey(val) is "oui" or "yes" or "true" or "1"; any = true; }
            else if (key.Contains("cout fiscal")) { p.IncludeAnnualTaxes = NormalizeKey(val) is "oui" or "yes" or "true" or "1"; any = true; }
            else if (key.Contains("prelevement fiscal")) { p.FinancialTaxDragPercent = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("remboursement dettes active")) { p.RepayDebtsEnabled = NormalizeKey(val) is "oui" or "yes" or "true" or "1"; any = true; }
            else if (key.Contains("annee remboursement")) { p.DebtRepaymentYear = (int)StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("part dettes")) { p.DebtRepaymentPercent = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
        }

        if (any) parsed.Projection = p;
    }

    private static void ParsePrevoyanceExitSheet(List<List<string>> rows, ExcelParsedData parsed)
    {
        var prev = new PrevoyanceExitSimulation();
        bool any = false;

        for (int i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.Count < 2) continue;
            var key = NormalizeKey(r[0]);
            var val = r[1].Trim();
            if (string.IsNullOrWhiteSpace(key)) continue;

            if (key.Contains("avoir") || key.Contains("lpp")) { prev.LppTotalCapital = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("part retiree")) { prev.CapitalWithdrawPercent = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("conversion")) { prev.ConversionRatePercent = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("avs") || key.Contains("1er pilier")) { prev.AvsMonthlyGross = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("autres revenus")) { prev.OtherAnnualIncome = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("besoin")) { prev.TargetMonthlyNetNeed = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("marie") || key.Contains("splitting")) { prev.IsMarried = NormalizeKey(val) is "oui" or "yes" or "true" or "1"; any = true; }
            else if (key.Contains("tranches")) { prev.CapitalWithdrawTranches = Math.Clamp((int)StatementScannerService.ParseFlexibleDecimal(val), 1, 3); any = true; }
            else if (key.Contains("rendement")) { prev.CapitalNetYieldPercent = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("horizon")) { prev.RetirementHorizonYears = Math.Clamp((int)StatementScannerService.ParseFlexibleDecimal(val), 5, 45); any = true; }
            else if (key.Contains("fortune")) { prev.ExistingTaxableWealth = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("centime")) { prev.GenevaCommunalCentimes = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
        }

        if (any) parsed.PrevoyanceExit = prev;
    }

    private static void ParseSciExitSheet(List<List<string>> rows, ExcelParsedData parsed)
    {
        var sci = new SciExitSimulation();
        bool any = false;

        static bool ParseYes(string v)
        {
            var n = NormalizeKey(v);
            return n is "oui" or "yes" or "true" or "1";
        }

        for (int i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.Count < 2) continue;
            var key = NormalizeKey(r[0]);
            var val = r[1].Trim();
            if (string.IsNullOrWhiteSpace(key)) continue;

            if (key == "nom") { sci.Name = val; any = true; }
            else if (key.Contains("prix d'achat") || key.Contains("prix d achat")) { sci.PurchasePrice = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("travaux") || key.Contains("acquisition")) { sci.AcquisitionAndWorks = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("amortiss")) { sci.AccumulatedDepreciation = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("revente")) { sci.SalePrice = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("cession")) { sci.SellingCosts = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("emprunt") || key.Contains("pret")) { sci.RemainingBankLoan = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("tresorerie")) { sci.ExistingSciCash = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("deficit")) { sci.TaxLossCarryForward = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("capital social")) { sci.ShareCapital = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("cca") && key.Contains("france")) { sci.ShareholderFrCca = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("cca") && key.Contains("suisse")) { sci.ShareholderChCca = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("part associe")) { sci.ShareholderFrPercent = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("eligible")) { sci.EligibleReducedIsRate = ParseYes(val); any = true; }
            else if (key.Contains("seuil")) { sci.ReducedIsThreshold = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("taux reduit")) { sci.ReducedIsRate = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("taux normal")) { sci.NormalIsRate = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("dissolution")) { sci.DissolutionCosts = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("partage")) { sci.PartitionTaxRate = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("pfu") || key.Contains("impot associe fr")) { sci.FrDividendTaxRate = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("retenue")) { sci.FrWithholdingRateForCh = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("marginal")) { sci.ChMarginalTaxRate = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("participation")) { sci.ChQualifiedParticipation = ParseYes(val); any = true; }
            else if (key.Contains("quote-part") || key.Contains("quote part")) { sci.ChTaxableDividendPercent = StatementScannerService.ParseFlexibleDecimal(val); any = true; }
            else if (key.Contains("credit")) { sci.ChApplyTaxCredit = ParseYes(val); any = true; }
        }

        if (any) parsed.SciExit = sci;
    }

    private static void ParseAccountTypesSheet(List<List<string>> rows, List<string> headers, ExcelParsedData parsed)
    {
        int colName = FindHeader(headers, "nom", "type", "name", "libelle");
        int colNature = FindHeader(headers, "nature", "dette", "debt", "passif");
        int colClass = FindHeader(headers, "classe", "class", "actif");
        int colColor = FindHeader(headers, "couleur", "color");
        if (colName < 0) return;

        for (int i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            var name = Cell(r, colName);
            if (string.IsNullOrWhiteSpace(name)) continue;
            var nat = NormalizeKey(Cell(r, colNature));
            var isDebt = nat.Contains("dette") || nat.Contains("passif") || nat.Contains("debt") || nat == "oui" || nat == "true";
            var assetClass = ParseAssetClass(Cell(r, colClass));
            parsed.AccountTypes.Add(new ExcelParsedData.AccountTypeRow(
                name, isDebt, assetClass, Cell(r, colColor)));
        }
    }

    private static void ParseInstitutionsSheet(List<List<string>> rows, List<string> headers, ExcelParsedData parsed)
    {
        int colName = FindHeader(headers, "etablissement", "banque", "institution", "nom");
        int colCountry = FindHeader(headers, "pays", "country");
        int colColor = FindHeader(headers, "couleur", "color");
        int colNotes = FindHeader(headers, "note", "comment");
        if (colName < 0) return;

        for (int i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            var name = Cell(r, colName);
            if (string.IsNullOrWhiteSpace(name)) continue;
            parsed.Institutions.Add(new ExcelParsedData.InstitutionRow(
                name, Cell(r, colCountry), Cell(r, colColor), Cell(r, colNotes)));
        }
    }

    private static void ParseRatesSheet(List<List<string>> rows, List<string> headers, ExcelParsedData parsed)
    {
        int colCurr = FindHeader(headers, "devise", "currency", "ccy");
        int colRate = FindHeader(headers, "taux", "rate", "chf");
        int colManual = FindHeader(headers, "manuel", "manual");
        if (colCurr < 0 || colRate < 0) return;

        for (int i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            var curr = Cell(r, colCurr);
            var rate = StatementScannerService.ParseFlexibleDecimal(Cell(r, colRate));
            if (string.IsNullOrWhiteSpace(curr) || rate <= 0m) continue;
            var manualStr = Cell(r, colManual).ToLowerInvariant();
            var isManual = manualStr is "oui" or "yes" or "true" or "1";
            parsed.ExchangeRates.Add(new ExchangeRate
            {
                Currency = CurrencyService.Normalize(curr),
                RateToChf = rate,
                IsManual = isManual,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }
    }

    private static void ParseSnapshotsSheet(
        List<List<string>> rows, List<string> headers, ExcelParsedData parsed, List<string> warnings)
    {
        int colInst = FindHeader(headers, "etablissement", "banque", "institution", "courtier", "broker");
        int colCountry = FindHeader(headers, "pays", "country");
        int colAcc = FindHeader(headers, "compte", "account", "portefeuille");
        int colType = FindHeader(headers, "type");
        int colNum = FindHeader(headers, "iban", "numero", "number");
        int colCurr = FindHeader(headers, "devise", "currency", "ccy", "monnaie");
        int colDate = FindHeader(headers, "date");
        int colCash = FindHeader(headers, "solde", "liquidit", "balance", "cash", "montant", "valeur");
        int colIn = FindHeader(headers, "entree", "apport", "depot", "inflow", "credit");
        int colOut = FindHeader(headers, "sortie", "retrait", "outflow", "debit");
        int colNet = FindHeader(headers, "flux", "netflow", "cashflow");
        int colNotes = FindHeader(headers, "note", "comment", "remarque");
        int colDebtCat = FindHeader(headers, "categorie", "hypotheque");
        int colRate = FindHeader(headers, "taux", "interest");
        int colMat = FindHeader(headers, "echeance", "maturity");
        int colMonthly = FindHeader(headers, "mensualit", "amortiss", "monthly");

        if (colInst < 0 && colAcc < 0) return;

        for (int i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            var inst = Cell(r, colInst);
            var acc = Cell(r, colAcc);
            if (string.IsNullOrWhiteSpace(inst) && string.IsNullOrWhiteSpace(acc)) continue;

            var dateRaw = Cell(r, colDate);
            var parsedDate = ParseExcelDate(dateRaw);
            if (!parsedDate.HasValue)
            {
                if (!string.IsNullOrWhiteSpace(dateRaw))
                    warnings.Add($"Ligne {i + 1} : date « {dateRaw} » non reconnue, remplacée par la date du jour.");
                parsedDate = DateOnly.FromDateTime(DateTime.Today);
            }

            var inflows = StatementScannerService.ParseFlexibleDecimal(Cell(r, colIn));
            var outflows = StatementScannerService.ParseFlexibleDecimal(Cell(r, colOut));
            decimal? explicitNet = colNet >= 0 && !string.IsNullOrWhiteSpace(Cell(r, colNet))
                ? StatementScannerService.ParseFlexibleDecimal(Cell(r, colNet))
                : null;

            var rawType = Cell(r, colType);
            parsed.Snapshots.Add(new ExcelParsedData.SnapshotRow(
                InstitutionName: string.IsNullOrWhiteSpace(inst) ? "Autre établissement" : inst,
                Country: Cell(r, colCountry),
                AccountName: string.IsNullOrWhiteSpace(acc) ? "Compte principal" : acc,
                AccountType: ParseAccountType(rawType),
                AccountTypeName: rawType,
                AccountNumber: Cell(r, colNum),
                Currency: CurrencyService.Normalize(Cell(r, colCurr)),
                Date: parsedDate.Value,
                CashBalance: StatementScannerService.ParseFlexibleDecimal(Cell(r, colCash)),
                Inflows: inflows,
                Outflows: outflows,
                ExplicitNetFlow: explicitNet,
                Notes: Cell(r, colNotes),
                DebtCategory: Cell(r, colDebtCat),
                InterestRate: colRate >= 0 && !string.IsNullOrWhiteSpace(Cell(r, colRate))
                    ? StatementScannerService.ParseFlexibleDecimal(Cell(r, colRate)) : null,
                MaturityDate: colMat >= 0 ? ParseExcelDate(Cell(r, colMat)) : null,
                MonthlyPayment: colMonthly >= 0 && !string.IsNullOrWhiteSpace(Cell(r, colMonthly))
                    ? StatementScannerService.ParseFlexibleDecimal(Cell(r, colMonthly)) : null
            ));
        }
    }

    private static void ParsePositionsSheet(List<List<string>> rows, List<string> headers, ExcelParsedData parsed)
    {
        int colInst = FindHeader(headers, "etablissement", "banque", "institution");
        int colAcc = FindHeader(headers, "compte", "account");
        int colDate = FindHeader(headers, "date");
        int colSym = FindHeader(headers, "symbole", "symbol", "ticker");
        int colIsin = FindHeader(headers, "isin");
        int colName = FindHeader(headers, "nom", "titre", "name", "libelle", "description");
        int colClass = FindHeader(headers, "classe", "class", "categorie", "asset");
        int colQty = FindHeader(headers, "quantit", "qty", "nombre");
        int colPrice = FindHeader(headers, "cours", "prix", "price", "nav");
        int colCurr = FindHeader(headers, "devise", "currency", "ccy");
        int colVal = FindHeader(headers, "valeur", "value", "montant", "market");

        for (int i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            var name = Cell(r, colName);
            var sym = Cell(r, colSym);
            var isin = Cell(r, colIsin);
            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(sym) && string.IsNullOrWhiteSpace(isin))
                continue;

            var date = ParseExcelDate(Cell(r, colDate)) ?? DateOnly.FromDateTime(DateTime.Today);
            decimal? mktVal = colVal >= 0 && !string.IsNullOrWhiteSpace(Cell(r, colVal))
                ? StatementScannerService.ParseFlexibleDecimal(Cell(r, colVal))
                : null;

            parsed.Positions.Add(new ExcelParsedData.PositionRow(
                InstitutionName: Cell(r, colInst),
                AccountName: Cell(r, colAcc),
                Date: date,
                Symbol: sym,
                Isin: isin,
                Name: name,
                AssetClass: ParseAssetClass(Cell(r, colClass)),
                Quantity: StatementScannerService.ParseFlexibleDecimal(Cell(r, colQty)),
                UnitPrice: StatementScannerService.ParseFlexibleDecimal(Cell(r, colPrice)),
                Currency: CurrencyService.Normalize(Cell(r, colCurr)),
                MarketValue: mktVal
            ));
        }
    }

    // ==================== Minimal Standards-Compliant OpenXML (.xlsx) Writer ====================

    private static byte[] BuildXlsxArchive(List<(string Name, List<List<object?>> Rows)> sheets)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            // [Content_Types].xml
            var ctDoc = new XDocument(
                new XElement(CtNs + "Types",
                    new XElement(CtNs + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
                    new XElement(CtNs + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
                    new XElement(CtNs + "Override", new XAttribute("PartName", "/xl/workbook.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")),
                    new XElement(CtNs + "Override", new XAttribute("PartName", "/xl/styles.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml")),
                    sheets.Select((_, idx) =>
                        new XElement(CtNs + "Override",
                            new XAttribute("PartName", $"/xl/worksheets/sheet{idx + 1}.xml"),
                            new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")))
                ));
            WriteXmlEntry(zip, "[Content_Types].xml", ctDoc);

            // _rels/.rels
            var rootRels = new XDocument(
                new XElement(PkgRelNs + "Relationships",
                    new XElement(PkgRelNs + "Relationship",
                        new XAttribute("Id", "rId1"),
                        new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"),
                        new XAttribute("Target", "xl/workbook.xml"))));
            WriteXmlEntry(zip, "_rels/.rels", rootRels);

            // xl/workbook.xml
            var wbDoc = new XDocument(
                new XElement(MainNs + "workbook",
                    new XAttribute(XNamespace.Xmlns + "r", RelNs),
                    new XElement(MainNs + "sheets",
                        sheets.Select((s, idx) =>
                            new XElement(MainNs + "sheet",
                                new XAttribute("name", s.Name),
                                new XAttribute("sheetId", idx + 1),
                                new XAttribute(RelNs + "id", $"rId{idx + 1}"))))));
            WriteXmlEntry(zip, "xl/workbook.xml", wbDoc);

            // xl/_rels/workbook.xml.rels
            var wbRels = new XDocument(
                new XElement(PkgRelNs + "Relationships",
                    sheets.Select((_, idx) =>
                        new XElement(PkgRelNs + "Relationship",
                            new XAttribute("Id", $"rId{idx + 1}"),
                            new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                            new XAttribute("Target", $"worksheets/sheet{idx + 1}.xml"))),
                    new XElement(PkgRelNs + "Relationship",
                        new XAttribute("Id", $"rId{sheets.Count + 1}"),
                        new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles"),
                        new XAttribute("Target", "styles.xml"))));
            WriteXmlEntry(zip, "xl/_rels/workbook.xml.rels", wbRels);

            // xl/styles.xml (style 0 = normal, style 1 = bold header with soft blue fill)
            var stylesDoc = new XDocument(
                new XElement(MainNs + "styleSheet",
                    new XElement(MainNs + "fonts", new XAttribute("count", 2),
                        new XElement(MainNs + "font",
                            new XElement(MainNs + "sz", new XAttribute("val", 11)),
                            new XElement(MainNs + "name", new XAttribute("val", "Calibri"))),
                        new XElement(MainNs + "font",
                            new XElement(MainNs + "b"),
                            new XElement(MainNs + "color", new XAttribute("rgb", "FFFFFFFF")),
                            new XElement(MainNs + "sz", new XAttribute("val", 11)),
                            new XElement(MainNs + "name", new XAttribute("val", "Calibri")))),
                    new XElement(MainNs + "fills", new XAttribute("count", 3),
                        new XElement(MainNs + "fill", new XElement(MainNs + "patternFill", new XAttribute("patternType", "none"))),
                        new XElement(MainNs + "fill", new XElement(MainNs + "patternFill", new XAttribute("patternType", "gray125"))),
                        new XElement(MainNs + "fill",
                            new XElement(MainNs + "patternFill", new XAttribute("patternType", "solid"),
                                new XElement(MainNs + "fgColor", new XAttribute("rgb", "FF0055B3"))))),
                    new XElement(MainNs + "borders", new XAttribute("count", 1),
                        new XElement(MainNs + "border",
                            new XElement(MainNs + "left"), new XElement(MainNs + "right"),
                            new XElement(MainNs + "top"), new XElement(MainNs + "bottom"),
                            new XElement(MainNs + "diagonal"))),
                    new XElement(MainNs + "cellStyleXfs", new XAttribute("count", 1),
                        new XElement(MainNs + "xf", new XAttribute("numFmtId", 0), new XAttribute("fontId", 0), new XAttribute("fillId", 0), new XAttribute("borderId", 0))),
                    new XElement(MainNs + "cellXfs", new XAttribute("count", 2),
                        new XElement(MainNs + "xf", new XAttribute("numFmtId", 0), new XAttribute("fontId", 0), new XAttribute("fillId", 0), new XAttribute("borderId", 0), new XAttribute("xfId", 0)),
                        new XElement(MainNs + "xf", new XAttribute("numFmtId", 0), new XAttribute("fontId", 1), new XAttribute("fillId", 2), new XAttribute("borderId", 0), new XAttribute("xfId", 0), new XAttribute("applyFont", 1), new XAttribute("applyFill", 1)))
                ));
            WriteXmlEntry(zip, "xl/styles.xml", stylesDoc);

            // Worksheets
            for (int sIdx = 0; sIdx < sheets.Count; sIdx++)
            {
                var rows = sheets[sIdx].Rows;
                var sheetData = new XElement(MainNs + "sheetData");

                for (int rIdx = 0; rIdx < rows.Count; rIdx++)
                {
                    var rowEl = new XElement(MainNs + "row", new XAttribute("r", rIdx + 1));
                    var row = rows[rIdx];
                    for (int cIdx = 0; cIdx < row.Count; cIdx++)
                    {
                        var val = row[cIdx];
                        var cellRef = $"{ColumnLetter(cIdx)}{rIdx + 1}";
                        var cellEl = new XElement(MainNs + "c", new XAttribute("r", cellRef));
                        if (rIdx == 0) cellEl.Add(new XAttribute("s", 1));

                        if (val is decimal d)
                        {
                            cellEl.Add(new XElement(MainNs + "v", d.ToString(CultureInfo.InvariantCulture)));
                        }
                        else if (val is int n)
                        {
                            cellEl.Add(new XElement(MainNs + "v", n.ToString(CultureInfo.InvariantCulture)));
                        }
                        else
                        {
                            var str = val?.ToString() ?? string.Empty;
                            cellEl.Add(new XAttribute("t", "inlineStr"));
                            cellEl.Add(new XElement(MainNs + "is", new XElement(MainNs + "t", str)));
                        }
                        rowEl.Add(cellEl);
                    }
                    sheetData.Add(rowEl);
                }

                var wsDoc = new XDocument(new XElement(MainNs + "worksheet", sheetData));
                WriteXmlEntry(zip, $"xl/worksheets/sheet{sIdx + 1}.xml", wsDoc);
            }
        }

        return ms.ToArray();
    }

    private static void WriteXmlEntry(ZipArchive zip, string path, XDocument doc)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        doc.Save(writer);
    }

    // ==================== OpenXML (.xlsx) Reader ====================

    private static ZipArchiveEntry? FindZipEntry(ZipArchive zip, string path)
    {
        var clean = path.TrimStart('/');
        return zip.GetEntry(clean)
               ?? zip.Entries.FirstOrDefault(e => e.FullName.Equals(clean, StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> ReadSharedStrings(ZipArchive zip)
    {
        var result = new List<string>();
        var entry = FindZipEntry(zip, "xl/sharedStrings.xml");
        if (entry is null) return result;

        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        foreach (var si in doc.Descendants().Where(e => e.Name.LocalName == "si"))
        {
            var text = string.Concat(si.Descendants().Where(e => e.Name.LocalName == "t").Select(t => t.Value));
            result.Add(text);
        }
        return result;
    }

    private static List<(string Name, string EntryPath)> ReadWorkbookSheets(ZipArchive zip)
    {
        var list = new List<(string, string)>();
        var wbEntry = FindZipEntry(zip, "xl/workbook.xml");
        var relsEntry = FindZipEntry(zip, "xl/_rels/workbook.xml.rels");
        if (wbEntry is null || relsEntry is null) return list;

        var relMap = new Dictionary<string, string>();
        using (var rs = relsEntry.Open())
        {
            var relDoc = XDocument.Load(rs);
            foreach (var rel in relDoc.Descendants().Where(e => e.Name.LocalName == "Relationship"))
            {
                var id = rel.Attribute("Id")?.Value;
                var target = rel.Attribute("Target")?.Value;
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(target))
                {
                    var trimmed = target.TrimStart('/').Replace("./", "");
                    var normalized = trimmed.StartsWith("xl/", StringComparison.OrdinalIgnoreCase)
                        ? trimmed
                        : $"xl/{trimmed}";
                    relMap[id] = normalized;
                }
            }
        }

        using (var ws = wbEntry.Open())
        {
            var wbDoc = XDocument.Load(ws);
            foreach (var sheet in wbDoc.Descendants().Where(e => e.Name.LocalName == "sheet"))
            {
                var name = sheet.Attribute("name")?.Value ?? "Sheet";
                var rId = sheet.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value;
                if (rId is not null && relMap.TryGetValue(rId, out var path))
                    list.Add((name, path));
            }
        }

        return list;
    }

    private static List<List<string>> ReadSheetRows(ZipArchiveEntry entry, List<string> sharedStrings)
    {
        var rows = new List<List<string>>();
        using var stream = entry.Open();
        var doc = XDocument.Load(stream);

        foreach (var rowEl in doc.Descendants().Where(e => e.Name.LocalName == "row"))
        {
            var cells = new List<string>();
            foreach (var c in rowEl.Elements().Where(e => e.Name.LocalName == "c"))
            {
                var cellRef = c.Attribute("r")?.Value ?? "";
                var colIndex = ColumnIndexFromRef(cellRef, cells.Count);
                while (cells.Count <= colIndex) cells.Add(string.Empty);

                var type = c.Attribute("t")?.Value;
                string value;
                if (type == "inlineStr")
                {
                    value = string.Concat(c.Descendants().Where(e => e.Name.LocalName == "t").Select(t => t.Value));
                }
                else if (type == "s")
                {
                    var v = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value;
                    value = int.TryParse(v, out var idx) && idx >= 0 && idx < sharedStrings.Count
                        ? sharedStrings[idx]
                        : string.Empty;
                }
                else
                {
                    value = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? string.Empty;
                }

                cells[colIndex] = value.Trim();
            }

            if (cells.Any(x => !string.IsNullOrWhiteSpace(x)))
                rows.Add(cells);
        }

        return rows;
    }

    // ==================== Utilities ====================

    private static string ColumnLetter(int colIndex)
    {
        var sb = new StringBuilder();
        int n = colIndex + 1;
        while (n > 0)
        {
            n--;
            sb.Insert(0, (char)('A' + (n % 26)));
            n /= 26;
        }
        return sb.ToString();
    }

    private static int ColumnIndexFromRef(string cellRef, int fallback)
    {
        if (string.IsNullOrWhiteSpace(cellRef)) return fallback;
        int col = 0;
        bool hasLetter = false;
        foreach (var ch in cellRef)
        {
            if (ch is >= 'A' and <= 'Z') { col = col * 26 + (ch - 'A' + 1); hasLetter = true; }
            else if (ch is >= 'a' and <= 'z') { col = col * 26 + (ch - 'a' + 1); hasLetter = true; }
            else break;
        }
        return hasLetter ? col - 1 : fallback;
    }

    private static string NormalizeKey(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        var norm = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var ch in norm)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(ch == '\u2019' ? '\'' : char.ToLowerInvariant(ch));
        }
        return sb.ToString().Trim();
    }

    private static int FindHeader(List<string> headers, params string[] keywords)
    {
        for (int i = 0; i < headers.Count; i++)
        {
            foreach (var kw in keywords)
                if (headers[i].Contains(kw, StringComparison.OrdinalIgnoreCase))
                    return i;
        }
        return -1;
    }

    private static string Cell(List<string> row, int index)
        => index >= 0 && index < row.Count ? row[index].Trim() : string.Empty;

    private static DateOnly? ParseExcelDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        // Excel serial date (days since 1899-12-30)
        if (double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var serial) && serial is > 20000 and < 80000)
        {
            var dt = new DateTime(1899, 12, 30).AddDays(Math.Floor(serial));
            return DateOnly.FromDateTime(dt);
        }

        string[] formats = ["yyyy-MM-dd", "dd.MM.yyyy", "dd/MM/yyyy", "dd-MM-yyyy", "yyyy/MM/dd", "MM/dd/yyyy"];
        if (DateOnly.TryParseExact(raw.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            return exact;

        if (DateOnly.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var generic))
            return generic;

        return null;
    }

    private static AccountType ParseAccountType(string raw)
    {
        var n = NormalizeKey(raw);
        if (n.Contains("titre") || n.Contains("broker") || n.Contains("portefeuille")) return AccountType.Brokerage;
        if (n.Contains("epargne") || n.Contains("saving")) return AccountType.Savings;
        if (n.Contains("3a") || n.Contains("pilier") || n.Contains("pillar") || n.Contains("prevoyance")) return AccountType.Pillar3a;
        if (n.Contains("crypto")) return AccountType.Crypto;
        if (n.Contains("immob") || n.Contains("estate")) return AccountType.RealEstate;
        if (n.Contains("dette") || n.Contains("hypo") || n.Contains("debt")) return AccountType.Debt;
        return AccountType.BankCash;
    }

    private static AssetClass ParseAssetClass(string raw)
    {
        var n = NormalizeKey(raw);
        if (n.Contains("etf") || n.Contains("tracker")) return AssetClass.Etf;
        if (n.Contains("oblig") || n.Contains("bond")) return AssetClass.Bond;
        if (n.Contains("fond") || n.Contains("fund")) return AssetClass.Fund;
        if (n.Contains("cash") || n.Contains("liquid")) return AssetClass.Cash;
        if (n.Contains("matier") || n.Contains("commod") || n.Contains("gold")) return AssetClass.Commodity;
        if (n.Contains("crypto")) return AssetClass.Crypto;
        if (n.Contains("immob") || n.Contains("estate")) return AssetClass.RealEstate;
        if (n.Contains("action") || n.Contains("equity") || n.Contains("stock")) return AssetClass.Equity;
        return AssetClass.Other;
    }
}
