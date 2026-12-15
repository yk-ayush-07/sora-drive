using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoraDrive.Core.Models;

namespace SoraDrive.Core.Configuration;

public sealed class ConfigStore
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Prefix marking a DPAPI-protected (CurrentUser) ClientSecret value.</summary>
    internal const string DpapiSecretPrefix = "dpapi:";

    private readonly SemaphoreSlim _ioLock;

    public string ConfigFilePath { get; }

    public ConfigStore(string? configFilePath = null)
    {
        ConfigFilePath = configFilePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoraDrive",
            "config.json");
        _ioLock = PathLocks.GetOrAdd(Path.GetFullPath(ConfigFilePath), _ => new SemaphoreSlim(1, 1));
    }

    public SoraDriveConfig Load()
    {
        _ioLock.Wait();
        try
        {
            if (!File.Exists(ConfigFilePath))
                return new SoraDriveConfig();

            using var stream = new FileStream(ConfigFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var config = JsonSerializer.Deserialize<SoraDriveConfig>(stream, JsonOptions)
                         ?? new SoraDriveConfig();
            return UnprotectClientSecrets(config);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<SoraDriveConfig> LoadAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(ConfigFilePath))
            {
                var defaultConfig = new SoraDriveConfig();
                await SaveUnlockedAsync(defaultConfig, ct).ConfigureAwait(false);
                return defaultConfig;
            }

            await using var stream = new FileStream(
                ConfigFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true);
            var config = await JsonSerializer.DeserializeAsync<SoraDriveConfig>(stream, JsonOptions, ct).ConfigureAwait(false)
                         ?? new SoraDriveConfig();
            return UnprotectClientSecrets(config);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveAsync(SoraDriveConfig config, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await SaveUnlockedAsync(config, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task SaveUnlockedAsync(SoraDriveConfig config, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(ConfigFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // Persist ClientSecret values DPAPI-protected (CurrentUser) with a
        // "dpapi:" prefix so plaintext secrets never land in config.json.
        // The in-memory config object is left untouched (plaintext in memory).
        var toPersist = ProtectClientSecrets(config);

        var tempPath = $"{ConfigFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, toPersist, JsonOptions, ct).ConfigureAwait(false);
            }
            File.Move(tempPath, ConfigFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch { /* best effort */ }
            }
        }
    }

    /// <summary>
    /// Returns a copy of <paramref name="config"/> whose account ClientSecret values
    /// are DPAPI-protected (<c>dpapi:&lt;base64&gt;</c>). Values already protected are
    /// left as-is; empty values are untouched. On non-Windows platforms DPAPI is
    /// unavailable and values are persisted unchanged (matching FileTokenStore).
    /// </summary>
    internal static SoraDriveConfig ProtectClientSecrets(SoraDriveConfig config)
    {
        if (config.Accounts.Count == 0)
            return config;

        var protectedAccounts = new List<CloudAccountConfig>(config.Accounts.Count);
        bool changed = false;
        foreach (var account in config.Accounts)
        {
            string? protectedSecret = ProtectClientSecret(account.ClientSecret);
            if (string.Equals(protectedSecret, account.ClientSecret, StringComparison.Ordinal))
            {
                protectedAccounts.Add(account);
            }
            else
            {
                protectedAccounts.Add(account with { ClientSecret = protectedSecret });
                changed = true;
            }
        }

        return changed ? config with { Accounts = protectedAccounts } : config;
    }

    /// <summary>
    /// Returns a copy of <paramref name="config"/> with any <c>dpapi:</c>-protected
    /// ClientSecret values transparently unprotected. Legacy plaintext values
    /// (written before DPAPI protection existed) are returned unchanged for
    /// backward compatibility and will be protected on the next save.
    /// </summary>
    internal static SoraDriveConfig UnprotectClientSecrets(SoraDriveConfig config)
    {
        if (config.Accounts.Count == 0)
            return config;

        var unprotectedAccounts = new List<CloudAccountConfig>(config.Accounts.Count);
        bool changed = false;
        foreach (var account in config.Accounts)
        {
            string? plainSecret = UnprotectClientSecret(account.ClientSecret);
            if (string.Equals(plainSecret, account.ClientSecret, StringComparison.Ordinal))
            {
                unprotectedAccounts.Add(account);
            }
            else
            {
                unprotectedAccounts.Add(account with { ClientSecret = plainSecret });
                changed = true;
            }
        }

        return changed ? config with { Accounts = unprotectedAccounts } : config;
    }

    internal static string? ProtectClientSecret(string? secret)
    {
        if (string.IsNullOrEmpty(secret))
            return secret;
        if (secret.StartsWith(DpapiSecretPrefix, StringComparison.OrdinalIgnoreCase))
            return secret;
        if (!OperatingSystem.IsWindows())
            return secret;

        byte[] protectedBytes = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser);
        return DpapiSecretPrefix + Convert.ToBase64String(protectedBytes);
    }

    internal static string? UnprotectClientSecret(string? secret)
    {
        if (string.IsNullOrEmpty(secret))
            return secret;
        if (!secret.StartsWith(DpapiSecretPrefix, StringComparison.OrdinalIgnoreCase))
            return secret; // Legacy plaintext config — backward compatible.
        if (!OperatingSystem.IsWindows())
            return secret;

        try
        {
            byte[] protectedBytes = Convert.FromBase64String(secret[DpapiSecretPrefix.Length..]);
            byte[] plainBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (CryptographicException)
        {
            // Protected for a different user/machine: leave the protected value
            // untouched rather than fabricating a credential.
            return secret;
        }
        catch (FormatException)
        {
            return secret;
        }
    }
}
