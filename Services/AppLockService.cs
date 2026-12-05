using System.Text.Json;
using Microsoft.JSInterop;

namespace Patrimoine.Services;

public class DeviceLockConfig
{
    public bool IsEnabled { get; set; }
    public bool BiometricEnabled { get; set; }
    public string CredentialId { get; set; } = string.Empty;
    public string PinHash { get; set; } = string.Empty;
    public string PinSalt { get; set; } = string.Empty;
    /// <summary>
    /// Auto-lock delay in minutes when returning from background (0 = immediate, -1 = never).
    /// </summary>
    public int AutoLockMinutes { get; set; } = 1;
}

public class BiometricCapabilities
{
    public bool Available { get; set; }
    public string Label { get; set; } = "Face ID / Touch ID";
    public bool IsIOS { get; set; }
    public bool IsMac { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public class AppLockService : IDisposable
{
    private readonly IJSRuntime _js;
    private DotNetObjectReference<AppLockService>? _selfRef;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public DeviceLockConfig Config { get; private set; } = new();
    public BiometricCapabilities Capabilities { get; private set; } = new();
    public bool IsInitialized { get; private set; }
    public bool IsLocked { get; private set; }

    public event Action? OnLockStateChanged;

    public AppLockService(IJSRuntime js)
    {
        _js = js;
    }

    public async Task InitializeAsync()
    {
        if (IsInitialized) return;

        try
        {
            Capabilities = await _js.InvokeAsync<BiometricCapabilities>("patrimoineInterop.getBiometricCapabilities");
            var json = await _js.InvokeAsync<string?>("patrimoineInterop.loadLockConfigJson");
            if (!string.IsNullOrWhiteSpace(json))
            {
                var loaded = JsonSerializer.Deserialize<DeviceLockConfig>(json, JsonOptions);
                if (loaded is not null)
                    Config = loaded;
            }

            IsLocked = Config.IsEnabled;

            _selfRef = DotNetObjectReference.Create(this);
            await _js.InvokeVoidAsync("patrimoineInterop.registerAutoLockWatcher", _selfRef);
        }
        catch
        {
            IsLocked = false;
        }

        IsInitialized = true;
        Notify();
    }

    [JSInvokable]
    public Task OnAppResumedFromBackground(double elapsedMs)
    {
        if (!Config.IsEnabled || Config.AutoLockMinutes < 0)
            return Task.CompletedTask;

        var thresholdMs = Config.AutoLockMinutes * 60_000.0;
        if (elapsedMs >= thresholdMs)
        {
            LockNow();
        }
        return Task.CompletedTask;
    }

    public void LockNow()
    {
        if (!Config.IsEnabled) return;
        IsLocked = true;
        Notify();
    }

    public async Task<(bool Success, string Message)> EnablePinAndBiometricAsync(string pin, bool enableBiometric, int autoLockMinutes)
    {
        if (string.IsNullOrWhiteSpace(pin) || pin.Length < 4)
            return (false, "Veuillez définir un code PIN de secours d'au moins 4 chiffres.");

        var hashed = await _js.InvokeAsync<PinHashResult>("patrimoineInterop.hashPin", pin, null);

        string credId = Config.CredentialId;
        bool bioActive = false;

        if (enableBiometric)
        {
            try
            {
                credId = await _js.InvokeAsync<string>("patrimoineInterop.registerBiometricCredential");
                bioActive = !string.IsNullOrWhiteSpace(credId);
            }
            catch (Exception ex)
            {
                return (false, $"Échec de l'enregistrement {Capabilities.Label} : {ex.Message}");
            }
        }

        Config = new DeviceLockConfig
        {
            IsEnabled = true,
            BiometricEnabled = bioActive,
            CredentialId = bioActive ? credId : string.Empty,
            PinHash = hashed.Hash,
            PinSalt = hashed.Salt,
            AutoLockMinutes = autoLockMinutes
        };

        await SaveConfigAsync();
        IsLocked = false;
        Notify();

        var msg = bioActive
            ? $"Verrouillage activé ({Capabilities.Label} + code PIN de secours)."
            : "Verrouillage par code PIN activé sur cet appareil.";
        return (true, msg);
    }

    public async Task UpdateAutoLockMinutesAsync(int minutes)
    {
        Config.AutoLockMinutes = minutes;
        await SaveConfigAsync();
        Notify();
    }

    public async Task DisableLockAsync()
    {
        Config = new DeviceLockConfig();
        await _js.InvokeVoidAsync("patrimoineInterop.saveLockConfigJson", (string?)null);
        IsLocked = false;
        Notify();
    }

    public async Task<(bool Success, string Error)> UnlockWithBiometricAsync()
    {
        if (!Config.BiometricEnabled || string.IsNullOrWhiteSpace(Config.CredentialId))
            return (false, $"{Capabilities.Label} n'est pas configuré sur cet appareil.");

        try
        {
            var ok = await _js.InvokeAsync<bool>("patrimoineInterop.verifyBiometricCredential", Config.CredentialId);
            if (ok)
            {
                IsLocked = false;
                Notify();
                return (true, string.Empty);
            }
            return (false, "Authentification biométrique refusée.");
        }
        catch (Exception ex)
        {
            return (false, $"Échec {Capabilities.Label} ({ex.Message}). Utilisez votre code PIN.");
        }
    }

    public async Task<(bool Success, string Error)> UnlockWithPinAsync(string pin)
    {
        if (string.IsNullOrWhiteSpace(pin) || string.IsNullOrWhiteSpace(Config.PinHash))
            return (false, "Code PIN invalide.");

        var hashed = await _js.InvokeAsync<PinHashResult>("patrimoineInterop.hashPin", pin, Config.PinSalt);
        if (hashed.Hash == Config.PinHash)
        {
            IsLocked = false;
            Notify();
            return (true, string.Empty);
        }

        return (false, "Code PIN incorrect.");
    }

    private async Task SaveConfigAsync()
    {
        var json = JsonSerializer.Serialize(Config, JsonOptions);
        await _js.InvokeVoidAsync("patrimoineInterop.saveLockConfigJson", json);
    }

    private void Notify() => OnLockStateChanged?.Invoke();

    public void Dispose()
    {
        _selfRef?.Dispose();
    }

    private sealed class PinHashResult
    {
        public string Salt { get; set; } = string.Empty;
        public string Hash { get; set; } = string.Empty;
    }
}
