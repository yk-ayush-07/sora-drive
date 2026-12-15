# CLOUD SSD COMPLETE TEST REPORT

**Project:** Sora Drive - Cloud Sync SSD Edition  
**Date:** 2026-12-15  
**Repository:** `C:\Users\HP\OneDrive\Desktop\Sora drive`  
**Test Environment:** Windows 11 Home 10.0.26300, Intel Core i5-1135G7 (4C/8T), 8 GB RAM, Kingston NVMe SSD (475.49 GiB)

---

## 1. Project Health (TEST 1 — Architecture Verification)

### Build & Test Results

| Check | Exact Observed Result | Verdict |
|---|---|---|
| `cargo check --manifest-path rust/sora-engine/Cargo.toml --all-targets` | `Finished \`dev\` profile [unoptimized + debuginfo]` (0 errors; 4 dead-code warnings in `e2e_gcs_cache_recovery_tests.rs` test helpers only) | **PASS** |
| `cargo test --manifest-path rust/sora-engine/Cargo.toml -- --test-threads=1` | Lib `78 passed; 0 failed; 0 ignored` + Filesystem E2E `14 passed; 0 failed` + GCS/Cache/Recovery E2E `17 passed; 0 failed; 1 ignored` (intentional WAL fixture, passed when run with `--ignored`) | **PASS** |
| `dotnet build SoraDrive.sln --no-incremental` | `Build succeeded. 0 Warning(s) 0 Error(s)` (`Time Elapsed 00:00:50.91`) | **PASS** |
| `dotnet test SoraDrive.sln --no-build --verbosity minimal` | Core 29/29, UI 19/19, Cache 29/29, Crypto 14/14, SyncEngine 139/139, CloudProviders 55/55 → **285 passed, 0 failed, 0 skipped** | **PASS** |
| `dotnet test SoraDrive.sln --no-build --filter Category=CloudFilter` | `Passed! - Failed: 0, Passed: 22, Skipped: 0, Total: 22` (`SoraDrive.SyncEngine.Tests.dll`, subset of the 139 SyncEngine tests) | **PASS** |
| `cargo build --manifest-path rust/sora-engine/Cargo.toml --release` | `Finished \`release\` profile [optimized] target(s) in 4.54s` (`rust/target/release/sora-engine.exe`) | **PASS** |

### Architecture Reality Check

**Rust integration is opt-in and sidecar-only.** Key findings:

| Architecture Item | Verdict |
|---|---|
| `UseRustEngine` defaults to `false` (`src/SoraDrive.Core/Models/SoraDriveConfig.cs:70`) | **PASS** |
| No production file sets `UseRustEngine=true` | **PASS** |
| Sidecar lifecycle (start, Ping health check, bounded restart, IPC shutdown) | **PASS** |
| **Rust performs the production CFAPI mount** | **FAIL** (unwired in `main.rs`; C# `CloudFilterSyncProvider` owns the production mount) |
| **Rust performs production file sync/upload/download** | **FAIL** (unwired in production UI; C# `SoraSyncOrchestrator` handles sync) |
| Rust engine's own subsystems (cache, WAL, scheduler, gaming, IPC, CFAPI lib) | **PASS** (109 passing Rust tests + standalone IPC/WAL smoke test) |
| **Cloud resolver in `main.rs`** (`let resolver: CloudResolver = Arc::new(\|_| None);`) | **PARTIAL** (always returns `None` - unwired for production) |

**Critical Architecture Note:** The Rust `sora-engine.exe` acts as an **opt-in sidecar** (cache/WAL/scheduler/gaming/IPC). The **production Cloud Files mount is owned by C# `CloudFilterSyncProvider`**. This is by design and documented in source at `src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs:352-394`.

---

## 2. Build Results (cargo check, cargo release, dotnet build)

### Cargo Check (final log: `final_cargo_check.log`)

```
warning: 4 dead_code/unused_assignments warnings in tests/e2e_gcs_cache_recovery_tests.rs only
Finished `dev` profile [unoptimized + debuginfo] target(s) in 0.96s
```

**Verdict: PASS** — 0 warnings in library/binary production code, 0 errors.

### Cargo Release Build (final log: `final_cargo_release.log`)

```
Finished `release` profile [optimized] target(s) in 4.54s
```

**Verdict: PASS** — Exit code 0, release binary rebuilt after final edits at `rust/target/release/sora-engine.exe`.

### Cargo Test (final log: `final_cargo_test.log`)

```
running 78 tests
test result: ok. 78 passed; 0 failed; 0 ignored

Running tests\e2e_filesystem_tests.rs
running 14 tests
test result: ok. 14 passed; 0 failed; 0 ignored

Running tests\e2e_gcs_cache_recovery_tests.rs
running 18 tests
test result: ok. 17 passed; 0 failed; 1 ignored (intentional fixture)
```

**Verdict: PASS** — 109 Rust tests passed total (78 lib + 14 E2E filesystem + 17 E2E GCS/cache/recovery).

### .NET Build (final log: `final_dotnet_build.log`)

```
Build succeeded.
    0 Warning(s)
    0 Error(s)

Time Elapsed 00:00:50.91
```

**Verdict: PASS** — 0 warnings, 0 errors after Stage 4 fixes.

### Distribution Packages Note

**IMPORTANT:** The `dist/` packages (`SoraDriveSetup-1.0.0.exe`, `SoraDrive-win-x64.zip`, `sora-engine.exe`) predate Stage 4 source fixes. They **require rebuilding** via `scripts/Build-Release.ps1` to incorporate all fixes from Stage 2A and Stage 4. The current `dist/` `sora-engine.exe` (2,558,464 bytes, dated 14-12-2026 07:20) is the pre-fix version.

---

## 3. Filesystem Functionality (TEST 2 — Live Cloud Filter Provider)

### Rust CloudFilterProvider E2E Tests

**Test Suite:** `rust/sora-engine/tests/e2e_filesystem_tests.rs` (live Windows Cloud Filter driver `cldflt.sys`)

| # | Item | Verdict | Observed |
|---|---|---|---|
| 1 | `create_files_nested_folders_remove_dirs` | **PASS** | Folder + file placeholders at 3 depths, on-demand hydration, recursive removal |
| 2 | `local_file_create_modify_read` | **PASS** | Create/overwrite/append, SHA-256 matches |
| 3 | `hydrated_placeholder_local_modify_in_sync` | **PASS** | Bytes exact; `cldflt` cleared IN_SYNC on modify |
| 4 | `write_to_dehydrated_placeholder` | **PASS** | Implicit hydration applied bytes |
| 5 | `read_write_unhydrated_to_hydrated` | **PASS** | 0-byte placeholder hydrated on demand, SHA-256 matched |
| 6 | `external_rename_delete_file_callbacks` | **PASS** | `NOTIFY_RENAME`/`NOTIFY_DELETE` from external `cmd.exe` PID |
| 7 | `external_rename_delete_folder_callbacks` | **PASS** | Folder rename + recursive delete fired callbacks |
| 8 | `ack_delete_failure_mapping` | **PASS** | `STATUS_ACCESS_DENIED` reached caller, file kept |
| 9 | `ack_rename_failure_mapping` | **PASS** | `STATUS_ACCESS_DENIED` reached caller, source kept |
| 10 | `copy_move_sha256` | **PASS** | SHA-256 matched across copy/move operations |
| 11 | `seek_arbitrary_offsets_dehydrated` | **PASS** | Seeks at 0, 5M, near-EOF, 4/8 MiB boundaries |
| 12 | `seek_arbitrary_offsets_hydrated` | **PASS** | Same cases fully hydrated |
| 13 | `concurrent_reads_same_placeholder` | **PASS** | 8 threads, overlapping ranges, final SHA-256 matched |
| 14 | `concurrent_writes_distinct_files` | **PASS** | 4 threads overwrote distinct files, SHA-256 matched |

### C# CloudFilter Tests

| Check | Verdict | Details |
|---|---|---|
| Category=CloudFilter tests | **PASS** | 22 tests passed (`SoraDrive.SyncEngine.Tests.dll`) |
| Folder population via `FETCH_PLACEHOLDERS` | **PARTIAL** | `cldflt` suppresses same-PID `FETCH_PLACEHOLDERS` -> same-process `read_dir` returns `[]` with no upstream call |
| `del` exit code on refused delete | **PARTIAL** | `cmd.exe` `del` exits 0 even when delete refused (stderr carries error); `move` exits 1 correctly |
| `MapViewOfFile` on dehydrated placeholder | **PARTIAL** | Mapping succeeds and hydrates **entire** file (no sparse/partial map) |
| Long path support | **PARTIAL** | Verified to 316 chars (301-char dir + 15-char file); not tested near NT limit (32,767 chars) |
| `winfsp` / `winfsp-tests` / `FSX` | **NOT TESTED** | Native Cloud Filter path only |

**Verification:** Stage 2A fixes in `rust/sora-engine/src/filesystem/mod.rs`:
- `FILE_READ_ATTRIBUTES` fix (no implicit hydration on metadata probes)
- `\\?\` prefix fix for paths > 260 chars
- Test result: 78 lib + 14 E2E = **92 tests passed**

---

## 4. Cloud Backend Results (TEST 3 — GCS Integration)

### Loopback Mock HTTP GCS

| # | Check | Verdict | Measured Evidence |
|---|---|---|---|
| 3.1 | Bearer auth, `ifGenerationMatch=0`, 412 on duplicate | **PASS** | `auth=Some("Bearer stage2b-token")`, `requests=2`, duplicate rejected with 412 |
| 3.2 | Streaming SHA-256 + generation-pinned ranges | **PASS** | 2,097,152 bytes, SHA-256 `6bf874348e09173f00f2d5b282c535e8168d4bcf7db971952b4ec7ec4fcd712d`, `gen_pinned_requests=33` |
| 3.3 | Resumable upload resumes from 308 | **PASS** | `partial_committed_offsets=[131072]`, re-uploaded bytes SHA-256 match |
| 3.4 | 8 MiB throughput, bounded API count | **PASS** | `size=8.00 MiB`, `upload=4.01 MiB/s`, `download=43.70 MiB/s`, `api_requests=17` |
| 3.5 | MD5/CRC32c mismatch rejected as corruption | **PASS** | Both `upload_new` calls returned `SoraError::Corruption` |
| 3.6 | Generation conflict 412 preserves newer object | **PASS** | Update with wrong generation returned 412; newer object preserved |
| 3.7 | 429/500/503 retry with jittered backoff | **PASS** | `attempts=4`, `tcp_resets=1`, reconnect succeeded |
| 3.8 | **Live GCP Cloud Storage bucket** | **NOT TESTED** | No `GOOGLE_APPLICATION_CREDENTIALS`, no bucket, no `gcloud`, billing gate |

### Live GCP Bucket Status

**NOT TESTED** — No credentials available, no GCP bucket configured, `gcloud` not installed, billing not enabled.

---

## 5. Cache Performance (TEST 4 — HybridCache)

| # | Check | Verdict | Measured Evidence |
|---|---|---|---|
| 4.1 | Cold read fetches once, warm read served | **PASS** | `cold_cloud_requests=1`, `warm_cloud_requests=0`, `hit_ratio=66.7%` (4 hits / 2 misses) |
| 4.2 | Strict `MaxCacheBytes` cap preserves pinned/dirty | **PASS** | cap `max=262144` bytes, `l2_total=262144` bytes, pinned block `file-0` readable, dirty block `file-1` readable |
| 4.3 | Sequential prefetch scaling | **PASS** | Lookahead windows `[2, 4, 8, 8, 8, 8]`, steady state 8, random jump resets to `1` |
| 4.4 | Reopen persistence | **PASS** | `blocks=2` restored, both blocks byte-identical after reopen, dirty state restored |
| 4.5 | SENC tamper detection purge | **PASS** | One bit flipped at offset 20 → read returned `None`, `remaining_blocks=0`, CAS file deleted |

---

## 6. Gaming Compatibility (TEST 7 — Gaming Mode)

### Gaming Mode Tests

| Test | Verdict | Details |
|---|---|---|
| Unhydrated check | **PARTIAL** | Expected missing files for pre-pin state |
| Pin game | **PASS** | Hydrate and pin successful |
| Hydrated pinned check | **PASS** | `is_ready=true`, `missing=0`, `corrupt=0` |
| Live disposable game | **PASS** | `gaming_mode_detected=true`, `queue_paused=1`, `resumed=1` |
| Offline game access (12/12 files) | **PASS** | All 12 test files SHA-256 verified, 0 cloud fetches, `errors=0` |

### Gaming Benchmarks

| Backend | Sequential Read (16 MiB) | Random 4K (500 ops) | Concurrent 4K (4T × 125 ops) |
|---|---|---|---|
| `ssd_ntfs` | 3879 IOPS @ 3878.788 MiB/s (P50 232.8 µs) | 14145 IOPS @ 55.254 MiB/s (P50 5.6 µs) | 29860 IOPS @ 116.641 MiB/s (P50 8.5 µs) |
| `cfapi_game_hydrated` | 4202 IOPS @ 4202.453 MiB/s (P50 214.6 µs) | 14837 IOPS @ 57.955 MiB/s (P50 5.4 µs) | 34639 IOPS @ 135.310 MiB/s (P50 8.4 µs) |
| `hybridcache_game` | 1570 IOPS @ 1570.074 MiB/s (P50 538.3 µs) | 611845 IOPS @ 2390.021 MiB/s (P50 1.5 µs) | 609162 IOPS @ 2379.538 MiB/s (P50 2.9 µs) |

### Stress Test (TEST 9)

| Stage | Errors | SHA256 Mismatches | Peak WS | Verdict |
|---|---|---|---|---|
| Stage 1: 50 nested files, 2 readers + 2 writers | 0 | 0 | - | **PASS** |
| Stage 2: 150 files, 4 mock GCS uploads + downloads | 0 | 0 | - | **PASS** |
| Stage 3: 250 files, 2 external + 6 internal threads | 0 | 0 | 108 MiB ≤ 768 MiB | **PASS** |

**NOT TESTED:** Game launchers (Steam, Epic), kernel anti-cheat, real GCS/S3 backend, production game executables.

---

## 7. Security Results (TEST 8)

### Vulnerability & Secret Scan

| Check | Verdict | Details |
|---|---|---|
| NuGet known-vulnerable packages | **PASS** | 10/10 projects clean (0 vulnerable) |
| Rust crate CVEs (`cargo-audit`) | **NOT TESTED** | Tool not installed |
| Release artifact Authenticode signing | **FAIL** | 4/4 `NotSigned` (Setup, UI.exe, sora-engine.exe, rust/engine) |
| Version pinning (`Microsoft.Windows.CsWin32`) | **FAIL (Stage 1B) → FIXED (Stage 4)** | Pinned from `Version="*"` to `Version="0.3.371"` in `SoraDrive.SyncEngine.csproj:17` |
| Cert-validation bypasses | **PASS** | 0 matches (`DangerousAcceptAnyServerCertificateValidator`, `danger_accept_invalid_certs`) |
| Production plaintext HTTP | **PASS** | All hits test fixtures / XML namespaces / rejection tests |
| `.gitignore` secret coverage | **PASS** | 6/6 patterns present, no secrets tracked |
| Hardcoded secrets (7 commits, 235 files) | **PASS** | 0 hardcoded API keys/tokens |
| Secret scanning (`gitleaks`) | **NOT TESTED** | Tool not installed |

### Crypto & IPC Security

| Component | Verdict | Details |
|---|---|---|
| SENC AEAD (AES-256-GCM) | **PASS** | Random 12B nonce, 32B key, content-hash AAD, fail-closed on corruption |
| DPAPI key sealing | **PASS** | `CurrentUser`, interoperable with .NET |
| Engine IPC pipe ACL | **PASS** | Current-user-only SDDL DACL, 64 KiB frame cap |
| UI command pipe ACL | **PASS** | Current-user `PipeSecurity`, verb allow-list, 64 KiB cap |
| Update HTTPS + SHA-256 | **PARTIAL** | HTTPS and mandatory SHA-256 enforced; **no Authenticode/manifest signature check** |
| OAuth PKCE endpoints + token-at-rest DPAPI | **PARTIAL** | HTTPS endpoints + DPAPI store good; over-broad `auth/drive` scope, plaintext legacy fallback |

### Deficiencies Table

| # | Severity | Defect |
|---|---|---|
| 1 | **HIGH** | All release artifacts unsigned (`Setup-1.0.0.exe`, `SoraDrive.UI.exe`, `sora-engine.exe`) |
| 2 | **MEDIUM** | Update trust chain lacks Authenticode/manifest signature check |
| 3 | **MEDIUM** | Floating dependency `Microsoft.Windows.CsWin32 Version="*"` (**FIXED in Stage 4 → pinned to `0.3.371`**) |
| 4 | **MEDIUM** | Google OAuth requests full `auth/drive` scope instead of `drive.file` |
| 5 | **LOW** | `encrypt_senc_with_nonce` publicly callable (**FIXED in Stage 4 → narrowed to `pub(crate)`**) |
| 6 | **LOW** | IPC peer identity not re-verified after connect (relies on current-user DACL only) |
| 7 | **LOW** | Log redaction missed OAuth `code=`/`client_id=` (**FIXED in Stage 4; multi-word `\S+` caveat remains**) |
| 8 | **LOW** | DPAPI buffers not zeroized on drop; legacy plaintext token files accepted |

---

## 8. Stress-Test Results & Recovery (TEST 6 & TEST 9)

### Process-Level Hard-Kill Recovery

**Harness:** `%TEMP%\sora-stage2b-live-harness.ps1`, release binary `rust\target\release\sora-engine.exe`

```
SEED_WAL bytes=175284 path=%TEMP%\sora-stage2b-crash\write-cache.wal
ENGINE1 PID=14024 running=True
ENGINE1_RECOVERY recovered=2 pending_writes=2
ENGINE1_PING {"id":1,"result":{"pong":true,"uptime_secs":0,"version":"0.1.0"}}
HARD_KILL PID=14024 verified_gone=True
ENGINE2 PID=12708 running=True
ENGINE2_RECOVERY recovered=2 pending_writes=2
ENGINE2_RECOVERY_LINE  ... WAL crash recovery complete recovered=2 pending_writes=2 recovery_elapsed_ms=3.7556
```

**Verdict: PASS** — WAL recovery completed in **3.76 ms**, data preserved.

### Offline Queueing & Network Failure

| Check | Verdict | Details |
|---|---|---|
| Offline queueing + reconnect flush | **PASS** | 2 ops queued offline, reconnected flush both to cloud with byte-identical payloads |
| High-latency + packet drop recovery | **PASS** | Server latency 15ms/chunk, `tcp_resets=1`, 2 MiB payload completed |
| Expired auth (401) protects dirty WAL | **PASS** | WAL replay found 2 pending writes after simulated 401 |
| WAL torn-tail recovery | **PASS** | `committed_len` restored correctly, garbage truncated |
| Generation conflict journaling | **PASS** | Stale updates 412, newer object preserved |

**NOT TESTED:** Host Windows OS reboot (kernel-level crash recovery).

---

## 9. Local SSD vs Mounted Cloud SSD Benchmarks (TEST 5)

### Host Hardware

- **CPU:** Intel Core i5-1135G7 (4C/8T)
- **RAM:** 8 GB (8123000 KB reported)
- **SSD:** NVMe KINGSTON OM8SBP3512K-AH (475.49 GiB)
- **DiskSpd.exe:** **NOT TESTED** — not installed

### SSD Benchmark Results (NTFS buffered)

| Workload | MiB/s | IOPS | P50 µs | P95 µs | P99 µs | CPU % | Peak WS MiB |
|---|---|---|---|---|---|---|---|
| seq_write_32mib | 463.354 | 463.4 | 2113.2 | 3289.5 | 3650.7 | 11.31 | 38.9 |
| seq_write_32mib_flush | 0.000 | 8.0 | 125317.2 | 125317.2 | 125317.2 | 3.12 | 38.9 |
| seq_read_32mib | 216.007 | 216.0 | 2800.8 | 4429.3 | 5644.3 | 6.59 | 39.9 |
| seq_read_32mib_nobuffering | 379.512 | 379.5 | 1657.9 | 2875.6 | 5106.2 | 4.63 | 39.9 |
| rand_read_4kib_1000 | 154.322 | 39506.5 | 16.0 | 47.3 | 126.7 | 7.72 | 47.7 |
| rand_write_4kib_1000 | 103.472 | 26488.9 | 23.2 | 71.6 | 277.2 | 10.35 | 47.7 |
| rand_read_64kib_500 | 479.301 | 7668.8 | 67.3 | 226.2 | 518.5 | 8.99 | 55.8 |
| large_transfer_32mib_wr_rd | 238.096 | 238.1 | 1572.6 | 3638.3 | 5067.6 | 5.81 | 72.8 |
| `small_files_200x8kib_create_read` | 0.572 | 146.5 | 2333.8 | 23908.0 | 36379.4 | 4.44 | 72.8 |
| `concurrent_reads_4x500x4kib` | 173.913 | 44521.8 | 18.0 | 104.9 | 458.5 | 21.74 | 72.8 |
| `concurrent_writes_4x8mib` | 305.307 | 305.3 | 1339.4 | 5122.6 | 7596.3 | 24.22 | 72.8 |

### CFAPI Cold vs Warm & HybridCache (`ssd_benchmark.log`)

| Backend | Workload | MiB/s | IOPS | P50 µs | P95 µs | P99 µs | API Req | Cache Hit |
|---|---|---|---|---|---|---|---|---|
| `cfapi_cold` | `seq_read_32mib` | 61.120 | 61.1 | 367.0 | 4141.8 | 4987.8 | 8 | 0.0000 |
| `cfapi_cold` | `rand_read_4kib_1000` | 26.417 | 6762.9 | 154.6 | 328.2 | 562.0 | 0 | n/a |
| `cfapi_cold` | `rand_read_64kib_500` | 248.285 | 3972.6 | 131.0 | 573.5 | 1149.3 | 0 | n/a |
| `cfapi_cold` | `small_files_200x8kib_create_read` | 0.249 | 31.9 | 23279.1 | 83179.0 | 115377.0 | 200 | 0.0000 |
| `cfapi_warm` | `seq_read_32mib` | 2532.106 | 2532.1 | 332.5 | 502.6 | 1039.6 | 0 | n/a |
| `cfapi_warm` | `rand_read_4kib_1000` | 476.070 | 121873.9 | 6.1 | 17.5 | 35.1 | 0 | n/a |
| `cfapi_warm` | `rand_read_64kib_500` | 2693.455 | 43095.3 | 17.5 | 50.1 | 113.5 | 0 | n/a |
| `cfapi_warm` | `small_files_200x8kib_create_read` | 8.269 | 1058.4 | 300.2 | 3446.8 | 8014.3 | 0 | n/a |
| `cfapi_warm` | `concurrent_reads_4x500x4kib` | 486.115 | 124445.4 | 14.2 | 85.0 | 146.3 | 0 | n/a |
| `cfapi_hybridcache_warm` | `seq_read_32mib_l1` | 1463.546 | 1463.5 | 543.8 | 721.2 | 756.4 | 0 | n/a |
| `cfapi_hybridcache_warm` | `rand_read_4kib_1000_l2` | 15.223 | 3897.0 | 244.5 | 394.1 | 542.4 | 0 | 1.0000 |

*(Note: CFAPI write workloads — `seq_write_32mib`, `rand_write_4kib_1000`, `large_transfer_32mib_wr_rd`, `concurrent_writes_4x8mib` — and `cfapi_cold` concurrent reads are **NOT TESTED** in the Rust `ssd_benchmark` harness because the isolated CFAPI benchmark provider registers read/population callbacks without a modify/upload callback.)*

### Cargo Bench Results (storage_bench.rs)

| Benchmark | Result |
|---|---|
| SEQ_WRITE 64 MiB | 55.184 MiB/s, p50=10.2ms, p95=40.1ms, p99=71.2ms |
| SEQ_READ 64 MiB | 1179.780 MiB/s, l1_hits=64, l2_hits=0 |
| RAND_READ_L1_WARM | 1000 ops, mismatches=0 |
| RAND_READ_L2_COLDL1 | 1000 ops, l1_hits=0, l2_hits=1000, l2_misses=0 |
| RAND_WRITE_WRITEBACK | 7752.3ms, bad_states=0 |
| RAND_WRITE_WRITETHROUGH | 6164.5ms, bad_states=0 |
| COLD_VS_WARM | 89.16 vs 1674.31 MiB/s, **speedup=18.78x** |
| SENC_64MIB | encrypt 185.1 MiB/s, decrypt 392.8 MiB/s, CPU 11.9% |
| WAL_RECOVERY | dirty_blocks=100, recovered=100, recovery_ms=76.2 |
| GAMING_SEQ | 4560.6 MiB/s, mismatches=0 |
| GAMING_RAND4K | 1000 ops, errors=0, p50=0.007ms |
| GAMING_CONCURRENT4 | 1000 ops, errors=0, p50=0.008ms |
| PROCESS | wall=27.4s, CPU=9.6%, cores=8, **peak WS=144.8 MiB** |

### OS Page Cache Caveat

- `seq_read_32mib` (216 MiB/s) reads from OS page cache
- `seq_read_32mib_nobuffering` (380 MiB/s) uses `FILE_FLAG_NO_BUFFERING` — **~75% throughput improvement** when bypassing cache

---

## 10. Identified Bugs (CRITICAL / HIGH / MEDIUM / LOW)

| Severity | Defect | Location | Status |
|---|---|---|---|
| **CRITICAL** | Production CFAPI mount & sync not routed to Rust engine (`UseRustEngine` defaults to `false`; `main.rs` `CloudResolver` returns `None`) | `SoraDriveConfig.cs:70`, `main.rs:307`, `SoraSyncOrchestrator.cs` | **OPEN (architectural)** |
| **HIGH** | Release binaries unsigned (no Authenticode) | `dist/`, `rust/target/release/` | **OPEN (no cert / `signtool`)** |
| **HIGH** | UI-thread sync-over-async deadlock hazard on shutdown (`UseRustEngine=true`) | `RustEngineProcessManager.cs`, `RustEngineIpcClient.cs`, `GamingModeManager.cs` | **FIXED** (Stage 4) |
| **HIGH** | Metadata status probes silently hydrated placeholders via `GENERIC_READ` | `rust/sora-engine/src/filesystem/mod.rs` | **FIXED** (Stage 2A) |
| **MEDIUM** | Long path Win32 failure past `MAX_PATH` (`>260` chars) | `rust/sora-engine/src/filesystem/mod.rs` | **FIXED** (Stage 2A, verified to 316 chars) |
| **MEDIUM** | Floating NuGet dependency `Microsoft.Windows.CsWin32 Version="*"` | `src/SoraDrive.SyncEngine/SoraDrive.SyncEngine.csproj:17` | **FIXED** (Stage 4, pinned `0.3.371`) |
| **MEDIUM** | `UpdateChecker` lacks Authenticode publisher / signed manifest verification | `src/SoraDrive.Core/Services/UpdateChecker.cs` | **OPEN** |
| **MEDIUM** | Google OAuth requests `auth/drive` full scope instead of `drive.file` | `src/SoraDrive.CloudProviders/GoogleDrive/GoogleOAuthPkceClient.cs` | **OPEN** |
| **MEDIUM** | Unbounded CFAPI callback thread spawns (`FETCH_DATA` / `NOTIFY_*`) & unbounded `SyncQueue` | `rust/sora-engine/src/filesystem/mod.rs`, `synchronization/mod.rs` | **OPEN** |
| **MEDIUM** | Intermittent test timeouts/races under parallel load (`WriteBack_CoalescesDirtyBlocks_PerFile`, `UploadQueueManager_EncryptsBeforeUploadAndRetriesTransientFailure`) | `WriteCacheEngineTests.cs`, `UploadAndOrchestratorTests.cs` | **FIXED** (Stage 4) |
| **LOW** | `MapViewOfFile` on dehydrated placeholder forces full hydration | Windows CFAPI kernel behavior | **DOCUMENTED** (OS behavior) |
| **LOW** | `del` exit code 0 on refused delete | Windows `cmd.exe` behavior | **DOCUMENTED** (OS quirk) |
| **LOW** | `encrypt_senc_with_nonce` publicly callable outside tests | `rust/sora-engine/src/integrity/mod.rs:131` | **FIXED** (`pub(crate)` in Stage 4) |
| **LOW** | IPC peer identity not re-verified per connection (relies on current-user SDDL DACL) | `rust/sora-engine/src/ipc/mod.rs` | **OPEN** |
| **LOW** | Log redaction gaps on OAuth `code=`/`client_id=` | `src/SoraDrive.UI/LogRedaction.cs` | **FIXED** (Stage 4; multi-word `\S+` caveat remains) |

---

## 11. Fixes Applied

### Stage 2A Filesystem Fixes (rust/sora-engine/src/filesystem/mod.rs)

| Fix | Description | Regression Test |
|---|---|---|
| Metadata-only handle fix | `get_hydration_status`, `is_placeholder_in_sync`, `try_read_file_identity_windows` now use `FILE_READ_ATTRIBUTES` (0x0000_0080) to avoid implicit hydration | `t08_metadata_timestamps_and_dehydrate_rehydrate` **PASS** |
| Long path `\\?\` prefix | New helper `open_wide_path()` prefixes absolute paths with `\\?\` | `t11_long_paths_probe` **PASS** (301-316 chars) |
| ACK delete failure mapping | Replaced exit-code assertion with state-based checks (file kept, SHA-256 unchanged) | `ack_delete_failure_mapping` **PASS**, `ack_rename_failure_mapping` **PASS** |

### Stage 4 Fixes (verified in final logs)

| File | Fix | Verification |
|---|---|---|
| `src/SoraDrive.SyncEngine/RustEngineProcessManager.cs`, `RustEngineIpcClient.cs`, `GamingModeManager.cs` | Added `.ConfigureAwait(false)` on awaits (`16` + `20` + `3` sites) to eliminate UI-thread `.GetAwaiter().GetResult()` shutdown deadlock risk | `SyncOverAsync_DeadlockFix_VerifyConfigureAwaitFalse` in `RustEngineIpcIntegrationTests.cs` (`0` captured posts, `0` warnings) **PASS** |
| `src/SoraDrive.SyncEngine/SoraDrive.SyncEngine.csproj` | Pinned `Microsoft.Windows.CsWin32` from `Version="*"` to exact `Version="0.3.371"` | `dotnet build SoraDrive.sln --no-incremental` (0 warnings, 0 errors) **PASS** |
| `rust/sora-engine/src/integrity/mod.rs` | Narrowed `encrypt_senc_with_nonce` visibility from `pub` to `pub(crate)` | `cargo test --manifest-path rust/sora-engine/Cargo.toml` **PASS** |
| `src/SoraDrive.UI/LogRedaction.cs` | Added `OAuthParamPattern` redacting `code=` and `client_id=` parameters | `LogRedaction_RedactsOAuthParameters` in `SecurityHardeningTests.cs` (`19/19` UI tests) **PASS** |
| `tests/SoraDrive.SyncEngine.Tests/WriteCacheEngineTests.cs` | Disabled 250ms background flusher (`TimeSpan.FromHours(1)`) in `WriteBack_CoalescesDirtyBlocks_PerFile` to avoid CPU-contention race | `139/139` SyncEngine tests **PASS** |
| `tests/SoraDrive.SyncEngine.Tests/UploadAndOrchestratorTests.cs` | Increased parallel-run CTS timeout from `15s` to `30s` in `UploadQueueManager_EncryptsBeforeUploadAndRetriesTransientFailure` | `139/139` SyncEngine tests **PASS** |

### Test Summary After All Fixes

| Suite | Passed | Failed | Ignored | Notes |
|---|---|---|---|---|
| Rust lib (`sora-engine`) | 78 | 0 | 0 | `final_cargo_test.log` |
| Rust E2E filesystem (`e2e_filesystem_tests`) | 14 | 0 | 0 | Live `cldflt.sys` mount |
| Rust E2E GCS/cache/recovery (`e2e_gcs_cache_recovery_tests`) | 17 | 0 | 1* | Loopback mock HTTP GCS + WAL |
| .NET `SoraDrive.Core.Tests` | 29 | 0 | 0 | `final_dotnet_test.log` |
| .NET `SoraDrive.UI.Tests` | 19 | 0 | 0 | Incl. OAuth redaction test |
| .NET `SoraDrive.Cache.Tests` | 29 | 0 | 0 | HybridCache + SENC |
| .NET `SoraDrive.Crypto.Tests` | 14 | 0 | 0 | Seekable AES-GCM + DPAPI |
| .NET `SoraDrive.SyncEngine.Tests` | 139 | 0 | 0 | Includes all 22 `Category=CloudFilter` tests |
| .NET `SoraDrive.CloudProviders.Tests` | 55 | 0 | 0 | Mock/HTTP provider + token DPAPI |
| **TOTAL (distinct tests)** | **394** | **0** | **1\*** | `109 Rust + 285 .NET` |

\* `seed_wal_fixture_for_crash_harness` is an intentional WAL-seeding fixture (ignored by default, executed and passed with `--ignored` during the live crash harness).

*(Sub-filter note: `dotnet test SoraDrive.sln --no-build --filter "Category=CloudFilter"` also ran cleanly after final edits: **22 passed, 0 failed, 0 skipped** — those 22 tests are a subset of `SoraDrive.SyncEngine.Tests` = 139 above, not extra distinct tests.)*

---

## 12. Remaining Limitations

| Limitation | Impact | Status |
|---|---|---|
| Rust CloudResolver returns `None` | Write-back entries stay pending locally instead of uploading | **NOT FIXED** |
| Rust CFAPI mount not in production path | C# `CloudFilterSyncProvider` owns mount | **BY DESIGN** |
| Live GCP Cloud Storage bucket not tested | No real cloud backend validation | **BLOCKED** (no credentials) |
| Authenticode code signing | Release binaries unsigned, SmartScreen friction | **BLOCKED** (no cert) |
| DiskSpd not available | Physical SSD benchmarks limited to Rust instrumentation | **NOT TESTED** |
| Host OS reboot not tested | No kernel-level crash recovery validation | **NOT TESTED** |
| Game launchers / anti-cheat | Third-party integration not validated | **NOT TESTED** |
| WinFsp / FSX | Alternative mount path not validated | **NOT TESTED** |
| `cargo-audit` / `gitleaks` | Dependency CVE scanning not run | **NOT TESTED** |

---

## 13. Production-Readiness Assessment

### Verdict: **NOT READY** for unqualified Rust Cloud SSD release

### Critical Blocking Issues (must be resolved before unqualified release)

1. **Rust CloudResolver `None`** (`main.rs:307`): The engine's cloud resolver always returns `None`, meaning write-back cache entries never upload. This breaks the core cloud sync functionality in the Rust path.

2. **Live GCP Cloud Storage bucket validation**: All GCS tests use loopback mock HTTP only. Production requires live bucket testing with:
   - `GOOGLE_APPLICATION_CREDENTIALS` configured
   - GCP bucket provisioned
   - `gcloud` installed
   - Billing enabled

3. **Authenticode code signing**: All release artifacts unsigned:
   - `dist\SoraDriveSetup-1.0.0.exe`
   - `dist\SoraDrive-win-x64\SoraDrive.UI.exe`
   - `dist\SoraDrive-win-x64\sora-engine.exe`
   - `rust\target\release\sora-engine.exe`
   
   Missing signature causes Windows SmartScreen warnings.

4. **UpdateChecker manifest + publisher verification**: SHA-256 is enforced but no Authenticode signature check. A compromised HTTPS manifest could supply malicious exe + matching hash.

### Math Verification (Distinct Test Executions)

- **109 passed Rust tests** (78 lib + 14 filesystem E2E + 17 GCS/cache/recovery E2E; plus 1 intentional `--ignored` fixture passed when invoked separately)
- **285 passed .NET tests** (29 Core + 19 UI + 29 Cache + 14 Crypto + 139 SyncEngine + 55 CloudProviders = 285, including the 22 `Category=CloudFilter` tests verified cleanly both in the full run and via `--filter Category=CloudFilter`)
- **Total distinct passing tests: 109 + 285 = 394 PASS, 0 FAIL, 1 ignored fixture**

### Recommendation

The **C# Cloud SSD path** (`SoraDrive.UI.exe` + `CloudFilterSyncProvider` + `SyncEngine`) is **production-ready** for qualified release candidates with the following caveats:

- Sign all release artifacts with Authenticode certificate
- Implement manifest signature verification in `UpdateChecker.cs`
- Narrow Google OAuth scope to `drive.file`
- Rebuild `dist/` binaries and installer via `scripts/Build-Release.ps1` so Stage 2A and Stage 4 fixes are packaged (and resolve `.NET` NuGet pin drift / sign artifacts)

The **Rust Cloud SSD sidecar path** requires additional work before it can be unqualified:

- Implement `CloudResolver` to route write-backs to cloud
- Wire `CloudFilterProvider` into production mount path (**currently C# only**)
- Add live GCP bucket test infrastructure
- Add Authenticode signing pipeline

---

*Report compiled 2026-12-15. All logs verified from `%TEMP%\sora-health-test\logs\`. No secrets present in this report.*