# Sora Drive — Rust Migration Phase 1: Full Existing Codebase Audit & Migration Map

- **Phase:** 1 — audit & migration map only. **No source code was modified in this step.**
- **Output:** `docs/RUST_MIGRATION_AUDIT.md` (this file)
- **Date:** 2026-12-14
- **Inputs read:** `GEMINI.md`, `docs/BENCHMARK_REPORT.md` (Story 9, generated `2026-12-14T12:17:59Z`),
  `docs/FINAL_ACCEPTANCE_REPORT.md` (v1.0.0 Hybrid Cloud-SSD), plus prior audits cited where noted
  (`docs/PHASE1_AUDIT_AND_PLAN.md`, `docs/ENGINEERING_REPORT.md`) and direct source inspection of
  `src/`, `tests/`, `scripts/`, `installer/`, `tools/`, and `SoraDrive.sln`.
- **Host check at audit time:** `dotnet 8.0.428` present (`%LocalAppData%\Microsoft\dotnet` on PATH);
  `SoraDrive.UI` process count `0` at the end of inspection (GEMINI.md hygiene rule honored);
  `rustc` / `cargo` / `rustup` / MSVC or MinGW linkers **not found** — see §3.

> Truthfulness note on a headline number: the task brief cites "managed heap 164+ MB". The latest
> `docs/BENCHMARK_REPORT.md` row 10 actually measured **GCHeap = 232.3 MB, WorkingSet = 281.0 MB**;
> an earlier run recorded in `docs/ENGINEERING_REPORT.md` measured **GCHeap = 164.4 MB,
> WorkingSet = 210.5 MB**. Both runs are > 164 MB of managed heap. This audit cites the exact
> per-report numbers (§1.9) and never quotes 164 MB as the BENCHMARK_REPORT figure. GC *pause
> durations* were not measured by `docs/BENCHMARK_REPORT.md` (only heap/working-set sizes), so no
> pause-ms value is invented here.

---

## 1. Existing Codebase Inventory

### 1.1 Languages, frameworks, and toolchain

| Layer | Technology (evidence) |
|---|---|
| Runtime / language | **.NET 8**, **C# 12** (`Directory.Build.props`: `LangVersion 12.0`, `Nullable enable`, `ImplicitUsings enable`, `Deterministic true`). Target frameworks differ per project: `net8.0` (Core, Cache, CloudProviders), `net8.0-windows` (Crypto), `net8.0-windows10.0.22621.0` with `SupportedOSPlatformVersion 10.0.17763.0` (SyncEngine, UI, Service, SyncEngine/UI tests). |
| Desktop UI | **WPF** (`UseWPF=true`) + **WinForms tray** (`UseWindowsForms=true`, `WinForms.NotifyIcon` in `App.xaml.cs`) — both set in `src/SoraDrive.UI/SoraDrive.UI.csproj`; `OutputType=WinExe`, app icon `Assets\soradrive.ico`, bundled `Assets\backdrop.mp4` + 5 TTF fonts. |
| Native interop | **CsWin32 P/Invoke**: `Microsoft.Windows.CsWin32` (`Version="*"`, floating — flagged PARTIAL in FINAL_ACCEPTANCE §6) in `SoraDrive.SyncEngine`, driven by `src/SoraDrive.SyncEngine/NativeMethods.txt` (CFAPI surface, §1.5). Inline `DllImport` also used (`DefineDosDeviceW`, `CfSetPinState`, `SHChangeNotify`, `GetCompressedFileSizeW`). `AllowUnsafeBlocks=true` in SyncEngine and UI. |
| Installer | **Inno Setup 6** (6.7.3 at last compile, FINAL_ACCEPTANCE §9) — `installer/SoraDrive.iss`, per-user (`PrivilegesRequired=lowest`, `{localappdata}\Programs\Sora Drive`, `AppMutex=Local\SoraDrive_UnifiedTrayApp_Mutex`, LZMA2). |
| Build/release scripting | **PowerShell** — `scripts/Build-Release.ps1` (prepends `%LocalAppData%\Microsoft\dotnet` to PATH per GEMINI.md, `dotnet publish` win-x64, optional `signtool` Authenticode, portable ZIP, invokes ISCC if present). |
| Tests | **xUnit 2.9.2** + `Microsoft.NET.Test.Sdk 17.11.1` — 6 test projects (§1.11). Clean-run evidence: **282/282 passed** (FINAL_ACCEPTANCE §8, Run 2); Run 1 was 280 passed / 2 failed (flaky Gaming-readiness + WriteBack-retry — see §1.12). |
| Benchmarks | `tools/SoraDrive.Benchmarks` (console exe referencing Core/Cache/Crypto/CloudProviders/SyncEngine) generates `docs/BENCHMARK_REPORT.md` with genuine `Stopwatch` timing. |

NuGet dependencies actually referenced (from `*.csproj` files on disk):

| Package | Version | Used by |
|---|---|---|
| `Google.Apis.Drive.v3` | 1.68.0.3544 | CloudProviders (Google Drive) |
| `SSH.NET` | 2026.0.1 | CloudProviders (SFTP) |
| `System.Security.Cryptography.ProtectedData` | 8.0.0 | Core (DPAPI `ClientSecret`), CloudProviders, Crypto (DPAPI key sealing) |
| `Konscious.Security.Cryptography.Argon2` | 1.3.1 | Crypto (`KeyManager` Argon2id master-key wrap) |
| `Microsoft.Windows.CsWin32` | `*` (floating) | SyncEngine (CFAPI P/Invoke generation) |
| `Microsoft.Extensions.Hosting.WindowsServices` | 8.0.1 | Service (Windows Service host) |

### 1.2 Repository structure (inspected on disk)

- **7 source projects** under `src/`: `SoraDrive.Core`, `SoraDrive.Cache`, `SoraDrive.Crypto`,
  `SoraDrive.CloudProviders`, `SoraDrive.SyncEngine`, `SoraDrive.Service`, `SoraDrive.UI`.
- **6 test projects** under `tests/`: Cache, CloudProviders, Core, Crypto, SyncEngine, UI `.Tests`.
- **1 tool project**: `tools/SoraDrive.Benchmarks`.
- `scripts/Build-Release.ps1`, `installer/SoraDrive.iss`, `config.example.json`,
  `oauth-defaults.example.json`, `docs/` (audits, manuals, benchmark + acceptance reports).
- **Source size (excl. `obj/`+`bin/`): 71 `.cs`/`.xaml` files, 21,026 lines** —
  Cache 5 files/1,803 lines · CloudProviders 13/4,386 · Core 17/1,999 · Crypto 6/938 ·
  Service 2/56 · SyncEngine 12/6,135 · UI 16/5,709. Largest single files:
  `SoraSyncOrchestrator.cs` (1,932), `MainWindow.xaml.cs` (1,325), `MainWindow.xaml` (1,296),
  `GoogleCloudStorageProvider.cs` (930), `ContentAddressedBlockStore.cs` (922).
  (Full per-file table: Appendix A.)
- **Solution-file anomaly (recorded, not fixed in Phase 1):** `SoraDrive.sln` as inspected lists
  only 4 src projects (`Crypto`, `SyncEngine`, `Service`, `UI`) + the 6 test projects; `Core`,
  `Cache`, and `CloudProviders` exist on disk and build transitively through `ProjectReference`s.
  Phase 2 should reconcile the `.sln` explicitly rather than relying on transitivity.

### 1.3 Frontend architecture — `SoraDrive.UI` (WPF + WinForms tray)

| Component | File(s) | Role |
|---|---|---|
| `MainWindow` | `MainWindow.xaml` (1,296) + `MainWindow.xaml.cs` (1,325) | Main dashboard window: accounts, storage/upload status, settings incl. `PasswordBox` secret fields (`MainWindow.xaml:662,717,855` per FINAL_ACCEPTANCE §6). |
| `App` | `App.xaml` (636) + `App.xaml.cs` (424) | Application host: single-instance mutex (`Local\SoraDrive_UnifiedTrayApp_Mutex`), **WinForms `NotifyIcon` tray** (`App.xaml.cs:30,309`), CLI paths (`--register-explorer` uses synchronous `ConfigStore.Load()`, never blocks the UI thread — GEMINI.md), redacted logging via `App.LogApp`. |
| `PerformanceDashboardViewModel` | `ViewModels/PerformanceDashboardViewModel.cs` (307) | Decoupled `INotifyPropertyChanged` ViewModel taking only `PerformanceSnapshot`/`SyncStatusSnapshot`/pinned-games/readiness — **no HWND references**, unit-testable headless (`SoraDrive.UI.Tests`). This is the UI binding surface that Rust telemetry (§2.2 `telemetry/`) must feed unchanged. |
| `PaletteWindow` | `PaletteWindow.xaml` (260) + `.xaml.cs` (306) | Quick-search palette (Ctrl+Alt+F) over `MetadataIndexStore` results. |
| `TrayDropWindow` | `TrayDropWindow.xaml` (81) + `.xaml.cs` (78) | Tray drag-and-drop upload window. |
| `ExplorerIntegrationManager` | `ExplorerIntegrationManager.cs` (249) | **Sole owner of Explorer integration** (GEMINI.md): HKCU CLSID namespace `{B7A4D810-4D3C-4B8F-9A12-5E2C8A7F1001}` = "Sora Drive", right-click menus restricted to `SyncRootPath`, `CleanupLegacyWinRtSidebarEntries`, and **`DefineDosDeviceW`** drive-letter mapping (§1.5). |
| `SingleInstancePipe` | `SingleInstancePipe.cs` (135) | Named-pipe bridge `SoraDrive.CommandPipe.v1`: current-user SID ACL, **64 KiB command cap**, verb allow-list (`ACTIVATE`, `pin`, `dehydrate`, `share`, `browser`, `dashboard`, `search`) — the existing security pattern the new engine pipe (§2.2 `ipc/`) mirrors. |
| Supporting UI | `VideoBackdropRenderer.cs` (446, `backdrop.mp4`), `WindowBackdropHelper.cs` (36), `UiConverters.cs` (50), `LogRedaction.cs` (71, credential-pattern redaction + 5 MiB rotation) | Presentation only; no engine logic. |

### 1.4 Backend architecture — `SoraDrive.SyncEngine`, `SoraDrive.Service`, orchestrator

- **`SoraSyncOrchestrator`** (`SoraSyncOrchestrator.cs`, 1,932 lines — largest file in the repo) is the
  composition root: it wires `ConfigStore`, `KeyManager`, `SeekableAesGcmCrypto`, `SyncRootRegistrar`,
  `PlaceholderManager`, `MetadataIndexStore`, `HybridCacheManager`, `VirtualReadPipeline`,
  `UploadQueueManager`, `WriteCacheEngine` + `CrashSafeWriteAheadJournal<WriteJournalRecord>`,
  `PrefetchScheduler`, `AdaptiveChunkEngine`, `StorageIntelligenceEngine`, `GamingModeManager`,
  per-account `ICloudProvider`s, one `CloudFilterSyncProvider` mount per account, `FileSystemWatcher`
  drop folders, quota refresh, and the background delta-sync loop (45 s polling per
  `docs/PHASE1_AUDIT_AND_PLAN.md`). Mount flow: create provider → authenticate → `RegisterAsync`
  (CFAPI sync root) → list root → populate 0-byte placeholders → `CfConnectSyncRoot` → delta loop.
- **`SoraDrive.Service`** (`Program.cs` 11 lines + `Worker.cs` 45 lines, `Microsoft.NET.Sdk.Worker`):
  a `BackgroundService` that checks `Local\SoraDrive_UnifiedTrayApp_Mutex`; if the desktop UI holds it,
  the service stands by (no duplicate mounts), otherwise it initializes the same
  `SoraSyncOrchestrator` and starts all mounts. It references every src project **except UI**.
- The engine surface today is therefore *in-process*: UI, Service, and tests all host the orchestrator
  directly. There is no out-of-process engine boundary yet — creating one is the core of §2.

### 1.5 Filesystem implementation — Windows Cloud Files API (`cldflt.sys`)

- **`CloudFilterSyncProvider`** (`CloudFilterSyncProvider.cs`, 548 lines): `CfConnectSyncRoot`
  (`:139`) with callbacks `FETCH_DATA`, `CANCEL_FETCH_DATA`, `FETCH_PLACEHOLDERS`, `NOTIFY_DELETE`,
  `NOTIFY_RENAME`; bounded transfers (`MaxConcurrentTransfers = 8`), 30 s fetch-timeout guard,
  ≤2 retries, per-`RequestKey` cancellation map. Kernel callbacks are managed delegates kept alive in
  `_pinnedDelegates` so the GC can never collect the thunks — a structural .NET cost/risk the Rust port
  removes (§1.9, §2.2).
- **`SyncRootRegistrar`** (`SyncRootRegistrar.cs`, 128 lines): native `CfRegisterSyncRoot` with
  `CF_HYDRATION_POLICY_FULL` + `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` (not PARTIAL/
  PROGRESSIVE — avoids 60 s kernel stalls), idempotent (`CfGetSyncRootInfoByPath` check +
  `CF_REGISTER_FLAG_UPDATE` + unregister-and-retry), and `UnregisterWinRtEntryIfPresent` — it calls
  WinRT `StorageProviderSyncRootManager.Unregister` only, **never `.Register`** (GEMINI.md).
- **`PlaceholderManager`** (`PlaceholderManager.cs`, 528 lines): `CfCreatePlaceholders` /
  update / convert-to-placeholder / dehydrate / hydrate (incl. direct `CfSetPinState` P/Invoke,
  `CF_PIN_STATE_PINNED = 2`), 0-byte placeholder creation inside `SyncRootPath`.
- **CsWin32 surface** (`NativeMethods.txt`): `CfRegisterSyncRoot`, `CfUnregisterSyncRoot`,
  `CfGetSyncRootInfoByPath`, `CfConnectSyncRoot`, `CfDisconnectSyncRoot`, `CfCreatePlaceholders`,
  `CfUpdatePlaceholder`, `CfConvertToPlaceholder`, `CfExecute`, `CfReportProviderProgress`,
  `CfDehydratePlaceholder`, `CfHydratePlaceholder`, `CfGetPlaceholderInfo` + all `CF_*` structs/flags.
- **Drive letter:** `ExplorerIntegrationManager` (`:34,246,267`) maps a letter via `DefineDosDeviceW`
  (`\??\<SyncRootPath>`, per-session DOS device) — user-mode convenience, **not a kernel driver**.
- **Why WinFsp and MSIX are rejected (GEMINI.md, verbatim substance):**
  - *MSIX / Sparse Packages*: "`Never introduce MSIX/Sparse Packages, Windows Developer Mode
    requirements, or self-signed dev certificates`" (GEMINI.md:4) — Sora Drive is a normal per-user
    HKCU + Inno Setup 6 install.
  - *WinFsp*: requires a third-party kernel driver + admin elevation + redistributable, violating the
    normal per-user install spirit (`docs/ENGINEERING_REPORT.md:105`, `PHASE1_AUDIT_AND_PLAN.md:174`:
    "**Reject**").
  - *WinRT Storage Provider registration*: rejected beyond GEMINI.md:4 because `Register` creates
    duplicate sidebar entries across HKCU/WOW6432Node/HKLM and interferes with `CfUnregisterSyncRoot`
    (GEMINI.md:6).
  - Every `PInvoke.CfExecute` must use `CreateOperationInfo` (`RequestKey = info.RequestKey`) +
    `OpParamSize(...)` (GEMINI.md:9; implemented `CloudFilterSyncProvider.cs:510,525-595`) — this
    invariant must survive the Rust port in manual-struct form (§2.2).

### 1.6 Cache engine — `HybridCacheManager` (L1 + L2 CAS)

`HybridCacheManager` (`HybridCacheManager.cs`, 346 lines) implements `ICacheManager`
(`TryReadRangeAsync`/`WriteRangeAsync`/`InvalidateFileAsync`/`EvictIfNeededAsync`/`ClearAsync`/`GetStats`)
and tiers two stores (defaults: 2 GiB disk cap, 256 MiB RAM cap, 4 MiB blocks):

- **L1 `L1MemoryCache`** (`L1MemoryCache.cs`, 232 lines): bounded in-RAM hot cache, thread-safe
  `ConcurrentDictionary` + eviction lock, LRU+frequency eviction, sub-range reads from RAM,
  `ArrayPool<T>` buffers explicitly to avoid GC pressure.
- **L2 `ContentAddressedBlockStore`** (`ContentAddressedBlockStore.cs`, 922 lines): blocks stored at
  `cas/<2-hex-prefix>/<sha256>.chk` — identical content stored once (cross-file dedup) with refcounts,
  `Fastest` compression skipped when the sample is ≥85% of input size, and optional **AES-256-GCM
  encryption at rest**: on-disk package `[SENC][nonce 12B][tag 16B][ciphertext]` authenticating the
  SHA-256 content hash as AAD (`:23,217,296-312`). Key comes from `LocalCacheKeyProvider`
  (32-byte key sealed with DPAPI `CurrentUser`, `Crypto/LocalCacheKeyProvider.cs`).
- Legacy `DiskLruCacheManager.cs` (266) still exists as the pre-CAS disk LRU.
- **Index cost:** the CAS index (`cas-index.json`: `Dictionary<hash,path>` + pinned/dirty lists,
  `:44-49`) is saved by serializing the **entire** index with `JsonSerializer.Serialize(index)` +
  temp-file `File.Move` (`:957-958`) and loaded by whole-file `Deserialize` (`:972`) — O(total blocks)
  CPU/allocations/write-amplification per save, growing linearly with CAS population (§1.9).

### 1.7 Synchronization & I/O engines

| Engine | File (lines) | What it does today |
|---|---|---|
| `WriteCacheEngine` | `SyncEngine/WriteCacheEngine.cs` (571) | WriteBack/WriteThrough writes: journal-first (WAL `WriteJournalRecord`: seq/account/file/offset/block/content-hash/expected ETag+generation), dirty blocks pinned against eviction, background coalescing flusher, ETag/generation conflict check before overwrite, Ack journaled only after server confirm, exponential-backoff retry without losing dirty state. |
| `UploadQueueManager` | `SyncEngine/UploadQueueManager.cs` (684) | Channel-based upload queue (`Channel<UploadTaskItem>`), configurable concurrency, optional seekable encryption before upload, conflict-safe naming, priority (fg/normal/bg), pause/resume + offline-safe queuing, SHA-256 change fingerprint, debounced atomic `uploads.json` persistence. |
| `VirtualReadPipeline` | `SyncEngine/VirtualReadPipeline.cs` (267) | Cache-first reads → aligned cloud range fetch (default 4 MiB alignment), single-flight dedup (`_inFlightBlocks`), per-file header cache, seekable range decryption via `DecryptMappedRange`; optional `AdaptiveChunkEngine`; delegates prefetch to `PrefetchScheduler` when wired. |
| `PrefetchScheduler` | `SyncEngine/PrefetchScheduler.cs` (197) | Foreground reads bypass the queue and preempt; background prefetches via channel, bounded concurrency (ctor default 4), per-file cancellation of stale prefetches. |
| `SequentialAccessDetector` | `SyncEngine/SequentialAccessDetector.cs` (115) | Per-file history (last 8 accesses); detects sequential and strided patterns; lookahead scales 1→2→4→8 chunks, resets on pattern shift. |
| `AdaptiveChunkEngine` | `Core/AdaptiveChunkEngine.cs` (104) | Chunk tiers **64 KiB / 512 KiB / 4 MiB** selected by file size × `WorkloadType` × `WorkloadProfile` (tiny/random/dev → 64 KiB; sequential/large-transfer → large tiers). Manifests persisted by `ChunkManifestStore` (128, per-file JSON, temp+move). |
| `StorageIntelligenceEngine` | `SyncEngine/StorageIntelligenceEngine.cs` (391) | Classifies workloads (extension sets for gaming/video/dev + I/O samples), applies **6 workload profiles** (Balanced/Performance/Gaming/Creator/Developer/Offline — FINAL_ACCEPTANCE §5) via `GetTuningForProfile`, tracks file temperature/pins, proposes cold dehydration candidates **excluding pinned and dirty files**. |
| `GamingModeManager` | `SyncEngine/GamingModeManager.cs` (492) | Game pin/unpin + persistence, launch-readiness classification (hydrated/missing/corrupt), **passive process-name-only watcher** ("never touches process memory or anti-cheat"), pauses background sync + protects pinned blocks while active. Known caveat: Gaming tuning sets `OfflineOnly=false` and `_enterOfflineMode` is a dead seam (FINAL_ACCEPTANCE §5 **FAIL-by-design**) — the Rust port must decide this explicitly (§2.2). |

Supporting Core services: `CrashSafeWriteAheadJournal<T>` (303 — binary framed WAL:
`[SORA magic][version][type][seq][payload-len][payload][checksum]`, torn-tail truncation on replay,
`FileStream.Flush(true)` commit points at `:77,163,201,288,316,327`), `BandwidthLimiter` (180),
`StorageMetricsCollector` (184 — ring buffer of 4,096 latency samples, P50/P95/P99 nearest-rank),
`MetadataIndexStore` (282 — `index.json` + `index.json.wal` checkpointed mutations powering Palette search).

### 1.8 Google Cloud integration & other providers

- **`GoogleCloudStorageProvider`** (`CloudProviders/Gcs/GoogleCloudStorageProvider.cs`, 930 lines;
  `ProviderId="gcs"`): native GCS JSON API v1 (`storage.googleapis.com/storage/v1` + upload host).
  Generation/metageneration/ETag/MD5 parsed onto `CloudItem` (`ParseObject`); uploads create-only via
  `ifGenerationMatch=0`, updates/deletes generation-pinned, **HTTP 412 → `CloudPreconditionFailedException`**;
  range reads pinnable to one generation (no mixed-version bytes); resumable uploads in 256 KiB units
  with 308 status-query/resume + MD5 verify; auth via OAuth bearer (`ITokenStore`) or external
  service-account JSON exchanged through an RS256 signed-JWT grant (key file never embedded).
  Status per FINAL_ACCEPTANCE §3: mock-HTTP-verified PASS; **live bucket NOT TESTED** (no credentials/`gcloud` here).
- **`GoogleDriveProvider`** (598) + `GoogleOAuthPkceClient` (188): Drive API v3, resumable sessions, PKCE loopback.
- Other providers behind the same `ICloudProvider` interface (`Core/Interfaces/ICloudProvider.cs`, with
  optional `IGenerationAwareCloudProvider` / `IResumableCloudProvider` extensions): Dropbox (534),
  OneDrive/Graph (501), S3-compatible incl. SigV4 + multipart (520), SFTP/SSH.NET (377), plus shared
  `OAuthPkceLoopback` (170) and per-provider PKCE clients.
- **`HttpConnectionPool`** (144): per-origin pooled `SocketsHttpHandler` — HTTP/2, multiple H2
  connections, 5 min pooled lifetime, 2 min idle timeout, 16 connections/server, gzip, 10 min timeout.
- **`NetworkHealthMonitor`** (257): 1,024-sample RTT ring; Healthy ≤200 ms / HighLatency ≤1,000 ms /
  Degraded / Offline; classifies 429/timeout; feeds `StorageMetricsCollector.SetNetworkLatencyMs`;
  computes adaptive transfer concurrency per profile.

Crypto baseline for §1.8 formats: `SeekableAesGcmCrypto` (228) + `SeekableEncryptingStream` (227) +
`SeekableContainerFormat` (99) implement the **SORAENC1** seekable container (4 MiB default plaintext
chunks, AES-256-GCM, 12 B nonce + 16 B tag per chunk); `KeyManager` (197) wraps the master key with
Argon2id + DPAPI and BIP39 recovery (`Bip39Mnemonic`, 92).

### 1.9 Performance bottlenecks & baseline (exact numbers, `docs/BENCHMARK_REPORT.md`)

Headline reconciliation (Story 9 measured vs Phase 1 baseline vs physical SSD, rows 1–29):

| Metric | Phase 1 baseline | Upgraded Hybrid Cloud-SSD (Story 9) | Physical SSD baseline (`%TEMP%`) |
|---|---:|---:|---:|
| Sequential read 64 MiB | 310.52 MB/s | **1551.651 MB/s** | **1957.091 MB/s** (P50 latency 29.661 ms) |
| Sequential write 64 MiB | 529.68 MB/s | **93.712 MB/s** (incl. `Flush(true)`, single sample) | **554.938 MB/s** (P50 latency 113.808 ms) |
| 4 KiB random read ×1,000 | 2,534 ms (~2.5 ms/read) | **11.643 ms** (L1 warm) | **18.675 ms** (P50 0.011 ms/op) |
| 4 KiB random write ×500 | n/a | WriteBack 2,596.49 ms / WriteThrough 1,705.53 ms | Flush(false) **8.154 ms** · Flush(true) **398.244 ms** |
| Crypto encrypt 64 MiB (AES-256-GCM) | 652.82 MB/s | **484.161 MB/s** | — |
| Crypto decrypt 64 MiB | 2,120.22 MB/s | (Phase 1 figure stands) | — |
| SHA-256 64 MiB | 1,580.12 MB/s | (Phase 1 figure stands) | — |
| Cold vs warm cache read 8 MiB | n/a | Cold **16,704.18 ms** vs Warm 8.58 ms (1,947×) | — |
| Live CFAPI open 4 MiB | n/a | Cold hydrate **9,874.00 ms** vs warm re-open 3.14 ms (3,141.9×) | — |
| Read latency P50/P95/P99 (2,000 ops) | n/a | **0.022 / 0.037 / 0.067 ms** | — |
| Write latency P50/P95/P99 (2,000 ops) | n/a | 0.017 / 0.033 / **2.527 ms** (P99 outlier) | — |
| Cache-hit ratio | n/a | 20.05% cold-inclusive (401/2,000) · warm 100% · mixed 55.70% | — |
| Eviction under pressure | n/a | pinned 16/16 ✓ · dirty 16/16 ✓ · cold 0/16 (evicted) ✓ | — |
| Concurrent stress (8 tasks) | n/a | 2,000 ops, 0 errors, 6,192 ms | — |
| Large-file streaming encrypt+transfer 64 MiB | n/a | **274.185 MB/s** | — |

**CPU/RAM (row 10, exact): CPU 45.8%, WorkingSet = 281.0 MB, GCHeap (managed heap) = 232.3 MB**
in `docs/BENCHMARK_REPORT.md`; earlier `docs/ENGINEERING_REPORT.md` run: 57.3% / 210.5 MB / **164.4 MB**.
Either way the managed heap alone exceeds 164 MB under benchmark load — this is the GC-pressure evidence
for §2 (pause *durations* were not instrumented; heap size is the recorded proxy).

Bottleneck mechanics (source-verified):

1. **GC pressure on the kernel-callback path.** CFAPI callbacks are managed delegates that must be
   rooted (`_pinnedDelegates`), reads/decrypts allocate per-range `byte[]` buffers, and the benchmark
   harness shows a 232.3 MB managed heap / 281.0 MB working set. Any GC pause lands directly on a
   `CfExecute(TRANSFER_DATA)` kernel callback. Rust has no GC: callbacks are plain `extern "system"`
   functions over `Arc` state — **zero GC pauses on kernel callbacks** (§2.2 `filesystem/`).
2. **Per-block temp+move syscalls.** Every CAS block write does write-temp-then-`File.Move(tmp, path)`
   (`ContentAddressedBlockStore.cs:333,371`; legacy `DiskLruCacheManager.cs:151`) — multiple syscalls +
   metadata churn per 64 KiB–4 MiB block, amortized poorly at the small tier. Rust keeps atomic
   same-directory temp+rename (correctness still requires it) but removes per-block managed allocations
   and whole-index serialization around it.
3. **JSON index serialization overhead on large CAS counts.** Saving serializes the *entire*
   `cas-index.json` (`JsonSerializer.Serialize(index)`, `:957`) then moves it over the old file (`:958`);
   loading deserializes the whole file (`:972`). Cost is O(blocks) CPU + allocation + write amplification
   per save and grows without bound as the CAS grows — the clearest "replace with journaled/binary index"
   candidate (§2.2 `cache/` + `journal/`). Adjacent same-pattern costs: `MetadataIndexStore.index.json`,
   `UploadQueueManager.uploads.json` (indented JSON), `ChunkManifestStore` per-file JSON.
4. **Durability-bound hybrid sequential write:** 93.712 MB/s hybrid vs 554.938 MB/s physical median —
   `Flush(true)` per commit + journal fsync + per-block rename + encrypt on the write path
   (single-sample measurement; FINAL_ACCEPTANCE §7 rates the regression budget **PARTIAL**, no SLA claimed).
5. **Cold first-byte latency is network-bound:** 9.87 s cold CFAPI hydrate / 16.7 s cold 8 MiB read vs
   ~3–9 ms warm — prefetch quality (detector + scheduler), not local disk, decides perceived latency.
6. **Polling overhead:** 45 s per-account delta polling (PHASE1_AUDIT) scales linearly with accounts.
7. Native tools unavailable: `diskspd.exe` absent; `winsat`/`fsutil` require elevation
   (BENCHMARK_REPORT "Native Benchmarking Tool Limitations").

### 1.10 Dependency graph between projects

Verified from `*.csproj` `ProjectReference`s (arrows = "depends on"):

```
SoraDrive.Core            (leaf; only ProtectedData)
  ▲         ▲          ▲                    ▲
Cache    Crypto    CloudProviders        (each → Core)
  ▲         ▲          ▲        ▲
  └────┬────┴── SyncEngine ────┘   SyncEngine → Core, Cache, Crypto, CloudProviders (+ CsWin32 *)
       │            ▲     ▲
       └──── UI ────┘     │        UI → Core, Cache, Crypto, CloudProviders, SyncEngine (WPF+WinForms)
             Service ─────┘        Service → all src except UI (Worker hosts SyncEngine)

Tests:  Core.Tests→Core · Cache.Tests→Core+Cache · Crypto.Tests→Core+Crypto
        CloudProviders.Tests→Core+CloudProviders · SyncEngine.Tests→Core+Cache+Crypto+CloudProviders+SyncEngine
        UI.Tests→Core+UI
Tools:  SoraDrive.Benchmarks→Core+Cache+Crypto+CloudProviders+SyncEngine
```

Runtime shape today: `SoraDrive.UI` (tray/mutex owner) and `SoraDrive.Service` (standby unless the UI
mutex is free) both host `SoraSyncOrchestrator` **in-process**; the orchestrator owns one
`CloudFilterSyncProvider` CFAPI connection per mounted account. There is no IPC boundary between UI
and engine today (the only pipe is UI single-instance `SoraDrive.CommandPipe.v1`) — §2 introduces one.

### 1.11 Tests, scripts, installer

- **Tests:** 6 xUnit projects; clean-run evidence **282 passed / 0 failed** (Core 29, Cache 29,
  CloudProviders 55, Crypto 14, SyncEngine 137, UI 18 — FINAL_ACCEPTANCE §8 Run 2). CI excludes
  `Category=CloudFilter` (live-CFAPI tests do not gate CI — recorded blocker, §1.12).
- **`scripts/Build-Release.ps1`:** `dotnet publish` of `SoraDrive.UI` (win-x64, optional
  self-contained), optional `signtool` signing of UI + setup exe, portable ZIP
  (`dist\SoraDrive-win-x64.zip`), Inno Setup compile when ISCC is found. Last verified artifacts:
  ZIP 25,537,001 B / setup 23,633,834 B, both **NotSigned** in that session.
- **`installer/SoraDrive.iss`:** per-user Inno Setup 6 script (§1.1); `[Files]` copies the whole
  publish dir (`{#PublishDir}\*`, recurse) — relevant to §2.1's optional engine bundling;
  `[Run]` registers Explorer integration via `SoraDrive.UI.exe --register-explorer`;
  `[UninstallRun]` calls `--unregister-explorer`.

### 1.12 Acceptance snapshot & known limitations (must not regress; several are migration inputs)

From `docs/FINAL_ACCEPTANCE_REPORT.md` (**PARTIAL — CONDITIONAL PASS**, not unconditional sign-off):

1. Flaky `GamingModeManagerTests.VerifyGameReadinessAsync_…` (failed Run 1 + isolated re-run,
   passed Run 2) and a one-off WriteBack-retry count failure — real stability risk, reported not hidden.
2. **Live GCS NOT TESTED** (no credentials/`gcloud`); GCS is mock-HTTP-verified only (§3).
3. **Install/upgrade NOT TESTED** — installer compiles (PASS) but was not executed; silent install,
   upgrade-over-existing, uninstall all NOT TESTED (§9).
4. **Unsigned artifacts + no runtime Authenticode** — trust rests on HTTPS + mandatory SHA-256 only;
   `Microsoft.Windows.CsWin32 Version="*"` still floating (§6).
5. `Category=CloudFilter` excluded from CI — live-CFAPI tests don't gate (§8/§9 blockers).
6. Gaming `OfflineOnly=false` by design; `_enterOfflineMode` seam dead — do not market Gaming as offline (§5).
7. Hybrid sequential-write single sample (93.712 MB/s) far below physical median — variance, no budget gate (§7).
8. NOT TESTED harnesses still absent: `MemoryMappedFile` over placeholder, concurrent same-file writers,
   arbitrary-seek through a live placeholder, real process-kill recovery, real ENOSPC (§2/§8).

---

## 2. Migration Map — What Moves to Rust vs. What Remains in C#/.NET

### 2.1 Keep in C#/WPF (unchanged UI & shell)

| Keep | Why it stays |
|---|---|
| `SoraDrive.UI` — `MainWindow` (+`.xaml`), `PaletteWindow`, `TrayDropWindow`, `App` tray (`NotifyIcon`), `VideoBackdropRenderer`, `WindowBackdropHelper`, `UiConverters`, `LogRedaction` | WPF/WinForms presentation is the product's shell; nothing in the Rust engine replaces XAML, the tray, or the video backdrop. |
| `ExplorerIntegrationManager` | **GEMINI.md invariant:** the single Explorer Navigation Pane entry (`{B7A4D810-…}`) and right-click menus are managed *exclusively* here via HKCU. The Rust engine must never register Explorer entries or call `StorageProviderSyncRootManager.Register` either (§1.5). `DefineDosDeviceW` letter mapping stays here initially. |
| `SingleInstancePipe` (`SoraDrive.CommandPipe.v1`) | Existing UI single-instance/verb pipe stays untouched and distinct from the new engine pipe (`\\.\pipe\SoraDrive.Engine.v1`, §2.2 `ipc/`) — different name, different purpose, same hardening pattern (current-user SID ACL, 64 KiB cap, verb allow-list). |
| `PerformanceDashboardViewModel` UI bindings | The ViewModel and its XAML bindings are unchanged; only its *data source* changes — snapshots arrive over the engine IPC instead of in-process `StorageMetricsCollector` (§2.2 `telemetry/`). |
| `installer/SoraDrive.iss` | **Updated only to optionally bundle `sora-engine.exe`** (e.g. copied into the publish dir by `Build-Release.ps1` before ZIP/ISCC, flowing through the existing recursive `[Files]` rule, or an explicit optional `Source:` line). Per-user `PrivilegesRequired=lowest`, mutex, HKCU tasks all unchanged. No MSIX, no elevation. |
| Deferred (stay C#, revisit per-phase) | OAuth PKCE loopback + browser UX (`OAuthPkceLoopback`, per-provider PKCE clients — browser interaction is UI-shell work; tokens are handed to the engine through IPC, §2.2 `ipc/`); `UpdateChecker` (HTTPS+SHA-256 flow unaffected); Dropbox/OneDrive/S3/SFTP providers (GCS first per §2.2 `cloud_storage/`, others after parity); `SoraDrive.Service` host (becomes a thin standby/shim or retires only after the Rust engine proves out — decision recorded Phase 2, no deletion in Phase 1); `ConfigStore` UI-side `Load()` remains the CLI/`--register-explorer` path per GEMINI.md. |

**Boundary rule:** C# keeps *presentation, Explorer registry, tray, windows, and user interaction*;
Rust takes *every hot-path byte*: kernel callbacks, cache, crypto, journaling, cloud transport, sync.
The C# `Core`/`Cache`/`Crypto`/`CloudProviders`/`SyncEngine` assemblies remain buildable and 100%
functional until the Rust engine passes parity gates (§2.3) — migration is opt-in per capability with
fallback to the in-process .NET engine when `sora-engine.exe` is absent (§3).

### 2.2 Migrate incrementally to Rust — `rust/sora-engine`

Proposed Cargo workspace (to be created in Phase 2+, §3):

```
rust/
  Cargo.toml                 # workspace
  sora-engine/               # binary crate sora-engine.exe
    Cargo.toml               # pinned deps incl. windows crate (features: Win32_Storage_CloudFilters, …)
    src/
      main.rs                # entry: init telemetry, ipc server, mount lifecycle
      filesystem/            # CFAPI cldflt.sys provider + sync-root registrar + placeholders
      cache/                 # L1 sharded memory cache + L2 NVMe CAS store + eviction
      io_engine/             # Tokio async I/O core; spawn_blocking pool isolates disk/crypto
      chunk_manager/         # adaptive 64 KiB / 512 KiB / 4 MiB tiers + manifests
      prefetch/              # sequential/strided detector + fg/bg prioritized prefetch
      scheduler/             # 6 workload profiles + I/O priority queue + temperature/pins
      synchronization/       # upload/download queues, delta sync, conflict handling
      cloud_storage/         # GCS JSON/resumable/generation client (reqwest, HTTP/2 pooling)
      journal/               # binary crash-safe WAL (CRC32 frames, FlushFileBuffers)
      integrity/             # AES-256-GCM SENC/SORAENC1 + SHA-256 + DPAPI key sealing
      telemetry/             # HDR histograms P50/P95/P99 + throughput counters
      gaming/                # game pinning, launch readiness, process-name watcher, throttling
      ipc/                   # \\.\pipe\SoraDrive.Engine.v1 server (JSON-RPC, SID ACL)
```

| Rust module | Absorbs (current C#) | Rust approach | Preserved semantics / notes |
|---|---|---|---|
| `filesystem/` | `CloudFilterSyncProvider.cs`, `SyncRootRegistrar.cs`, `PlaceholderManager.cs` (+ `NativeMethods.txt` surface) | `windows` crate: `CfConnectSyncRoot` / `CfExecute` / `CfCreatePlaceholders` / `CfHydratePlaceholder` (+ dehydrate, register/unregister, `CfGetSyncRootInfoByPath`). `extern "system"` callbacks over shared `Arc` state on dedicated threads — **zero GC pauses on kernel callbacks** (no GC, no delegate pinning). | `CF_HYDRATION_POLICY_FULL` + `STREAMING_ALLOWED`; idempotent register (`UPDATE` flag + unregister-retry, never WinRT `Register`); manual `CreateOperationInfo` equivalent (`RequestKey` copied, op-param size = header offset + union field — GEMINI.md:9); ≤8 concurrent transfers; 30 s fetch timeout → typed failure status; per-request cancellation. |
| `cache/` | `HybridCacheManager.cs`, `L1MemoryCache.cs`, `ContentAddressedBlockStore.cs` (legacy `DiskLruCacheManager.cs` = parity reference) | L1: **lock-free/sharded** bounded memory cache (sharded map, LRU/LFU eviction, pinned/dirty sets). L2: NVMe CAS at existing `cas/<prefix>/<sha256>.chk` layout for on-disk compat; same-directory temp+rename for atomicity; index becomes journaled/binary (Phase 2 format decision with read-compat or one-way migration + test vectors). | Cross-file dedup by SHA-256; eviction preserves pinned+dirty (benchmark row 22 is the parity gate); compression policy parity (skip ≥85% samples); SENC framing unchanged (see `integrity/`). |
| `io_engine/` | `VirtualReadPipeline.cs` coordination core | **Tokio async I/O + blocking threadpool isolation**: cloud/cache async work on Tokio; synchronous disk I/O and crypto on `spawn_blocking` so CFAPI callback threads and the async runtime never block on the kernel's behalf. | Cache-first reads, aligned range fetch, single-flight dedup per block, header caching, seekable decryption hand-off — behavior parity with `VirtualReadPipeline` tests. |
| `chunk_manager/` | `AdaptiveChunkEngine.cs`, `ChunkManifestStore.cs` | Pure tier selection: 64 KiB / 512 KiB / 4 MiB by (file size, workload type, profile); manifest read/write with SHA-256 verification of chunks. | Tier table is a direct port of `SelectTierSize`; benchmark row 11–13 planning figures are the reference. Manifest on-disk format: compat-or-migrate decision in Phase 2. |
| `prefetch/` | `PrefetchScheduler.cs`, `SequentialAccessDetector.cs` | Sequential/strided detector (history + 1→2→4→8 lookahead growth, reset on pattern shift) feeding a **prioritized foreground/background prefetch** queue (fg bypass/preempt, bounded bg concurrency, per-file cancellation). | Direct port of detector thresholds and `PrefetchPriority` semantics; targets the cold-hydration latency in §1.9(5). |
| `scheduler/` | `StorageIntelligenceEngine.cs` (+ `BandwidthLimiter.cs`) | 6 workload profiles (Balanced/Performance/Gaming/Creator/Developer/Offline) with per-profile tuning; file-temperature scoring; pin sets; cold-dehydration candidates excluding pinned/dirty; **I/O priority queue** (foreground reads > interactive > background sync/prefetch). | `GetTuningForProfile` parity is testable pure logic — port first, prove with translated unit tests before wiring to mounts. |
| `synchronization/` | `SoraSyncOrchestrator.cs` (mount/delta/conflict lifecycle), `UploadQueueManager.cs`, `WriteCacheEngine.cs` flush logic, `MetadataIndexStore.cs` | Background upload/download queues on Tokio channels; delta sync with backoff (replacing fixed 45 s polling where providers allow); conflict handling via ETag/generation preconditions (412 → typed conflict, never silent overwrite). | **Last to migrate** (largest, riskiest — 1,932-line orchestrator). Read-only telemetry/status IPC first, write paths behind flags only after GCS+CFAPI parity (§2.3). |
| `cloud_storage/` | `GoogleCloudStorageProvider.cs` (first), `GoogleDriveProvider.cs` (second); semantics from `HttpConnectionPool.cs`, `NetworkHealthMonitor.cs` | GCS JSON/resumable/**generation-precondition** client (`ifGenerationMatch`: create-only `0`, pinned updates/deletes, generation-pinned range reads) via `google-cloud-storage` where it fits or `reqwest` directly; **HTTP/2 pooling** mirroring today's pool (per-origin reuse, bounded connections/lifetime). Network-health classification feeds `scheduler/`+`telemetry/`. | 256 KiB resumable units + 308-resume; service-account JWT (RS256) with external key path only; 412 mapped to the same typed conflict the C# `CloudPreconditionFailedException` carries today. Live-bucket test remains a release gate (§1.12.2) — mock parity first. |
| `journal/` | `CrashSafeWriteAheadJournal<T>` (`Core/Services`), WAL use in `WriteCacheEngine`/`MetadataIndexStore` | **Binary crash-safe WAL**: length-prefixed frames with **CRC32** over header+payload, sequence numbers, checkpoint frames; commit = `FlushFileBuffers` (via `windows` crate / `sync_all`); replay stops at last good frame and truncates the torn tail. | Same framing discipline as today (`[SORA]`-style magic/version/type/seq/len/checksum) so crash-recovery tests (torn-tail tolerance) translate directly; payload encoding (JSON records today) becomes an explicit Phase 2 choice. |
| `integrity/` | `SeekableAesGcmCrypto.cs`, `SeekableEncryptingStream.cs`, `SeekableContainerFormat.cs`, `LocalCacheKeyProvider.cs`, `KeyManager.cs` (custody), `ChecksumProviders.cs` | **AES-256-GCM** (`aes-gcm` crate) preserving both on-disk formats: CAS **SENC** `[magic][nonce 12B][tag 16B][ct]` with SHA-256 AAD, and **SORAENC1** seekable container chunk math; **SHA-256** (`sha2` crate) for content addressing/fingerprints; **DPAPI key sealing** (`CryptProtectData`/`CryptUnprotectData`, `CurrentUser`) via the `windows` crate. | Byte-format compatibility is the parity gate (existing `Crypto.Tests` 14 + `CacheEncryptionAtRestTests` vectors). Argon2id master-key custody/rotation is a Phase 2 security decision — engine runs per-user like the UI, so DPAPI scope stays valid. Never log key material (mirror `LogRedaction`). |
| `telemetry/` | `StorageMetricsCollector.cs` (+ dashboard data path) | **HDR histograms** (`hdrhistogram` crate) for P50/P95/P99 latency + lock-free throughput/hit counters in ring buffers; snapshot assembled for IPC. | Same counter names/units as today so `docs/BENCHMARK_REPORT.md` rows stay comparable; zero fabricated values (counters start at 0, observed activity only — the C# collector's stated rule). Feeds `PerformanceDashboardViewModel` unchanged (§2.1). |
| `gaming/` | `GamingModeManager.cs` | Game pinning/persistence; launch-readiness classification (hydrated/missing/corrupt); **passive process-name watcher** (names only — no process-memory access, anti-cheat-safe); background-sync throttling/pause delegated to `scheduler/`+`synchronization/`; pinned-block eviction protection in `cache/`. | Must explicitly resolve today's known defects rather than porting them silently: Gaming `OfflineOnly=false` + dead `_enterOfflineMode` seam, and the flaky readiness test (§1.12.1/6) become Phase 2 acceptance items. |
| `ipc/` | **New** (pattern proven by `SingleInstancePipe.cs`) | Windows Named Pipe **`\\.\pipe\SoraDrive.Engine.v1`**: DACL restricted to the **current-user SID** (built from the caller token, like `SingleInstancePipe`), **length-prefixed** frames (`u32` LE length + JSON payload) carrying **JSON-RPC 2.0-style** requests (`{id, method, params}` → `{id, result|error}`), method allow-list, size caps (64 KiB command pattern inherited; bulk file bytes never traverse IPC — path/offset references only), protocol-version handshake. | Proposed method families (Phase 2 contract to finalize): `engine.version/ping`, `mounts.list/status`, `cache.stats/pin/evict`, `sync.pause/resume/status`, `uploads.list/enqueue`, `gaming.pin/activate/readiness`, `telemetry.snapshot`, `config.view` (no secrets). C# caller is an **opt-in client** (§3): UI tries the pipe, falls back to the in-process .NET engine on absence/timeout/version mismatch. |

### 2.3 Incremental sequencing (strangler order) & rollback

1. `ipc/` contract + C# opt-in client + `telemetry/` snapshots (read-only; UI renders identical data).
2. `integrity/` + `journal/` format-parity vectors (SENC/SORAENC1/CRC32-WAL interop tests against C# fixtures).
3. `cache/` (L1/L2 + binary index) proving eviction/dedup/encryption parity, then `chunk_manager/` + `prefetch/` + `scheduler/` pure-logic ports with translated tests.
4. `cloud_storage/` GCS mock-parity (generation/412/resumable) — live bucket only with real credentials.
5. `filesystem/` CFAPI provider behind an opt-in mount flag (highest kernel risk; `Category=CloudFilter` live tests must be promoted to a dedicated CI job first, §1.12.5).
6. `synchronization/` + orchestrator lifecycle and `gaming/` last, each behind `engine.present`/feature gating.

**Rollback at every step:** stop `sora-engine.exe`, and the existing .NET engine (unchanged in Phase 1
and throughout until parity gates pass) serves mounts exactly as today. On-disk formats (SENC,
SORAENC1, CAS layout, DPAPI-sealed keys) are kept compatible precisely so rollback never strands data.

### 2.4 Compatibility & risk register (Phase 2 entry conditions)

| Risk | Mitigation / gate |
|---|---|
| CFAPI callback threading (Tokio runtime + kernel threads) | Dedicated callback threads + `spawn_blocking` isolation (§2.2 `io_engine/`); preserve 8-transfer bound, 30 s timeout, per-`RequestKey` cancellation; live-mount tests promoted into CI. |
| On-disk format drift (SENC, SORAENC1, `cas-index.json`, `index.json`, `uploads.json`, `config.json`, DPAPI/Argon2id key wrapping) | Byte-level fixture vectors from current test suites before any format change; one-way migrations only with explicit migrator + rollback note. |
| DPAPI scope | Engine process runs as the same interactive user (per-user install, no service elevation) so `CurrentUser` unprotection keeps working. |
| Pipe security | Current-user SID DACL only (never `Everyone`), length-prefix sanity + size caps, method allow-list, path confinement to `SyncRootPath` for any file-touching method (mirror Explorer `AppliesTo`). |
| GEMINI.md invariants in Rust | Single Explorer entry stays C#-owned; no WinRT `Register`; `FULL`+`STREAMING_ALLOWED`; idempotent registration; no `SearchOption.AllDirectories`-equivalent scans of unpopulated offline dirs at startup. |
| Floating native dependency (today `CsWin32 Version="*"`) | Pin the `windows` crate + `Cargo.lock` from day one; enable only needed features (`Win32_Storage_CloudFilters` etc.). |
| Known C# defects carried over silently | Gaming offline seam + flaky readiness test (§1.12) are explicit Phase 2 fixes with regression tests, not transliterations. |

---

## 3. Environment & Toolchain Note (honest recording)

Verified on this host during Phase 1 (plain PowerShell session, `Get-Command` per tool):

| Tool | Found? |
|---|---|
| `rustc` | **NOT FOUND** |
| `cargo` | **NOT FOUND** |
| `rustup` | **NOT FOUND** |
| `link` / `cl` (MSVC) | **NOT FOUND** on PATH (no Visual Studio developer environment loaded) |
| `gcc` / `clang` (MinGW/Clang) | **NOT FOUND** |
| `dotnet` | 8.0.428 at `%LocalAppData%\Microsoft\dotnet` (per GEMINI.md) ✔ |

There is also **no `rust/` directory in the repository** today (`Test-Path rust` = False), and no Rust
source was created in this Phase 1 step.

**Consequence:** Phase 2+ first installs the toolchain — `rustup` with the stable MSVC target
(`x86_64-pc-windows-msvc`) plus the Microsoft C++ Build Tools (MSVC v143 + Windows 10 SDK, providing
`cl`/`link`) — and *only then* builds the complete Cargo workspace and modular Rust source (§2.2)
together with the opt-in C# IPC client (§2.2 `ipc/`). Until `rustup` + MSVC Build Tools are installed
and the workspace compiles/tests green, **the existing .NET engine remains 100% functional and is the
product**; nothing in this audit claims a Rust build, test, or benchmark result. If the toolchain
install slips, Phase 2 deliverables degrade gracefully to: IPC contract + C# client stubs that detect
engine absence and fall back to the in-process engine.

---

## Appendix A — Source inventory (excl. `obj/`/`bin/`)

| Project | Files | Lines | Key files (lines) |
|---|---:|---:|---|
| `SoraDrive.Core` | 17 | 1,999 | `CrashSafeWriteAheadJournal.cs` (303), `DomainModels.cs` (215), `ConfigStore.cs` (201), `UpdateChecker.cs` (197), `StorageMetricsCollector.cs` (184), `BandwidthLimiter.cs` (180), `ChunkManifestStore.cs` (128), `SoraDriveConfig.cs` (109), `AdaptiveChunkEngine.cs` (104) |
| `SoraDrive.Cache` | 5 | 1,803 | `ContentAddressedBlockStore.cs` (922), `HybridCacheManager.cs` (346), `DiskLruCacheManager.cs` (266), `L1MemoryCache.cs` (232), `CacheEntryMetadata.cs` (37) |
| `SoraDrive.Crypto` | 6 | 938 | `SeekableAesGcmCrypto.cs` (228), `SeekableEncryptingStream.cs` (227), `KeyManager.cs` (197), `SeekableContainerFormat.cs` (99), `LocalCacheKeyProvider.cs` (95), `Bip39Mnemonic.cs` (92) |
| `SoraDrive.CloudProviders` | 13 | 4,386 | `GoogleCloudStorageProvider.cs` (930), `GoogleDriveProvider.cs` (598), `DropboxProvider.cs` (534), `S3CompatibleProvider.cs` (520), `OneDriveProvider.cs` (501), `SftpProvider.cs` (377), `NetworkHealthMonitor.cs` (257), `HttpConnectionPool.cs` (144), PKCE/OAuth helpers (170/188/51/50), `HttpRetryHelper.cs` (66) |
| `SoraDrive.SyncEngine` | 12 | 6,135 | `SoraSyncOrchestrator.cs` (1,932), `UploadQueueManager.cs` (684), `WriteCacheEngine.cs` (571), `CloudFilterSyncProvider.cs` (548), `PlaceholderManager.cs` (528), `GamingModeManager.cs` (492), `StorageIntelligenceEngine.cs` (391), `MetadataIndexStore.cs` (282), `VirtualReadPipeline.cs` (267), `PrefetchScheduler.cs` (197), `SyncRootRegistrar.cs` (128), `SequentialAccessDetector.cs` (115) |
| `SoraDrive.UI` | 16 | 5,709 | `MainWindow.xaml.cs` (1,325), `MainWindow.xaml` (1,296), `App.xaml` (636), `App.xaml.cs` (424), `VideoBackdropRenderer.cs` (446), `PerformanceDashboardViewModel.cs` (307), `PaletteWindow.xaml.cs` (306), `PaletteWindow.xaml` (260), `ExplorerIntegrationManager.cs` (249), `SingleInstancePipe.cs` (135), `TrayDropWindow.xaml[.cs]` (81/78), `LogRedaction.cs` (71), `UiConverters.cs` (50), `WindowBackdropHelper.cs` (36) |
| `SoraDrive.Service` | 2 | 56 | `Worker.cs` (45), `Program.cs` (11) |
| **Total src** | **71** | **21,026** | |

Tests (source files, excl. generated): Cache.Tests (5 files), CloudProviders.Tests (8),
Core.Tests (4), Crypto.Tests (2), SyncEngine.Tests (18), UI.Tests (2) — 282 tests in the clean run.

## Appendix B — Benchmark traceability

All §1.9 figures: `docs/BENCHMARK_REPORT.md` rows 1–29 + Phase 4 three-column table (physical SSD
baselines measured on `%TEMP%` via `FileStream` SequentialScan / `RandomAccess.Read`, 10-iteration
medians for sequential, per-op `Stopwatch.GetTimestamp()` for 4 KiB random). Phase 1 baseline column:
`docs/PHASE1_AUDIT_AND_PLAN.md`. Earlier heap run (164.4 MB): `docs/ENGINEERING_REPORT.md` row 10.
Cloud/network rows use mock providers (no live credentials) — cold-hydration numbers therefore exclude
real provider latency; live-CFAPI row 19 used a real sync root with a warmed placeholder proxy.

## Appendix C — GEMINI.md invariants the migration must preserve

1. Normal per-user install only: HKCU + Inno Setup 6; never MSIX/Sparse/Developer Mode/self-signed certs.
2. Single Explorer entry via `ExplorerIntegrationManager` (`{B7A4D810-…}`); never
   `StorageProviderSyncRootManager.Register` (keep unregister-cleanup behavior).
3. Every `CfExecute` via `CreateOperationInfo` (`RequestKey`) + `OpParamSize(...)` semantics.
4. `CF_HYDRATION_POLICY_FULL` + `STREAMING_ALLOWED`; idempotent `RegisterAsync`
   (`CfGetSyncRootInfoByPath` + `CF_REGISTER_FLAG_UPDATE` + unregister retry).
5. No `SearchOption.AllDirectories` on `SyncRootPath`; skip unpopulated `Offline` subdirs pre-connect.
6. Never block the WPF UI thread on async config load (sync `Load()` for CLI/registration paths).
7. PATH hygiene (`%LocalAppData%\Microsoft\dotnet` first) and stop `SoraDrive.UI` after automation
   so `Local\SoraDrive_UnifiedTrayApp_Mutex` never blocks desktop launch.

## Appendix D — Phase 2 entry gate (checklist)

- [ ] Install `rustup` + stable `x86_64-pc-windows-msvc` + MSVC Build Tools (C++ workload, Windows SDK); record `rustc --version` / `cargo --version`.
- [ ] Scaffold `rust/sora-engine` workspace (§2.2 layout) with pinned `windows` crate features; `cargo build`/`clippy`/`test` green in CI.
- [ ] Freeze `\\.\pipe\SoraDrive.Engine.v1` contract (framing, handshake, allow-list, caps) + C# opt-in client with fallback; UI unchanged when engine absent.
- [ ] Land format-parity fixtures (SENC, SORAENC1, CAS paths, WAL replay incl. torn tail, DPAPI-sealed key) from current C# test suites.
- [ ] Promote `Category=CloudFilter` live tests to a dedicated CI job before any `filesystem/` cutover.
- [ ] Reconcile `SoraDrive.sln` project list (§1.2 anomaly) and pin `CsWin32` (close FINAL_ACCEPTANCE §6 PARTIAL).
- [ ] Decide explicitly: Gaming offline semantics (§1.12.6), service-host retirement, provider migration order beyond GCS/Drive, manifest/index format migrations.
- [ ] Keep the full C# build + 282-test suite green at every Rust increment; benchmark-parity run of `tools/SoraDrive.Benchmarks` rows before claiming any Rust performance delta.

*End of Phase 1 audit. No source code was modified; the only file added is this document.*
