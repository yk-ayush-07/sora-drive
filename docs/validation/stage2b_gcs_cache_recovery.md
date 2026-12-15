# Stage 2B - TEST 3, TEST 4, TEST 6 validation (GCS loopback, SSD cache, crash recovery)

**Repository:** `C:\Users\HP\OneDrive\Desktop\Sora drive`
**Validation date:** 2026-12-14 (logs 21:26-21:28 local; confirmation run 21:29 local)
**Scope:** `rust/sora-engine/tests/e2e_gcs_cache_recovery_tests.rs` against `rust/sora-engine/src/` (`cloud_storage`, `cache`, `prefetch`, `synchronization`, `journal`, `integrity`), plus a live `--release` `sora-engine.exe` hard-kill/restart harness.
**Isolation rule:** every test creates its own `%TEMP%\sora-stage2b-*` directory that is removed by `Drop`; the harness used a dedicated `%TEMP%\sora-stage2b-crash` directory and a dedicated named pipe. The production sync root and the running `SoraDrive.UI` (PID 20292) were never touched.

**Evidence sources**

| Log | Contents |
|---|---|
| `%TEMP%\sora-health-test\logs\e2e_gcs_cache_recovery.log` | 21:26:24 run, UTF-16 PowerShell capture, 18 tests (17 passed, 1 ignored), all TEST 3/4/6 `println!` metrics |
| `%TEMP%\sora-health-test\logs\live-crash-harness.log` | 21:27:49-21:27:53 transcript of the real `Stop-Process -Force` + restart harness |
| `%TEMP%\sora-health-test\logs\full-suite.log` | 21:28:14 full `cargo test` run (78 lib + 14 filesystem E2E + 17 cache/GCS E2E) |
| `%TEMP%\sora-stage2b-live-harness.ps1` | the harness script itself (retained as evidence; not a directory) |

---

## 1. Environment cleanup and process state

Commands and raw results at report time (21:29:52 local):

```
Get-ChildItem $env:TEMP -Directory -Filter "sora-stage2b-*" -Force | Measure-Object | Select -Expand Count
0
Get-Process sora-engine -ErrorAction SilentlyContinue | Measure-Object | Select -Expand Count
0
Get-Process SoraDrive.UI -> Id 20292, StartTime 14-12-2026 19:53:02
```

- The harness removes `%TEMP%\sora-stage2b-crash` after `Stop-Transcript`; the directory is **absent** now, and no `sora-stage2b-*` directory of any kind remains.
- `sora-engine` is **not running** (count 0). `SoraDrive.UI` (PID 20292) is still running and was left untouched.
- The only `sora-stage2b*` item left in `%TEMP%` is the harness file `sora-stage2b-live-harness.ps1` (6,271 bytes), deliberately kept as evidence.

**Verdict: PASS.**

---

## 2. Source modification audit for Stage 2B

`rust/` is untracked in git (`git status` shows `?? rust/`), so a baseline diff is unavailable; the audit is by file modification time. Stage 2B started after the Stage 2A report was written at **21:17:49**.

```
(Get-ChildItem rust\sora-engine\src -Recurse -File |
   Where-Object { $_.LastWriteTime -gt [datetime]'2026-12-14 21:18:00' }).Count
0
```

Newest `src/` file: `rust/sora-engine/src/filesystem/mod.rs` at **21:12:47** - i.e. during Stage 2A, before Stage 2B began. No engine source file was modified during Stage 2B.

Files that did change during Stage 2B:

| File | Time | Nature |
|---|---|---|
| `rust/sora-engine/tests/e2e_gcs_cache_recovery_tests.rs` | 21:26:08 | test-only edits (metrics/wording); 18 test functions unchanged in intent |
| `rust/target/release/sora-engine.exe` | 21:27:12 | build artifact used by the harness (source-built, not hand-modified) |

**Verdict: PASS - no Stage 2B change to engine source.**

---

## 3. Exact current test result (confirmation run)

Command (with `$env:USERPROFILE\.cargo\bin` on `PATH`):

```
cargo test --manifest-path rust/sora-engine/Cargo.toml --test e2e_gcs_cache_recovery_tests
```

Exact result:

```
running 18 tests
test seed_wal_fixture_for_crash_harness ... ignored
test result: ok. 17 passed; 0 failed; 1 ignored; 0 measured; 0 filtered out; finished in 2.33s
```

- Cargo wall time: **3.01 s** (incremental build 0.52 s).
- Total test functions: **18**; **17 passed**, **0 failed**, **1 ignored**.
- The ignored test is `seed_wal_fixture_for_crash_harness`, an intentional fixture that does nothing unless `SORA_SEED_WAL_DIR` is set. The harness invoked it explicitly with `--ignored` and it **passed** (`1 passed; ... finished in 0.03s`). It is not a skipped validation.
- The earlier dedicated run (`e2e_gcs_cache_recovery.log`, 21:26:24) reported the same **17 passed / 0 failed / 1 ignored** in **2.54 s**; the full-suite run at 21:28:14 the same counts in **4.01 s**.
- The test build emits 4 compiler warnings in the test file only (`committed_after` never read, `RecordedReq::method` never read, `ResumableSession::expected_generation` never read, `FakeCloud::object_count` never used). Warnings, not failures; no engine-source warning.

**Verdict: PASS.**

---

## 4. TEST 3 - Loopback mock HTTP GCS integration

The mock is a real TCP server bound to `127.0.0.1:0` (ephemeral port), serving the GCS JSON-API subset the Rust `GcsStorageClient` implements: `uploadType=media` + `ifGenerationMatch`, resumable initiation + `308 Resume Incomplete`, generation-pinned range GETs, server-reported CRC32c/MD5, injected 429/500/503, and abrupt TCP resets. Auth is `Bearer stage2b-token` against bucket `test-bucket`. Plain HTTP on loopback only; no TLS and no real GCS endpoint.

| # | Check | Verdict | Measured evidence |
|---|---|---|---|
| 3.1 | Bearer auth on every request, `uploadType=media`, `ifGenerationMatch=0` on create, 412 on duplicate create | **PASS** | `auth=Some("Bearer stage2b-token")`, `requests=2`, duplicate rejected with 412, object generation stayed `1` |
| 3.2 | Streaming SHA-256 + partial range reads pinned to exact generation; stale generation rejected | **PASS** | 2,097,152 bytes, SHA-256 `6bf874348e09173f00f2d5b282c535e8168d4bcf7db971952b4ec7ec4fcd712d`, `requests=34`, `gen_pinned_requests=33`, stale generation `999` → 412 |
| 3.3 | Resumable upload resumes from server-reported `308` committed offset | **PASS** | 1,048,576 bytes, `partial_committed_offsets=[131072]`, re-uploaded bytes SHA-256 match |
| 3.4 | 8 MiB transfer throughput and bounded API request count | **PASS** (loopback only) | `size=8.00 MiB`, `upload=4.01 MiB/s`, `download=43.70 MiB/s`, `api_requests=17` (asserted `< 40`). Timing is loopback + local disk, **not** WAN/GCS throughput |
| 3.5 | MD5 and CRC32c mismatch rejected as corruption | **PASS** | both `upload_new` calls returned `SoraError::Corruption` |
| 3.6 | Generation conflict: stale update gets 412 and newer object preserved | **PASS** | update with generation 1 after gen-2 exists returned 412; `conflict.bin` still generation `2` / `version-B` |
| 3.7 | Retry with jittered backoff on 429/500/503, reconnect after TCP reset | **PASS** | `attempts=4` (3 failures + 1 success), `elapsed=79.3176ms`, `tcp_resets=1`, reconnect succeeded |
| 3.8 | **Live GCP Cloud Storage bucket** (real network, real IAM, real billing) | **NOT TESTED** | No credentials and no bucket available: `GOOGLE_APPLICATION_CREDENTIALS` empty, `GCS_BUCKET` empty, no service-account JSON in the repo, `gcloud` not installed. Live bucket also gated on GCP billing enablement. Everything in TEST 3 above is mock-only |

> Metric note: the line `api_requests=17 (upload_requests=9, download_requests=8)` contains a literal sub-breakdown string in the test's `println!`; only the total `api_requests=17` is measured/asserted. It is reported here exactly as printed, with that caveat.

**TEST 3 verdict: PASS for mock HTTP GCS integration; NOT TESTED for live GCP Cloud Storage.**

---

## 5. TEST 4 - Local SSD HybridCache

| # | Check | Verdict | Measured evidence |
|---|---|---|---|
| 4.1 | Cold read fetches once, warm read served from cache with **zero** cloud requests | **PASS** | `cold_cloud_requests=1`, `warm_cloud_requests=0` (GET counter unchanged at 1), `hit_ratio=66.7% (4 hits / 2 misses)`, bytes identical both times |
| 4.2 | Strict `MaxCacheBytes` cap with pinned and dirty blocks protected from eviction | **PASS** | cap `max=262144` bytes, `l2_total=262144` bytes (never exceeded), `blocks=4`, pinned block `file-0` and dirty block `file-1` both readable with correct first bytes, dirty list exactly 1 entry ending `:0`; a later block (`file-9`) was not readable after the cap was reached (`evicted_visible=false`, an observed print, not a separate assertion) |
| 4.3 | Sequential prefetch grows lookahead, random jump resets it | **PASS** | lookahead windows `[2, 4, 8, 8, 8, 8]`, steady state 8, random jump reset to `1` |
| 4.4 | Reopen persistence of block mappings, pin, priority and dirty state | **PASS** | `blocks=2` restored, both blocks byte-identical after reopen, dirty entry `def0b17f603285ef:2729cb6f68244280:1` (block 1) restored |
| 4.5 | SENC tamper detection: corrupted ciphertext never returned and purged | **PASS** | block `5885bdc941fb4453bee82cf14fa17186c4445bc0ba8f3d3a86a21a370a03bca7`; one bit flipped at offset 20; read returned `None`, `remaining_blocks=0`, CAS file deleted, `verify_all_blocks().corrupted_purged == 0` (already purged) |

> Note on 4.2: the test asserts cap compliance, pinned/dirty survival and block-count bound. It does not separately assert the *ordering policy* (pure LRU vs LFU victim choice); eviction of the post-cap block is printed as an observation. The user-visible guarantee (cap respected, pins and dirty data never evicted) is what was asserted and passed.

**TEST 4 verdict: PASS (5/5 checks).**

---

## 6. TEST 6 - Offline queueing, network failure and crash recovery

### 6.1 In-process checks (cargo test)

| # | Check | Verdict | Measured evidence |
|---|---|---|---|
| 6.1 | Offline queueing and flush on reconnect with no data loss | **PASS** | 2 ops queued while offline (`Offline (queueing)`, `pop_next() == None`), failed flush retained `pending_count=2`, reconnect flushed both to cloud (`CloudAcked`, `pending_count=0`), queue then dispatched 2 ops with byte-identical payloads |
| 6.2 | High-latency + mid-stream packet/chunk drop recovery | **PASS** | server latency 15 ms/chunk, `elapsed=749.5124ms`, injected `tcp_resets=1`, 2 MiB payload completed, stored bytes equal source, resumable offset honored |
| 6.3 | Expired auth (401) protects dirty WAL across restart | **PASS** | flush returned `Failed` with `pending_count=2`, WAL replay found 2 `Write` records, restart `recover_pending_writes()=2`, flush after re-auth `CloudAcked`, 2 uploads, last block's bytes durable |
| 6.4 | WAL torn-tail recovery truncates garbage without losing committed frames | **PASS** | `committed_len=81`, appended 20 garbage bytes → replayed **3** entries with `committed_len` restored to 81 and file truncated; truncated-payload copy replayed **2** entries (tail frame discarded, prefix kept); magic `SRWL` intact |
| 6.5 | Generation conflict journaled, remote preserved, not retried as pending | **PASS** | expected generation `4` vs remote `5` → `WriteSyncState::Conflict`, 1 conflict recorded with `expected_generation=4`, `pending_count=0`, remote bytes `newer-remote-bytes`/generation 5 preserved, `recover_pending_writes()=0` |
| 6.6 | **Host Windows OS reboot** (power loss / kernel restart) | **NOT TESTED** | Not performed. Only process-level (`Stop-Process -Force`) and simulated torn-WAL crashes were exercised |

### 6.2 Live `sora-engine.exe` hard-kill and restart (harness transcript)

Harness: `%TEMP%\sora-stage2b-live-harness.ps1`, release binary `rust\target\release\sora-engine.exe` (2,561,024 bytes, built 21:27:12), cache dir `%TEMP%\sora-stage2b-crash`, unique pipe `\\.\pipe\SoraStage2bCrash.21a58365731445ad91d67a4ce9fe8fc4`.

Exact transcript lines (`live-crash-harness.log`, transcript 21:27:49 → 21:27:53):

```
HARNESS cache_dir=C:\Users\HP\AppData\Local\Temp\sora-stage2b-crash pipe=\\.\pipe\SoraStage2bCrash.21a58365731445ad91d67a4ce9fe8fc4 exe=C:\Users\HP\OneDrive\Desktop\Sora drive\rust\target\release\sora-engine.exe
running 1 test
seeded pending_writes=2 wal=C:\Users\HP\AppData\Local\Temp\sora-stage2b-crash\write-cache.wal
test result: ok. 1 passed; 0 failed; 0 ignored; 0 measured; 17 filtered out; finished in 0.03s
SEED_WAL bytes=175284 path=C:\Users\HP\AppData\Local\Temp\sora-stage2b-crash\write-cache.wal
ENGINE1 pid=14024 running=True
ENGINE1_RECOVERY recovered=2 pending_writes=2
ENGINE1_PING {"id":1,"result":{"pong":true,"uptime_secs":0,"version":"0.1.0"}}
HARD_KILL pid=14024 verified_gone=True
ENGINE2 pid=12708 running=True
ENGINE2_RECOVERY recovered=2 pending_writes=2
ENGINE2_PING {"id":2,"result":{"pong":true,"uptime_secs":0,"version":"0.1.0"}}
ENGINE2_SHUTDOWN {"id":3,"result":{"shutting_down":true}}
ENGINE2_EXIT code=
REMAINING_OUR_ENGINE_PROCESSES count=0
ENGINE2_RECOVERY_LINE 2026-12-14T15:57:52.623574Z  INFO sora_engine: WAL crash recovery complete recovered=2 pending_writes=2 wal=C:\Users\HP\AppData\Local\Temp\sora-stage2b-crash\write-cache.wal recovery_elapsed_ms=3.7556
```

Interpretation, strictly as observed:

- Two dirty writes (2 × 64 KiB blocks) were seeded into an isolated `write-cache.wal` (175,284 bytes) by the ignored fixture.
- Engine 1 (PID 14024) started against that cache dir and recovered `recovered=2 pending_writes=2`; IPC `Ping` returned `pong:true`.
- `Stop-Process -Force` on PID 14024 succeeded and the harness **verified the process was gone** (`verified_gone=True`); no surviving `sora-engine` for that pipe.
- Engine 2 (PID 12708) restarted on the same WAL and again recovered `recovered=2 pending_writes=2` with `recovery_elapsed_ms=3.7556`; IPC `Ping` returned `pong:true`.
- IPC `Shutdown` returned `{"shutting_down":true}`; the harness's `WaitForExit(15000)` succeeded. The printed `ENGINE2_EXIT code=` is blank - the exit code was not captured by the harness after the process object exited, so graceful-exit status rests on a successful wait plus `REMAINING_OUR_ENGINE_PROCESSES count=0`, not on a recorded exit code.
- Harness duration: ~4 seconds total. Cleanup ran after `Stop-Transcript`, so its `CLEANUP temp_removed=` line is not in the transcript; the directory was verified absent afterwards (section 1).

**Verdict: PASS** for live process hard-kill + WAL restart recovery, with the noted exit-code recording gap.

**TEST 6 verdict: PASS for offline/401/torn-WAL/live hard-kill checks; NOT TESTED for host OS reboot.**

---

## 7. Summary

| Area | Verdict |
|---|---|
| TEST 3.1 bearer auth + `ifGenerationMatch=0` simple upload + 412 duplicate | PASS |
| TEST 3.2 streaming SHA-256 + generation-pinned ranges | PASS |
| TEST 3.3 resumable 308 recovery | PASS |
| TEST 3.4 8 MiB throughput + API count (loopback) | PASS |
| TEST 3.5 MD5/CRC32c integrity rejection | PASS |
| TEST 3.6 generation conflict 412 preserves newer object | PASS |
| TEST 3.7 429/500/503 backoff + TCP reset reconnect | PASS |
| TEST 3.8 live GCP Cloud Storage bucket | NOT TESTED |
| TEST 4.1 cold vs warm + zero warm cloud requests | PASS |
| TEST 4.2 strict-cap eviction preserving pins & dirty blocks | PASS |
| TEST 4.3 sequential prefetch scaling / reset | PASS |
| TEST 4.4 reopen persistence | PASS |
| TEST 4.5 SENC tamper detection & purge | PASS |
| TEST 6.1 offline queue + reconnect flush | PASS |
| TEST 6.2 high-latency/packet-drop recovery | PASS |
| TEST 6.3 401 auth expiry WAL protection | PASS |
| TEST 6.4 WAL torn-tail truncation | PASS |
| TEST 6.5 generation conflict journaling | PASS |
| TEST 6.6 live `Stop-Process -Force` + restart WAL recovery | PASS |
| TEST 6.7 host Windows OS reboot | NOT TESTED |

**Totals:** 17 automated tests passed, 0 failed, 1 intentional fixture ignored (executed separately and passed); **18 of 20** listed checks PASS, **2 NOT TESTED** (live GCP bucket, host reboot).

---

## 8. Reproduce

```powershell
$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"
cargo test --manifest-path rust/sora-engine/Cargo.toml --test e2e_gcs_cache_recovery_tests

# Live hard-kill harness (creates and removes %TEMP%\sora-stage2b-crash)
powershell -NoProfile -ExecutionPolicy Bypass -File "$env:TEMP\sora-stage2b-live-harness.ps1"

Get-Process sora-engine -ErrorAction SilentlyContinue   # expect empty
Get-ChildItem $env:TEMP -Directory -Filter "sora-stage2b-*"  # expect empty
```

**Limitations:** no live GCP bucket, no billing-enabled GCP project, no TLS/HTTPS path, no WAN latency or real-world bandwidth measurement, no host OS reboot, one hard-kill cycle on one machine. Loopback throughput numbers characterize the engine's local code path only.
