# Sora Drive Architecture

Sora Drive is a hybrid Cloud-SSD virtual drive for Windows 10/11 (`x64`) that combines a **.NET 8 WPF desktop application**, the **Windows Cloud Files Mini-Filter (`cldflt.sys`)**, and an optional **native Rust storage engine (`sora-engine`)**.

## Solution Components

### .NET 8 Projects (`src/`)

| Project | Role |
| :--- | :--- |
| `SoraDrive.Core` | Domain models (`CloudItem`, `SoraDriveConfig`, `CloudPreconditionFailedException`), `ConfigStore`, `AdaptiveChunkEngine`, `ChunkManifestStore`, `BandwidthLimiter`, `CrashSafeWriteAheadJournal`, `StorageMetricsCollector`, `UpdateChecker` |
| `SoraDrive.Crypto` | `SORAENC1` seekable AES-256-GCM streams, Argon2id key wrapping, Windows DPAPI `KeyManager`, `LocalCacheKeyProvider`, 24-word BIP39 recovery |
| `SoraDrive.Cache` | `HybridCacheManager` (L1 RAM `L1MemoryCache` + L2 disk `ContentAddressedBlockStore`), `CacheEntryMetadata`, pin/dirty-aware eviction |
| `SoraDrive.CloudProviders` | `GoogleCloudStorageProvider` (GCS JSON API v1), Google Drive, OneDrive, Dropbox, S3-compatible (SigV4), SFTP, `HttpConnectionPool`, `NetworkHealthMonitor`, single-flight OAuth PKCE |
| `SoraDrive.SyncEngine` | `CloudFilterSyncProvider` (`CfExecute` callbacks), `SyncRootRegistrar`, `PlaceholderManager`, `SoraSyncOrchestrator`, `UploadQueueManager`, `VirtualReadPipeline`, `WriteCacheEngine`, `PrefetchScheduler`, `SequentialAccessDetector`, `StorageIntelligenceEngine`, `GamingModeManager`, `RustEngineProcessManager`, `RustEngineIpcClient` |
| `SoraDrive.UI` | Liquid-glass WPF desktop + tray UI, `PerformanceDashboardViewModel`, `ExplorerIntegrationManager`, `SingleInstancePipe`, `LogRedaction` |
| `SoraDrive.Service` | Optional headless Windows service host |

### Rust Storage Engine (`rust/sora-engine/`)

`sora-engine.exe` is an optional native sidecar launched and managed by `RustEngineProcessManager` and queried over a current-user-ACL local named pipe (`RustEngineIpcClient`):

- **`cache`**: L1 memory + L2 CAS disk block store with pin/dirty/lease protection.
- **`chunk_manager`**: Adaptive `64 KiB` / `512 KiB` / `4 MiB` chunk planning.
- **`cloud_storage`**: GCS JSON API v1 + `308` resumable uploads + `ifGenerationMatch` preconditions over `reqwest` (`rustls-tls`).
- **`filesystem`**: Windows Cloud Filter (`cldflt.sys`) integration.
- **`gaming`**: Game folder pinning, hydration, readiness verification, and process detection.
- **`integrity`**: `SENC` AES-256-GCM block encryption/verification, SHA-256, DPAPI, and secure file deletion.
- **`journal`**: Crash-safe `WriteAheadJournal` with torn-tail detection and recovery.
- **`prefetch` / `scheduler` / `synchronization` / `telemetry`**: Sequential lookahead prefetching, 6 workload profiles, coalesced WriteBack/WriteThrough queues, and bounded-ring P50/P95/P99 latency metrics.

## Windows Shell & Cloud Filter Invariants

1. **Per-User Installation**: Registered in `HKCU` via Inno Setup 6 — no MSIX, Sparse Packages, or Developer Mode.
2. **Single Explorer Entry**: `ExplorerIntegrationManager` manages `HKCU\...\CLSID\{B7A4D810-4D3C-4B8F-9A12-5E2C8A7F1001}` (`"Sora Drive"`). `StorageProviderSyncRootManager.Register` is never called.
3. **Hydration Policy**: Sync roots use `CF_HYDRATION_POLICY_FULL` + `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` to avoid 60-second kernel stalls on `.NET`/PowerShell `CreateFile` calls while preserving 0-byte placeholders.
4. **Placeholder Detection**: `PlaceholderManager.GetHydrationStatus` inspects `FileAttributes.ReparsePoint`, `FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS` (`0x00400000`), and `FILE_ATTRIBUTE_RECALL_ON_OPEN` (`0x00040000`) before calling `CfGetPlaceholderInfo`.
