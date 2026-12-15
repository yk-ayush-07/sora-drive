# Sora Drive — Rust Migration Report (Phases 1–4)

*Generated: 2026-12-14 · Inputs: `docs/RUST_MIGRATION_AUDIT.md` (Phase 1), `docs/RUST_BENCHMARK_REPORT.md` (Phase 3B), `docs/BENCHMARK_REPORT.md` (Story 9 + Phase 4 physical-SSD baselines), Phase 4 live verification runs (see §5).*

## Executive summary

Sora Drive's storage engine now exists in two interchangeable implementations:

- **.NET 8 (default, unchanged product):** the in-process engine in `SoraDrive.SyncEngine`
  / `SoraDrive.Cache` / `SoraDrive.Crypto` / `SoraDrive.Core` that powers the WPF UI,
  Explorer integration, Cloud Filter mounts, and all cloud providers.
- **Rust `sora-engine.exe` (opt-in sidecar, new in Phases 2–4):** a native binary with
  ports of the cache, crypto, WAL journal, scheduler, gaming, GCS client, Cloud Filter
  filesystem, and telemetry subsystems (15 library modules — see
  `docs/RUST_DEVELOPER_GUIDE.md` §2), fronted by a current-user-only named-pipe IPC
  server (`\\.\pipe\SoraDrive.Engine.v1`, length-prefixed JSON-RPC).

Phase 4 closes the loop: the C# app can now **start the sidecar, talk to it over IPC,
mirror profile/game/gate calls to it, and shut it down cleanly** — while remaining
100% functional with the sidecar absent. `UseRustEngine` defaults to `false`; enabling
it is a single config flag. On-disk formats (SENC CAS blocks, SORAENC1, WAL framing,
DPAPI-sealed keys, PascalCase config JSON) are shared, so either engine can read the
other's data and rollback is safe.

Measured headline (Phase 3B, same host class): the Rust engine removes the GC entirely
from the hot path (bench-process CPU **10.302 %** of 8 cores vs .NET **45.8 %**; peak
working set **144.543 MB** vs .NET working set **281.0 MB** / managed heap **232.3 MB**),
its L2 cold-L1 random reads land at **0.084 ms P50**, and its WAL crash recovery replays
100 dirty blocks in **41.589 ms**. Sequential *writes* are slower than .NET in both
implementations (durability-first `sync_all` per block — §4 caveats), and Rust SENC
encrypt (**289.37 MiB/s**) trails .NET (484.16 MB/s). Full numbers in §3.

## Migration map

Phase 1 (`docs/RUST_MIGRATION_AUDIT.md` §2) defined the strangler sequence; Phases 2–4
landed it in this order: IPC contract + telemetry → integrity/journal format parity →
cache/chunk/prefetch/scheduler ports → GCS client → Cloud Filter filesystem →
synchronization/gaming → (Phase 4) C# IPC client + sidecar manager + installer packaging.

| Rust module | C# origin | Status |
|---|---|---|
| `ipc` | new (UI `SingleInstancePipe` pattern) | ✅ Server + dispatch; ✅ C# client (Phase 4) |
| `telemetry` | `StorageMetricsCollector` | ✅ HDR-style percentiles, snapshot over IPC |
| `integrity` | `SeekableAesGcmCrypto`, DPAPI key provider | ✅ SENC/SORAENC1 byte-compatible, SHA-256, DPAPI sealing |
| `journal` | `CrashSafeWriteAheadJournal<T>` | ✅ Binary WAL, CRC frames, torn-tail truncation |
| `cache` | `HybridCacheManager`, L1/L2 CAS | ✅ Dedup, eviction parity, integrity verify |
| `chunk_manager` / `prefetch` / `scheduler` | `AdaptiveChunkEngine`, `PrefetchScheduler`, `StorageIntelligenceEngine` | ✅ Pure-logic ports, translated tests |
| `cloud_storage` | `GoogleCloudStorageProvider` | ✅ GCS JSON/resumable/generation client (mock-verified; live bucket not tested — §4) |
| `filesystem` | `CloudFilterSyncProvider`, `SyncRootRegistrar`, `PlaceholderManager` | ✅ CFAPI provider port (GEMINI invariants preserved); .NET mounts remain the UI's live path in Phase 4 |
| `synchronization` | `WriteCacheEngine`, upload queue | ✅ WriteBack/WriteThrough + WAL recovery; cloud resolver is a local no-client stub at process start (recovered writes stay pending, never dropped) |
| `gaming` | `GamingModeManager` | ✅ Pin/readiness/hydrate, process-name watcher; known C# seam defects resolved explicitly (Gaming profile pauses sync via tuning table) |
| `io_engine` | `VirtualReadPipeline` | ✅ Tokio + blocking-pool isolation |
| `config` / `error` | `SoraDriveConfig.cs`, `DomainModels.cs` | ✅ .NET-JSON-compatible models |

**Stays in C# (by design):** `SoraDrive.UI` (WPF tray, `MainWindow`, palette, video
backdrop), `ExplorerIntegrationManager` (sole owner of the single Explorer entry),
OAuth PKCE/browser flows, Dropbox/OneDrive/S3/SFTP providers, `UpdateChecker`,
`SoraDrive.Service` host. The Phase 4 boundary: C# owns *presentation, Explorer registry,
and user interaction*; the Rust sidecar owns a *mirrored, opt-in slice* of engine state
(profile, game pins, sync gates, telemetry, cache integrity) over IPC. Full mount
cutover to the Rust `filesystem/` provider is future work behind the same flag.

### Phase 4 deliverables

| Deliverable | Evidence |
|---|---|
| `UseRustEngine` config flag (bool, default `false`, absent-in-old-config safe) | `src/SoraDrive.Core/Models/SoraDriveConfig.cs` |
| `RustEngineIpcClient` — 14 typed methods, 4-byte LE length-prefixed JSON frames exactly matching `ipc/mod.rs`, 64 KiB request / 4 MiB response caps, `RustEngineIpcException { Method, ErrorCode, Message }` | `src/SoraDrive.SyncEngine/RustEngineIpcClient.cs` |
| `RustEngineProcessManager` — discovery, `Ping` health check, bounded auto-restart (default 3), clean IPC shutdown + kill fallback, `LastExitCode` | `src/SoraDrive.SyncEngine/RustEngineProcessManager.cs` |
| Orchestrator wiring — starts sidecar in `InitializeAsync` only when opted-in + found; mirrors profile/pin/gates best-effort; clean disposal; never throws | `SoraSyncOrchestrator.TryInitializeRustEngineAsync` |
| Live E2E integration test — real spawn on unique temp pipe/config/cache; Ping/GetStatus/SetWorkloadProfile(Gaming)/snapshot/integrity/structured-error/Shutdown → exit code 0, temp cleaned | `tests/SoraDrive.SyncEngine.Tests/RustEngineIpcIntegrationTests.cs` |
| Packaging — `Build-Release.ps1` cargo-checks/builds/copies the sidecar; `SoraDrive.iss` bundles it (`ignoreversion skipifsourcedoesntexist`) with all GEMINI invariants intact | `scripts/Build-Release.ps1`, `installer/SoraDrive.iss` |

## Comparative benchmarks (exact numbers)

Rust column: `docs/RUST_BENCHMARK_REPORT.md` primary run (2026-12-14T13:56:23Z,
`cargo bench`, byte-verified, `mismatches=0`, `errors=0`). .NET 8 Hybrid and Physical
Local SSD columns: `docs/BENCHMARK_REPORT.md` (Story 9 measured + Phase 4 `%TEMP%`
`FileStream`/`RandomAccess` baselines, same host class). Methodologies differ
layer-for-layer — see caveats (§4) before drawing conclusions.

| Metric | Rust `sora-engine` | .NET 8 Hybrid | Physical Local SSD |
|---|---|---|---|
| Sequential read 64 MiB | **2464.458 MiB/s** (L1 hits 64/64; P50 0.237 ms) | 1551.651 MB/s | 1957.091 MB/s median (P50 lat 29.661 ms) |
| Sequential write 64 MiB | **63.578 MiB/s** (CAS + `sync_all` + index per 1 MiB block; P50 8.924 ms) | 93.712 MB/s (incl. `Flush(true)`) | 554.938 MB/s median (P50 lat 113.808 ms) |
| 4 KiB random read ×1000 | L1 warm **1.411 ms** sum; L2 cold-L1 **87.577 ms** sum (P50 0.084 ms) | 11.643 ms total (L1 warm) | 18.675 ms total (P50 0.011 ms/op) |
| Random-read latency P50/P95/P99 | warm **0.001/0.002/0.002 ms**; L2 **0.084/0.099/0.129 ms** | 0.022/0.037/0.067 ms | 0.011/0.042/0.168 ms |
| 4 KiB random write ×500 | WriteBack **5817.977 ms**, WriteThrough **5470.826 ms** (full cache+WAL fsync, local mock upload) | WriteBack 2596.487 ms, WriteThrough 1705.53 ms (ratio 1.52×) | Flush(false) 8.154 ms; Flush(true) 398.244 ms (raw file) |
| Cold → warm read 8 MiB | **133.968 ms → 4.279 ms (31.31×)**, local mock, no injected latency | 16704.183 ms → 8.58 ms (1947.0×), network-simulated mock | n/a |
| Concurrent readers/writers (8 tasks, 2000 ops) | **errors=0**, wall **7386.136 ms** (write P50 56.744 ms) | errors=0, elapsed 6192 ms | n/a |
| SENC AES-256-GCM encrypt 64 MiB | **289.374 MiB/s** (incl. per-chunk SHA-256 AAD) | 484.161 MB/s (Phase 1 baseline 652.82 MB/s) | n/a |
| SENC AES-256-GCM decrypt 64 MiB | **467.022 MiB/s** | not in Story 9 (Phase 1 `DecryptMappedRange` 2120.22 MB/s) | n/a |
| WAL crash recovery (100 dirty blocks) | **41.589 ms**, 100/100 recovered, torn tail truncated | n/a | n/a |
| Gaming (`.pak`) | seq **4095.397 MiB/s**; 4 KiB ×1000 **5.690 ms** sum; 4-way concurrent errors=0 in 5.550 ms; ready 4/4 | n/a | n/a |
| CPU & RAM (bench process) | CPU **10.302 %** (8-core normalised); WS 9.039 MB end, **144.543 MB peak**; private 2.914 MB | CPU **45.8 %**; WS **281.0 MB**; GC heap **232.3 MB** | n/a |
| Binary size | `sora-engine.exe` **2,558,464 bytes** (SHA-256 `6718BCD9…F049E21`) | n/a (framework-dependent publish) | n/a |

Run-to-run variance (two `cargo bench` runs, both exit 0, correctness counters
identical): seq write 70.651→63.578 MiB/s, seq read 2462.903→2464.458 MiB/s,
L2 cold-L1 92.368→87.577 ms, WB/WT writes 6067.812/4647.413→5817.977/5470.826 ms,
WAL recovery 42.733→41.589 ms, CPU 10.544 %→10.302 %, peak WS 145.859→144.543 MB.

## Verification (Phase 4 live runs, 2026-12-14)

Toolchain: `rustc 1.100.1 (20ddd0171 2026-11-25)`, `cargo 1.100.1`, `dotnet 8.0.428`;
`PATH` prepended with `%USERPROFILE%\.cargo\bin` and `%LocalAppData%\Microsoft\dotnet`.

| Check | Result |
|---|---|
| `cargo test --manifest-path rust/sora-engine/Cargo.toml` | **78 passed; 0 failed; 0 ignored** (lib) + 0 (bin) + 0 (doc-tests) = **78 total, 0 warnings, exit 0** |
| `dotnet build SoraDrive.sln` | **0 Warning(s), 0 Error(s)**, exit 0 |
| `dotnet test SoraDrive.sln --no-build --verbosity minimal` | **283 passed; 0 failed; 0 skipped** across all 6 test projects — Core 29, Cache 29, Crypto 14, CloudProviders 55, **SyncEngine 138** (137 prior + new `RustEngineIpcIntegrationTests`), UI 18 |
| Live IPC E2E (isolated run) | Passed in 112 ms: real sidecar spawn → Ping → GetStatus → `SetWorkloadProfile(Gaming)` → snapshot `ActiveProfile == Gaming` → unknown-profile `RustEngineIpcException` → `VerifyCacheIntegrity` → clean `Shutdown`, exit code **0**, temp dir removed |
| `scripts/Build-Release.ps1` | Exit **0**; Inno Setup 6.7.3 compile succeeded, log shows `Compressing: …\sora-engine.exe` |
| Process hygiene | `Get-Process SoraDrive.UI, sora-engine` count = **0** after all runs |

### Release artifacts (exact sizes, this run)

| Artifact | Bytes | Contains `sora-engine.exe`? |
|---|---|---|
| `rust/target/release/sora-engine.exe` | 2,558,464 | — (source of the copies below) |
| `dist\SoraDrive-win-x64\sora-engine.exe` | 2,558,464 | — (publish-dir copy) |
| `dist\SoraDrive-win-x64.zip` | 26,708,761 | ✅ (entry `sora-engine.exe`, 2,558,464 bytes) |
| `dist\SoraDriveSetup-1.0.0.exe` | 24,522,129 | ✅ (Inno Setup log compresses it; explicit `ignoreversion skipifsourcedoesntexist` entry) |

For scale: the pre-Rust artifacts recorded in the Phase 1 audit were ZIP 25,537,001 B /
setup 23,633,834 B — the sidecar adds ~1.17 MB compressed to the ZIP and ~0.89 MB to the
LZMA2 installer, exactly the size of the compressed 2.44 MiB native binary.

## Honest caveats

1. **Opt-in mirroring, not cutover.** With `UseRustEngine=true` the .NET engine still
   owns live Cloud Filter mounts, uploads, and downloads; profile/pin/gate calls are
   mirrored to the sidecar best-effort. The Rust `filesystem/` CFAPI provider exists and
   is unit-tested, but driving production mounts from it (and retiring the in-process
   engine) remains future work behind the same flag.
2. **Sequential write is durability-bound in both engines** (Rust 63.578 MiB/s and
   .NET hybrid 93.712 MB/s vs physical 554.938 MB/s): per-block SHA-256 + temp-write +
   `sync_all` + rename + index persistence. Closing this gap needs batched/group-commit
   writes, not a language change — do not market Rust sequential write as faster.
3. **Cache-hit numbers are not device numbers.** Rust seq-read (2464.458 MiB/s) hit L1
   64/64; gaming reads sat in the OS page cache. The honest device-level Rust figures
   are L2 cold-L1 random reads (0.084 ms P50) and the CAS-backed write path. Physical
   SSD baselines carry the same page-cache caveat.
4. **Cold-cache numbers are not comparable across engines** (Rust cold = local mock
   133.968 ms with no injected latency; .NET cold = network-simulated 16704.183 ms).
   Warm numbers are comparable in kind (Rust 4.279 ms vs .NET 8.58 ms for 8 MiB).
   WriteBack measured slower than WriteThrough in both engines because the mock upload
   is a local memcpy — the delta is fsync/index variance, not a mode ordering.
5. **Crypto:** Rust encrypt (289.374 MiB/s incl. SHA-256 AAD) trails .NET
   `SeekableAesGcmCrypto` (484.161 MB/s); Rust decrypt measured 467.022 MiB/s. Both
   single-threaded.
6. **Cloud:** GCS Rust client is mock-verified only; **live bucket NOT TESTED** (no
   credentials), same as the C# provider's status. Other providers (Drive/Dropbox/
   OneDrive/S3/SFTP) remain C#-only. The sidecar's cloud resolver starts as a no-client
   stub, so recovered WriteBack writes stay pending locally instead of being dropped.
7. **Installer:** `SoraDriveSetup-1.0.0.exe` compiles and contains the sidecar, but
   silent install / upgrade-over-existing / uninstall were **not executed** in this
   phase. Artifacts are unsigned (no signing cert configured); trust rests on HTTPS +
   SHA-256 as before. `Microsoft.Windows.CsWin32 Version="*"` floating pin remains an
   open Phase 1 item.
8. **Pre-existing known limitations carry over unchanged:** `Category=CloudFilter`
   live-CFAPI xUnit tests are excluded from default runs; no `diskspd`/`winsat`
   (elevation) native-tool numbers exist in either report; benchmark numbers are
   single-host (8 logical cores, NVMe `%TEMP%`) with the run-to-run variance tabled in
   `docs/RUST_BENCHMARK_REPORT.md`.

## GEMINI.md invariants (verified untouched)

Per-user HKCU + Inno Setup install (`PrivilegesRequired=lowest`, `AppMutex`); single
Explorer entry owned by `ExplorerIntegrationManager`; no
`StorageProviderSyncRootManager.Register`; CFAPI `FULL` + `STREAMING_ALLOWED` and
idempotent registration; no `SearchOption.AllDirectories` scans of unpopulated offline
dirs; no UI-thread blocking introduced (`MainWindow.xaml.cs` untouched by Phase 4);
`SoraDrive.UI`/`sora-engine` process count 0 at the end of verification.
