using System.Collections.Concurrent;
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
            return JsonSerializer.Deserialize<SoraDriveConfig>(stream, JsonOptions)
                   ?? new SoraDriveConfig();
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
            return await JsonSerializer.DeserializeAsync<SoraDriveConfig>(stream, JsonOptions, ct).ConfigureAwait(false)
                   ?? new SoraDriveConfig();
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

        var tempPath = $"{ConfigFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, config, JsonOptions, ct).ConfigureAwait(false);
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
}
