using System.Collections.Concurrent;
using System.Text.Json;
using SoraDrive.Cache;
using SoraDrive.CloudProviders;
using SoraDrive.CloudProviders.Dropbox;
using SoraDrive.CloudProviders.Gcs;
using SoraDrive.CloudProviders.GoogleDrive;
using SoraDrive.CloudProviders.OneDrive;
using SoraDrive.CloudProviders.S3;
using SoraDrive.CloudProviders.Sftp;
using SoraDrive.Core;
using SoraDrive.Core.Configuration;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using SoraDrive.Crypto;

namespace SoraDrive.SyncEngine;

/// <summary>
/// High-level orchestrator that wires ConfigStore, KeyManager, DiskLruCacheManager,
/// multi-cloud providers (Google Drive, Dropbox, SFTP), CloudFilterSyncProvider mounts,
/// MetadataIndexStore, background delta sync, Explorer drop watching, and UploadQueueManager.
/// </summary>
public sealed class SoraSyncOrchestrator : IDisposable
{
    private static readonly string[] IgnoredTempExtensions = [".tmp", ".crdownload", ".part", ".partial"];

    private readonly ConfigStore _configStore;
    private readonly KeyManager _keyManager;
    private readonly SeekableAesGcmCrypto _crypto;
    private readonly SyncRootRegistrar _registrar;
    private readonly PlaceholderManager _placeholderManager;
    private readonly ITokenStore _tokenStore;
    private readonly MetadataIndexStore _metadataIndex;
    private readonly string _uploadsPath;

    private ICacheManager? _cache;
    private byte[]? _cacheKey;
    private VirtualReadPipeline? _readPipeline;
    private UploadQueueManager? _uploadQueue;

    private StorageMetricsCollector? _metrics;
    private PrefetchScheduler? _prefetchScheduler;
    private WriteCacheEngine? _writeEngine;
    private CrashSafeWriteAheadJournal<WriteJournalRecord>? _writeJournal;
    private AdaptiveChunkEngine? _chunkEngine;

    // Story 6: storage intelligence engine & gaming performance mode.
    private StorageIntelligenceEngine? _intelligence;
    private GamingModeManager? _gamingMode;

    // Rust migration Phase 4: opt-in sora-engine.exe sidecar (null unless UseRustEngine).
    private RustEngineProcessManager? _rustEngine;

    private readonly ConcurrentDictionary<string, ICloudProvider> _providers = new();
    private readonly ConcurrentDictionary<string, CloudFilterSyncProvider> _mounts = new();
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, string> _mountPaths = new();
    private readonly ConcurrentDictionary<string, string> _accountStates = new();
    private readonly ConcurrentDictionary<string, CloudStorageQuota> _accountQuotas = new();
    private readonly ConcurrentDictionary<string, byte> _quotaRefreshInFlight = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastQuotaRefreshUtc = new();
    private readonly ConcurrentDictionary<string, byte> _pendingDrops = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _resolvedFolderIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _folderCreateLock = new(1, 1);
    private readonly ConcurrentQueue<string> _recentFiles = new();
    private readonly ConcurrentQueue<string> _activityLog = new();

    private byte[]? _unlockedMasterKey;
    private CancellationTokenSource? _runCts;
    private Task? _uploadTask;
    private Task? _deltaSyncTask;
    private long _spaceSavedBytes;
    private int _totalFiles;
    private string? _lastError;
    private bool _isPaused;

    // Story 4: central network pool, health monitor, bandwidth limiter
    private readonly HttpConnectionPool _httpPool = HttpConnectionPool.Shared;
    private readonly NetworkHealthMonitor _networkHealth = NetworkHealthMonitor.Shared;
    private readonly BandwidthLimiter _bandwidthLimiter = new();
    private int _backgroundSyncPaused;
    private int _offlineMode;
    private int _activeTransfers;

    public SoraDriveConfig CurrentConfig { get; private set; } = new();

    // Story 6: intelligence & gaming mode accessors.
    public StorageIntelligenceEngine Intelligence => _intelligence
        ?? throw new InvalidOperationException("StorageIntelligenceEngine is not initialized. Call InitializeAsync first.");
    public GamingModeManager GamingMode => _gamingMode
        ?? throw new InvalidOperationException("GamingModeManager is not initialized. Call InitializeAsync first.");

    /// <summary>Rust sidecar manager when the opt-in Rust engine is connected; otherwise null.</summary>
    public RustEngineProcessManager? RustEngine => _rustEngine;

    /// <summary>Typed Rust IPC client when the sidecar is connected; otherwise null.</summary>
    public RustEngineIpcClient? RustEngineClient => _rustEngine?.Client;

    /// <summary>True while an opt-in Rust sidecar is running and answering Ping.</summary>
    public bool IsRustEngineConnected => _rustEngine is { IsRunning: true };

    public bool IsVaultUnlocked => _unlockedMasterKey is not null;
    public bool HasMasterKey => _keyManager.HasMasterKey;
    public string GetAccountSyncState(string accountId)
        => _isPaused ? "Paused" : _accountStates.GetValueOrDefault(accountId, "Connecting...");

    public bool IsAccountNeedsReauth(string accountId)
        => string.Equals(_accountStates.GetValueOrDefault(accountId), "Re-sign in needed", StringComparison.Ordinal);

    public CloudStorageQuota GetAccountQuota(string accountId)
        => _accountQuotas.TryGetValue(accountId, out var quota)
            ? quota
            : new CloudStorageQuota(_metadataIndex.GetAccountTrackedBytes(accountId), null, IsEstimate: true);

    public event Action? StatusChanged;
    public event Action<string>? ActivityLogged;

    public SoraSyncOrchestrator(
        ConfigStore? configStore = null,
        KeyManager? keyManager = null,
        ITokenStore? tokenStore = null)
    {
        _configStore = configStore ?? new ConfigStore();
        _keyManager = keyManager ?? new KeyManager();
        _tokenStore = tokenStore ?? new FileTokenStore();
        _crypto = new SeekableAesGcmCrypto();
        _registrar = new SyncRootRegistrar();
        _placeholderManager = new PlaceholderManager(_crypto);

        string dataDir = Path.GetDirectoryName(_configStore.ConfigFilePath)
                         ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SoraDrive");
        _metadataIndex = new MetadataIndexStore(Path.Combine(dataDir, "index.json"));
        _uploadsPath = Path.Combine(dataDir, "uploads.json");

        // Story 4: initialize bandwidth limits from config (0 = unlimited).
        _bandwidthLimiter.UpdateRates(CurrentConfig.MaxUploadBandwidthKbps, CurrentConfig.MaxDownloadBandwidthKbps);
    }

    public void PreloadConfigSnapshot()
    {
        try
        {
            CurrentConfig = _configStore.Load();
            _isPaused = CurrentConfig.IsSyncPaused;
        }
        catch
        {
            // InitializeAsync will load or default cleanly
        }
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        CurrentConfig = await _configStore.LoadAsync(ct);
        _isPaused = CurrentConfig.IsSyncPaused;

        _metrics = new StorageMetricsCollector();

        // Story 7: when cache encryption-at-rest is enabled, resolve a local DPAPI-sealed
        // 256-bit cache key and pass it into the HybridCacheManager so all L2 blocks are
        // encrypted at rest with AES-256-GCM. Falls back cleanly (plaintext) when no key
        // is available or encryption is disabled.
        if (CurrentConfig.EncryptCacheAtRest && _cacheKey is null)
        {
            var keyProvider = new LocalCacheKeyProvider();
            _cacheKey = keyProvider.GetOrCreateCacheKey();
        }

        _cache = new HybridCacheManager(
            CurrentConfig,
            metrics: _metrics,
            encryptionKey: _cacheKey,
            encryptAtRest: CurrentConfig.EncryptCacheAtRest);
        _chunkEngine = new AdaptiveChunkEngine();
        _readPipeline = new VirtualReadPipeline(_cache, _crypto, CurrentConfig.ReadAheadBytes, _metrics, _chunkEngine);

        // Prioritized prefetch scheduler: resolves providers per account, bounded concurrency
        // tuned to the configured workload profile.
        _prefetchScheduler = new PrefetchScheduler(
            accountId => _providers.TryGetValue(accountId, out var p) ? p : null,
            _readPipeline,
            GetConcurrencyForProfile(CurrentConfig.WorkloadProfile));
        _readPipeline.PrefetchScheduler = _prefetchScheduler;

        // Write-back / write-through engine with crash-safe WAL journal.
        string dataDir = Path.GetDirectoryName(_configStore.ConfigFilePath)
                         ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SoraDrive");
        string journalPath = Path.Combine(dataDir, "write-journal.wal");
        _writeJournal = new CrashSafeWriteAheadJournal<WriteJournalRecord>(
            journalPath,
            DeserializeWriteJournalRecord,
            SerializeWriteJournalRecord);
        _writeEngine = new WriteCacheEngine(
            accountId => _providers.TryGetValue(accountId, out var p) ? p : null,
            _cache,
            _writeJournal,
            _metrics,
            CurrentConfig.WriteMode);

        // Recover any un-acked writes from a previous crash.
        _ = _writeEngine.RecoverPendingWritesAsync(ct);

        var uploadQueue = new UploadQueueManager(_crypto, _uploadsPath);
        _uploadQueue = uploadQueue;
        uploadQueue.TaskUpdated += task =>
        {
            if (task.State == UploadState.Failed && !string.IsNullOrWhiteSpace(task.ErrorMessage))
            {
                _lastError = $"Upload failed ({task.FileName}): {task.ErrorMessage}";
                LogActivity(_lastError);
            }
            StatusChanged?.Invoke();
        };
        uploadQueue.UploadCompleted += OnUploadCompleted;

        // Story 4: wire network health into metrics and bind the upload queue to
        // bandwidth limiter, health monitor, and metrics collector.
        _networkHealth.BindMetrics(_metrics);
        uploadQueue.WireDependencies(_bandwidthLimiter, _networkHealth, _metrics);

        await _uploadQueue.LoadPendingAsync(ct);
        await _metadataIndex.LoadAsync(ct);

        // Story 6: instantiate the Storage Intelligence Engine and Gaming Mode Manager.
        _intelligence = new StorageIntelligenceEngine(
            _bandwidthLimiter,
            _metrics,
            _chunkEngine,
            _uploadQueue,
            CurrentConfig,
            configChanged: config =>
            {
                CurrentConfig = config;
                _ = _configStore.SaveAsync(config, ct);
            });

        _gamingMode = new GamingModeManager(
            _intelligence,
            _placeholderManager,
            _cache as HybridCacheManager,
            _metrics,
            _configStore,
            pauseBackgroundSync: PauseBackgroundSync,
            resumeBackgroundSync: ResumeBackgroundSync,
            enterOfflineMode: EnterOfflineMode,
            exitOfflineMode: ExitOfflineMode,
            isBackgroundSyncPaused: () => IsBackgroundSyncPaused,
            isOfflineMode: () => IsOfflineMode,
            pollInterval: TimeSpan.FromSeconds(2));

        if (CurrentConfig.EnableAutoGameDetection)
            _ = _gamingMode.StartWatcherAsync(ct);

        // Rust migration Phase 4 (opt-in): start the sora-engine sidecar only when
        // UseRustEngine is set and the executable is found. Any failure falls back
        // seamlessly to the in-process .NET engine above — never fails initialization.
        _ = await TryInitializeRustEngineAsync(ct);

        _unlockedMasterKey ??= _keyManager.TryUnlockWithDpapi();
        RecalculateLocalStats();
        StatusChanged?.Invoke();
    }

    public string InitializeNewVault(string passphrase, bool rememberWithDpapi = true)
    {
        _unlockedMasterKey = _keyManager.InitializeNewMasterKey(passphrase, rememberWithDpapi);
        StatusChanged?.Invoke();
        return Bip39Mnemonic.Encode24Words(_unlockedMasterKey);
    }

    public void UnlockVault(string passphrase)
    {
        _unlockedMasterKey = _keyManager.UnlockWithPassphrase(passphrase);
        StatusChanged?.Invoke();
    }

    public void ChangeVaultPassphrase(string currentPassphrase, string newPassphrase, bool rememberWithDpapi = true)
    {
        _unlockedMasterKey = _keyManager.ChangePassphrase(currentPassphrase, newPassphrase, rememberWithDpapi);
        StatusChanged?.Invoke();
    }

    public void RecoverVaultFromBip39(string mnemonic24Words, string newPassphrase, bool rememberWithDpapi = true)
    {
        byte[] key = Bip39Mnemonic.Decode24Words(mnemonic24Words);
        _keyManager.SaveMasterKey(key, newPassphrase, rememberWithDpapi);
        _unlockedMasterKey = key;
        StatusChanged?.Invoke();
    }

    public async Task StartAllMountsAsync(CancellationToken ct = default)
    {
        if (_cache is null || _readPipeline is null || _uploadQueue is null)
            await InitializeAsync(ct);

        _runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _uploadTask = Task.Run(() => _uploadQueue!.RunAsync(
            accountId => _providers.GetValueOrDefault(accountId),
            () => _unlockedMasterKey,
            _runCts.Token), _runCts.Token);

        foreach (var account in CurrentConfig.Accounts.ToList())
        {
            try
            {
                await MountAccountAsync(account, _runCts.Token);
            }
            catch (CloudReauthRequiredException ex)
            {
                _accountStates[account.AccountId] = "Re-sign in needed";
                _lastError = $"{account.DisplayName}: {ex.Message}";
                LogActivity($"{account.DisplayName}: Re-sign in needed");
                StatusChanged?.Invoke();
            }
            catch (Exception ex)
            {
                _accountStates[account.AccountId] = "Attention needed";
                _lastError = $"{account.DisplayName}: {ex.Message}";
                StatusChanged?.Invoke();
            }
        }

        _deltaSyncTask = Task.Run(() => DeltaSyncLoopAsync(_runCts.Token), _runCts.Token);
    }

    public async Task MountAccountAsync(CloudAccountConfig account, CancellationToken ct = default)
    {
        ICloudProvider provider = CreateProviderForAccount(account);
        await provider.AuthenticateAsync(ct);
        _providers[account.AccountId] = provider;

        string folderName = string.IsNullOrWhiteSpace(account.SyncRootSubfolder)
            ? account.DisplayName
            : account.SyncRootSubfolder;
        string mountPath = Path.Combine(CurrentConfig.SyncRootPath, folderName);
        _mountPaths[account.AccountId] = mountPath;

        await _registrar.RegisterAsync(mountPath, account.AccountId, account.DisplayName);

        var rootItems = await provider.ListFolderAsync("root", ct);
        PopulatePlaceholders(mountPath, provider, rootItems);
        _metadataIndex.CacheFolderListing(account.AccountId, "root", rootItems);
        _metadataIndex.UpsertFolderEntries(
            account.AccountId,
            mountPath,
            string.Empty,
            rootItems,
            i => _placeholderManager.ResolveDisplayName(i, _unlockedMasterKey));

        var syncProvider = new CloudFilterSyncProvider(
            mountPath,
            provider,
            _readPipeline!,
            _placeholderManager,
            () => _unlockedMasterKey,
            () => _isPaused,
            folderId => _metadataIndex.TryGetCachedFolderListing(account.AccountId, folderId),
            _metrics);

        syncProvider.FileAccessed += path =>
        {
            _recentFiles.Enqueue(path);
            while (_recentFiles.Count > 10) _recentFiles.TryDequeue(out _);
            StatusChanged?.Invoke();
        };
        syncProvider.FileCloseCompleted += (path, identity) =>
        {
            QueueImmediatePlaceholderCloseSync(account.AccountId, mountPath, path, identity);
        };
        syncProvider.HydrationTrace += (proc, path, offset, length) =>
        {
            LogActivity($"Streamed {Path.GetFileName(path)} ({length:N0} B @ {offset:N0}) via {proc}");
        };
        syncProvider.PlaceholdersPopulated += (count, _) =>
        {
            if (count > 0) LogActivity($"Populated {count} placeholder(s)");
            RecalculateLocalStats();
            StatusChanged?.Invoke();
        };
        syncProvider.ErrorOccurred += err =>
        {
            _lastError = err;
            if (!IsAccountNeedsReauth(account.AccountId))
                _accountStates[account.AccountId] = "Attention needed";
            LogActivity($"Error: {err}");
            StatusChanged?.Invoke();
        };
        syncProvider.ReauthRequired += err =>
        {
            _lastError = $"{account.DisplayName}: {err}";
            _accountStates[account.AccountId] = "Re-sign in needed";
            LogActivity($"{account.DisplayName}: Re-sign in needed");
            StatusChanged?.Invoke();
        };

        syncProvider.Connect();
        _mounts[account.AccountId] = syncProvider;
        _accountStates[account.AccountId] = "Synced";

        StartExplorerDropWatcher(account.AccountId, mountPath);
        _ = Task.Run(() => QueueUnplacedLocalFiles(account.AccountId, mountPath), _runCts?.Token ?? CancellationToken.None);
        _ = RefreshAccountQuotaAsync(account.AccountId, provider, _runCts?.Token ?? CancellationToken.None);
        if (provider is ICloudChangeNotifier changeNotifier)
        {
            var listenerCt = _runCts?.Token ?? CancellationToken.None;
            _ = Task.Run(async () =>
            {
                try
                {
                    await changeNotifier.ListenForChangesAsync(() =>
                    {
                        Interlocked.Increment(ref _remoteChangeNotificationCount);
                        RequestImmediateDeltaSync();
                    }, listenerCt);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    LogActivity($"{account.DisplayName}: change listener stopped ({ex.Message})");
                }
            }, listenerCt);
        }
        LogActivity($"Mounted {account.DisplayName} ({rootItems.Count} root items)");
        RecalculateLocalStats();
        StatusChanged?.Invoke();

        // Crawl remote subfolders in the background for instant Ctrl+Alt+F global search
        _ = Task.Run(async () =>
        {
            try
            {
                await _metadataIndex.CrawlAccountAsync(
                    provider,
                    mountPath,
                    i => _placeholderManager.ResolveDisplayName(i, _unlockedMasterKey),
                    ct: _runCts?.Token ?? CancellationToken.None);
            }
            catch
            {
                // Background index crawl is best-effort
            }
        });
    }

    public async Task ReauthenticateAccountAsync(string accountId, CancellationToken ct = default)
    {
        var account = CurrentConfig.Accounts.FirstOrDefault(a => a.AccountId == accountId)
                      ?? throw new InvalidOperationException($"Account '{accountId}' was not found.");

        if (_watchers.TryRemove(accountId, out var oldWatcher))
            oldWatcher.Dispose();

        if (_mounts.TryRemove(accountId, out var oldMount))
            oldMount.Dispose();

        if (_providers.TryRemove(accountId, out var oldProvider))
            (oldProvider as IDisposable)?.Dispose();

        if (account.ProviderId is "google-drive" or "dropbox" or "onedrive")
            await _tokenStore.DeleteAsync(accountId, ct);

        _accountStates[accountId] = "Signing in...";
        _lastError = null;
        StatusChanged?.Invoke();

        try
        {
            await MountAccountAsync(account, ct);
        }
        catch (CloudReauthRequiredException ex)
        {
            _accountStates[accountId] = "Re-sign in needed";
            _lastError = $"{account.DisplayName}: {ex.Message}";
            LogActivity($"{account.DisplayName}: Re-sign in needed");
            StatusChanged?.Invoke();
            throw;
        }
        catch (Exception ex)
        {
            _accountStates[accountId] = "Attention needed";
            _lastError = $"{account.DisplayName}: {ex.Message}";
            StatusChanged?.Invoke();
            throw;
        }
    }

    private readonly ConcurrentDictionary<string, int> _deltaFailureCount = new();
    private readonly SemaphoreSlim _deltaWakeSignal = new(0, 1);
    private long _remoteChangeNotificationCount;
    public long RemoteChangeNotificationCount => Interlocked.Read(ref _remoteChangeNotificationCount);

    /// <summary>
    /// Push wake-up seam for immediate remote-to-local delta convergence.
    /// Phase 02+ push listeners (GCS Pub/Sub, Drive webhooks, S3 SQS) call this
    /// instead of waiting for the idle <c>DeltaPollIntervalSeconds</c> ceiling.
    /// </summary>
    public void RequestImmediateDeltaSync()
    {
        if (_deltaWakeSignal.CurrentCount == 0)
        {
            try { _deltaWakeSignal.Release(); }
            catch (SemaphoreFullException) { }
        }
    }

    private async Task DeltaSyncLoopAsync(CancellationToken ct)
    {
        var idleMax = TimeSpan.FromSeconds(Math.Max(5, CurrentConfig.DeltaPollIntervalSeconds));
        var nextDelay = idleMax;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _deltaWakeSignal.WaitAsync(nextDelay, ct);
                bool anyChangesThisCycle = false;

                // Automatic pause in Offline / Gaming mode: skip delta polling while
                // background sync is paused or the connection is offline.
                if (_isPaused || IsBackgroundSyncPaused || IsOfflineMode)
                {
                    _deltaFailureCount.Clear();
                    continue;
                }

                bool configDirty = false;
                foreach (var account in CurrentConfig.Accounts.ToList())
                {
                    if (!_providers.TryGetValue(account.AccountId, out var provider)) continue;
                    if (!_mountPaths.TryGetValue(account.AccountId, out string? mountPath)) continue;

                    try
                    {
                        _accountStates[account.AccountId] = "Syncing...";

                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        var batch = await provider.GetDeltaChangesAsync(account.DeltaCursor, ct);
                        sw.Stop();
                        double rttMs = sw.Elapsed.TotalMilliseconds;

                        bool success = batch is not null;
                        bool is429 = false;
                        bool isTimeout = false;

                        if (!success)
                        {
                            // Treat a null batch as a successful no-op (still record healthy RTT).
                            success = true;
                        }

                        _networkHealth.RecordRequest(rttMs, success, is429, isTimeout);
                        Interlocked.Increment(ref _activeTransfers);
                        try
                        {
                            if (batch is not null)
                            {
                                if (batch.Changes.Count > 0)
                                {
                                    ApplyDeltaChanges(account, mountPath, provider, batch.Changes);
                                    ScheduleQuotaRefresh(account.AccountId, provider, ct);
                                }

                                _accountStates[account.AccountId] = "Synced";
                                _deltaFailureCount.TryRemove(account.AccountId, out _);
                                if (!string.Equals(account.DeltaCursor, batch.NewCursor, StringComparison.Ordinal))
                                {
                                    account.DeltaCursor = batch.NewCursor;
                                    configDirty = true;
                                }
                            }
                            else
                            {
                                _accountStates[account.AccountId] = "Synced";
                            }
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _activeTransfers);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (CloudReauthRequiredException ex)
                    {
                        _accountStates[account.AccountId] = "Re-sign in needed";
                        _lastError = $"{account.DisplayName}: {ex.Message}";
                        LogActivity($"{account.DisplayName}: Re-sign in needed");
                        StatusChanged?.Invoke();
                        Interlocked.Decrement(ref _activeTransfers);
                    }
                    catch (Exception ex)
                    {
                        // Record failure and apply exponential backoff with jitter.
                        int failures = _deltaFailureCount.AddOrUpdate(account.AccountId, 1, (_, c) => c + 1);
                        _networkHealth.RecordTimeout(0);
                        _accountStates[account.AccountId] = "Degraded";
                        _lastError = $"{account.DisplayName}: delta sync error - {ex.Message}";
                        LogActivity($"{account.DisplayName}: delta sync error - {ex.Message}");
                        StatusChanged?.Invoke();

                        // Exponential backoff with jitter before the next account/poll.
                        double baseSeconds = Math.Pow(2, Math.Min(failures, 6));
                        int jitterMs = Random.Shared.Next(100, 450);
                        await Task.Delay(TimeSpan.FromSeconds(baseSeconds) + TimeSpan.FromMilliseconds(jitterMs), ct);
                    }
                }

                if (configDirty)
                {
                    anyChangesThisCycle = true;
                    await _configStore.SaveAsync(CurrentConfig, ct);
                    await _metadataIndex.SaveAsync(ct);
                    RecalculateLocalStats();
                    StatusChanged?.Invoke();
                }

                // Adaptive delta polling: shorten temporarily after remote activity,
                // backing off smoothly to the idle DeltaPollIntervalSeconds ceiling.
                nextDelay = anyChangesThisCycle
                    ? TimeSpan.FromSeconds(5)
                    : TimeSpan.FromSeconds(Math.Min(idleMax.TotalSeconds, Math.Max(5, nextDelay.TotalSeconds * 2)));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep outer delta loop alive across unexpected errors
            }
        }
    }

    public void ApplyDeltaChanges(
        CloudAccountConfig account,
        string mountPath,
        ICloudProvider provider,
        IReadOnlyList<CloudDeltaChange> changes)
    {
        foreach (var change in changes)
        {
            if (change.Removed)
            {
                if (_metadataIndex.TryGetEntry(account.AccountId, change.ItemId, out var existing) &&
                    existing is not null &&
                    File.Exists(existing.LocalPath))
                {
                    try
                    {
                        var attrs = File.GetAttributes(existing.LocalPath);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                        {
                            // Preserve locally modified files instead of deleting user edits
                            if ((attrs & FileAttributes.Offline) == 0 && !_placeholderManager.IsPlaceholderInSync(existing.LocalPath))
                            {
                                PreserveConflictCopy(existing.LocalPath);
                            }

                            if (_mounts.TryGetValue(account.AccountId, out var mount))
                                mount.SuppressRemoteDelete(change.ItemId);
                            File.Delete(existing.LocalPath);
                        }
                    }
                    catch
                    {
                        // Skip if currently open or provider not yet connected
                    }
                }
                _metadataIndex.RemoveItem(account.AccountId, change.ItemId);
                _readPipeline?.InvalidateFile(account.AccountId, change.ItemId);
                _ = _cache?.InvalidateFileAsync(account.AccountId, change.ItemId);
                if (!string.IsNullOrEmpty(change.ParentId))
                    _metadataIndex.InvalidateFolderListing(account.AccountId, change.ParentId);
                continue;
            }

            if (change.Item is null) continue;
            string effectiveParentId = string.IsNullOrEmpty(change.ParentId) ? "root" : change.ParentId;
            _metadataIndex.InvalidateFolderListing(account.AccountId, effectiveParentId);

            string? targetDir = null;
            string parentRelPath = string.Empty;
            if (effectiveParentId == "root")
            {
                targetDir = mountPath;
            }
            else if (_metadataIndex.TryGetEntry(account.AccountId, effectiveParentId, out var parentEntry) &&
                     parentEntry is { IsFolder: true } &&
                     Directory.Exists(parentEntry.LocalPath))
            {
                targetDir = parentEntry.LocalPath;
                parentRelPath = parentEntry.RelativePath;
            }

            string resolvedName = PlaceholderManager.SanitizeFileName(
                _placeholderManager.ResolveDisplayName(change.Item, _unlockedMasterKey));
            string? newLocalPath = targetDir is not null && !string.IsNullOrWhiteSpace(resolvedName)
                ? Path.Combine(targetDir, resolvedName)
                : null;

            if (_metadataIndex.TryGetEntry(account.AccountId, change.Item.Id, out var tracked) &&
                tracked is not null)
            {
                string oldParentId = string.IsNullOrEmpty(tracked.ParentId) ? "root" : tracked.ParentId;
                if (!string.Equals(oldParentId, effectiveParentId, StringComparison.OrdinalIgnoreCase))
                    _metadataIndex.InvalidateFolderListing(account.AccountId, oldParentId);

                bool pathChanged = newLocalPath is null ||
                                   !string.Equals(
                                       Path.GetFullPath(tracked.LocalPath),
                                       Path.GetFullPath(newLocalPath),
                                       StringComparison.OrdinalIgnoreCase);

                if (change.Item.IsFolder && Directory.Exists(tracked.LocalPath) && pathChanged)
                {
                    try
                    {
                        var dirAttrs = File.GetAttributes(tracked.LocalPath);
                        if (_mounts.TryGetValue(account.AccountId, out var mount))
                            mount.SuppressRemoteDelete(change.Item.Id);

                        if (newLocalPath is not null && !Directory.Exists(newLocalPath))
                        {
                            Directory.Move(tracked.LocalPath, newLocalPath);
                        }
                        else if ((dirAttrs & FileAttributes.ReparsePoint) != 0 &&
                                 (dirAttrs & FileAttributes.Offline) != 0)
                        {
                            Directory.Delete(tracked.LocalPath, recursive: true);
                        }
                    }
                    catch
                    {
                        // Skip locked or open folders
                    }
                }
                else if (!change.Item.IsFolder && File.Exists(tracked.LocalPath))
                {
                    try
                    {
                        var localAttrs = File.GetAttributes(tracked.LocalPath);
                        bool isPlaceholder = (localAttrs & FileAttributes.ReparsePoint) != 0;
                        bool isHydrated = (localAttrs & FileAttributes.Offline) == 0;
                        bool isDirty = isPlaceholder && isHydrated && !_placeholderManager.IsPlaceholderInSync(tracked.LocalPath);

                        if (isDirty)
                            PreserveConflictCopy(tracked.LocalPath);

                        if (pathChanged)
                        {
                            if (_mounts.TryGetValue(account.AccountId, out var mount))
                                mount.SuppressRemoteDelete(change.Item.Id);

                            if (newLocalPath is not null && !File.Exists(newLocalPath) && isHydrated && !isDirty)
                            {
                                File.Move(tracked.LocalPath, newLocalPath);
                            }
                            else if (isPlaceholder)
                            {
                                File.Delete(tracked.LocalPath);
                            }
                        }
                    }
                    catch
                    {
                        // Skip locked files
                    }
                }
            }

            if (targetDir is not null)
            {
                if (!string.IsNullOrEmpty(newLocalPath) &&
                    !(change.Item.IsFolder ? Directory.Exists(newLocalPath) : File.Exists(newLocalPath)))
                {
                    try
                    {
                        PopulatePlaceholders(targetDir, provider, [change.Item]);
                    }
                    catch
                    {
                        // Non-fatal if sync root is temporarily disconnected or unpopulated
                    }
                }

                _metadataIndex.UpsertFolderEntries(
                    account.AccountId,
                    mountPath,
                    parentRelPath,
                    [change.Item],
                    i => _placeholderManager.ResolveDisplayName(i, _unlockedMasterKey));
            }
            else
            {
                _metadataIndex.RemoveItem(account.AccountId, change.Item.Id);
            }
        }
    }

    private void PreserveConflictCopy(string localPath)
    {
        string dir = Path.GetDirectoryName(localPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(localPath);
        string ext = Path.GetExtension(localPath);
        string stamp = DateTime.Now.ToString("yyyy-MM-dd HHmm");
        string conflictPath = Path.Combine(dir, $"{stem} (conflicted copy on {Environment.MachineName} {stamp}){ext}");
        int n = 2;
        while (File.Exists(conflictPath))
            conflictPath = Path.Combine(dir, $"{stem} (conflicted copy on {Environment.MachineName} {stamp} #{n++}){ext}");

        File.Copy(localPath, conflictPath, overwrite: false);
        LogActivity($"Saved conflict copy: {Path.GetFileName(conflictPath)}");
    }

    private ICloudProvider CreateProviderForAccount(CloudAccountConfig account)
    {
        return account.ProviderId switch
        {
            "google-drive" => !string.IsNullOrWhiteSpace(account.ClientId)
                ? new GoogleDriveProvider(account.AccountId, account.DisplayName, account.ClientId, account.ClientSecret, tokenStore: _tokenStore)
                : throw new InvalidOperationException("Google OAuth ClientId is not configured."),
            "dropbox" => !string.IsNullOrWhiteSpace(account.ClientId)
                ? new DropboxProvider(account.AccountId, account.DisplayName, account.ClientId, account.ClientSecret, tokenStore: _tokenStore)
                : throw new InvalidOperationException("Dropbox App Key (ClientId) is not configured."),
            "onedrive" => !string.IsNullOrWhiteSpace(account.ClientId)
                ? new OneDriveProvider(account.AccountId, account.DisplayName, account.ClientId, account.ClientSecret, tokenStore: _tokenStore)
                : throw new InvalidOperationException("OneDrive ClientId is not configured."),
            "s3" => !string.IsNullOrWhiteSpace(account.S3Endpoint) && !string.IsNullOrWhiteSpace(account.S3Bucket) && !string.IsNullOrWhiteSpace(account.S3AccessKeyId)
                ? new S3CompatibleProvider(
                    account.AccountId,
                    account.DisplayName,
                    account.S3Endpoint,
                    account.S3Bucket,
                    account.S3Region ?? "auto",
                    account.S3AccessKeyId,
                    tokenStore: _tokenStore)
                : throw new InvalidOperationException("S3 Endpoint, Bucket, and Access Key ID must be configured."),
            "gcs" => !string.IsNullOrWhiteSpace(account.GcsBucket)
                ? new GoogleCloudStorageProvider(
                    account.AccountId,
                    account.DisplayName,
                    account.GcsBucket,
                    account.GcsPrefix,
                    account.GcsCredentialsPath,
                    tokenStore: _tokenStore,
                    maxResumableChunkBytes: CurrentConfig.GcsResumableMaxChunkBytes,
                    pubSubSubscription: account.GcsPubSubSubscription)
                : throw new InvalidOperationException("GCS bucket must be configured."),
            "sftp" => !string.IsNullOrWhiteSpace(account.SftpHost) && !string.IsNullOrWhiteSpace(account.SftpUsername)
                ? new SftpProvider(
                    account.AccountId,
                    account.DisplayName,
                    account.SftpHost,
                    account.SftpPort,
                    account.SftpUsername,
                    account.SftpPrivateKeyPath,
                    account.SftpRemoteBasePath,
                    _tokenStore)
                : throw new InvalidOperationException("SFTP host and username must be configured."),
            _ => throw new NotSupportedException($"Provider '{account.ProviderId}' is not supported.")
        };
    }

    public async Task RefreshAccountAsync(string accountId, CancellationToken ct = default)
    {
        if (!_providers.TryGetValue(accountId, out var provider)) return;
        if (!_mountPaths.TryGetValue(accountId, out string? mountPath)) return;

        var rootItems = await provider.ListFolderAsync("root", ct);
        _metadataIndex.CacheFolderListing(accountId, "root", rootItems);
        ReconcileRemovedRootPlaceholders(mountPath, provider, rootItems);
        PopulatePlaceholders(mountPath, provider, rootItems);
        await _metadataIndex.CrawlAccountAsync(
            provider,
            mountPath,
            i => _placeholderManager.ResolveDisplayName(i, _unlockedMasterKey),
            ct: ct);
        await RefreshAccountQuotaAsync(accountId, provider, ct);
        RecalculateLocalStats();
        StatusChanged?.Invoke();
    }

    public async Task RefreshAccountQuotaAsync(
        string accountId,
        ICloudProvider? providerOverride = null,
        CancellationToken ct = default)
    {
        var provider = providerOverride ?? _providers.GetValueOrDefault(accountId);
        if (provider is null) return;
        if (!_quotaRefreshInFlight.TryAdd(accountId, 0)) return;

        try
        {
            var quota = await provider.GetStorageQuotaAsync(ct);
            if (quota is not null)
            {
                _accountQuotas[accountId] = quota;
            }
            else if (!_accountQuotas.ContainsKey(accountId))
            {
                _accountQuotas[accountId] = new CloudStorageQuota(
                    _metadataIndex.GetAccountTrackedBytes(accountId),
                    null,
                    IsEstimate: true);
            }
            _lastQuotaRefreshUtc[accountId] = DateTimeOffset.UtcNow;
            StatusChanged?.Invoke();
        }
        catch (CloudReauthRequiredException ex)
        {
            _accountStates[accountId] = "Re-sign in needed";
            _lastError = ex.Message;
            StatusChanged?.Invoke();
        }
        catch
        {
            // Keep prior cached quota or fallback estimate across transient offline states
        }
        finally
        {
            _quotaRefreshInFlight.TryRemove(accountId, out _);
        }
    }

    private void ScheduleQuotaRefresh(string accountId, ICloudProvider? provider = null, CancellationToken ct = default)
    {
        if (_lastQuotaRefreshUtc.TryGetValue(accountId, out var last) &&
            DateTimeOffset.UtcNow - last < TimeSpan.FromSeconds(5))
        {
            return;
        }
        _ = RefreshAccountQuotaAsync(accountId, provider, ct);
    }

    private void ReconcileRemovedRootPlaceholders(string mountPath, ICloudProvider provider, IReadOnlyList<CloudItem> remoteItems)
    {
        if (!Directory.Exists(mountPath)) return;

        var remoteNames = new HashSet<string>(
            remoteItems.Select(i => PlaceholderManager.SanitizeFileName(_placeholderManager.ResolveDisplayName(i, _unlockedMasterKey))),
            StringComparer.OrdinalIgnoreCase);

        foreach (string filePath in Directory.EnumerateFiles(mountPath))
        {
            try
            {
                var attrs = File.GetAttributes(filePath);
                if ((attrs & FileAttributes.ReparsePoint) == 0) continue;
                string name = Path.GetFileName(filePath);
                if (!remoteNames.Contains(name))
                {
                    if (_mounts.TryGetValue(provider.AccountId, out var mount))
                    {
                        var id = _placeholderManager.TryReadFileIdentity(filePath);
                        if (id is not null) mount.SuppressRemoteDelete(id.FileId);
                    }
                    File.Delete(filePath);
                }
            }
            catch
            {
                // Skip files currently open by Explorer or apps
            }
        }
    }

    public async Task RemoveAccountAsync(string accountId, CancellationToken ct = default)
    {
        if (_watchers.TryRemove(accountId, out var watcher))
            watcher.Dispose();

        if (_mounts.TryRemove(accountId, out var mount))
            mount.Dispose();

        if (_mountPaths.TryRemove(accountId, out string? mountPath))
            _registrar.Unregister(mountPath, accountId);

        if (_providers.TryRemove(accountId, out var provider))
        {
            await provider.RevokeAsync(ct);
            (provider as IDisposable)?.Dispose();
        }

        _metadataIndex.RemoveAccount(accountId);
        _accountStates.TryRemove(accountId, out _);
        _accountQuotas.TryRemove(accountId, out _);
        _lastQuotaRefreshUtc.TryRemove(accountId, out _);
        string folderKeyPrefix = $"{accountId}:";
        foreach (string key in _resolvedFolderIds.Keys.Where(k => k.StartsWith(folderKeyPrefix, StringComparison.OrdinalIgnoreCase)).ToList())
            _resolvedFolderIds.TryRemove(key, out _);
        await _metadataIndex.SaveAsync(ct);

        CurrentConfig.Accounts.RemoveAll(a => a.AccountId == accountId);
        await _configStore.SaveAsync(CurrentConfig, ct);
        RecalculateLocalStats();
        StatusChanged?.Invoke();
    }

    private void StartExplorerDropWatcher(string accountId, string mountPath)
    {
        var watcher = new FileSystemWatcher(mountPath)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.CreationTime | NotifyFilters.LastWrite | NotifyFilters.Size
        };

        watcher.Created += (sender, e) => QueueLocalCreationSync(accountId, mountPath, e.FullPath);
        watcher.Changed += (sender, e) => QueueLocalEditSync(accountId, mountPath, e.FullPath);
        watcher.Renamed += (sender, e) =>
        {
            if (Directory.Exists(e.FullPath))
            {
                QueueLocalCreationSync(accountId, mountPath, e.FullPath);
                return;
            }

            if (!File.Exists(e.FullPath))
                return;

            string ext = Path.GetExtension(e.FullPath);
            if (Array.Exists(IgnoredTempExtensions, t => ext.Equals(t, StringComparison.OrdinalIgnoreCase)))
                return;

            try
            {
                if ((File.GetAttributes(e.FullPath) & FileAttributes.ReparsePoint) == 0)
                    QueueLocalCreationSync(accountId, mountPath, e.FullPath);
            }
            catch
            {
                // Ignore transient file disappeared during atomic save
            }
        };

        watcher.EnableRaisingEvents = true;
        _watchers[accountId] = watcher;
    }

    private void QueueUnplacedLocalFiles(string accountId, string mountPath)
    {
        if (!Directory.Exists(mountPath)) return;

        var dirs = new Stack<string>();
        dirs.Push(mountPath);

        while (dirs.Count > 0)
        {
            string current = dirs.Pop();
            try
            {
                foreach (string file in Directory.EnumerateFiles(current))
                {
                    string ext = Path.GetExtension(file);
                    if (Array.Exists(IgnoredTempExtensions, t => ext.Equals(t, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    var attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        continue;

                    QueueLocalCreationSync(accountId, mountPath, file);
                }

                foreach (string sub in Directory.EnumerateDirectories(current))
                {
                    var subAttrs = File.GetAttributes(sub);
                    // Respect Cloud Filter invariant: never expand unpopulated offline placeholder directories at startup.
                    if ((subAttrs & FileAttributes.Offline) == 0)
                        dirs.Push(sub);
                }
            }
            catch
            {
                // Best-effort offline reconciliation scan
            }
        }
    }

    internal void QueueImmediatePlaceholderCloseSync(string accountId, string mountPath, string fullPath, FileIdentity identity)
    {
        string ext = Path.GetExtension(fullPath);
        if (Array.Exists(IgnoredTempExtensions, t => ext.Equals(t, StringComparison.OrdinalIgnoreCase)))
            return;

        if (!_pendingDrops.TryAdd(fullPath, 0))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!File.Exists(fullPath))
                    return;

                var attrs = File.GetAttributes(fullPath);
                if ((attrs & FileAttributes.Directory) != 0 || (attrs & FileAttributes.Offline) != 0)
                    return;

                // Re-entrancy guard: ignore closes triggered by UpdatePlaceholderAndDehydrate
                // after an upload completes and marks the placeholder IN_SYNC.
                if (_placeholderManager.IsPlaceholderInSync(fullPath))
                    return;

                string? dir = Path.GetDirectoryName(fullPath);
                string parentFolderId = string.IsNullOrEmpty(dir)
                    ? "root"
                    : await EnsureRemoteFolderChainAsync(accountId, mountPath, dir, CancellationToken.None);

                // Zero debounce, no WaitForFileReadyAsync: cldflt.sys guarantees writer handle is closed.
                EnqueueUpload(
                    fullPath,
                    accountId,
                    parentFolderId,
                    existingRemoteFileId: identity.FileId,
                    expectedGeneration: identity.Generation);
            }
            catch
            {
                // Ignore transient filesystem errors
            }
            finally
            {
                _pendingDrops.TryRemove(fullPath, out byte _);
            }
        });
    }

    private void QueueLocalEditSync(string accountId, string mountPath, string fullPath)
    {
        string ext = Path.GetExtension(fullPath);
        if (Array.Exists(IgnoredTempExtensions, t => ext.Equals(t, StringComparison.OrdinalIgnoreCase)))
            return;

        if (!_pendingDrops.TryAdd(fullPath, 0))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400);
                if (!File.Exists(fullPath) || !await WaitForFileReadyAsync(fullPath))
                    return;

                var attrs = File.GetAttributes(fullPath);
                if ((attrs & FileAttributes.Directory) != 0)
                    return;

                string? existingFileId = null;
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    if ((attrs & FileAttributes.Offline) != 0 || _placeholderManager.IsPlaceholderInSync(fullPath))
                        return;

                    existingFileId = _placeholderManager.TryReadFileIdentity(fullPath)?.FileId;
                }

                string? dir = Path.GetDirectoryName(fullPath);
                string parentFolderId = string.IsNullOrEmpty(dir)
                    ? "root"
                    : await EnsureRemoteFolderChainAsync(accountId, mountPath, dir, CancellationToken.None);

                EnqueueUpload(fullPath, accountId, parentFolderId, existingRemoteFileId: existingFileId);
            }
            catch
            {
                // Ignore transient editor locks
            }
            finally
            {
                _pendingDrops.TryRemove(fullPath, out byte _);
            }
        });
    }

    private void QueueLocalCreationSync(string accountId, string mountPath, string fullPath)
    {
        string ext = Path.GetExtension(fullPath);
        if (Array.Exists(IgnoredTempExtensions, t => ext.Equals(t, StringComparison.OrdinalIgnoreCase)))
            return;

        if (!_pendingDrops.TryAdd(fullPath, 0))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!await WaitForFileReadyAsync(fullPath))
                    return;

                var attrs = File.GetAttributes(fullPath);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    return;

                if ((attrs & FileAttributes.Directory) != 0)
                {
                    await Task.Delay(500);
                    if (!Directory.Exists(fullPath))
                        return;

                    attrs = File.GetAttributes(fullPath);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        return;

                    await EnsureRemoteFolderChainAsync(accountId, mountPath, fullPath, CancellationToken.None);
                    RecalculateLocalStats();
                    StatusChanged?.Invoke();
                    return;
                }

                string? dir = Path.GetDirectoryName(fullPath);
                string parentFolderId = string.IsNullOrEmpty(dir)
                    ? "root"
                    : await EnsureRemoteFolderChainAsync(accountId, mountPath, dir, CancellationToken.None);
                EnqueueUpload(fullPath, accountId, parentFolderId);
            }
            catch
            {
                // Ignore transient file access locks
            }
            finally
            {
                _pendingDrops.TryRemove(fullPath, out byte _);
            }
        });
    }

    internal static async Task<bool> WaitForFileReadyAsync(string filePath)
    {
        long? stableLength = null;
        for (int i = 0; i < 15; i++)
        {
            if (!File.Exists(filePath) && !Directory.Exists(filePath)) return false;
            try
            {
                var attrs = File.GetAttributes(filePath);
                if ((attrs & FileAttributes.ReparsePoint) != 0 || (attrs & FileAttributes.Directory) != 0)
                    return true;

                await using var probe = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                long currentLength = probe.Length;
                if (stableLength.HasValue && stableLength.Value == currentLength)
                    return true;

                stableLength = currentLength;
            }
            catch (IOException)
            {
                stableLength = null;
            }
            catch
            {
                return false;
            }

            await Task.Delay(150);
        }
        return false;
    }

    public async Task<string> EnsureRemoteFolderChainAsync(
        string accountId,
        string mountPath,
        string localDir,
        CancellationToken ct = default)
    {
        string normMount = Path.GetFullPath(mountPath).TrimEnd('\\');
        string normDir = Path.GetFullPath(localDir).TrimEnd('\\');
        if (string.Equals(normDir, normMount, StringComparison.OrdinalIgnoreCase) ||
            !normDir.StartsWith(normMount, StringComparison.OrdinalIgnoreCase))
        {
            return "root";
        }

        FileIdentity? existingId = _placeholderManager.TryReadFileIdentity(normDir);
        if (existingId is not null)
            return existingId.FileId;

        string rel = Path.GetRelativePath(normMount, normDir);
        if (rel == "." || string.IsNullOrEmpty(rel))
            return "root";

        if (!_providers.TryGetValue(accountId, out var provider))
            return "root";

        await _folderCreateLock.WaitAsync(ct);
        try
        {
            string currentParentId = "root";
            string currentLocal = normMount;
            foreach (string segment in rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (string.IsNullOrWhiteSpace(segment)) continue;
                currentLocal = Path.Combine(currentLocal, segment);
                string cacheKey = $"{accountId}:{currentLocal}";

                if (_resolvedFolderIds.TryGetValue(cacheKey, out string? cachedId))
                {
                    currentParentId = cachedId;
                    continue;
                }

                var dirIdentity = _placeholderManager.TryReadFileIdentity(currentLocal);
                if (dirIdentity is not null)
                {
                    _resolvedFolderIds[cacheKey] = dirIdentity.FileId;
                    currentParentId = dirIdentity.FileId;
                    continue;
                }

                string remoteFolderName = ResolveRemoteFolderName(accountId, segment);
                var siblings = await provider.ListFolderAsync(currentParentId, ct);
                CloudItem? match = FindMatchingRemoteFolder(siblings, segment, remoteFolderName);
                CloudItem remoteFolder = match ?? await provider.CreateFolderAsync(currentParentId, remoteFolderName, ct);

                if (Directory.Exists(currentLocal) && (File.GetAttributes(currentLocal) & FileAttributes.ReparsePoint) == 0)
                {
                    try
                    {
                        _placeholderManager.ConvertToPlaceholder(currentLocal, new FileIdentity
                        {
                            ProviderId = provider.ProviderId,
                            AccountId = accountId,
                            FileId = remoteFolder.Id,
                            IsEncrypted = remoteFolder.IsEncrypted,
                            PlaintextSize = 0,
                            FileSaltBase64 = remoteFolder.EncryptionSaltBase64
                        });
                    }
                    catch
                    {
                        // Non-fatal if path is outside a connected Cloud Filter root
                    }
                }

                string parentRel = Path.GetRelativePath(normMount, Path.GetDirectoryName(currentLocal) ?? normMount);
                if (parentRel == ".") parentRel = string.Empty;
                _metadataIndex.UpsertFolderEntries(
                    accountId,
                    normMount,
                    parentRel,
                    [remoteFolder],
                    item => _placeholderManager.ResolveDisplayName(item, _unlockedMasterKey));

                _resolvedFolderIds[cacheKey] = remoteFolder.Id;
                currentParentId = remoteFolder.Id;
            }

            return currentParentId;
        }
        finally
        {
            _folderCreateLock.Release();
        }
    }

    private void OnUploadCompleted(UploadTaskItem task, CloudItem uploaded)
    {
        bool reclaimedSpace = false;
        bool freedExternalSource = false;
        try
        {
            _metadataIndex.InvalidateFolderListing(task.AccountId, task.TargetParentFolderId);
            _readPipeline?.InvalidateFile(task.AccountId, uploaded.Id);

            if (_mountPaths.TryGetValue(task.AccountId, out string? mountPath) &&
                _providers.TryGetValue(task.AccountId, out var provider))
            {
                string normMount = Path.GetFullPath(mountPath).TrimEnd('\\');
                string normSource = Path.GetFullPath(task.LocalFilePath);
                bool insideMount = normSource.StartsWith(normMount + "\\", StringComparison.OrdinalIgnoreCase);

                if (insideMount && File.Exists(task.LocalFilePath))
                {
                    string parentDir = Path.GetDirectoryName(task.LocalFilePath) ?? mountPath;
                    string parentRel = Path.GetRelativePath(mountPath, parentDir);
                    if (parentRel == ".") parentRel = string.Empty;

                    _metadataIndex.UpsertFolderEntries(
                        task.AccountId,
                        mountPath,
                        parentRel,
                        [uploaded],
                        item => _placeholderManager.ResolveDisplayName(item, _unlockedMasterKey));
                    _ = _metadataIndex.SaveAsync();

                    var identity = new FileIdentity
                    {
                        ProviderId = provider.ProviderId,
                        AccountId = task.AccountId,
                        FileId = uploaded.Id,
                        IsEncrypted = uploaded.IsEncrypted || task.Encrypt,
                        PlaintextSize = uploaded.PlaintextSize ?? task.TotalBytes,
                        FileSaltBase64 = uploaded.EncryptionSaltBase64,
                        Generation = uploaded.Generation
                    };

                    var attrs = File.GetAttributes(task.LocalFilePath);
                    if ((attrs & FileAttributes.ReparsePoint) == 0)
                    {
                        _placeholderManager.ConvertToPlaceholder(task.LocalFilePath, identity);
                        _placeholderManager.DehydratePlaceholder(task.LocalFilePath);
                    }
                    else
                    {
                        _placeholderManager.UpdatePlaceholderAndDehydrate(task.LocalFilePath, identity, identity.PlaintextSize);
                    }
                    reclaimedSpace = true;
                }
                else if (!insideMount && !string.IsNullOrEmpty(uploaded.Id))
                {
                    string relDir = string.IsNullOrWhiteSpace(task.TargetMountRelativeDir)
                        ? string.Empty
                        : task.TargetMountRelativeDir;
                    string targetMountDir = string.IsNullOrEmpty(relDir)
                        ? mountPath
                        : Path.Combine(mountPath, relDir);

                    Directory.CreateDirectory(targetMountDir);
                    _placeholderManager.CreatePlaceholders(
                        targetMountDir,
                        provider.ProviderId,
                        task.AccountId,
                        [uploaded],
                        _unlockedMasterKey);
                    _metadataIndex.UpsertFolderEntries(
                        task.AccountId,
                        mountPath,
                        relDir,
                        [uploaded],
                        item => _placeholderManager.ResolveDisplayName(item, _unlockedMasterKey));
                    _ = _metadataIndex.SaveAsync();
                    reclaimedSpace = true;

                    if (task.DeleteSourceOnSuccess && File.Exists(task.LocalFilePath))
                    {
                        File.Delete(task.LocalFilePath);
                        freedExternalSource = true;
                        TryPruneEmptyMovedSourceDir(Path.GetDirectoryName(task.LocalFilePath), relDir);
                    }
                }
            }
        }
        catch
        {
            // Non-fatal: uploaded safely to cloud even if Explorer holds a transient handle
        }
        finally
        {
            if (_metrics is not null && task.TotalBytes > 0)
                _metrics.RecordCloudUpload(task.TotalBytes);
            RecalculateLocalStats();
            ScheduleQuotaRefresh(task.AccountId, null, _runCts?.Token ?? CancellationToken.None);
            string note = reclaimedSpace
                ? (freedExternalSource ? " (Moved · 0 B on disk)" : " (0 B on disk)")
                : string.Empty;
            LogActivity($"Uploaded {task.FileName}{(task.Encrypt ? " (Encrypted)" : "")}{note}");
            StatusChanged?.Invoke();
        }
    }

    private static void TryPruneEmptyMovedSourceDir(string? sourceDir, string targetMountRelativeDir)
    {
        if (string.IsNullOrWhiteSpace(sourceDir) || string.IsNullOrWhiteSpace(targetMountRelativeDir))
            return;

        int maxDepth = targetMountRelativeDir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Length;
        string? cur = sourceDir;
        for (int i = 0; i < maxDepth && !string.IsNullOrEmpty(cur); i++)
        {
            try
            {
                if (!Directory.Exists(cur) || Directory.EnumerateFileSystemEntries(cur).Any())
                    break;
                string? parent = Path.GetDirectoryName(cur);
                Directory.Delete(cur, recursive: false);
                cur = parent;
            }
            catch
            {
                break;
            }
        }
    }

    private void PopulatePlaceholders(string mountPath, ICloudProvider provider, IReadOnlyList<CloudItem> items)
    {
        _placeholderManager.CreatePlaceholders(
            mountPath,
            provider.ProviderId,
            provider.AccountId,
            items,
            _unlockedMasterKey);
    }

    internal void RecalculateLocalStats()
    {
        if (!Directory.Exists(CurrentConfig.SyncRootPath))
        {
            Interlocked.Exchange(ref _totalFiles, 0);
            Interlocked.Exchange(ref _spaceSavedBytes, 0);
            return;
        }

        int count = 0;
        long totalVirtualBytes = 0;
        var pendingDirs = new Stack<DirectoryInfo>();
        pendingDirs.Push(new DirectoryInfo(CurrentConfig.SyncRootPath));

        while (pendingDirs.Count > 0)
        {
            var dir = pendingDirs.Pop();
            try
            {
                foreach (var fi in dir.EnumerateFiles())
                {
                    try
                    {
                        count++;
                        totalVirtualBytes += fi.Length;
                    }
                    catch (IOException) when ((fi.Attributes & FileAttributes.Offline) != 0)
                    {
                        // Skip unhydrated Cloud Filter placeholders (ERROR_INVALID_NAME 0x8007007B)
                        continue;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Skip files we can't access (system protected or locked)
                        continue;
                    }
                    catch (Exception) when (fi.Exists == false)
                    {
                        // Skip files that vanished during enumeration (race condition or CFAPI placeholder)
                        continue;
                    }
                    catch (Exception) when ((fi.Attributes & FileAttributes.Offline) != 0)
                    {
                        // Skip files that are CFAPI offline placeholders (may throw on length read)
                        continue;
                    }
                    catch (Exception)
                    {
                        // Skip any other file access errors during enumeration
                        continue;
                    }
                }

                bool isSyncRootParent = string.Equals(
                    dir.FullName.TrimEnd('\\'),
                    CurrentConfig.SyncRootPath.TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase);

                foreach (var sub in dir.EnumerateDirectories())
                {
                    try
                    {
                        // Always descend into top-level mount folders (e.g. "Google Drive"); deeper, skip unpopulated offline placeholders.
                        if (isSyncRootParent || (sub.Attributes & FileAttributes.Offline) == 0)
                            pendingDirs.Push(sub);
                    }
                    catch (IOException) when ((sub.Attributes & FileAttributes.Offline) != 0)
                    {
                        // Skip unhydrated Cloud Filter placeholder directories (ERROR_INVALID_NAME 0x8007007B)
                        continue;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Skip directories we can't access
                        continue;
                    }
                    catch (Exception)
                    {
                        // Skip any other directory enumeration errors
                        continue;
                    }
                }
            }
            catch (IOException) when ((dir.Attributes & FileAttributes.Offline) != 0)
            {
                // Skip unhydrated Cloud Filter placeholder directories entirely
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                // Skip directories we can't access (could be system protected)
                continue;
            }
            catch (Exception)
            {
                // Ignore transient or inaccessible cloud placeholder enumeration errors
            }
        }

        Interlocked.Exchange(ref _totalFiles, count);
        Interlocked.Exchange(ref _spaceSavedBytes, totalVirtualBytes);
    }

    public string GetUniqueSubfolderName(string displayName)
    {
        string baseName = PlaceholderManager.SanitizeFileName(displayName);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "CloudDrive";

        var used = new HashSet<string>(
            CurrentConfig.Accounts.Select(a => string.IsNullOrWhiteSpace(a.SyncRootSubfolder) ? a.DisplayName : a.SyncRootSubfolder),
            StringComparer.OrdinalIgnoreCase);

        if (!used.Contains(baseName)) return baseName;
        int idx = 2;
        while (used.Contains($"{baseName} ({idx})"))
            idx++;
        return $"{baseName} ({idx})";
    }

    public async Task<(int Files, int Folders)> EnqueuePathsAsync(
        IEnumerable<string> localPaths,
        string accountId,
        string parentFolderId = "root",
        bool deleteSourceOnSuccess = false,
        CancellationToken ct = default)
    {
        int fileCount = 0;
        int folderCount = 0;
        foreach (string path in localPaths)
        {
            if (File.Exists(path))
            {
                if (EnqueueUpload(path, accountId, parentFolderId, targetMountRelativeDir: string.Empty, deleteSourceOnSuccess: deleteSourceOnSuccess) is not null)
                    fileCount++;
            }
            else if (Directory.Exists(path))
            {
                var (f, d) = await EnqueueDirectoryRecursiveAsync(path, accountId, parentFolderId, string.Empty, deleteSourceOnSuccess, ct);
                fileCount += f;
                folderCount += d;
            }
        }
        return (fileCount, folderCount);
    }

    private async Task<(int Files, int Folders)> EnqueueDirectoryRecursiveAsync(
        string localDir,
        string accountId,
        string parentFolderId,
        string parentMountRelativeDir,
        bool deleteSourceOnSuccess,
        CancellationToken ct)
    {
        if (!_providers.TryGetValue(accountId, out var provider))
            return (0, 0);

        string dirName = Path.GetFileName(localDir.TrimEnd('\\'));
        string remoteDirName = ResolveRemoteFolderName(accountId, dirName);
        var existing = await provider.ListFolderAsync(parentFolderId, ct);
        CloudItem remoteDir = FindMatchingRemoteFolder(existing, dirName, remoteDirName)
                              ?? await provider.CreateFolderAsync(parentFolderId, remoteDirName, ct);

        string relDir = string.IsNullOrEmpty(parentMountRelativeDir)
            ? dirName
            : Path.Combine(parentMountRelativeDir, dirName);

        if (_mountPaths.TryGetValue(accountId, out string? mountPath))
        {
            string localTargetParent = string.IsNullOrEmpty(parentMountRelativeDir)
                ? mountPath
                : Path.Combine(mountPath, parentMountRelativeDir);
            PopulatePlaceholders(localTargetParent, provider, [remoteDir]);
        }

        int files = 0;
        int folders = 1;
        foreach (string file in Directory.EnumerateFiles(localDir))
        {
            if (EnqueueUpload(file, accountId, remoteDir.Id, targetMountRelativeDir: relDir, deleteSourceOnSuccess: deleteSourceOnSuccess) is not null)
                files++;
        }
        foreach (string sub in Directory.EnumerateDirectories(localDir))
        {
            var (cf, cd) = await EnqueueDirectoryRecursiveAsync(sub, accountId, remoteDir.Id, relDir, deleteSourceOnSuccess, ct);
            files += cf;
            folders += cd;
        }
        return (files, folders);
    }

    private string ResolveRemoteFolderName(string accountId, string plainName)
    {
        var acc = CurrentConfig.Accounts.FirstOrDefault(a => a.AccountId == accountId);
        if (acc?.EncryptFolderNames == true && _unlockedMasterKey is { } masterKey)
            return _crypto.EncryptName(plainName, masterKey);
        return plainName;
    }

    private CloudItem? FindMatchingRemoteFolder(IReadOnlyList<CloudItem> siblings, string plainName, string remoteName)
        => siblings.FirstOrDefault(i =>
            i.IsFolder &&
            (string.Equals(_placeholderManager.ResolveDisplayName(i, _unlockedMasterKey), plainName, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(i.Name, remoteName, StringComparison.OrdinalIgnoreCase)));

    private void LogActivity(string message)
    {
        string entry = $"[{DateTime.Now:HH:mm:ss}] {message}";
        _activityLog.Enqueue(entry);
        while (_activityLog.Count > 25)
            _activityLog.TryDequeue(out _);
        ActivityLogged?.Invoke(entry);
    }

    public IReadOnlyList<string> GetRecentActivity()
        => _activityLog.Reverse().ToArray();

    public async Task AddGoogleDriveAccountAsync(
        string displayName,
        string clientId,
        string? clientSecret,
        bool encryptByDefault,
        bool encryptFolderNames = false,
        CancellationToken ct = default)
    {
        var account = new CloudAccountConfig
        {
            AccountId = Guid.NewGuid().ToString("N")[..12],
            ProviderId = "google-drive",
            DisplayName = displayName,
            ClientId = clientId,
            ClientSecret = clientSecret,
            SyncRootSubfolder = GetUniqueSubfolderName(displayName),
            EncryptUploadsByDefault = encryptByDefault,
            EncryptFolderNames = encryptFolderNames
        };

        await RegisterAndMountNewAccountAsync(account, ct);
    }

    public async Task AddDropboxAccountAsync(
        string displayName,
        string appKey,
        string? appSecret,
        bool encryptByDefault,
        bool encryptFolderNames = false,
        CancellationToken ct = default)
    {
        var account = new CloudAccountConfig
        {
            AccountId = Guid.NewGuid().ToString("N")[..12],
            ProviderId = "dropbox",
            DisplayName = displayName,
            ClientId = appKey,
            ClientSecret = appSecret,
            SyncRootSubfolder = GetUniqueSubfolderName(displayName),
            EncryptUploadsByDefault = encryptByDefault,
            EncryptFolderNames = encryptFolderNames
        };

        await RegisterAndMountNewAccountAsync(account, ct);
    }

    public async Task AddOneDriveAccountAsync(
        string displayName,
        string clientId,
        string? clientSecret,
        bool encryptByDefault,
        bool encryptFolderNames = false,
        CancellationToken ct = default)
    {
        var account = new CloudAccountConfig
        {
            AccountId = Guid.NewGuid().ToString("N")[..12],
            ProviderId = "onedrive",
            DisplayName = displayName,
            ClientId = clientId,
            ClientSecret = clientSecret,
            SyncRootSubfolder = GetUniqueSubfolderName(displayName),
            EncryptUploadsByDefault = encryptByDefault,
            EncryptFolderNames = encryptFolderNames
        };

        await RegisterAndMountNewAccountAsync(account, ct);
    }

    public async Task AddS3AccountAsync(
        string displayName,
        string endpointUrl,
        string bucket,
        string region,
        string accessKeyId,
        string secretAccessKey,
        bool encryptByDefault,
        bool encryptFolderNames = false,
        CancellationToken ct = default)
    {
        string accountId = Guid.NewGuid().ToString("N")[..12];
        await _tokenStore.SaveAsync(accountId, new OAuthTokenSet
        {
            AccessToken = secretAccessKey,
            ExpiresInSeconds = int.MaxValue
        }, ct);

        var account = new CloudAccountConfig
        {
            AccountId = accountId,
            ProviderId = "s3",
            DisplayName = displayName,
            S3Endpoint = endpointUrl.Trim().TrimEnd('/'),
            S3Bucket = bucket.Trim(),
            S3Region = string.IsNullOrWhiteSpace(region) ? "auto" : region.Trim(),
            S3AccessKeyId = accessKeyId.Trim(),
            SyncRootSubfolder = GetUniqueSubfolderName(displayName),
            EncryptUploadsByDefault = encryptByDefault,
            EncryptFolderNames = encryptFolderNames
        };

        await RegisterAndMountNewAccountAsync(account, ct);
    }

    public async Task AddSftpAccountAsync(
        string displayName,
        string host,
        int port,
        string username,
        string? passwordOrPassphrase,
        string? privateKeyPath,
        string? remoteBasePath,
        bool encryptByDefault,
        bool encryptFolderNames = false,
        CancellationToken ct = default)
    {
        string accountId = Guid.NewGuid().ToString("N")[..12];
        if (!string.IsNullOrEmpty(passwordOrPassphrase))
        {
            await _tokenStore.SaveAsync(accountId, new OAuthTokenSet
            {
                AccessToken = passwordOrPassphrase,
                ExpiresInSeconds = int.MaxValue
            }, ct);
        }

        var account = new CloudAccountConfig
        {
            AccountId = accountId,
            ProviderId = "sftp",
            DisplayName = displayName,
            SftpHost = host,
            SftpPort = port <= 0 ? 22 : port,
            SftpUsername = username,
            SftpPrivateKeyPath = string.IsNullOrWhiteSpace(privateKeyPath) ? null : privateKeyPath.Trim(),
            SftpRemoteBasePath = string.IsNullOrWhiteSpace(remoteBasePath) ? "/" : remoteBasePath.Trim(),
            SyncRootSubfolder = GetUniqueSubfolderName(displayName),
            EncryptUploadsByDefault = encryptByDefault,
            EncryptFolderNames = encryptFolderNames
        };

        await RegisterAndMountNewAccountAsync(account, ct);
    }

    public async Task AddGcsAccountAsync(
        string displayName,
        string bucketName,
        string? prefix,
        string? projectId,
        string? credentialsPath,
        bool encryptByDefault,
        bool encryptFolderNames = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(bucketName))
            throw new ArgumentException("GCS bucket name is required.", nameof(bucketName));

        string accountId = Guid.NewGuid().ToString("N")[..12];
        // Store credentials path - projectId is informational (not used for auth)
        // Credentials path will be used by GoogleCloudStorageProvider constructor
        var account = new CloudAccountConfig
        {
            AccountId = accountId,
            ProviderId = "gcs",
            DisplayName = displayName,
            GcsBucket = bucketName.Trim(),
            GcsPrefix = prefix?.Trim().TrimEnd('/') ?? string.Empty,
            GcsProjectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim(),
            GcsCredentialsPath = string.IsNullOrWhiteSpace(credentialsPath) ? null : credentialsPath.Trim(),
            SyncRootSubfolder = GetUniqueSubfolderName(displayName),
            EncryptUploadsByDefault = encryptByDefault,
            EncryptFolderNames = encryptFolderNames
        };

        await RegisterAndMountNewAccountAsync(account, ct);
    }

    private async Task RegisterAndMountNewAccountAsync(CloudAccountConfig account, CancellationToken ct)
    {
        CurrentConfig.Accounts.Add(account);
        await _configStore.SaveAsync(CurrentConfig, ct);
        try
        {
            await MountAccountAsync(account, ct);
        }
        catch (Exception ex)
        {
            _lastError = $"{account.DisplayName}: {ex.Message}";
            LogActivity($"Account setup failed: {ex.Message}");

            if (_watchers.TryRemove(account.AccountId, out var watcher)) watcher.Dispose();
            if (_mounts.TryRemove(account.AccountId, out var mount)) mount.Dispose();
            if (_mountPaths.TryRemove(account.AccountId, out string? mp)) _registrar.Unregister(mp, account.AccountId);
            if (_providers.TryRemove(account.AccountId, out var prov)) (prov as IDisposable)?.Dispose();

            CurrentConfig.Accounts.RemoveAll(a => a.AccountId == account.AccountId);
            await _configStore.SaveAsync(CurrentConfig, ct);
            throw;
        }
    }

    public IReadOnlyList<IndexedCloudEntry> SearchRemoteIndex(string query, int maxResults = 30)
        => _metadataIndex.Search(query, maxResults);

    public Task PinFileOfflineAsync(string localPath)
        => Task.Run(() => ApplyToFiles(localPath, _placeholderManager.HydratePlaceholder, includeOfflineSubdirs: true));

    public Task FreeUpSpaceAsync(string localPath)
        => Task.Run(() => ApplyToFiles(localPath, _placeholderManager.DehydratePlaceholder, includeOfflineSubdirs: false));

    private static void ApplyToFiles(string localPath, Action<string> action, bool includeOfflineSubdirs)
    {
        if (File.Exists(localPath))
        {
            action(localPath);
            return;
        }

        if (!Directory.Exists(localPath))
            return;

        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(localPath));
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            try
            {
                foreach (var fi in dir.EnumerateFiles())
                {
                    try { action(fi.FullName); }
                    catch { /* Skip non-placeholder or locked files */ }
                }

                foreach (var sub in dir.EnumerateDirectories())
                {
                    if (includeOfflineSubdirs || (sub.Attributes & FileAttributes.Offline) == 0)
                        pending.Push(sub);
                }
            }
            catch
            {
                // Skip offline or inaccessible directories
            }
        }
    }

    // Story 6: safe pin / hydrate / dehydrate helpers exposed for Gaming Mode / Folder Pinning.
    // Folder variants walk only populated folders (never unpopulated Offline placeholders)
    // so they never trigger unwanted hydration of cloud-only data.

    public Task PinFileAsync(string localPath, CancellationToken ct = default)
        => _placeholderManager.HydrateFileAsync(localPath, ct);

    public Task UnpinFileAsync(string localPath, CancellationToken ct = default)
        => _placeholderManager.UnpinFileAsync(localPath, ct);

    public Task DehydrateFileAsync(string localPath, CancellationToken ct = default)
        => Task.Run(() =>
        {
            _placeholderManager.DehydratePlaceholder(localPath);
        }, ct);

    public async Task PinFolderAsync(string localPath, CancellationToken ct = default)
    {
        if (File.Exists(localPath))
        {
            await _placeholderManager.HydrateFileAsync(localPath, ct);
            return;
        }
        if (!Directory.Exists(localPath)) return;

        foreach (string dir in _placeholderManager.WalkPopulatedFoldersSafe(localPath))
        {
            ct.ThrowIfCancellationRequested();
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await _placeholderManager.HydrateFileAsync(file, ct);
                }
                catch
                {
                    // Skip non-placeholder or locked files.
                }
            }
        }
    }

    public async Task UnpinFolderAsync(string localPath, CancellationToken ct = default)
    {
        if (File.Exists(localPath))
        {
            await _placeholderManager.UnpinFileAsync(localPath, ct);
            return;
        }
        if (!Directory.Exists(localPath)) return;

        foreach (string dir in _placeholderManager.WalkPopulatedFoldersSafe(localPath))
        {
            ct.ThrowIfCancellationRequested();
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await _placeholderManager.UnpinFileAsync(file, ct);
                }
                catch
                {
                    // Skip non-placeholder or locked files.
                }
            }
        }
    }

    public Task DehydrateFolderAsync(string localPath, CancellationToken ct = default)
    {
        if (File.Exists(localPath))
        {
            _placeholderManager.DehydratePlaceholder(localPath);
            return Task.CompletedTask;
        }
        if (!Directory.Exists(localPath)) return Task.CompletedTask;

        foreach (string dir in _placeholderManager.WalkPopulatedFoldersSafe(localPath))
        {
            ct.ThrowIfCancellationRequested();
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    _placeholderManager.DehydratePlaceholder(file);
                }
                catch
                {
                    // Skip non-placeholder or locked files.
                }
            }
        }
        return Task.CompletedTask;
    }

    public Task<(bool Exists, bool IsPlaceholder, bool IsPinned, bool IsFullyHydrated, long FileSize, long OnDiskSize)>
        GetHydrationStatusAsync(string localPath, CancellationToken ct = default)
        => Task.Run(() => _placeholderManager.GetHydrationStatus(localPath), ct);

    // ------------------------------------------------------------------
    // Rust engine sidecar (Phase 4, opt-in — zero regression when disabled/absent)
    // ------------------------------------------------------------------

    /// <summary>
    /// Starts the Rust <c>sora-engine.exe</c> sidecar when
    /// <see cref="SoraDriveConfig.UseRustEngine"/> is true and the executable is found.
    /// Returns false (and keeps the .NET engine) when disabled, absent, or unhealthy.
    /// Never throws.
    /// </summary>
    public async Task<bool> TryInitializeRustEngineAsync(CancellationToken ct = default)
    {
        if (!CurrentConfig.UseRustEngine)
            return false;
        if (_rustEngine is { IsRunning: true })
            return true;

        string? exe = RustEngineProcessManager.FindEngineExecutable();
        if (exe is null)
        {
            LogActivity("Rust engine requested but sora-engine.exe was not found; using .NET engine");
            return false;
        }

        try
        {
            _rustEngine ??= new RustEngineProcessManager(new RustEngineProcessManagerOptions { ExecutablePath = exe });
            await _rustEngine.StartAsync(ct);
            LogActivity($"Rust engine connected (pid {_rustEngine.ProcessId})");
            return true;
        }
        catch (Exception ex)
        {
            LogActivity($"Rust engine failed to start ({ex.Message}); using .NET engine");
            try { _rustEngine?.Dispose(); } catch { /* best effort */ }
            _rustEngine = null;
            return false;
        }
    }

    /// <summary>Cleanly shuts down the Rust sidecar, if one is running. Never throws.</summary>
    public async Task ShutdownRustEngineAsync(CancellationToken ct = default)
    {
        var rust = _rustEngine;
        _rustEngine = null;
        if (rust is null)
            return;
        try { await rust.ShutdownAsync(ct); }
        catch { /* best effort during shutdown */ }
        finally { rust.Dispose(); }
    }

    /// <summary>Best-effort mirror of a call to the Rust sidecar; swallowed when not connected.</summary>
    private async Task TryMirrorRustAsync(Func<RustEngineIpcClient, Task> action, CancellationToken ct = default)
    {
        var client = RustEngineClient;
        if (client is null || !IsRustEngineConnected)
            return;
        try { await action(client); }
        catch (Exception ex) { LogActivity($"Rust engine mirror failed ({ex.Message}); .NET engine unaffected"); }
    }

    private void TryMirrorRustFireAndForget(Func<RustEngineIpcClient, Task> action)
        => _ = TryMirrorRustAsync(action);

    // ------------------------------------------------------------------
    // Story 6: Storage Intelligence Engine & Gaming Mode passthroughs
    // ------------------------------------------------------------------

    /// <summary>Applies a workload profile via the Storage Intelligence Engine (mirrored to Rust when connected).</summary>
    public async Task SetWorkloadProfileAsync(WorkloadProfile profile, CancellationToken ct = default)
    {
        await _intelligence!.ApplyProfileAsync(profile, ct);
        await TryMirrorRustAsync(client => client.SetWorkloadProfileAsync(profile, ct), ct);
    }

    /// <summary>Persists the cache write mode (WriteBack / WriteThrough) to config.</summary>
    public Task SetWriteModeAsync(CacheWriteMode mode, CancellationToken ct = default)
    {
        CurrentConfig = CurrentConfig with { WriteMode = mode };
        return _configStore.SaveAsync(CurrentConfig, ct);
    }

    /// <summary>Pins a game for Gaming Performance Mode (mirrored to Rust when connected).</summary>
    public async Task PinGameAsync(string folderPath, string gameName, CancellationToken ct = default)
    {
        await _gamingMode!.PinGameAsync(folderPath, gameName, ct);
        await TryMirrorRustAsync(client => client.PinGameAsync(folderPath, gameName, ct), ct);
    }

    /// <summary>Unpins a previously pinned game (mirrored to Rust when connected).</summary>
    public async Task UnpinGameAsync(string folderPath, CancellationToken ct = default)
    {
        await _gamingMode!.UnpinGameAsync(folderPath, ct);
        await TryMirrorRustAsync(client => client.UnpinGameAsync(folderPath, ct), ct);
    }

    /// <summary>Verifies game launch readiness (hydration + integrity + disk space).</summary>
    public Task<GameReadinessReport> VerifyGameReadinessAsync(string folderPath, string gameName, CancellationToken ct = default)
        => _gamingMode!.VerifyGameReadinessAsync(folderPath, gameName, ct);

    /// <summary>Hydrates and warms game assets, reporting progress.</summary>
    public Task HydrateGameAsync(string folderPath, IProgress<GameReadinessReport>? progress = null, CancellationToken ct = default)
        => _gamingMode!.HydrateGameAsync(folderPath, progress, ct);

    /// <summary>
    /// Returns a genuine performance snapshot reflecting the active profile, detected
    /// workload, cache/storage metrics, and gaming state.
    /// </summary>
    public PerformanceSnapshot GetPerformanceSnapshot()
    {
        var cacheStats = _cache?.GetStats() ?? new CacheStats(
            0, CurrentConfig.MaxCacheBytes, 0, 0, 0, 0);
        long availableDisk = GetAvailableFreeSpace(CurrentConfig.SyncRootPath);

        return _metrics!.Snapshot(
            activeProfile: _intelligence?.ActiveProfile ?? CurrentConfig.WorkloadProfile,
            detectedWorkload: _intelligence?.DetectedWorkload ?? WorkloadType.General,
            backgroundSyncStatus: _uploadQueue?.StatusBackground ?? "Idle",
            gamingModeActive: _gamingMode?.IsGamingModeActive ?? false,
            activeGameProcess: _gamingMode?.ActiveGameProcess,
            cacheUsedBytes: cacheStats.TotalCacheBytes,
            cacheCapacityBytes: CurrentConfig.MaxCacheBytes,
            availableLocalDiskBytes: availableDisk,
            cachedFileCount: cacheStats.CachedChunkCount,
            pinnedFolderCount: _gamingMode?.PinnedGames.Count ?? 0);
    }

    private static long GetAvailableFreeSpace(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return long.MaxValue;
            return new DriveInfo(root!).AvailableFreeSpace;
        }
        catch
        {
            return long.MaxValue;
        }
    }

    public async Task<string?> CreateShareLinkForPathAsync(string localPath, CancellationToken ct = default)
    {
        var identity = _placeholderManager.TryReadFileIdentity(localPath);
        if (identity is null || !_providers.TryGetValue(identity.AccountId, out var provider))
            return null;

        return await provider.CreateShareLinkAsync(identity.FileId, ct);
    }

    public async Task<string?> GetWebViewLinkForPathAsync(string localPath, CancellationToken ct = default)
    {
        var identity = _placeholderManager.TryReadFileIdentity(localPath);
        if (identity is null || !_providers.TryGetValue(identity.AccountId, out var provider))
            return null;

        var meta = await provider.GetMetadataAsync(identity.FileId, ct);
        return meta?.WebViewLink;
    }

    public async Task UpdateSyncRootPathAsync(string newPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newPath))
            throw new ArgumentException("Sync root path cannot be empty.", nameof(newPath));

        string fullPath = Path.GetFullPath(newPath.Trim());
        Directory.CreateDirectory(fullPath);
        CurrentConfig = CurrentConfig with { SyncRootPath = fullPath };
        await _configStore.SaveAsync(CurrentConfig, ct);
        StatusChanged?.Invoke();
    }

    public async Task UpdateVideoBackdropAsync(bool enabled, CancellationToken ct = default)
    {
        CurrentConfig = CurrentConfig with { EnableVideoBackdrop = enabled };
        await _configStore.SaveAsync(CurrentConfig, ct);
    }

    public async Task UpdateManifestUrlAsync(string? manifestUrl, CancellationToken ct = default)
    {
        string? cleaned = string.IsNullOrWhiteSpace(manifestUrl) ? null : manifestUrl.Trim();
        CurrentConfig = CurrentConfig with { UpdateManifestUrl = cleaned };
        await _configStore.SaveAsync(CurrentConfig, ct);
    }

    public async Task UpdateVirtualDriveLetterAsync(string? driveLetter, CancellationToken ct = default)
    {
        string? cleaned = string.IsNullOrWhiteSpace(driveLetter) ? null : driveLetter.Trim();
        CurrentConfig = CurrentConfig with { VirtualDriveLetter = cleaned };
        await _configStore.SaveAsync(CurrentConfig, ct);
        StatusChanged?.Invoke();
    }

    public UploadTaskItem? EnqueueUpload(
        string localFilePath,
        string accountId,
        string parentFolderId = "root",
        bool? encrypt = null,
        string? existingRemoteFileId = null,
        string? targetMountRelativeDir = null,
        bool deleteSourceOnSuccess = false,
        string? expectedGeneration = null)
    {
        if (_uploadQueue is null) return null;
        var acc = CurrentConfig.Accounts.FirstOrDefault(a => a.AccountId == accountId);
        bool shouldEncrypt = encrypt ?? acc?.EncryptUploadsByDefault ?? CurrentConfig.EncryptionEnabled;
        return _uploadQueue.Enqueue(
            localFilePath,
            accountId,
            parentFolderId,
            shouldEncrypt && IsVaultUnlocked,
            existingRemoteFileId,
            targetMountRelativeDir,
            deleteSourceOnSuccess,
            expectedGeneration: expectedGeneration);
    }

    public IReadOnlyCollection<UploadTaskItem> GetUploadTasks()
        => _uploadQueue?.GetTasks() ?? [];

    public void CancelUpload(string taskId)
        => _uploadQueue?.Cancel(taskId);

    public bool RetryUpload(string taskId)
        => _uploadQueue?.Retry(taskId) ?? false;

    public int ClearFinishedUploads()
    {
        int removed = _uploadQueue?.ClearFinished() ?? 0;
        if (removed > 0) StatusChanged?.Invoke();
        return removed;
    }

    public async Task ClearCacheAsync(CancellationToken ct = default)
    {
        if (_cache is not null)
        {
            await _cache.ClearAsync(ct);
            StatusChanged?.Invoke();
        }
    }

    /// <summary>Verifies integrity of all cached blocks, purging any that fail authentication.</summary>
    public Task<ContentAddressedBlockStore.CacheIntegrityReport> VerifyCacheIntegrityAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var report = _cache is HybridCacheManager hcm
            ? hcm.VerifyAllBlocks()
            : new ContentAddressedBlockStore.CacheIntegrityReport();
        return Task.FromResult(report);
    }

    public async Task SetPausedAsync(bool paused)
    {
        _isPaused = paused;
        CurrentConfig = CurrentConfig with { IsSyncPaused = paused };
        await _configStore.SaveAsync(CurrentConfig);
        StatusChanged?.Invoke();
    }

    /// <summary>Pause background sync. Foreground user uploads continue.</summary>
    public void PauseBackgroundSync()
    {
        Interlocked.Exchange(ref _backgroundSyncPaused, 1);
        if (_uploadQueue is not null) _uploadQueue.PauseBackgroundSync();
        TryMirrorRustFireAndForget(client => client.PauseBackgroundSyncAsync());
        StatusChanged?.Invoke();
    }

    /// <summary>Resume background sync.</summary>
    public void ResumeBackgroundSync()
    {
        Interlocked.Exchange(ref _backgroundSyncPaused, 0);
        if (_uploadQueue is not null) _uploadQueue.ResumeBackgroundSync();
        TryMirrorRustFireAndForget(client => client.ResumeBackgroundSyncAsync());
        StatusChanged?.Invoke();
    }

    /// <summary>True when background sync is paused.</summary>
    public bool IsBackgroundSyncPaused =>
        Volatile.Read(ref _backgroundSyncPaused) == 1 || (_uploadQueue?.IsBackgroundSyncPaused ?? false);

    /// <summary>Enter offline mode: pending ops are queued safely, not failed/discarded.</summary>
    public void EnterOfflineMode()
    {
        Interlocked.Exchange(ref _offlineMode, 1);
        _networkHealth.MarkOffline();
        if (_uploadQueue is not null) _uploadQueue.EnterOfflineMode();
        TryMirrorRustFireAndForget(client => client.EnterOfflineModeAsync());
        StatusChanged?.Invoke();
    }

    /// <summary>Exit offline mode: queued ops resume automatically.</summary>
    public void ExitOfflineMode()
    {
        Interlocked.Exchange(ref _offlineMode, 0);
        if (_uploadQueue is not null) _uploadQueue.ExitOfflineMode();
        TryMirrorRustFireAndForget(client => client.ExitOfflineModeAsync());
        StatusChanged?.Invoke();
    }

    /// <summary>True when in offline mode.</summary>
    public bool IsOfflineMode =>
        Volatile.Read(ref _offlineMode) == 1 || (_uploadQueue?.IsOfflineMode ?? false);

    public async Task UpdateMaxCacheBytesAsync(long maxCacheBytes)
    {
        CurrentConfig = CurrentConfig with { MaxCacheBytes = maxCacheBytes };
        await _configStore.SaveAsync(CurrentConfig);
        if (_cache is not null)
        {
            (_cache as IDisposable)?.Dispose();
            _cache = new HybridCacheManager(
                CurrentConfig,
                metrics: _metrics,
                encryptionKey: _cacheKey,
                encryptAtRest: CurrentConfig.EncryptCacheAtRest);
            _readPipeline = new VirtualReadPipeline(_cache, _crypto, CurrentConfig.ReadAheadBytes, _metrics,
                new AdaptiveChunkEngine());
            _prefetchScheduler = new PrefetchScheduler(
                accountId => _providers.TryGetValue(accountId, out var p) ? p : null,
                _readPipeline,
                GetConcurrencyForProfile(CurrentConfig.WorkloadProfile));
            _readPipeline.PrefetchScheduler = _prefetchScheduler;
        }
        StatusChanged?.Invoke();
    }

    public SyncStatusSnapshot GetStatus()
    {
        var cacheStats = _cache?.GetStats() ?? new CacheStats(0, CurrentConfig.MaxCacheBytes, 0, 0, 0, 0);
        int activeUploads = _uploadQueue?.GetTasks().Count(t => t.State is UploadState.Queued or UploadState.Uploading or UploadState.Paused) ?? 0;
        int pendingSyncOps = _uploadQueue?.PendingTaskCount ?? 0;
        string backgroundStatus = _uploadQueue?.StatusBackground ?? "Idle";

        var snapshot = new SyncStatusSnapshot(
            IsConnected: !_mounts.IsEmpty,
            IsPaused: _isPaused,
            SpaceSavedBytes: Math.Max(0, Interlocked.Read(ref _spaceSavedBytes) - cacheStats.TotalCacheBytes),
            TotalFiles: _totalFiles,
            CacheUsedBytes: cacheStats.TotalCacheBytes,
            CacheMaxBytes: cacheStats.MaxCacheBytes,
            ActiveUploads: activeUploads,
            RecentFiles: _recentFiles.Reverse().ToArray(),
            LastError: _lastError)
        {
            BackgroundSyncStatus = backgroundStatus,
            ActiveTransfers = _activeTransfers,
            PendingSyncOps = pendingSyncOps,
            NetworkLatencyMs = _networkHealth.LatestRttMs
        };
        return snapshot;
    }

    private static int GetConcurrencyForProfile(WorkloadProfile profile)
        => profile switch
        {
            WorkloadProfile.Performance => 6,
            WorkloadProfile.Gaming => 4,
            WorkloadProfile.Creator => 4,
            WorkloadProfile.Developer => 2,
            WorkloadProfile.Offline => 2,
            _ => 4 // Balanced
        };

    private static byte[] SerializeWriteJournalRecord(WriteJournalRecord record)
        => JsonSerializer.SerializeToUtf8Bytes(record, s_writeJournalOptions);

    private static WriteJournalRecord DeserializeWriteJournalRecord(byte[] bytes)
        => JsonSerializer.Deserialize<WriteJournalRecord>(bytes, s_writeJournalOptions)
           ?? throw new InvalidDataException("Failed to deserialize write journal record.");

    private static readonly JsonSerializerOptions s_writeJournalOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public void Dispose()
    {
        // Rust sidecar first (best-effort clean IPC shutdown, then termination fallback).
        try { ShutdownRustEngineAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch { /* best effort during disposal */ }
        _runCts?.Cancel();
        foreach (var watcher in _watchers.Values)
            watcher.Dispose();
        _watchers.Clear();
        foreach (var mount in _mounts.Values)
            mount.Dispose();
        _mounts.Clear();
        foreach (var provider in _providers.Values)
            (provider as IDisposable)?.Dispose();
        _providers.Clear();
        (_cache as IDisposable)?.Dispose();
        _writeEngine?.Dispose();
        _writeJournal?.Dispose();
        _prefetchScheduler?.Dispose();
        _intelligence?.Dispose();
        try { _gamingMode?.StopWatcherAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch { /* best effort during disposal */ }
        _gamingMode?.Dispose();
        _metrics?.Dispose();
        _runCts?.Dispose();
    }
}
