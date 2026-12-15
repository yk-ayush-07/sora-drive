# Sora Drive — Rust Engine Developer Guide

*Phase 4 (C# IPC integration) · 2026-12-14 · Companion: `docs/RUST_MIGRATION_REPORT.md`, `docs/RUST_BENCHMARK_REPORT.md` (Phase 3B measurements), `GEMINI.md` (workspace invariants, authoritative).*

The Rust engine (`sora-engine.exe`) is an **opt-in sidecar**. The .NET engine inside
`SoraDrive.SyncEngine` remains the default and fully functional product; the sidecar is
started only when `SoraDriveConfig.UseRustEngine == true` **and** `sora-engine.exe` is
found. When the flag is off, the binary is absent, or the sidecar fails its health check,
Sora Drive behaves exactly as before (zero regressions by construction).

---

## 1. Workspace layout

```text
SoraDrive.sln                         # .NET solution (UI + SyncEngine + Core/Cache/Crypto/CloudProviders + 6 test projects)
rust/
  Cargo.lock                          # pinned crate versions (windows, tokio, serde, aes-gcm, sha2, ...)
  target/release/sora-engine.exe      # release binary (2,558,464 bytes in the Phase 3B/4 builds)
  sora-engine/
    Cargo.toml                        # crate manifest; [[bench]] storage_bench (harness = false)
    benches/storage_bench.rs          # genuine Instant-timed benchmarks -> docs/RUST_BENCHMARK_REPORT.md
    src/
      main.rs                         # binary entry point (see §3)
      lib.rs                          # library root re-exporting config/error types
      config.rs  error.rs             # .NET-JSON-compatible models / typed errors
      cache/ chunk_manager/ cloud_storage/ filesystem/ gaming/ integrity/
      io_engine/ ipc/ journal/ prefetch/ scheduler/ synchronization/ telemetry/
src/SoraDrive.Core/Models/SoraDriveConfig.cs        # UseRustEngine (bool, default false)
src/SoraDrive.SyncEngine/RustEngineIpcClient.cs     # C# named-pipe client (Phase 4)
src/SoraDrive.SyncEngine/RustEngineProcessManager.cs# C# sidecar lifecycle (Phase 4)
src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs    # opt-in wiring (TryInitializeRustEngineAsync)
tests/SoraDrive.SyncEngine.Tests/RustEngineIpcIntegrationTests.cs  # live E2E test (Phase 4)
scripts/Build-Release.ps1             # dotnet publish + cargo build + copy sidecar + ZIP + Inno Setup
installer/SoraDrive.iss               # per-user installer; bundles sora-engine.exe when present
docs/RUST_MIGRATION_AUDIT.md          # Phase 1 audit + migration map
docs/RUST_BENCHMARK_REPORT.md         # Phase 3B Rust vs .NET 8 vs physical SSD measurements
docs/RUST_DEVELOPER_GUIDE.md          # this file
docs/RUST_MIGRATION_REPORT.md         # Phase 4 migration report
```

Toolchain (verified on this host): `rustc 1.100.1`, `cargo 1.100.1`, `dotnet 8.0.428`.
Prepend both toolchains to `PATH` before building:

```powershell
$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:LocalAppData\Microsoft\dotnet;$env:PATH"
```

## 2. Rust modules

`lib.rs` declares the modules below (13 engine subsystems plus the `config`/`error`
models — 15 `pub mod` entries in total). Each maps to the C# component it absorbs;
on-disk formats (SENC CAS blocks, SORAENC1 containers, WAL framing, DPAPI-sealed keys,
PascalCase config JSON, enum-by-name serialization) are kept compatible so rollback to
the .NET engine never strands data.

| Module | Absorbs (C#) | Responsibility |
|---|---|---|
| `config` | `SoraDriveConfig.cs`, `DomainModels.cs` | Persisted config + `PerformanceSnapshot`/`CacheStats` models. PascalCase JSON, string enums, C# defaults for absent fields. |
| `error` | — | Typed `SoraError` (`Io`, `Json`, `Crypto`, `InvalidArgument`, `Internal`, ...) over `std::io::Error`. |
| `telemetry` | `StorageMetricsCollector.cs` | Lock-free counters, bounded 4,096-sample latency rings, nearest-rank P50/P95/P99, rolling throughput windows. Zero fabricated values. |
| `scheduler` | `StorageIntelligenceEngine.cs`, `BandwidthLimiter.cs` | The 6 workload profiles (Balanced/Performance/Gaming/Creator/Developer/Offline) and their tuning table, workload classification, file temperature, pinned sets, cold-dehydration candidates (pinned/dirty excluded). |
| `cache` | `HybridCacheManager.cs`, `L1MemoryCache.cs`, `ContentAddressedBlockStore.cs` | Sharded L1 RAM cache + L2 NVMe content-addressed store (`cas/<2-hex>/<sha256>.chk`), SHA-256 dedup, SENC encryption at rest, pinned/dirty-preserving eviction, integrity verification. |
| `integrity` | `SeekableAesGcmCrypto.cs`, `LocalCacheKeyProvider.cs`, `KeyManager.cs` custody | AES-256-GCM SENC + SORAENC1 seekable containers, SHA-256, DPAPI (`CurrentUser`) cache-key sealing. |
| `journal` | `CrashSafeWriteAheadJournal<T>` | Binary framed WAL (magic/version/type/seq/len/CRC + payload), `sync_all` commits, torn-tail truncation on replay. |
| `io_engine` | `VirtualReadPipeline.cs` coordination | Tokio runtime; blocking disk/crypto work isolated on the blocking pool so kernel callback threads never stall on I/O. |
| `prefetch` | `PrefetchScheduler.cs`, `SequentialAccessDetector.cs` | Sequential/strided detection (1→2→4→8 lookahead) feeding prioritized foreground/background prefetch with bounded concurrency. |
| `chunk_manager` | `AdaptiveChunkEngine.cs`, `ChunkManifestStore.cs` | 64 KiB / 512 KiB / 4 MiB tier selection by (file size, workload, profile); per-file manifests. |
| `synchronization` | `WriteCacheEngine.cs`, `UploadQueueManager.cs` (flush logic), `SyncQueue` | WriteBack/WriteThrough engine with WAL journaling, generation/ETag conflict handling (HTTP 412 preserved, never silent overwrite), delta-sync queue with pause/offline gates. |
| `cloud_storage` | `GoogleCloudStorageProvider.cs` (first; others follow) | GCS JSON API client: generation preconditions (`ifGenerationMatch=0` create-only, pinned updates), generation-pinned range reads, 256 KiB resumable uploads with 308 resume. HTTP/2 pooling. |
| `filesystem` | `CloudFilterSyncProvider.cs`, `SyncRootRegistrar.cs`, `PlaceholderManager.cs` | Windows Cloud Files (`cldflt.sys`) provider via the `windows` crate: `extern "system"` callbacks over `Arc` state (no GC, no delegate pinning), placeholder create/hydrate/dehydrate, idempotent sync-root registration. |
| `gaming` | `GamingModeManager.cs` | Game pin/unpin, launch-readiness (100% hydrated + sufficient free disk), passive process-*name* watcher (never process memory / anti-cheat), background-sync pause delegation. |
| `ipc` | **New** (pattern from UI `SingleInstancePipe.cs`) | Named-pipe JSON-RPC server + `EngineService` dispatch (§3). The Phase 4 C# client talks only to this surface. |

## 3. Binary entry point (`main.rs`)

```text
sora-engine [--pipe-name <name>] [--config <path>] [--cache-dir <path>]   (-h/--help)
```

- `--pipe-name` accepts a full `\\.\pipe\...` path or a bare name (normalized to
  `\\.\pipe\<name>`); default `\\.\pipe\SoraDrive.Engine.v1`.
- `--config` loads a .NET-compatible `SoraDriveConfig` JSON when present (defaults
  otherwise; UTF-8 BOM tolerated; malformed JSON is a hard error, exit 1).
- `--cache-dir` defaults to `<SyncRootPath>\.sora-cache`; the WAL lives at
  `<cache-dir>\write-cache.wal`, the DPAPI-sealed key at `<cache-dir>\cache-key.dpapi`
  (only when `EncryptCacheAtRest` is set).
- Startup wires **one shared** `MetricsCollector` into the cache, write-back engine and
  IPC service (so cache latencies reach performance snapshots), recovers pending WAL
  writes, applies the configured profile's queue gates, then serves the pipe.
- Exit is graceful (code 0) on an IPC `Shutdown` request or Ctrl+C/Ctrl+Break
  (a real `SetConsoleCtrlHandler` wakes the serve loop via a `Shutdown` self-call).

## 4. Named-pipe JSON-RPC protocol (`ipc/mod.rs` ↔ `RustEngineIpcClient.cs`)

Transport: byte-mode Windows named pipe, **single instance, clients served sequentially**
(one UI client at a time), DACL `D:P(A;;GA;;;<current-user SID>)` — only the owning
interactive user can connect. Framing is identical on both sides:

```text
[u32 LE payload length][UTF-8 JSON payload]
request : {"id": 1, "method": "Ping", "params": {}}
response: {"id": 1, "result": {...}}   |   {"id": 1, "error": "<message>"}
```

- Request frames are capped at **64 KiB**; oversized frames are rejected with an error
  response and the connection is closed. Responses are sanity-capped at **4 MiB**.
- Bulk file bytes never traverse IPC — path/offset references only.
- A `Shutdown` request is answered first (`{"shutting_down": true}`), then the accept
  loop stops and the process exits 0.
- Param names accept snake_case (`folder_path`) or PascalCase (`FolderPath`).

### Methods (14)

| Method | Params | Result (Rust JSON) | C# client method |
|---|---|---|---|
| `Ping` | — | `{pong, version, uptime_secs}` | `PingAsync` → `RustEnginePingResult` |
| `GetStatus` | — | `{status, active_profile, detected_workload, gaming_mode_active, active_game_process, pinned_games, background_sync_paused, offline_mode, background_sync_status, pending_sync_ops, cache|null, uptime_secs}` | `GetStatusAsync` → `RustEngineStatus` |
| `GetPerformanceSnapshot` | — | PascalCase `PerformanceSnapshot` (same shape as C# `DomainModels.PerformanceSnapshot`) | `GetPerformanceSnapshotAsync` → `PerformanceSnapshot` |
| `SetWorkloadProfile` | `{profile}` | `{active_profile, pause_background_sync, offline_only, background_sync_paused, offline_mode}` | `SetWorkloadProfileAsync(WorkloadProfile|string)` |
| `PinGame` | `{folder_path, game_name}` | `{pinned:true, folder_path, game_name, pinned_games}` | `PinGameAsync` |
| `UnpinGame` | `{folder_path}` | `{pinned:false, folder_path, pinned_games}` | `UnpinGameAsync` |
| `VerifyGameReadiness` | `{folder_path, game_name}` | snake_case readiness report (totals, hydrated/missing/corrupt, free-disk sufficiency, `last_verified_utc`) | `VerifyGameReadinessAsync` → `GameReadinessReport` |
| `HydrateGame` | `{folder_path}` | same readiness report after hydration | `HydrateGameAsync` → `GameReadinessReport` |
| `PauseBackgroundSync` / `ResumeBackgroundSync` | — | `{background_sync_paused, offline_mode}` | `PauseBackgroundSyncAsync` / `ResumeBackgroundSyncAsync` |
| `EnterOfflineMode` / `ExitOfflineMode` | — | `{offline_mode, background_sync_paused}` | `EnterOfflineModeAsync` / `ExitOfflineModeAsync` |
| `VerifyCacheIntegrity` | — | `{cache_available, total_blocks, verified, corrupted_purged, purged_hashes}` | `VerifyCacheIntegrityAsync` → `RustEngineCacheIntegrityResult` |
| `Shutdown` | — | `{shutting_down:true}` | `ShutdownAsync` |

Errors: the server's `error` string (e.g. `unknown workload profile 'Turbo'`,
`missing param 'game_name' for method 'PinGame'`) surfaces in C# as
`RustEngineIpcException { Method, ErrorCode, Message }`; transport failures use codes
such as `connect_timeout`, `unexpected_eof`, `request_too_large`, `response_too_large`,
`missing_result`. The client serializes requests (single-instance server) and opens a
fresh connection per request, matching the Rust `call()` helper.

### C# sidecar manager (`RustEngineProcessManager`)

- `StartAsync` — discovers the exe (explicit path → `%SORA_ENGINE_PATH%` → next to the
  app → walk-up `rust/target/release/sora-engine.exe` → current directory), launches with
  `--pipe-name/--config/--cache-dir`, drains stdout/stderr, then health-checks via
  `PingAsync` until the startup timeout (15 s default).
- `EnsureHealthyAsync` — pings; on failure performs a **bounded** restart
  (`MaxAutoRestarts`, default 3). An `Exited` handler also schedules bounded auto-restart
  after an unexpected exit (suppressed once shutdown begins).
- `ShutdownAsync` / `Dispose` / `DisposeAsync` — IPC `Shutdown`, wait up to 5 s, then
  `Kill(entireProcessTree: true)` as fallback. `LastExitCode` records the child exit code
  (0 on clean shutdown); `RestartCount`/`UnexpectedExitCount`/`LastError` are observable.

### Orchestrator wiring (`SoraSyncOrchestrator`)

During `InitializeAsync`, after the .NET engine is fully built,
`TryInitializeRustEngineAsync` runs: returns `false` immediately when
`UseRustEngine == false`; logs and keeps the .NET engine when the exe is absent or the
sidecar fails to start (it never throws). When connected, workload-profile changes,
game pin/unpin, and pause/resume/offline gates are **mirrored** to the sidecar
best-effort (failures are logged, never propagated). `Dispose` shuts the sidecar down
first. Public surface: `RustEngine`, `RustEngineClient`, `IsRustEngineConnected`,
`TryInitializeRustEngineAsync`, `ShutdownRustEngineAsync`.

Enabling the sidecar is a config edit only — e.g. set `"UseRustEngine": true` in the
persisted `SoraDriveConfig` JSON (absent ⇒ `false`, backward compatible).

## 5. Build / test / bench commands

```powershell
$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:LocalAppData\Microsoft\dotnet;$env:PATH"

# Rust engine
cargo build --manifest-path rust/sora-engine/Cargo.toml --release   # -> rust/target/release/sora-engine.exe
cargo test  --manifest-path rust/sora-engine/Cargo.toml             # unit + live named-pipe round-trip tests
cargo bench --manifest-path rust/sora-engine/Cargo.toml             # storage_bench.rs -> docs/RUST_BENCHMARK_REPORT.md

# .NET solution
dotnet build SoraDrive.sln
dotnet test  SoraDrive.sln --no-build --verbosity minimal

# Live C# <-> Rust E2E test only (spawns the real sidecar on a unique temp pipe)
dotnet test tests/SoraDrive.SyncEngine.Tests/SoraDrive.SyncEngine.Tests.csproj `
  --filter "FullyQualifiedName~RustEngineIpcIntegrationTests"

# Full release packaging (dotnet publish + cargo build + ZIP + Inno Setup installer)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Build-Release.ps1
```

Manual sidecar smoke test:

```powershell
rust\target\release\sora-engine.exe --pipe-name SoraDrive.Engine.v1 --cache-dir $env:TEMP\sora-cache
# from another shell, send a length-prefixed Ping frame; exit cleanly with a Shutdown frame (verified by the E2E test)
```

## 6. `GEMINI.md` invariants (must not regress)

1. **Normal per-user install only** — HKCU + Inno Setup 6 (`installer/SoraDrive.iss`,
   `PrivilegesRequired=lowest`, `AppMutex=Local\SoraDrive_UnifiedTrayApp_Mutex`).
   Never MSIX/Sparse Packages, Developer Mode, or self-signed dev certificates.
2. **Single Explorer Navigation Pane entry** via `ExplorerIntegrationManager`
   (HKCU CLSID `{B7A4D810-4D3C-4B8F-9A12-5E2C8A7F1001}`, "Sora Drive"). Never call
   `StorageProviderSyncRootManager.Register` in `SyncRootRegistrar` (unregister-cleanup
   only); the Rust engine registers no Explorer entries either.
3. **Cloud Filter rules** — every `CfExecute` uses `CreateOperationInfo`
   (`RequestKey = info.RequestKey`) + `OpParamSize(...)`;
   `CF_HYDRATION_POLICY_FULL` + `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED`;
   idempotent `RegisterAsync` (`CfGetSyncRootInfoByPath` + `CF_REGISTER_FLAG_UPDATE` +
   unregister retry); never `SearchOption.AllDirectories` on `SyncRootPath` (skip
   unpopulated `Offline` subdirectories before `CfConnectSyncRoot`).
4. **Never block the WPF UI thread** on async config load (synchronous `ConfigStore.Load()`
   for `--register-explorer`/CLI paths) — the Phase 4 wiring never touches `MainWindow`.
5. **Toolchain/runtime hygiene** — prepend `%LocalAppData%\Microsoft\dotnet` (and
   `%USERPROFILE%\.cargo\bin`) to `PATH`; stop any `SoraDrive.UI`/`sora-engine` processes
   after automation so the tray mutex never blocks a desktop launch:
   `Get-Process SoraDrive.UI, sora-engine -ErrorAction SilentlyContinue | Stop-Process -Force`.
