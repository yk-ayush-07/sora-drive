using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SoraDrive.Core.Models;

namespace SoraDrive.UI.ViewModels;

/// <summary>
/// Decoupled, fully unit-testable ViewModel for the Performance Dashboard.
///
/// Takes only <see cref="PerformanceSnapshot"/>, <see cref="SyncStatusSnapshot"/>,
/// pinned games and game readiness reports — no WPF HWND or window references — so it
/// can be thoroughly unit-tested without launching the UI.
/// </summary>
public sealed class PerformanceDashboardViewModel : INotifyPropertyChanged
{
    private readonly object _lock = new();

    private PerformanceSnapshot _snapshot;
    private SyncStatusSnapshot _status;
    private readonly IReadOnlyList<PinnedGameEntry> _pinnedGames;
    private IReadOnlyDictionary<string, GameReadinessReport> _gameReadiness;

    public event PropertyChangedEventHandler? PropertyChanged;

    public PerformanceDashboardViewModel(
        PerformanceSnapshot snapshot,
        SyncStatusSnapshot status,
        IReadOnlyList<PinnedGameEntry> pinnedGames,
        IReadOnlyDictionary<string, GameReadinessReport> gameReadiness)
    {
        _snapshot = snapshot;
        _status = status;
        _pinnedGames = pinnedGames ?? Array.Empty<PinnedGameEntry>();
        _gameReadiness = gameReadiness ?? new Dictionary<string, GameReadinessReport>();
        RefreshPinnedGames();
    }

    // ------------------------------------------------------------------
    // Live Metrics
    // ------------------------------------------------------------------

    public string CacheReadSpeed => FormatBytesPerSec(_snapshot.CacheReadBytesPerSec);
    public string CacheWriteSpeed => FormatBytesPerSec(_snapshot.CacheWriteBytesPerSec);
    public string CloudDownloadSpeed => FormatBytesPerSec(_snapshot.CloudDownloadBytesPerSec);
    public string CloudUploadSpeed => FormatBytesPerSec(_snapshot.CloudUploadBytesPerSec);
    public string CacheHitRatio => $"{_snapshot.CacheHitRatio * 100:0.##}%";
    public string CacheUtilizationPercent =>
        _snapshot.CacheCapacityBytes > 0
            ? $"{_snapshot.CacheUsedBytes * 100.0 / _snapshot.CacheCapacityBytes:0.##}%"
            : "0%";
    public string CacheUtilizationBytes =>
        $"{FormatBytes(_snapshot.CacheUsedBytes)} / {FormatBytes(_snapshot.CacheCapacityBytes)}";
    public string ActiveTransfers => _snapshot.ActiveTransfers.ToString(CultureInfo.InvariantCulture);
    public string PendingSyncOps => _snapshot.PendingSyncOps.ToString(CultureInfo.InvariantCulture);
    public string CurrentWorkloadProfile => _snapshot.ActiveProfile.ToString();
    public string DetectedWorkload => _snapshot.DetectedWorkload.ToString();
    public string NetworkLatency => _snapshot.NetworkLatencyMs > 0
        ? $"{_snapshot.NetworkLatencyMs:0.##} ms"
        : "n/a";
    public string ReadLatencyP50 => FormatLatency(_snapshot.ReadLatencyP50Ms);
    public string ReadLatencyP95 => FormatLatency(_snapshot.ReadLatencyP95Ms);
    public string ReadLatencyP99 => FormatLatency(_snapshot.ReadLatencyP99Ms);
    public string WriteLatencyP50 => FormatLatency(_snapshot.WriteLatencyP50Ms);
    public string WriteLatencyP95 => FormatLatency(_snapshot.WriteLatencyP95Ms);
    public string WriteLatencyP99 => FormatLatency(_snapshot.WriteLatencyP99Ms);
    public string BackgroundSyncStatus => _snapshot.BackgroundSyncStatus ?? "Idle";

    // ------------------------------------------------------------------
    // Game Mode
    // ------------------------------------------------------------------

    public string GamingModeActive => _snapshot.GamingModeActive ? "Active" : "Inactive";
    public string ActiveGameProcess => _snapshot.ActiveGameProcess ?? "—";

    public ObservableCollection<PinnedGameViewModel> PinnedGames { get; } = new();

    // ------------------------------------------------------------------
    // Storage
    // ------------------------------------------------------------------

    public string CloudStorageUsed => FormatBytes(_status.SpaceSavedBytes);
    public string CloudStorageTotal =>
        _status.CacheMaxBytes > 0 ? FormatBytes(_status.CacheMaxBytes) : "Unlimited";
    public string CloudStoragePercent =>
        _status.CacheMaxBytes > 0
            ? $"{_status.SpaceSavedBytes * 100.0 / _status.CacheMaxBytes:0.##}%"
            : "n/a";
    public string LocalCacheCapacity => FormatBytes(_snapshot.CacheCapacityBytes);
    public string LocalCacheUsage => FormatBytes(_snapshot.CacheUsedBytes);
    public string AvailableLocalDiskSpace => FormatBytes(_snapshot.AvailableLocalDiskBytes);
    public string CachedFilesCount => _snapshot.CachedFileCount.ToString(CultureInfo.InvariantCulture);
    public string PinnedFoldersCount => _snapshot.PinnedFolderCount.ToString(CultureInfo.InvariantCulture);
    public string PendingWriteBackBytes => FormatBytes(_snapshot.PendingWriteBackBytes);

    // ------------------------------------------------------------------
    // Refresh / snapshot replacement
    // ------------------------------------------------------------------

    /// <summary>Replace the underlying snapshots and notify all properties.</summary>
    public void Refresh(PerformanceSnapshot snapshot, SyncStatusSnapshot status)
    {
        lock (_lock)
        {
            _snapshot = snapshot;
            _status = status;
        }
        RefreshPinnedGames();
        NotifyAll();
    }

    /// <summary>Replace the pinned games list and refresh the game-mode panel.</summary>
    public void SetPinnedGames(IReadOnlyList<PinnedGameEntry> pinnedGames)
    {
        var games = pinnedGames ?? new List<PinnedGameEntry>();
        PinnedGames.Clear();
        foreach (var g in games)
            PinnedGames.Add(new PinnedGameViewModel(g, _gameReadiness));
        NotifyAll();
    }

    /// <summary>Update cached readiness reports and refresh the game-mode badges.</summary>
    public void SetReadinessReports(IReadOnlyDictionary<string, GameReadinessReport> reports)
    {
        lock (_lock)
        {
            _gameReadiness = reports ?? new Dictionary<string, GameReadinessReport>();
        }
        // Rebuild pinned game VMs so badges reflect the latest reports.
        var games = _pinnedGames;
        PinnedGames.Clear();
        foreach (var g in games)
            PinnedGames.Add(new PinnedGameViewModel(g, _gameReadiness));
        NotifyAll();
    }

    private void RefreshPinnedGames()
    {
        var games = _pinnedGames;
        PinnedGames.Clear();
        foreach (var g in games)
            PinnedGames.Add(new PinnedGameViewModel(g, _gameReadiness));
    }

    // ------------------------------------------------------------------
    // Export helpers (genuine serialized telemetry)
    // ------------------------------------------------------------------

    /// <summary>Export the current <see cref="PerformanceSnapshot"/> to parseable CSV.</summary>
    public string ExportMetricsCsv(PerformanceSnapshot snapshot)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Metric,Value,Unit");
        sb.AppendLine($"CacheReadBytesPerSec,{snapshot.CacheReadBytesPerSec:R},bytes/sec");
        sb.AppendLine($"CacheWriteBytesPerSec,{snapshot.CacheWriteBytesPerSec:R},bytes/sec");
        sb.AppendLine($"CloudDownloadBytesPerSec,{snapshot.CloudDownloadBytesPerSec:R},bytes/sec");
        sb.AppendLine($"CloudUploadBytesPerSec,{snapshot.CloudUploadBytesPerSec:R},bytes/sec");
        sb.AppendLine($"CacheHitRatio,{snapshot.CacheHitRatio:R},ratio");
        sb.AppendLine($"CacheUsedBytes,{snapshot.CacheUsedBytes},bytes");
        sb.AppendLine($"CacheCapacityBytes,{snapshot.CacheCapacityBytes},bytes");
        sb.AppendLine($"AvailableLocalDiskBytes,{snapshot.AvailableLocalDiskBytes},bytes");
        sb.AppendLine($"CachedFileCount,{snapshot.CachedFileCount},count");
        sb.AppendLine($"PinnedFolderCount,{snapshot.PinnedFolderCount},count");
        sb.AppendLine($"ActiveTransfers,{snapshot.ActiveTransfers},count");
        sb.AppendLine($"PendingSyncOps,{snapshot.PendingSyncOps},count");
        sb.AppendLine($"PendingWriteBackBytes,{snapshot.PendingWriteBackBytes},bytes");
        sb.AppendLine($"NetworkLatencyMs,{snapshot.NetworkLatencyMs:R},ms");
        sb.AppendLine($"ReadLatencyP50Ms,{snapshot.ReadLatencyP50Ms:R},ms");
        sb.AppendLine($"ReadLatencyP95Ms,{snapshot.ReadLatencyP95Ms:R},ms");
        sb.AppendLine($"ReadLatencyP99Ms,{snapshot.ReadLatencyP99Ms:R},ms");
        sb.AppendLine($"WriteLatencyP50Ms,{snapshot.WriteLatencyP50Ms:R},ms");
        sb.AppendLine($"WriteLatencyP95Ms,{snapshot.WriteLatencyP95Ms:R},ms");
        sb.AppendLine($"WriteLatencyP99Ms,{snapshot.WriteLatencyP99Ms:R},ms");
        sb.AppendLine($"ActiveProfile,{snapshot.ActiveProfile},enum");
        sb.AppendLine($"DetectedWorkload,{snapshot.DetectedWorkload},enum");
        sb.AppendLine($"BackgroundSyncStatus,{EscapeCsv(snapshot.BackgroundSyncStatus)},string");
        sb.AppendLine($"GamingModeActive,{snapshot.GamingModeActive},bool");
        sb.AppendLine($"ActiveGameProcess,{EscapeCsv(snapshot.ActiveGameProcess ?? string.Empty)},string");
        sb.AppendLine($"TimestampUtc,{snapshot.TimestampUtc:O},iso8601");
        return sb.ToString();
    }

    /// <summary>Export the current <see cref="PerformanceSnapshot"/> to parseable JSON.</summary>
    public string ExportMetricsJson(PerformanceSnapshot snapshot)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        return JsonSerializer.Serialize(snapshot, options);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static string FormatBytesPerSec(double bytesPerSec)
    {
        if (bytesPerSec < 1) return "0 B/s";
        string[] units = ["B/s", "KB/s", "MB/s", "GB/s", "TB/s"];
        double val = bytesPerSec;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return $"{val:0.##} {units[idx]}";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return $"{val:0.#} {units[idx]}";
    }

    private static string FormatLatency(double ms)
    {
        if (ms <= 0) return "n/a";
        return $"{ms:0.##} ms";
    }

    private static string EscapeCsv(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }

    private void NotifyAll()
    {
        // Notify every property so bindings refresh after a snapshot swap.
        var names = new[]
        {
            nameof(CacheReadSpeed), nameof(CacheWriteSpeed), nameof(CloudDownloadSpeed),
            nameof(CloudUploadSpeed), nameof(CacheHitRatio), nameof(CacheUtilizationPercent),
            nameof(CacheUtilizationBytes), nameof(ActiveTransfers), nameof(PendingSyncOps),
            nameof(CurrentWorkloadProfile), nameof(DetectedWorkload), nameof(NetworkLatency),
            nameof(ReadLatencyP50), nameof(ReadLatencyP95), nameof(ReadLatencyP99),
            nameof(WriteLatencyP50), nameof(WriteLatencyP95), nameof(WriteLatencyP99),
            nameof(BackgroundSyncStatus), nameof(GamingModeActive), nameof(ActiveGameProcess),
            nameof(PinnedGames), nameof(CloudStorageUsed), nameof(CloudStorageTotal),
            nameof(CloudStoragePercent), nameof(LocalCacheCapacity), nameof(LocalCacheUsage),
            nameof(AvailableLocalDiskSpace), nameof(CachedFilesCount), nameof(PinnedFoldersCount),
            nameof(PendingWriteBackBytes)
        };
        foreach (var n in names)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    private void NotifyPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName!));
}

/// <summary>View-model for a single pinned game with readiness badge.</summary>
public sealed class PinnedGameViewModel : INotifyPropertyChanged
{
    private readonly PinnedGameEntry _entry;
    private bool _isSelected;

    public PinnedGameViewModel(PinnedGameEntry entry, IReadOnlyDictionary<string, GameReadinessReport> readiness)
    {
        _entry = entry;
        readiness.TryGetValue(entry.FolderPath, out var report);
        Report = report;
    }

    public string GameName => _entry.GameName;
    public string FolderPath => _entry.FolderPath;
    public bool Enabled => _entry.Enabled;
    public string AddedUtc => _entry.AddedUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public GameReadinessReport? Report { get; }

    public string HydrationProgress =>
        Report is null || Report.TotalFiles == 0
            ? "—"
            : $"{Report.HydratedFiles} / {Report.TotalFiles}";
    public string HydrationBytes =>
        Report is null || Report.TotalBytes == 0
            ? "—"
            : $"{FormatBytes(Report.HydratedBytes)} / {FormatBytes(Report.TotalBytes)}";
    public string IsReadyText => Report?.IsReady == true ? "Ready" : "Not Ready";
    public string ReadinessBadge
    {
        get
        {
            if (Report is null) return "Unknown";
            if (Report.TotalFiles == 0) return "Not Scanned";
            if (Report.IsReady) return "Ready";
            if (Report.MissingFiles > 0) return $"Missing {Report.MissingFiles}";
            if (Report.CorruptFiles > 0) return $"Corrupt {Report.CorruptFiles}";
            return "Partial";
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return $"{val:0.#} {units[idx]}";
    }
}
