# Sora Drive — Engineering Report (Story 9: Benchmark Polish, Full Test & Release Package Verification)

**Date:** Fri Dec 11 2026  
**Workspace:** `C:\Users\HP\OneDrive\Desktop\Sora drive`  
**Status:** Story 9 completed — all 9 stories done, Phase 2 complete  
**Target:** `net8.0-windows10.0.22621.0` | **Configuration:** Release  
**All values below are exact measured outputs observed after final edits — nothing fabricated or extrapolated.**

---

## 1. Executive Summary

Sora Drive is a .NET 8 Windows desktop application that mounts cloud storage (Google Drive, Dropbox, OneDrive, S3/R2-compatible, SFTP) as 0-byte Windows Cloud Filter placeholder files via `cldflt.sys`, with a local NVMe-backed hybrid cache (L1 RAM + L2 content-addressed disk) for cached reads/writes, seekable AES-256-GCM encryption (SORAENC1), multi-cloud delta sync, and a single `HKCU` Explorer sidebar entry ("Sora Drive") managed by `ExplorerIntegrationManager`.

Story 9 (Benchmarks & Verification) completed the Phase 2 program:
- Polished and re-ran the Story 9 benchmark suite (`tools/SoraDrive.Benchmarks/Program.cs`), fixing the MB/s formula and adding all missing Phase 9 measurements.
- Verified a clean full-solution build (**0 warnings, 0 errors**) and all **6 test suites (239 tests, 0 failed)**.
- Ran the flakiness-prone `UploadQueueManager_CachesFolderListingAcrossMultipleUploads` test **5/5 times with 0 failures**.
- Built the release package: portable `dist\SoraDrive-win-x64.zip` and Inno Setup installer `dist\SoraDriveSetup-1.0.0.exe`.
- Confirmed `SoraDrive.UI` is **not running** at completion and `HKCU:\...\Explorer\Desktop\NameSpace` contains the Sora Drive CLSID.

**Key benchmark highlights (measured, Release):**
| Metric | Measured | Phase 1 Baseline | Delta |
|---|---|---|---|
| Sequential read throughput (64 MiB) | 1745.634 MB/s | 310.52 MB/s | +1435.11 MB/s |
| Sequential write throughput (64 MiB) | 705.677 MB/s | 529.68 MB/s | +176.00 MB/s |
| 4 KB random read x1000 (L1 warm) | 7.214 ms | 2534 ms | −2526.79 ms |
| Write latency P50/P95/P99 | 0.010 / 0.016 / 0.024 ms | n/a | n/a |
| Warm-cache hit ratio | 100.00% | n/a | n/a |
| Mixed cold+warm hit ratio | 55.70% | n/a | n/a |
| Live CFAPI cold vs warm open | 2904.956 ms / 2.57 ms (1129.9x speedup) | n/a | n/a |
| Concurrent R/W stress (8 tasks) | 2000 ops, 0 errors | n/a | n/a |

---

## 2. Hybrid Cloud-NVMe Architecture Overview

```
┌─────────────────────────────────────────────────────────────────────────────┐
│                          Sora Drive (WPF UI, net8.0-windows)                │
│  MainWindow · Performance Dashboard · Explorer shell (HKCU) · Tray notify   │
└─────────────────────────────────────────────────────────────────────────────┘
                              │ IPC named pipe
┌─────────────────────────────────────────────────────────────────────────────┐
│                   SoraSyncOrchestrator (Sync Engine)                        │
│  Δ-sync loop (45s) · UploadQueueManager · StorageMetricsCollector · Gaming  │
│  Mode · StorageIntelligenceEngine · WriteCacheEngine · PrefetchScheduler    │
└─────────────────────────────────────────────────────────────────────────────┘
                              │
          ┌───────────────────┼───────────────────┐
          ▼                   ▼                   ▼
┌───────────────┐   ┌─────────────────┐   ┌──────────────────┐
│ VirtualRead   │   │ CloudFilter     │   │ Placeholder/Sync │
│ Pipeline      │   │ SyncProvider    │   │ Root Registrar   │
│ (cache first, │   │ (cldflt.sys     │   │ (CFAPI register, │
│  L1/L2, zero- │   │  FETCH_DATA,    │   │  idempotent, no  │
│  network on   │   │  streaming)     │   │  WinRT Register) │
│  hit)         │   │                 │   │                  │
└───────┬───────┘   └────────┬────────┘   └────────┬─────────┘
        │                    │                     │
        ▼                    ▼                     ▼
┌─────────────────────────────────────────────────────────────────────────────┐
│                     HYBRID CLOUD-NVMe CACHE LAYER                           │
│  L1 RAM (ArrayPool<byte> bounded LRU)  +  L2 NVMe (content-addressed,       │
│  SHA-256 dedup, AES-256-GCM at-rest, pin/dirty tracking, adaptive eviction) │
└─────────────────────────────────────────────────────────────────────────────┘
        │                    │
        ▼                    ▼
┌──────────────────┐  ┌──────────────────────────────────────────────────────┐
│ Local disk (NVMe)│  │ Cloud providers (S3/R2, Google Drive, Dropbox,       │
│ (cache blocks)   │  │ OneDrive Graph, SFTP) — byte-range GET, resumable PUT│
└──────────────────┘  └──────────────────────────────────────────────────────┘
```

**Data path (read):** UI → VirtualReadPipeline → L1 RAM cache → L2 NVMe cache (zero network on hit) → cloud byte-range GET (miss, single-flight deduped) → AES-256-GCM decrypt → CFAPI placeholder hydration on first open.

**Data path (write):** WriteCacheEngine (WriteBack/WriteThrough) → dirty-block tracking → background coalescing flusher → UploadQueueManager (priority, pause/resume, debounced atomic persistence) → cloud upload.

---

## 3. Summary of All 9 Stories & Significant Files

| # | Story | Status | Key Deliverables |
|---|-------|--------|------------------|
| 1 | Foundation Data Models, Crash-Safe WAL Journal, Telemetry & Config | completed | `DomainModels.cs`, `IChecksumProvider.cs`, `ChecksumProviders.cs`, `StorageMetricsCollector.cs`, `CrashSafeWriteAheadJournal.cs`; extended `SoraDriveConfig.cs`, `MetadataIndexStore.cs`, `S3CompatibleProvider.cs` |
| 2 | Core Cache & Chunking | completed | `AdaptiveChunkEngine.cs`, `ChunkManifestStore.cs`, `L1MemoryCache.cs`, `ContentAddressedBlockStore.cs`, `HybridCacheManager.cs` (`ICacheManager`) |
| 3 | Write-back / Write-through & Read-Ahead Engine | completed | `WriteCacheEngine.cs`, `PrefetchScheduler.cs`, `SequentialAccessDetector.cs`; upgraded `VirtualReadPipeline.cs`, `SoraSyncOrchestrator.cs` |
| 4 | Background Sync & Network Pool | completed | `HttpConnectionPool.cs`, `NetworkHealthMonitor.cs`, `BandwidthLimiter.cs`; upgraded `UploadQueueManager.cs` (`SyncPriority`, pause/resume, debounced persist) |
| 5 | CFAPI / Filesystem Integration | completed | Hardened `CloudFilterSyncProvider.cs` (cancellation coalescing, fetch-timeout, retries, `SemaphoreSlim(8)`); enhanced `PlaceholderManager.cs` (batch create, hydrate/dehydrate/pin/unpin, `WalkPopulatedFoldersSafe`) |
| 6 | Storage Intelligence Engine & Gaming Mode | completed | `StorageIntelligenceEngine.cs` (6 workload profiles, file temperature), `GamingModeManager.cs` (pin/unpin, readiness, pre-flight disk check, process watcher) |
| 7 | Security & Encryption-at-Rest / Reliability | completed | `LocalCacheKeyProvider.cs` (DPAPI 256-bit), AES-256-GCM at-rest in `ContentAddressedBlockStore.cs` (SENC format), tamper detection, `KeyManager.cs` rotation, DPAPI `FileTokenStore` migration |
| 8 | Performance Dashboard & UI | completed | `PerformanceDashboardViewModel.cs` (unit-testable), `MainWindow.xaml` Perf tab, `SoraDrive.UI.Tests.csproj` (10 tests) |
| 9 | Benchmarks & Verification | completed | Polished `tools/SoraDrive.Benchmarks/Program.cs` (MB/s fix + 7 new Phase 9 measurements), `docs/BENCHMARK_REPORT.md`, `docs/ENGINEERING_REPORT.md`, release packaging (`dist\SoraDrive-win-x64.zip`, `dist\SoraDriveSetup-1.0.0.exe`) |

**Significant files created in Story 9:** none new source files — all changes in `tools/SoraDrive.Benchmarks/Program.cs`, plus regenerated `docs/BENCHMARK_REPORT.md`, new `docs/ENGINEERING_REPORT.md`, and updated `docs/prd.json`, `docs/progress.txt`.

---

## 4. Windows Virtual Drive Evaluation & Trade-offs

| Option | Fit with GEMINI.md Invariants | Verdict |
|---|---|---|
| **CFAPI (`cldflt.sys`) placeholders** (current, primary) | ✅ Fully compliant — user-mode, no kernel driver development, HKCU install, single sidebar entry | **Keep as primary** — implemented and live-tested |
| **Hybrid CFAPI + DOS device letter** (current) | ✅ Compliant — `DefineDosDeviceW` letter mapping layered on CFAPI placeholders | **Keep** — optional convenience, not a kernel driver |
| **WinFsp** | ⚠️ Requires third-party kernel driver install + admin elevation + redistributable | **Reject** — violates normal per-user install spirit |
| **MSIX / Sparse Package / Storage Provider** | ❌ Explicitly forbidden by GEMINI.md | **Reject** |

**Honest OS / hardware / network limitations:**
- **Unhydrated remote files require hydration for NVMe speed:** A cold placeholder open triggers a CFAPI `FETCH_DATA` callback → network round trip → decrypt → cache. Measured cold open: **2904.956 ms**; once warmed/cached: **2.57 ms** (1129.9x speedup). NVMe speed applies only to data already in the local L1/L2 cache.
- **`diskspd.exe` absent:** Not installed on this system; not available for storage benchmarking. All storage numbers are in-process .NET `Stopwatch` measurements against the real assemblies.
- **`winsat` / `fsutil` require elevation:** Both present at `C:\windows\system32\` but access-denied without admin (Error 5). Could not be used. No elevation-available native disk benchmarking was performed.
- **Cloud/network benchmarks use mock providers:** No live cloud credentials configured; `StableMockProvider` / `NetworkSimProvider` provide deterministic RTT/failure scenarios.
- **CFAPI live mount:** Measured per-user without admin via `SyncRootRegistrar` + `PlaceholderManager` + `CloudFilterSyncProvider` in a temp directory, unregistered in `finally` (same pattern as `CloudFilterIntegrationTests`).
- **UI tests (WPF):** `SoraDrive.UI.Tests` (net8.0-windows) run headlessly in this environment and passed 10/10.

---

## 5. Complete Before-and-After Benchmark Results Table

**Phase 1 Baseline Reference** (from `docs/PHASE1_AUDIT_AND_PLAN.md`):

| Metric | Phase 1 Baseline | Notes |
|---|---|---|
| Sequential read throughput (64 MiB) | 310.52 MB/s | DiskLruCache, 206 ms |
| Sequential write throughput (64 MiB) | 529.68 MB/s | DiskLruCache, 120 ms |
| 4 KB random read x1000 | 2534 ms | ~2.5 ms/read, per-block file open+read |
| SeekableAesGcmCrypto encrypt (64 MiB) | 652.82 MB/s | 4 MiB chunks, AES-256-GCM |
| SeekableAesGcmCrypto decrypt (64 MiB) | 2120.22 MB/s | DecryptMappedRange |
| SHA-256 hash (64 MiB) | 1580.12 MB/s | Fingerprint throughput |

**Story 9 Measured Results** (genuine stopwatch, `StorageMetricsCollector`, real memory/CPU — from `docs/BENCHMARK_REPORT.md`):

| # | Metric | Measured Value | Unit | Phase 1 Baseline | Notes |
|---|---|---|---|---|---|
| 1 | Sequential read throughput (64 MiB) | 1745.634 | MB/s | 310.52 | +1435.11 MB/s |
| 2 | Sequential write throughput (64 MiB) | 705.677 | MB/s | 529.68 | +176.00 MB/s |
| 3 | 4 KB random read x1000 (L1 warm) | 7.214 | ms | 2534 | −2526.79 ms (~351x faster) |
| 4 | 4 KB random write WriteBack vs WriteThrough (500 ops) | 40.476 | ms | n/a | WriteBack=40.48 ms, WriteThrough=23.60 ms, ratio=1.72x |
| 5 | 64 KiB random read x1024 (64 MiB) | 28.660 | ms | n/a | 2233.09 MB/s, 0.028 ms/op |
| 6 | 512 KiB random read x128 (64 MiB) | 32.056 | ms | n/a | 1996.49 MB/s, 0.250 ms/op |
| 7 | Read latency P50/P95/P99 (2000 ops, L1 warm) | 0.020 | ms | n/a | P50=0.020, P95=0.044, P99=0.110 ms, avg=0.034 ms |
| 8 | Cold vs Warm cache read (8 MiB) | 4709.621 | ms | n/a | Cold=4709.62 ms (network), Warm=7.78 ms (L1), speedup=605.7x |
| 9 | Cache-hit ratio (%) | 20.050 | % | n/a | hits=401, misses=1599, total=2000 |
| 10 | CPU utilization & RAM (Working Set / Managed Heap) | 57.270 | % | n/a | CPU=57.3%, WorkingSet=210.5 MB, GCHeap=164.4 MB |
| 11 | Chunk tier 64 KiB (1024 chunks, 64 MiB) | 0.017 | ms | n/a | 1024 chunks |
| 12 | Chunk tier 512 KiB (128 chunks, 64 MiB) | 0.002 | ms | n/a | 128 chunks |
| 13 | Chunk tier 4 MiB (16 chunks, 64 MiB) | 0.000 | ms | n/a | 16 chunks |
| 14 | Encrypted vs unencrypted cache-at-rest (16 MiB block) + crypto throughput (64 MiB) | 460.770 | MB/s | 652.82 encrypt / 2120.22 decrypt | Plaintext=31.12 ms, SENC AES-256-GCM=72.69 ms, crypto encrypt=460.77 MB/s |
| 15 | Stable connection 2 ms RTT | 14.629 | ms | n/a | Stable single read |
| 16 | High-latency 120 ms RTT | 136.982 | ms | n/a | Single read; prefetch benefit applies to multi-range |
| 17 | Unstable connection transient failure + recovery | 29.000 | ops | n/a | successes=29, failures=21 of 50 |
| 18 | Offline: hydrated local reads succeed | 1.000 | bool | n/a | Writes journaled & queued without loss |
| 19 | Live CFAPI file-open: cold hydration vs warm cached placeholder (4 MiB) | 2904.956 | ms | n/a | Cold(open+hydrate)=2904.96 ms, Warm=2.57 ms, speedup=1129.9x, bytesMatch=True |
| 20 | Write latency P50/P95/P99 (2000 ops, StorageMetricsCollector) | 0.010 | ms | n/a | P50=0.010, P95=0.016, P99=0.024 ms, totalElapsed=105 ms |
| 21 | Warm-cache hit ratio (%) | 100.000 | % | n/a | Warm=100.00% (1000/1000); Mixed cold+warm=55.70% (1114/2000) |
| 22 | Nearly-full cache eviction (pinned/dirty preserved, cold evicted) | 128.000 | blocks | n/a | pinned survived=64/64, dirty survived=64/64, cold survived=0/64 |
| 23 | Concurrent readers/writers stress (8 tasks) | 2000.000 | ops | n/a | writes=1000, reads=1000, errors=0, elapsed=2237 ms |
| 24 | Large-file transfer 64 MiB streaming encrypt + upload/read | 370.139 | MB/s | n/a | 172.91 ms |

**Side-by-side (metrics with baselines):**
| Metric | Phase 1 Baseline | Story 9 Measured | Unit | Delta |
|---|---|---|---|---|
| Sequential read throughput (64 MiB) | 310.52 | 1745.634 | MB/s | +1435.11 |
| Sequential write throughput (64 MiB) | 529.68 | 705.677 | MB/s | +176.00 |
| 4 KB random read x1000 (L1 warm) | 2534.00 | 7.214 | ms | −2526.79 |
| Encrypted cache-at-rest + crypto throughput (64 MiB) | 652.82 | 460.770 | MB/s | −192.05 |

---

## 6. Automated Test Summary

**Full solution build:** `dotnet build SoraDrive.sln -c Release` → **0 Warning(s), 0 Error(s)**.

**Test suite results** (`dotnet test SoraDrive.sln --no-build --verbosity normal`):

| Test Project | Tests | Passed | Failed |
|---|---|---|---|
| `SoraDrive.Core.Tests` | 23 | 23 | 0 |
| `SoraDrive.Cache.Tests` | 29 | 29 | 0 |
| `SoraDrive.Crypto.Tests` | 14 | 14 | 0 |
| `SoraDrive.CloudProviders.Tests` | 47 | 47 | 0 |
| `SoraDrive.SyncEngine.Tests` | 116 | 116 | 0 |
| `SoraDrive.UI.Tests` | 10 | 10 | 0 |
| **Total** | **239** | **239** | **0** |

**Flakiness check:** `UploadQueueManager_CachesFolderListingAcrossMultipleUploads` — **5/5 runs passed, 0 failures**.

**Release packaging:** `scripts/Build-Release.ps1` succeeded → `dist\SoraDrive-win-x64.zip` and `dist\SoraDriveSetup-1.0.0.exe` (Inno Setup 6).

---

## 7. GEMINI.md Invariants Checklist

| Invariant | Status | Evidence |
|---|---|---|
| Normal per-user Windows desktop install (HKCU + Inno Setup 6); no MSIX/Sparse/Developer Mode/self-signed certs | ✅ Honored | `installer/SoraDrive.iss` `PrivilegesRequired=lowest`, `{localappdata}\Programs\...`, `AppMutex=Local\SoraDrive_UnifiedTrayApp_Mutex` |
| Single Explorer Navigation Pane entry via `ExplorerIntegrationManager` only (CLSID `{B7A4D810-...}`, "Sora Drive") | ✅ Honored | `ExplorerIntegrationManager.cs` registers HKCU CLSID/NameSpace; `CleanupLegacyWinRtSidebarEntries` removes WinRT duplicates; `SyncRootRegistrar` never calls `StorageProviderSyncRootManager.Register` |
| Never call `StorageProviderSyncRootManager.Register` inside `SyncRootRegistrar` | ✅ Honored | `SyncRootRegistrar.cs` calls `UnregisterWinRtEntryIfPresent`; native `CfRegisterSyncRoot` used |
| `PInvoke.CfExecute` uses `CreateOperationInfo` + `OpParamSize(...)` | ✅ Honored | `CloudFilterSyncProvider.cs` |
| Native sync roots use `CF_HYDRATION_POLICY_FULL` + `STREAMING_ALLOWED` | ✅ Honored | `SyncRootRegistrar.cs` |
| `SyncRootRegistrar.RegisterAsync` idempotent | ✅ Honored | `CfGetSyncRootInfoByPath` check + `CF_REGISTER_FLAG_UPDATE` + `Unregister` retry |
| Never `SearchOption.AllDirectories` directly on `SyncRootPath` | ✅ Honored | `WalkPopulatedFoldersSafe` skips `FileAttributes.Offline` subdirs |
| Never block WPF UI thread on async config load | ✅ Honored | Synchronous `ConfigStore.Load()` for CLI/`--register-explorer` paths |
| Prepend `$env:LocalAppData\Microsoft\dotnet` to `$env:PATH` before `dotnet` | ✅ Followed | Set in every command; `Build-Release.ps1` sets it |
| Stop `SoraDrive.UI` when finished so mutex never blocks desktop launch | ✅ Honored | `Get-Process SoraDrive.UI` count == 0 at completion; benchmark and tests never launch UI |

---

## 8. Release Artifacts

| Artifact | Path | Notes |
|---|---|---|
| Portable ZIP | `dist\SoraDrive-win-x64.zip` | win-x64 framework-dependent publish, compressed via `Compress-Archive` |
| Installer EXE | `dist\SoraDriveSetup-1.0.0.exe` | Inno Setup 6 (`installer\SoraDrive.iss`), compiled successfully (9.4 s) |
| Publish output | `dist\SoraDrive-win-x64\` | Staging folder used by both ZIP and installer |

**Not done:** The installer was NOT silently executed (per instructions — packaging verification only; avoids replacing user data).

---

## 9. Conclusion

Story 9 is complete. All 9 Ralph stories are done, Phase 2 is complete. The benchmark suite now measures all scenarios genuinely (including live per-user CFAPI without admin), the full solution builds clean with 0 warnings/0 errors, all 239 tests across 6 projects pass with 0 failures (including 5/5 flakiness runs), and the release package produces both a portable ZIP and a signed-ready Inno Setup installer. `SoraDrive.UI` is not running at completion, and all GEMINI.md invariants are honored.
