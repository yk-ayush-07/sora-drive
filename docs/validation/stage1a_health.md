# Stage 1A — TEST 1: Project Health

**Repository:** `c:\Users\HP\OneDrive\Desktop\Sora drive`
**Date:** 2026-12-14
**Scope rule:** no product source was edited; the running `SoraDrive.UI.exe` and production config were not touched. All test artifacts live under `%TEMP%\sora-health-test\`.

**Environment notes**
- `cargo` is not on the PATH of this shell; it was invoked as `C:\Users\HP\.cargo\bin\cargo.exe`.
- Pre-existing logs are UTF-16 LE. They were verified byte-for-byte and converted to UTF-8 copies under `%TEMP%\sora-health-test\logs-utf8\` for reading.
- The PowerShell "NativeCommandError" text around cargo output is PowerShell wrapping cargo's stderr progress lines; the real cargo exit code is reported separately below.

---

## 1. Logged build & test runs (verified, not re-run)

Logs present in `%TEMP%\sora-health-test\logs\`: `cargo-check.log`, `cargo-test.log`, `dotnet-build.log`, `dotnet-test-all.log`, `dotnet-test-cloudfilter.log` (all dated 2026-12-14, 20:13–20:17). Because `cargo-test.log` already existed, `cargo test` was **not** re-run.

| Check | Exact observed result | Verdict |
|---|---|---|
| `cargo check --manifest-path rust/sora-engine/Cargo.toml` | `Finished \`dev\` profile [unoptimized + debuginfo] target(s) in 22.02s` | **PASS** |
| `cargo test --manifest-path rust/sora-engine/Cargo.toml` | lib: `running 78 tests` … `test result: ok. 78 passed; 0 failed; 0 ignored`; bin: `0 passed`; doc-tests: `0 passed` | **PASS** |
| `dotnet build` (solution) | `Build succeeded. 0 Warning(s) 0 Error(s)`, `Time Elapsed 00:00:09.87` | **PASS** |
| `dotnet test` (all suites) | Core 29/29, UI 18/18, Cache 29/29, Crypto 14/14, SyncEngine 138/138, CloudProviders 55/55 → **283 passed, 0 failed** | **PASS** |
| `dotnet test --filter Category=CloudFilter` | `Total tests: 22  Passed: 22`, `Test Run Successful`, `0 Warning(s) 0 Error(s)` (only SyncEngine has `Category=CloudFilter` tests; other projects report "No test matches") | **PASS** |

---

## 2. Release binary

Command (background build, then exit-code check):

```
cargo build --manifest-path rust/sora-engine/Cargo.toml --release
cargo exit code: 0
```

`rust\target\release\sora-engine.exe` exists: **2,558,464 bytes**, last written 2026-12-14 19:20:58. Verdict: **PASS**.

---

## 3. Standalone runtime smoke test (isolated pipe + isolated cache/sync dir)

Isolation used: unique pipe `\\.\pipe\SoraHealthTest.<guid>` per run (never `SoraDrive.Engine.v1`), cache/sync under `%TEMP%\sora-health-test\runtime\`, a test-only `config.json` (`SyncRootPath` = temp `sync`, `WorkloadProfile` = `Creator`, `MaxCacheBytes` = 268435456, `WriteMode` = `WriteThrough`, `EncryptCacheAtRest` = true), and a minimal framing client (`runtime\ipc_client.ps1`) speaking `[u32 LE length][JSON]`.

Observed server log (`engine.stdout.log`):

```
INFO sora_engine: WAL crash recovery complete recovered=0 pending_writes=0 wal=...\runtime\cache\write-cache.wal recovery_elapsed_ms=0.0421
INFO sora_engine: sora-engine service initialized active_profile=Creator detected_workload=General pinned_games=0 gaming_mode_active=false cache_blocks=0 encrypt_at_rest=true cpu_permits=4
INFO sora_engine: starting named pipe IPC server pipe=\\.\pipe\SoraHealthTest.01b32ef4f5cf4fa48cc0ac690dbcd699
INFO sora_engine: sora-engine stopped cleanly
```

Observed IPC exchanges (abridged to the meaningful fields):

```
Ping                -> {"id":101,"result":{"pong":true,"uptime_secs":0,"version":"0.1.0"}}
GetPerformanceSnapshot -> {"id":102,"result":{"ActiveProfile":"Creator","CacheCapacityBytes":268435456,...}}
SetWorkloadProfile  -> {"id":103,"result":{"active_profile":"Gaming","pause_background_sync":true,"background_sync_paused":true,"offline_mode":false}}
GetPerformanceSnapshot -> {"id":104,"result":{"ActiveProfile":"Gaming","BackgroundSyncStatus":"Paused",...}}
GetStatus           -> {"id":105,"result":{"status":"ok","active_profile":"Gaming","background_sync_status":"Paused",...}}
Shutdown            -> {"id":106,"result":{"shutting_down":true}}
```

Exit / cleanup:

```
EXITCODE=0
STILL RUNNING sora-engine: 0
```

The isolated cache directory after the run contained `cas\`, `cache-key.dpapi` (262 B, DPAPI key created at startup) and `write-cache.wal` (6 B). Stdout/stderr logs were clean (no errors).

| Runtime check | Verdict |
|---|---|
| Standalone startup (release exe, no UI) | **PASS** |
| Config loading (profile `Creator` and 256 MiB cache reflected in snapshot) | **PASS** |
| Logging (INFO lifecycle lines to stdout, no stderr) | **PASS** |
| IPC handshake `ping` | **PASS** |
| IPC `get_snapshot` (`GetPerformanceSnapshot`) | **PASS** |
| IPC `set_profile` (`SetWorkloadProfile Gaming`; visible in next snapshot/status) | **PASS** |
| IPC `shutdown` (reply `{"shutting_down":true}`) | **PASS** |
| Clean shutdown, exit code 0, no stray `sora-engine` process | **PASS** |

Error paths (same binary):

| Case | Observed | Verdict |
|---|---|---|
| `--help` | usage printed, `exit=0` | **PASS** |
| Malformed config JSON | `sora-engine failed: invalid JSON: failed to parse config '...bad-config.json': invalid type: string "not-a-number", expected u64 at line 1 column 33`, `exit=1` | **PASS** |
| Unknown argument | `sora-engine failed: invalid argument: unknown argument '--bogus'`, `exit=1` | **PASS** |

---

## 4. Architecture completeness: what is Rust vs still C#

**Rust integration is opt-in and sidecar-only.** `UseRustEngine` defaults to `false` (`src/SoraDrive.Core/Models/SoraDriveConfig.cs:70`), and no production file sets it true (only docs/installer comments reference it). When enabled, `SoraSyncOrchestrator.TryInitializeRustEngineAsync` starts `sora-engine.exe` and falls back silently to .NET on any failure (`SoraSyncOrchestrator.cs:1884-1912`, called at line 259).

**Mirrored to Rust (best-effort, .NET still authoritative):** workload profile (`SoraSyncOrchestrator.cs:1947`), game pin/unpin (`:1961`, `:1968`), pause/resume background sync and offline enter/exit (`:2138`, `:2147`, `:2161`, `:2170`). Failures are swallowed (`:1927-1934`).

**Still entirely C#:** the Cloud Files mount and all file I/O. `CloudFilterSyncProvider` is constructed and `Connect()`ed in `SoraSyncOrchestrator.cs:352-394`; placeholder creation, hydration, upload queue, delta sync, metadata index, cache and provider clients all stay in the .NET orchestrator.

**Does `sora-engine.exe` run the CFAPI mount in the production UI?** **No.** `rust/sora-engine/src/main.rs` wires cache, scheduler, gaming, write-back WAL and the IPC server only; `CloudFilterProvider` is never constructed there (only in `filesystem/mod.rs` itself and its live test at `:1862`). The Rust CFAPI module is real and live-tested (`filesystem::tests::live_cfapi_register_placeholder_hydrate_roundtrip ... ok`), but it is not wired into the product binary. In production the engine acts as a **sidecar** (cache/WAL/scheduler/gaming/IPC); the mount is done by C#.

| Architecture item | Verdict |
|---|---|
| `UseRustEngine` opt-in flag, default off, safe fallback | **PASS** |
| Sidecar lifecycle (start, Ping health check, bounded restart, IPC shutdown) — `RustEngineProcessManager.cs`, integration test `RustEngineIpcIntegrationTests.cs` | **PASS** |
| Rust performs the production CFAPI mount | **FAIL** (not wired; C# `CloudFilterSyncProvider` mounts) |
| Rust performs production file sync/upload/download | **FAIL** (not routed; C# does it) |
| Rust engine's own subsystems (cache, WAL, scheduler, gaming, IPC) | **PASS** (78 unit tests + smoke test above) |
| Cloud resolver in `main.rs` | **PARTIAL** — `let resolver: CloudResolver = Arc::new(|_account_id| None);` (`main.rs:307`), so recovered write-back entries stay pending locally instead of uploading; documented in the source as a later phase |

---

## 5. Stub / mock audit

| Search | Result | Verdict |
|---|---|---|
| `todo!()` / `unimplemented!()` in `rust/` | **none** | **PASS** |
| Stub-like comments in `rust/` | only the non-Windows DPAPI stubs in `integrity/mod.rs:332,342` (`#[cfg(not(windows))]`, by design) | **PASS** |
| `NotImplementedException` / `NotSupportedException` in `src/` | `UiConverters.cs:22,38,48,58` (one-way converters' `ConvertBack`), `SeekableEncryptingStream.cs:184,251,252` (non-seekable source / unwritable stream, by design), `SeekableContainerFormat.cs:54` (unsupported container version), `SoraSyncOrchestrator.cs:810` (unsupported `ProviderId`), `UploadQueueManager.cs:723` (defensive `catch (NotImplementedException)` fallback). All matches in `tests/` and `tools/SoraDrive.Benchmarks` are test/bench doubles. | **PASS** (no hidden product stubs) |
| `GoogleCloudStorageProvider` mocked? | Real implementation at `src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs:25`, constructed by the orchestrator at `SoraSyncOrchestrator.cs:791` | **PASS** |
| `rust/sora-engine/src/cloud_storage/mod.rs` mocked? | Real GCS JSON API v1 + resumable protocol over `reqwest`; the HTTP mock server exists only inside `#[cfg(test)]` (`:682-1028`) | **PASS** |

---

## 6. Threading / deadlock / leak risks

**Sync-over-async (`.Result` / `.GetAwaiter().GetResult()` / `.Wait()`):**

| Site | Assessment |
|---|---|
| `SoraSyncOrchestrator.cs:2255` `ShutdownRustEngineAsync(...).GetAwaiter().GetResult()` | **Risk.** `Dispose()` is called from the WPF UI thread (`App.xaml.cs:469`). `RustEngineProcessManager` awaits pipe I/O without `ConfigureAwait(false)` (no matches in that file), so continuations can post to the blocked UI `SynchronizationContext` → deadlock when `UseRustEngine=true` and the sidecar is running. Not reachable with the default config (no sidecar → method returns immediately). |
| `SoraSyncOrchestrator.cs:2272` `_gamingMode?.StopWatcherAsync(...).GetAwaiter().GetResult()` | **Risk** of the same class on the UI thread; not exercised by tests. |
| `RustEngineProcessManager.cs:416` `ShutdownAsync(...).GetAwaiter().GetResult()` | Same context-capture risk; called from `Dispose()`. |
| `WriteCacheEngine.cs:434` `_flusherTask.GetAwaiter().GetResult()` | **Low risk**: the flusher loop and its uploads consistently use `ConfigureAwait(false)` (23 matches), and the CTS is cancelled first. Can still block the caller briefly. |
| `ConfigStore.cs:37` `_ioLock.Wait()` | Synchronous semaphore wait in the sync `Load()` API (paired with the async `LoadAsync`); blocking, not a deadlock by itself. |

**Lock ordering / locks held across await:**
- `rust/.../synchronization/mod.rs`: locks on `pending`, `conflicts`, `journal` are statement-scoped and never held across `.await` (`:499-516`, `:553`, `:567-568`, `:582`). No inversion observed.
- `rust/.../filesystem/mod.rs`: `inner` and `connection_key` locks are each released at the end of their statement/if-let (`:1338-1339`, `:1252-1259`); no lock held while calling the kernel.

**Unbounded queues / tasks:**
- `SyncQueue` is an unbounded `Vec<SyncOp>` (`synchronization/mod.rs:721,771`); entries coalesce per (account, file, kind) but there is no capacity cap.
- Every CFAPI callback spawns a new raw thread with no bound: `FETCH_DATA` (`filesystem/mod.rs:1405`), `FETCH_PLACEHOLDERS` (`:1526`), `NOTIFY_DELETE` (`:1595`), `NOTIFY_RENAME` (`:1639`).
- `SoraSyncOrchestrator` has many fire-and-forget tasks whose exceptions are unobserved, e.g. `_ = _writeEngine.RecoverPendingWritesAsync(ct)` (`:203`), `_ = _configStore.SaveAsync(config, ct)` (`:236`), `_ = _gamingMode.StartWatcherAsync(ct)` (`:254`), plus `Task.Run` sites at `:399`, `:406`, `:1038`, `:1086`.

**Lifetime / use-after-free assumption:** CFAPI callbacks dereference `&'static ProviderInner` obtained from the raw callback context (`filesystem/mod.rs:1352-1367`). The code relies on `CfDisconnectSyncRoot` quiescing callbacks before the `Arc` is dropped (documented in the comment at `:1362-1365`); this is an assumption, not enforced by the type system.

| Threading item | Verdict |
|---|---|
| Lock ordering / locks across await in engine hot paths | **PASS** (none found) |
| Sync-over-async deadlock risk in UI shutdown path (`UseRustEngine=true`) | **PARTIAL** (real risk, only when sidecar enabled; not covered by tests) |
| Bounded queues / bounded task creation | **PARTIAL** (unbounded sync queue and per-callback thread spawn) |
| Callback context lifetime safety | **PARTIAL** (relies on kernel quiescence assumption) |

---

## 7. Verdict summary for TEST 1

| # | TEST 1 item | Verdict |
|---|---|---|
| 1 | Build/test logs present and green (cargo check/test, dotnet build/test) | **PASS** |
| 2 | `rust/target/release/sora-engine.exe` builds (`cargo build --release`, exit 0) | **PASS** |
| 3 | `sora-engine.exe` standalone startup | **PASS** |
| 4 | Config loading (valid + malformed + missing-file fallback) | **PASS** |
| 5 | Logging | **PASS** |
| 6 | IPC handshake: ping / get_snapshot / set_profile / shutdown | **PASS** |
| 7 | Clean shutdown: exit 0, no stray process | **PASS** |
| 8 | Rust vs C# routing audited; sidecar-only integration reported | **PASS** (reported; see item 9-10) |
| 9 | Rust runs production CFAPI mount | **FAIL** (C# mounts; Rust is sidecar) |
| 10 | Rust runs production file sync | **FAIL** (C# only) |
| 11 | Cloud resolver wired in engine binary | **PARTIAL** (always `None`) |
| 12 | Stub/mock audit (`todo!`, `unimplemented!`, `NotImplemented`, mocked GCS) | **PASS** |
| 13 | Deadlock/lock-ordering hazards | **PARTIAL** (UI-thread sync-over-async risk; no lock inversion found) |
| 14 | Unbounded queues/tasks/leaks | **PARTIAL** (unbounded sync queue, unbounded callback threads, unobserved fire-and-forget tasks) |

**Overall:** the project builds and all logged suites pass (283 .NET tests, 22 live CloudFilter tests, 78 Rust tests), and the release `sora-engine.exe` starts, loads config, logs, serves the full IPC handshake and shuts down cleanly with exit 0 and no stray process. The Rust engine is an opt-in sidecar, not the production data path or mount owner; the remaining risks are the UI-thread sync-over-async shutdown path, unbounded callback threads/queue, and the engine's cloud resolver being unwired.
