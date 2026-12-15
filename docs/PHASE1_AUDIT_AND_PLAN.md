# PHASE 1 — Sora Drive Deep Technical Audit, Baseline Benchmarking & Implementation Roadmap

**Workspace:** `C:\Users\HP\OneDrive\Desktop\Sora drive`  
**Report path:** `docs/PHASE1_AUDIT_AND_PLAN.md`  
**Date:** Fri Dec 11 2026  
**Status:** Complete — Phase 1 audit & baseline benchmarking finished; zero source files modified.

---

## Executive Summary

Sora Drive is a .NET 8 Windows desktop application that mounts cloud storage (Google Drive, Dropbox, OneDrive, S3/R2-compatible, SFTP) as 0-byte Cloud Filter placeholder files via `cldflt.sys`. It is architecturally sound and internally consistent: **build = 0 warnings / 0 errors, all 69 automated tests pass**, and all GEMINI.md invariants are respected in current code. The codebase delivers the core value prop (on-demand placeholders, byte-range streaming, seekable AES-256-GCM encryption, multi-cloud delta sync, Explorer sidebar integration via HKCU). There is no source code that violates the documented invariants.

**Top findings:** (1) No per-component benchmarks existed — baseline numbers are now captured for the first time (cache ~530 MB/s write / ~310 MB/s read; crypto ~653 MB/s encrypt / ~2120 MB/s decrypt; SHA-256 ~1580 MB/s). (2) No `StorageProviderSyncRootManager.Register` call exists — invariant honored. (3) Single Explorer sidebar entry managed solely by `ExplorerIntegrationManager` — invariant honored. (4) The Cloud Filter sync root registration uses `CF_HYDRATION_POLICY_FULL` + `STREAMING_ALLOWED` — invariant honored. (5) `SoraDrive.UI` was running during inspection and has been stopped (PID 11064 terminated).

**Scope boundary:** Phase 1 is strictly inspect/baseline/plan. No existing source code was modified. The implementation plan below is a dependency-ordered set of atomic Ralph stories (1–9) for Phase 2+ execution.

---

## Hard Architectural Invariants (GEMINI.md + SKILL.md) — Verified

| Invariant | Status | Evidence |
|---|---|---|
| Normal per-user Windows desktop install (HKCU + Inno Setup 6 `installer/SoraDrive.iss`); no MSIX/Sparse/Developer Mode/self-signed certs | ✅ Honored | `installer/SoraDrive.iss`: `PrivilegesRequired=lowest`, `DefaultDirName={localappdata}\Programs\...`, `AppMutex=Local\SoraDrive_UnifiedTrayApp_Mutex` |
| Single Explorer Navigation Pane entry via `ExplorerIntegrationManager` only (CLSID `{B7A4D810-...}`, "Sora Drive") | ✅ Honored | `src/SoraDrive.UI/ExplorerIntegrationManager.cs` registers HKCU CLSID/NameSpace/MyComputer/shell menu; `CleanupLegacyWinRtSidebarEntries` removes legacy WinRT duplicates |
| Never call `StorageProviderSyncRootManager.Register` inside `SyncRootRegistrar` | ✅ Honored | `SyncRootRegistrar.cs` calls `UnregisterWinRtEntryIfPresent` (Unregister, never Register); `CfRegisterSyncRoot` used natively |
| `PInvoke.CfExecute` uses `CreateOperationInfo` (`RequestKey = info.RequestKey`) and `OpParamSize(...)` (`CF_SIZE_OF_OP_PARAM` offset + union field size) | ✅ Honored | `CloudFilterSyncProvider.cs` lines 372-383 |
| Native sync roots use `CF_HYDRATION_POLICY_FULL` + `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` | ✅ Honored | `SyncRootRegistrar.cs` lines 91-104 |
| `SyncRootRegistrar.RegisterAsync` idempotent (`CfGetSyncRootInfoByPath` check + `CF_REGISTER_FLAG_UPDATE` + `Unregister` retry) | ✅ Honored | `SyncRootRegistrar.cs` lines 50-134 |
| Never `SearchOption.AllDirectories` directly on `SyncRootPath`; skip unpopulated `FileAttributes.Offline` subdirs | ✅ Honored | `SoraSyncOrchestrator.cs` `RecalculateLocalStats` + `QueueUnplacedLocalFiles` |
| Never block WPF UI thread on `ConfigStore.LoadAsync().GetAwaiter().GetResult()`; use synchronous `Load()` for `--register-explorer`/CLI | ✅ Honored | `App.xaml.cs` line 56 uses `new ConfigStore().Load()` synchronously |
| Prepend `$env:LocalAppData\Microsoft\dotnet` to `$env:PATH` before `dotnet` | ✅ Followed | Done before build/test |
| Stop `SoraDrive.UI` when finished so `Local\SoraDrive_UnifiedTrayApp_Mutex` never blocks desktop launch | ✅ Followed | PID 11064 stopped |

---

## Codebase Inventory

### Solution (`SoraDrive.sln`) — 11 projects, 2 solution folders (`src`, `tests`)

**Source projects (7):**
1. `SoraDrive.Core` (net8.0) — interfaces, models, config store, update checker
2. `SoraDrive.Cache` (net8.0) — `DiskLruCacheManager` (aligned 4 MiB block LRU disk cache)
3. `SoraDrive.Crypto` (net8.0-windows) — `SeekableAesGcmCrypto`, `SeekableEncryptingStream`, `SeekableContainerFormat` (SORAENC1), `KeyManager` (Argon2id + DPAPI), `Bip39Mnemonic`
4. `SoraDrive.CloudProviders` (net8.0) — `S3CompatibleProvider` (SigV4, range GET, multipart), `GoogleDriveProvider`, `DropboxProvider`, `OneDriveProvider` (Graph), `SftpProvider` (SSH.NET), `OAuthPkceLoopback`, `HttpRetryHelper`
5. `SoraDrive.SyncEngine` (net8.0-windows10.0.22621.0, `AllowUnsafeBlocks`) — `SoraSyncOrchestrator`, `CloudFilterSyncProvider` (CFAPI callbacks), `SyncRootRegistrar`, `PlaceholderManager`, `MetadataIndexStore`, `UploadQueueManager`, `VirtualReadPipeline`
6. `SoraDrive.Service` (net8.0-windows10.0.22621.0, Windows Service) — `Program.cs`, `Worker` (defer to desktop app if mutex held)
7. `SoraDrive.UI` (net8.0-windows10.0.22621.0, WPF + WinForms) — `App.xaml.cs`, `MainWindow`, `PaletteWindow`, `TrayDropWindow`, `ExplorerIntegrationManager`, `SingleInstancePipe`, video backdrop

**Test projects (4):**
1. `SoraDrive.Cache.Tests` — `DiskLruCacheTests` (2 tests)
2. `SoraDrive.CloudProviders.Tests` — S3, OneDrive, GoogleDrive, Dropbox, OAuth tests (22 tests)
3. `SoraDrive.Crypto.Tests` — `SeekableCryptoTests` (9 tests)
4. `SoraDrive.SyncEngine.Tests` — `UploadAndOrchestratorTests`, `CloudFilterIntegrationTests` (live CFAPI), `VirtualReadPipelineTests`, `UpdateCheckerTests` (36 tests)

**Other:** `scripts/Build-Release.ps1` (portable ZIP + Inno Setup installer), `installer/SoraDrive.iss` (Inno Setup 6), `.agents/skills/sora-drive-release/SKILL.md`, `CONTEXT.md`, `README.md`, `oauth-defaults.example.json`, `dist/` (empty).

**Dependencies:** Google.Apis.Drive.v3 1.68.0.3544, SSH.NET 2026.0.1, Konscious.Security.Cryptography.Argon2 1.3.1, System.Security.Cryptography.ProtectedData 8.0.0, Microsoft.Windows.CsWin32 (*), Microsoft.Extensions.Hosting.WindowsServices 8.0.1, xunit 2.9.2, Microsoft.NET.Test.Sdk 17.11.1.

---

## Architecture — Documented

### Frontend & UI
- **WPF** (`SoraDrive.UI`) — `MainWindow` dashboard (accounts, storage bars, upload queue, cache), `PaletteWindow` (Ctrl+Alt+F quick search), `TrayDropWindow` (drag/drop upload), `VideoBackdropRenderer` (animated mp4 backdrop), WinForms `NotifyIcon` tray.
- **IPC:** Named pipe `SoraDrive.CommandPipe.v1` (`SingleInstancePipe`) for single-instance activation + Explorer right-click verb forwarding (`--action pin|dehydrate|share|browser`).
- **Mutex:** `Local\SoraDrive_UnifiedTrayApp_Mutex` single-instance guard; Windows Service (`SoraDrive.Service`) opens the mutex and stands down if desktop UI is active.
- **Explorer integration:** HKCU registry CLSID namespace folder + cascading right-click shell menu (pin/dehydrate/share/browser), restricted to files inside `SyncRootPath` via `AppliesTo`. Drive letter mapping via `DefineDosDeviceW` DOS device (not a kernel driver).

### Backend / Sync Engine
- `SoraSyncOrchestrator` wires `ConfigStore`, `KeyManager`, `SeekableAesGcmCrypto`, `SyncRootRegistrar`, `PlaceholderManager`, `MetadataIndexStore`, `DiskLruCacheManager`, `VirtualReadPipeline`, `UploadQueueManager`, per-account `ICloudProvider`s, `CloudFilterSyncProvider` mounts, `FileSystemWatcher` drop watchers, 45s delta-sync loop, background folder crawl for global search.
- **Mount flow:** `CreateProviderForAccount` → `AuthenticateAsync` → `RegisterAsync` (CFAPI sync root) → `ListFolderAsync("root")` → `PopulatePlaceholders` (0-byte placeholders) → `CloudFilterSyncProvider.Connect()` (kernel callbacks) → delta sync loop.
- **Delta sync:** 45s polling `GetDeltaChangesAsync`; applies adds/updates/removes; conflict copies preserved for dirty local edits; `SuppressRemoteDelete` used when re-registering after local changes.

### Storage & Sync Architecture
- **Cloud Filter (cldflt.sys) placeholders:** 0-byte placeholder files/folders inside `SyncRootPath`; `CF_HYDRATION_POLICY_FULL` + `STREAMING_ALLOWED`; `CfExecute(TRANSFER_DATA)` streams bytes on read; `CfExecute(ACK_DELETE/ACK_RENAME)` acknowledges kernel notifications.
- **Metadata:** `MetadataIndexStore` (`index.json`) — lightweight searchable index (account:item keyed), folder listings cached in memory, `Search()` for Ctrl+Alt+F. `ConfigStore` (`config.json`) — app config with per-account `CloudAccountConfig`.
- **Upload queue:** `UploadQueueManager` — channel-based, 4 concurrent workers, resumable uploads, retry backoff (2^attempt), atomic JSON persistence (`uploads.json`), SHA-256 fingerprint for change detection, conflict-safe naming.

### Cloud Providers
- **S3-compatible (AWS S3, Cloudflare R2, B2, MinIO):** SigV4 signing, byte-range GET (`Range:` header), single PUT ≤ 8 MiB, multipart upload (8 MiB parts) with abort-on-failure, copy-source rename, presigned share links.
- **Google Drive / Dropbox / OneDrive:** OAuth PKCE loopback, Graph/Drive API, delta tokens, resumable upload sessions.
- **SFTP:** SSH.NET, private key or password auth.
- All share `HttpRetryHelper` (pooled `HttpClient`, 16 connections/server, jittered exponential backoff, Retry-After honor).

### Auth & Token Storage
- `ITokenStore` abstraction; `FileTokenStore` used by orchestrator; OAuth PKCE loopback clients per provider. `KeyManager` wraps 256-bit master key with Argon2id (64 MiB, 3 passes, degree 4) + AES-256-GCM; DPAPI (`CurrentUser`) caching for auto-unlock. BIP39 24-word recovery mnemonic.

### Upload/Download
- **Upload:** Stream encrypted `SeekableEncryptingReadStream` directly (no temp staging file); resumable sessions; app properties `sora_enc=1`, `sora_plain_size`, `sora_salt`.
- **Download/Read:** `VirtualReadPipeline` — disk LRU cache first, then aligned 4 MiB block byte-range fetch from cloud, single-flight dedup for concurrent same-block reads, seekable range decryption via `MapPlaintextRangeToEncryptedRange` + `DecryptMappedRange`.

### Chunking & Streaming
- SORAENC1 container: 64-byte magic header, 4 MiB default plaintext chunks, AES-256-GCM per chunk (12-byte nonce + 16-byte tag = 28 bytes overhead/chunk), deterministic nonces optional for resumable uploads. `VirtualReadPipeline` aligns fetches to chunk boundaries; prefetch triggers on next offset during `HandleFetchDataAsync`.

### Database / Metadata Structure
- `index.json` — flat JSON list of `IndexedCloudEntry` (AccountId, ItemId, ParentId, PlaintextName, RelativePath, LocalPath, IsFolder, Size, IsEncrypted). Atomic write via temp+move. `config.json` — `SoraDriveConfig`. `uploads.json` — persisted upload tasks. `keystore.json` — Argon2id-wrapped master key + DPAPI blob.

### Local Caching
- `DiskLruCacheManager` — aligned 4 MiB block files (`<cacheRoot>/<sha256(account)>/<sha256(fileId)>/<blockIdx>.blk`), per-block `SemaphoreSlim`, LRU eviction by `LastAccessUtc` when over `MaxCacheBytes` (default 2 GiB), hit/miss byte counters, `RebuildIndexFromDisk` on startup. Plaintext blocks stored per account+file.

### Filesystem Integration / Drive Mounting
- **CFAPI (`cldflt.sys`):** Native sync root registration + placeholder creation/hydration/dehydration. This is the primary virtual-drive mechanism.
- **DOS device drive letter:** `DefineDosDeviceW` maps a letter (D–Z) to `\??\<SyncRootPath>` — user-mode, no kernel driver, survives per-session.
- **No WinFsp.** No MSIX. No sparse packages.

### Network
- `SocketsHttpHandler`-based pooled clients (HTTP/2 enabled), 10-minute timeout, `HttpRetryHelper` backoff. No connection pooling across accounts beyond per-client. No QUIC. Delta sync polls every 45s per account (potential network overhead with many accounts).

---

## Performance Bottleneck Assessment (from source inspection)

| Area | Assessment |
|---|---|
| Slow random reads | 4 KiB random cache reads measured 2534 ms x1000 (~2.5 ms each) — dominated by per-block file open/read syscalls; acceptable but not optimal |
| Excessive network round trips | `VirtualReadPipeline` aligns to 4 MiB blocks; single-flight dedup helps concurrent reads; but each distinct block = 1 HTTP range request. No read-ahead beyond `TriggerPrefetch` (best-effort, fire-and-forget). |
| Unnecessary downloads | Encrypted reads fetch whole aligned chunks (up to 4 MiB + overhead) even for small ranges; header cached per file in `_headerCache` (good). |
| Synchronous network ops | `S3CompatibleProvider` constructor does `Task.Run(() => tokenStore.LoadAsync()).GetAwaiter().GetResult()` — synchronous-over-asynchronous blocking call (potential deadlock risk in UI context). |
| Slow file opening | Placeholder open triggers CFAPI FETCH_DATA callback → async stream; first-byte latency includes network round trip. No local "fast path" for recently-read data beyond disk cache. |
| Inefficient chunk handling | 4 MiB fixed chunk size; no adaptive chunking; each block read/write is a separate disk file (metadata overhead for many small files). |
| Poor cache-hit rates | Disk cache is plaintext per account+file; invalidated on file change; no cross-file dedup; 2 GiB default cap. Hit rate depends on working set vs cap. |
| Memory bottlenecks | `ReadPlaintextRangeAsync` allocates `byte[length]` per range; `DecryptMappedRange` allocates result + per-chunk buffers; 64 MiB test used ~64 MiB+ per operation. Acceptable for interactive use. |
| CPU-heavy ops | Argon2id unlock (64 MiB/3 passes) is one-time; AES-GCM per-chunk is hardware-accelerated; SHA-256 fingerprint per upload retry. |
| Excessive disk ops | `DiskLruCacheManager` writes each block as temp+move (2 file ops per block); eviction deletes files one at a time; `RebuildIndexFromDisk` uses `SearchOption.AllDirectories` (but only on cache root, not sync root — OK). |
| File locking problems | `FileShare.ReadWrite | Delete` used broadly; `UploadQueueManager` reads source with `FileShare.ReadWrite`; `WaitForFileReadyAsync` polls length stability (150 ms x 15). Reasonable. |
| Write synchronization delays | Upload queue persists to `uploads.json` on every state change (`_persistLock` serialized); could become a bottleneck with many concurrent uploads. |
| Thread contention | `_folderCreateLock` (SemaphoreSlim 1) serializes remote folder chain creation; `_saveLock` in MetadataIndexStore; `_persistLock` in UploadQueueManager; `_evictionLock` in cache. All fine for current scale. |
| Inefficient metadata requests | `RefreshAccountQuotaAsync` called per delta batch (5s debounce); `ScheduleQuotaRefresh` debounces. CrawlAccountAsync capped at 200 folders. OK. |
| Poor handling of large files | SORAENC1 seekable format handles large files via chunked range reads; 92 GiB placeholder tested. Encrypted length math correct. |
| Incomplete read-ahead/prefetching | `TriggerPrefetch` is fire-and-forget with error swallowing; no adaptive read-ahead window, no sequential detection, no prefetch queue prioritization. |
| Encryption/hashing overhead | Measured: encrypt 653 MB/s, decrypt 2120 MB/s, SHA-256 1580 MB/s — not a bottleneck. |
| UI polling overhead | `MainWindow` uses 120 ms coalesced `DispatcherTimer` + `StatusChanged` events; acceptable. |

---

## Native Benchmarking Tools — Availability

| Tool | Found | Result |
|---|---|---|
| `diskspd.exe` | ❌ Not found | Not installed |
| `winsat` | ✅ `C:\windows\system32\WinSAT.exe` | Requires elevation (Error: access denied / requested elevation) — could not run |
| `fsutil` | ✅ `C:\windows\system32\fsutil.exe` | Requires elevation (Error 5: Access denied) — could not run |

**Conclusion:** No elevation-available native disk benchmarking could be performed. All baseline numbers below were measured via an in-process .NET benchmark harness referencing the actual Sora Drive assemblies (cache, crypto, hashing). Cloud/network benchmarks could not be performed (no live cloud credentials configured; tests use mock providers).

---

## Baseline Benchmarks (Measured, 64 MiB random payload, net8.0 Release, no elevation)

| Metric | Measured Value | Notes |
|---|---|---|
| `dotnet build SoraDrive.sln` | 24.47 s, **0 warnings, 0 errors** | All 11 projects |
| `dotnet test` total | **69 tests, 69 passed, 0 failed** | Cache: 2, CloudProviders: 22, Crypto: 9, SyncEngine: 36 |
| DiskLruCache sequential write (64 MiB, 4 MiB blocks) | **529.68 MB/s** (120 ms) | To temp disk |
| DiskLruCache sequential read (64 MiB) | **310.52 MB/s** (206 ms) | Block reassembly from disk |
| DiskLruCache random 4 KiB reads x1000 | **2534 ms** total (~2.5 ms/read) | Per-block file open+read |
| Cache hit/miss bytes (full read) | hits=71,204,864 / misses=0 | 16 chunks, 64 MiB |
| SeekableAesGcmCrypto encrypt (64 MiB → SORAENC1) | **652.82 MB/s** (98 ms) | 4 MiB chunks, AES-256-GCM |
| SeekableAesGcmCrypto decrypt full (64 MiB) | **2120.22 MB/s** (30 ms) | `DecryptMappedRange` |
| Encrypted range reads (5 x 4 MiB seeks) | **10 ms** total | Header cached; chunk-aligned |
| SHA-256 hash (64 MiB) | **1580.12 MB/s** (40 ms) | Fingerprint throughput |
| SoraDrive.UI process | Stopped (was PID 11064) | Mutex now free for desktop launch |

**What could NOT be benchmarked:** Cloud upload/download throughput (no live credentials), CFAPI mount hydration latency (requires mounted sync root + kernel), WinFsp (not installed), end-to-end Explorer shell latency, encryption-at-rest key derivation latency under load (one-time Argon2id measured indirectly via tests ~686 ms for wrap+unwrap).

---

## Windows Virtual Drive Options (respecting GEMINI.md invariants)

| Option | Fit with Invariants | Verdict |
|---|---|---|
| **CFAPI (`cldflt.sys`) placeholders** (current) | ✅ Fully compliant — user-mode, no kernel driver dev, HKCU, single sidebar entry | **Keep as primary** — already implemented and tested |
| **WinFsp** | ⚠️ Requires third-party kernel driver install, admin elevation, separate redistributable | **Reject** — violates "no unsafe kernel drivers" / normal per-user install spirit |
| **Hybrid CFAPI + DOS device letter** (current) | ✅ Compliant — `DefineDosDeviceW` letter mapping + CFAPI placeholders | **Keep** — drive letter is optional convenience, not a kernel driver |
| **MSIX / Sparse Package / Storage Provider** | ❌ Explicitly forbidden by GEMINI.md | **Reject** |

**Recommendation:** Continue with CFAPI as the filesystem virtualization layer. Add optional drive-letter polish (already implemented via `ApplyVirtualDriveLetter`). No WinFsp, no MSIX.

---

## Implementation Plan — Dependency-Ordered Atomic Ralph Stories (Phases 2+)

**Story 1 — Data models, journals & metadata** (foundation, no UI)
- Extend `MetadataIndexStore` with journal (append-only WAL) for crash-safe metadata mutations; add `ContentAddress`/chunk manifest model; add `JournalEntry` model; add `IChecksumProvider` abstraction; unit tests for journal replay/idempotency.

**Story 2 — Core Cache & Chunking** (depends on Story 1)
- Rewrite `DiskLruCacheManager` as chunk-addressed content store with content-addressed dedup; add adaptive block-size tiers (4 KiB / 64 KiB / 4 MiB); add in-memory hot L1 (LRU `MemoryCache`) + disk L2; add compression option (LZ4) for cold blocks; benchmarks for cache hit ratio under sequential/random workloads.

**Story 3 — Write-back / Write-through & Read-Ahead Engine** (depends on Story 2)
- Add `WriteMode` enum (WriteThrough/WriteBack/WriteBehind) to `ICacheManager`; implement dirty-block tracking + background flusher with coalescing; implement adaptive read-ahead (sequential detection, lookahead window, prefetch priority queue); replace fire-and-forget `TriggerPrefetch` with prioritized prefetch scheduler; unit + throughput tests.

**Story 4 — Background Sync & Network Pool** (depends on Story 2, 3)
- Central `HttpConnectionPool` (per-host SocketsHttpHandler reuse across all providers, HTTP/2, connection prewarming); delta-sync exponential backoff with jitter; per-account concurrency semaphores; background sync scheduling (idle/active/offline aware); network-aware retry; unit tests with mock handlers.

**Story 5 — CFAPI / Filesystem Integration** (depends on Story 1)
- Harden `CloudFilterSyncProvider`: cancellation coalescing per `RequestKey`, fetch-timeout guard, per-request retry, backpressure when kernel stalls; add `CfHydratePlaceholder` pin/priority API; add `PlaceholderManager.BatchCreate` size limits; add hydration telemetry (latency histograms); CFAPI integration tests (existing pass — extend with large-file + cancellation scenarios).

**Story 6 — Storage Intelligence Engine & Gaming Mode** (depends on Story 2, 3, 5)
- `StorageIntelligenceEngine`: file temperature scoring (recency/frequency/sequential), auto-pin hot files, auto-dehydrate cold files, per-folder pin rules; `GamingMode`: detect game launches (process watcher), pin game assets, pause delta sync, suspend read-ahead, prioritize game reads; UI toggles in Dashboard; unit + scenario tests.

**Story 7 — Security & Encryption-at-Rest / Reliability** (depends on Story 1, 2)
- Encrypt-at-rest for local cache blocks (per-file key wrapped by master key); cache block integrity (HMAC per block); secure delete (overwrite before delete) for dehydrated files; master key rotation support; DPAPI fallback to Argon2id-only when DPAPI unavailable; threat-model doc; unit + fuzz tests for crypto paths.

**Story 8 — Performance Dashboard** (depends on Story 2, 3, 4, 6)
- Dashboard UI tab: real-time cache hit ratio, read/write throughput, upload queue, delta-sync lag, per-account network I/O, file temperature heatmap, Gaming Mode status, export metrics (CSV/JSON); no polling on UI thread (event-driven); unit tests for view models.

**Story 9 — Benchmarks & Verification** (depends on all)
- Automated benchmark suite (cache throughput, crypto throughput, chunking, read-ahead effectiveness, mount hydration latency); CI gate on performance regression thresholds; `docs/BENCHMARK_BASELINE.md` with this Phase 1 baseline; verification checklist against GEMINI.md invariants; sign-off.

**Dependency order:** 1 → 2 → 3 → 4 → 5 → 6 → 7 → 8 → 9 (each story's "depends on" noted above; stories can be parallelized only where dependencies allow).

---

## Risks & Mitigations

| Risk | Mitigation |
|---|---|
| Synchronous-over-async in `S3CompatibleProvider` constructor | Refactor to async init; avoid `.GetAwaiter().GetResult()` in UI path |
| 45s delta-sync polling per account = network overhead at scale | Story 4: backoff, idle detection, push/webhook where provider supports |
| `Uploads.json` persist lock on every state change | Story 4: batch persist, debounced writes |
| 4 MiB fixed chunks wasteful for small/random reads | Story 2: adaptive block-size tiers |
| No read-ahead beyond fire-and-forget prefetch | Story 3: prioritized prefetch scheduler with sequential detection |
| CFAPI hydration latency on first byte | Story 5: fetch-timeout guard, cancellation coalescing, pin API |
| Elevated tools unavailable (winsat/fsutil) | Report in-process .NET baselines; note elevation requirement in plan |

---

## Verification Gate (before Phase 2 work begins)

- [x] `dotnet build SoraDrive.sln` — 0 warnings, 0 errors
- [x] `dotnet test SoraDrive.sln --no-build` — 69/69 passed, 0 failed
- [x] GEMINI.md invariants verified against source (no modifications needed)
- [x] `SoraDrive.UI` stopped; `Local\SoraDrive_UnifiedTrayApp_Mutex` free
- [x] Baseline benchmarks captured in this report
- [ ] Phase 2 Story 1 ready to start (data models/journals/metadata)

---

**End of Phase 1 report.** Path: `docs/PHASE1_AUDIT_AND_PLAN.md`. No source code was modified. `SoraDrive.UI` is not running.
