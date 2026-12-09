using System.Text.Json;
using Microsoft.JSInterop;
using Patrimoine.Models;

namespace Patrimoine.Services;

public class VaultStateService
{
    private readonly IJSRuntime _js;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public PatrimoineVault Vault { get; private set; } = new();
    public bool IsLoaded { get; private set; }
    public int VaultRevision { get; private set; }
    public bool IsPrivacyMode => DisplayLabels.IsPrivacyMode;
    public event Action? OnChange;

    public void TogglePrivacyMode()
    {
        DisplayLabels.IsPrivacyMode = !DisplayLabels.IsPrivacyMode;
        NotifyStateChanged();
    }

    public VaultStateService(IJSRuntime js)
    {
        _js = js;
    }

    public async Task EnsureLoadedAsync()
    {
        if (IsLoaded) return;

        try
        {
            var json = await _js.InvokeAsync<string?>("patrimoineInterop.loadVaultJson");
            if (!string.IsNullOrWhiteSpace(json))
            {
                var loaded = JsonSerializer.Deserialize<PatrimoineVault>(json, JsonOptions);
                if (loaded is not null)
                {
                    Vault = loaded;
                    if (Vault.ExchangeRates.Count == 0)
                        Vault.ExchangeRates = PatrimoineVault.DefaultExchangeRates();
                    if (Vault.AccountTypes.Count == 0)
                        Vault.AccountTypes = PatrimoineVault.DefaultAccountTypes();
                    Vault.SciExit ??= new SciExitSimulation();
                    Vault.PrevoyanceExit ??= new PrevoyanceExitSimulation();
                    Vault.Projection ??= new WealthProjectionSimulation();
                    Vault.Inheritance ??= new InheritanceSimulation();
                    Vault.ReportConfig ??= new PdfReportConfig();
                    Vault.GenevaTax ??= new GenevaTaxSimulation();
                    Vault.Settings.InstrumentPriceSources ??= new(StringComparer.OrdinalIgnoreCase);
                    Vault.Settings.InstrumentTickers ??= new(StringComparer.OrdinalIgnoreCase);
                    if (Vault.Settings.AiModel == "gemini-2.5-flash")
                        Vault.Settings.AiModel = "gemini-3.5-flash-lite";
                }
            }
            else
            {
                // First launch: load rich demo data so user immediately sees charts & workflow
                Vault = DemoDataService.CreateDemoVault();
                await PersistAsync();
            }
        }
        catch
        {
            Vault = DemoDataService.CreateDemoVault();
        }

        IsLoaded = true;
        await ApplyThemeAsync();
        NotifyStateChanged();
    }

    public async Task PersistAsync()
    {
        Vault.UpdatedAt = DateTimeOffset.UtcNow;
        var json = JsonSerializer.Serialize(Vault, JsonOptions);
        await _js.InvokeVoidAsync("patrimoineInterop.saveVaultJson", json);
        NotifyStateChanged();
    }

    public async Task ApplyThemeAsync()
    {
        try
        {
            await _js.InvokeVoidAsync("patrimoineInterop.applyTheme", Vault.Settings.Theme);
        }
        catch { /* ignore during pre-init */ }
    }

    // --- Institutions ---
    public async Task SaveInstitutionAsync(Institution institution)
    {
        var idx = Vault.Institutions.FindIndex(i => i.Id == institution.Id);
        if (idx >= 0) Vault.Institutions[idx] = institution;
        else Vault.Institutions.Add(institution);
        await PersistAsync();
    }

    public async Task DeleteInstitutionAsync(string institutionId)
    {
        var accountIds = Vault.Accounts.Where(a => a.InstitutionId == institutionId).Select(a => a.Id).ToHashSet();
        Vault.Snapshots.RemoveAll(s => accountIds.Contains(s.AccountId));
        Vault.Accounts.RemoveAll(a => a.InstitutionId == institutionId);
        Vault.Institutions.RemoveAll(i => i.Id == institutionId);
        await PersistAsync();
    }

    public async Task MoveInstitutionAsync(string institutionId, int delta)
    {
        var idx = Vault.Institutions.FindIndex(i => i.Id == institutionId);
        if (idx < 0) return;
        var targetIdx = idx + delta;
        if (targetIdx < 0 || targetIdx >= Vault.Institutions.Count) return;

        var item = Vault.Institutions[idx];
        Vault.Institutions.RemoveAt(idx);
        Vault.Institutions.Insert(targetIdx, item);
        await PersistAsync();
    }

    // --- Accounts ---
    public async Task SaveAccountAsync(Account account)
    {
        var idx = Vault.Accounts.FindIndex(a => a.Id == account.Id);
        if (idx >= 0) Vault.Accounts[idx] = account;
        else Vault.Accounts.Add(account);
        await PersistAsync();
    }

    public async Task DeleteAccountAsync(string accountId)
    {
        Vault.Snapshots.RemoveAll(s => s.AccountId == accountId);
        Vault.Accounts.RemoveAll(a => a.Id == accountId);
        await PersistAsync();
    }

    // --- Snapshots ---
    public async Task SaveSnapshotAsync(StatementSnapshot snapshot)
    {
        var idx = Vault.Snapshots.FindIndex(s => s.Id == snapshot.Id);
        if (idx >= 0) Vault.Snapshots[idx] = snapshot;
        else Vault.Snapshots.Add(snapshot);
        await PersistAsync();
    }

    public async Task DeleteSnapshotAsync(string snapshotId)
    {
        Vault.Snapshots.RemoveAll(s => s.Id == snapshotId);
        await PersistAsync();
    }

    // --- Account Types ---
    public async Task SaveAccountTypeAsync(AccountTypeDefinition def)
    {
        var idx = Vault.AccountTypes.FindIndex(t => t.Id == def.Id);
        if (idx >= 0) Vault.AccountTypes[idx] = def;
        else Vault.AccountTypes.Add(def);
        await PersistAsync();
    }

    public async Task DeleteAccountTypeAsync(string typeId)
    {
        if (Vault.AccountTypes.Count <= 1) return;
        var toDelete = Vault.AccountTypes.FirstOrDefault(t => t.Id == typeId);
        if (toDelete is null) return;

        var fallback = Vault.AccountTypes.FirstOrDefault(t => t.Id != typeId && t.IsDebt == toDelete.IsDebt)
                       ?? Vault.AccountTypes.First(t => t.Id != typeId);

        foreach (var acc in Vault.Accounts.Where(a => a.EffectiveTypeId == typeId))
        {
            acc.TypeId = fallback.Id;
            if (Enum.TryParse<AccountType>(fallback.Id, out var parsedEnum))
                acc.Type = parsedEnum;
            else
                acc.Type = fallback.IsDebt ? AccountType.Debt : AccountType.BankCash;
        }

        Vault.AccountTypes.RemoveAll(t => t.Id == typeId);
        await PersistAsync();
    }

    // --- Exchange Rates & Settings ---
    public async Task UpdateExchangeRatesAsync(List<ExchangeRate> rates)
    {
        Vault.ExchangeRates = rates;
        await PersistAsync();
    }

    public async Task SaveSettingsAsync(AppSettings settings)
    {
        Vault.Settings = settings;
        await ApplyThemeAsync();
        await PersistAsync();
    }

    // --- Demo & Reset ---
    public async Task LoadDemoDataAsync()
    {
        var currentKey = Vault.Settings.AiApiKey;
        var currentProvider = Vault.Settings.AiProvider;
        var currentTheme = Vault.Settings.Theme;

        Vault = DemoDataService.CreateDemoVault();
        Vault.Settings.AiApiKey = currentKey;
        Vault.Settings.AiProvider = currentProvider;
        Vault.Settings.Theme = currentTheme;
        VaultRevision++;
        await PersistAsync();
    }

    public async Task ClearAllDataAsync()
    {
        var settings = Vault.Settings;
        var rates = Vault.ExchangeRates;
        var types = Vault.AccountTypes;
        Vault = new PatrimoineVault
        {
            Settings = settings,
            ExchangeRates = rates,
            AccountTypes = types.Count > 0 ? types : PatrimoineVault.DefaultAccountTypes()
        };
        VaultRevision++;
        await PersistAsync();
    }

    // --- 1-Click Encrypted iCloud Drive Backup / Restore Shortcut (passphrase stored locally per device only) ---
    public async Task<string> GetQuickBackupPassphraseAsync()
    {
        try
        {
            return await _js.InvokeAsync<string>("patrimoineInterop.getQuickBackupPassphrase") ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public async Task SetQuickBackupPassphraseAsync(string? passphrase)
    {
        await _js.InvokeAsync<bool>("patrimoineInterop.setQuickBackupPassphrase", (passphrase ?? string.Empty).Trim());
    }

    private sealed class QuickImportJsResult
    {
        public string Status { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
    }

    private sealed class PickFolderJsResult
    {
        public string Status { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    public async Task<(bool Success, string Message)> PickQuickBackupFolderAsync()
    {
        var res = await _js.InvokeAsync<PickFolderJsResult>("patrimoineInterop.pickQuickBackupFolder");
        return res.Status switch
        {
            "ok" => (true, $"Dossier iCloud mémorisé : « {res.Name} ». Les exports/imports 1-clic liront et écriront directement dedans."),
            "cancelled" => (false, "Sélection du dossier annulée."),
            "unsupported" => (false, "Votre navigateur (ex. Safari/iOS) utilise le sélecteur Fichiers / Partager natif pour iCloud Drive."),
            _ => (false, $"Impossible de mémoriser le dossier : {res.Name}")
        };
    }

    public async Task<(bool Success, string Message)> QuickExportToICloudAsync()
    {
        try
        {
            var passphrase = await GetQuickBackupPassphraseAsync();
            if (string.IsNullOrWhiteSpace(passphrase))
                return (false, "Aucune passphrase locale mémorisée sur cet appareil. Configurez-la une fois dans Réglages & Sync.");

            var plainJson = JsonSerializer.Serialize(Vault, JsonOptions);
            var encrypted = await _js.InvokeAsync<string>("patrimoineInterop.encryptVault", plainJson, passphrase);
            var fileName = $"PatBac_{DateTime.Now:yyyyMMddHHmmss}.bin";
            var res = await _js.InvokeAsync<string>("patrimoineInterop.quickExportToICloud", fileName, encrypted);

            if (res == "cancelled")
                return (false, "Export 1-clic annulé.");

            Vault.Settings.LastSyncAt = DateTimeOffset.UtcNow;
            Vault.Settings.LastSyncFileName = fileName;
            await PersistAsync();

            if (res.StartsWith("folder:", StringComparison.Ordinal))
            {
                var folder = res["folder:".Length..];
                return (true, $"Export chiffré 1-clic enregistré dans « {folder} » : {fileName}");
            }
            if (res == "shared")
                return (true, $"Export chiffré {fileName} partagé vers iCloud Drive.");
            return (true, $"Export chiffré téléchargé : {fileName}");
        }
        catch (Exception ex)
        {
            return (false, $"Erreur export 1-clic : {ex.Message}");
        }
    }

    public async Task<(bool Success, string Message)> QuickImportFromICloudAsync()
    {
        try
        {
            // Call file/folder picker FIRST (before any other await) so Safari/Edge preserve the user gesture
            var res = await _js.InvokeAsync<QuickImportJsResult>("patrimoineInterop.quickImportFromICloud");
            if (res.Status == "cancelled")
                return (false, "Import 1-clic annulé.");
            if (res.Status != "ok" || string.IsNullOrWhiteSpace(res.Content))
                return (false, "Aucun fichier coffre .bin valide sélectionné.");

            var passphrase = await GetQuickBackupPassphraseAsync();
            if (string.IsNullOrWhiteSpace(passphrase))
                return (false, "Aucune passphrase locale mémorisée sur cet appareil. Configurez-la une fois dans Réglages & Sync.");

            var parsed = await DecryptVaultPreviewAsync(res.Content, passphrase);
            await ImportVaultAsync(parsed, keepCurrentApiKey: true);

            var where = res.Source.StartsWith("folder:", StringComparison.Ordinal)
                ? $"depuis « {res.Source["folder:".Length..]} »"
                : "depuis le fichier sélectionné";

            return (true, $"Import chiffré 1-clic réussi ({res.FileName} {where}) : {parsed.Institutions.Count} établissements, {parsed.Accounts.Count} comptes, {parsed.Snapshots.Count} relevés.");
        }
        catch (Exception ex)
        {
            return (false, $"Erreur import 1-clic : {ex.Message}");
        }
    }

    // --- Encrypted iCloud Drive Vault Export / Import ---
    public async Task<string> ExportEncryptedVaultAsync(string password, bool includeApiKey, bool preferShareSheet)
    {
        var clone = JsonSerializer.Deserialize<PatrimoineVault>(
            JsonSerializer.Serialize(Vault, JsonOptions), JsonOptions) ?? new PatrimoineVault();

        if (!includeApiKey)
            clone.Settings.AiApiKey = string.Empty;

        var plainJson = JsonSerializer.Serialize(clone, JsonOptions);
        var encrypted = await _js.InvokeAsync<string>("patrimoineInterop.encryptVault", plainJson, password);

        var fileName = $"PAT{DateTime.Now:ddMMyyyyHHmmss}.bin";
        var result = await _js.InvokeAsync<string>(
            "patrimoineInterop.saveFileToDevice", fileName, encrypted, preferShareSheet);

        if (result != "cancelled")
        {
            Vault.Settings.LastSyncAt = DateTimeOffset.UtcNow;
            Vault.Settings.LastSyncFileName = fileName;
            await PersistAsync();
        }
        return result;
    }

    public async Task<PatrimoineVault> DecryptVaultPreviewAsync(string envelopeJson, string password)
    {
        var plainJson = await _js.InvokeAsync<string>("patrimoineInterop.decryptVault", envelopeJson, password);
        var parsed = JsonSerializer.Deserialize<PatrimoineVault>(plainJson, JsonOptions)
                     ?? throw new InvalidOperationException("Le fichier coffre est vide ou invalide.");
        return parsed;
    }

    public async Task ImportVaultAsync(PatrimoineVault imported, bool keepCurrentApiKey = true)
    {
        if (keepCurrentApiKey && string.IsNullOrWhiteSpace(imported.Settings.AiApiKey))
        {
            imported.Settings.AiApiKey = Vault.Settings.AiApiKey;
            imported.Settings.AiProvider = Vault.Settings.AiProvider;
            imported.Settings.AiModel = Vault.Settings.AiModel;
        }
        if (keepCurrentApiKey && string.IsNullOrWhiteSpace(imported.Settings.FinnhubApiKey))
        {
            imported.Settings.FinnhubApiKey = Vault.Settings.FinnhubApiKey;
        }
        if (keepCurrentApiKey && string.IsNullOrWhiteSpace(imported.Settings.TwelveDataApiKey))
        {
            imported.Settings.TwelveDataApiKey = Vault.Settings.TwelveDataApiKey;
        }
        if (keepCurrentApiKey && string.IsNullOrWhiteSpace(imported.Settings.EodhdApiKey))
        {
            imported.Settings.EodhdApiKey = Vault.Settings.EodhdApiKey;
        }
        if (keepCurrentApiKey && string.IsNullOrWhiteSpace(imported.Settings.YahooProxyUrl))
        {
            imported.Settings.YahooProxyUrl = Vault.Settings.YahooProxyUrl;
        }
        imported.Settings.InstrumentPriceSources ??= new(StringComparer.OrdinalIgnoreCase);
        imported.Settings.InstrumentTickers ??= new(StringComparer.OrdinalIgnoreCase);
        imported.Settings.LastSyncAt = DateTimeOffset.UtcNow;
        Vault = imported;
        if (Vault.ExchangeRates.Count == 0)
            Vault.ExchangeRates = PatrimoineVault.DefaultExchangeRates();
        if (Vault.AccountTypes.Count == 0)
            Vault.AccountTypes = PatrimoineVault.DefaultAccountTypes();
        Vault.SciExit ??= new SciExitSimulation();
        Vault.PrevoyanceExit ??= new PrevoyanceExitSimulation();
        Vault.Projection ??= new WealthProjectionSimulation();
        Vault.Inheritance ??= new InheritanceSimulation();
        Vault.ReportConfig ??= new PdfReportConfig();
        Vault.GenevaTax ??= new GenevaTaxSimulation();
        VaultRevision++;
        await ApplyThemeAsync();
        await PersistAsync();
    }

    private void NotifyStateChanged() => OnChange?.Invoke();
}
