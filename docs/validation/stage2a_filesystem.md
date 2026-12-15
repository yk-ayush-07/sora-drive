# Stage 2A - TEST 2: Filesystem / Cloud Filter end-to-end validation

**Repository:** `C:\Users\HP\OneDrive\Desktop\Sora drive`
**Date:** 2026-12-14 (final run 21:14 local)
**Scope:** `rust/sora-engine/src/filesystem/mod.rs` (`PlaceholderManager`, `CloudFilterProvider`, `SyncRootRegistrar`) exercised against a **live Windows Cloud Filter driver** (`cldflt.sys`).
**Isolation rule:** every test mounts its own sync root under `%TEMP%\sora-fs-e2e-*` with a unique provider/account id. The production sync root and the running `SoraDrive.UI.exe` were never touched. All logs live under `%TEMP%\sora-health-test\logs\`.

**Evidence sources**

| Log | Contents |
|---|---|
| `cargo-test-full-stage2a.log` | lib 78 tests + bin + E2E 14 tests + doc-tests, single run |
| `e2e_filesystem_tests.log` | final E2E run: 27 `RESULT|...` items, `EVIDENCE|...` raw observations |
| `e2e_filesystem_tests_run2.log` | previous run that surfaced the `del` exit-code false assumption (13 passed, 1 failed) |
| `zz_probe.log` .. `zz_probe4.log` | throwaway probes that isolated the metadata-handle, long-path, folder-population and ACK-exit-code behaviours |

---

## 1. Temporary probe cleanup

Two leftover probe roots existed from the diagnostic phase:

- `%TEMP%\sora-probe-16900-1797262698376744100`
- `%TEMP%\sora-probe2-16580-1797262786909056600`

Both were **fully disconnected sync roots already** (their providers had exited), so `CfUnregisterSyncRoot` was not required for removal. They were removed with `Remove-Item -Recurse -Force`.

Post-cleanup check for any `sora-probe*` or `sora-fs-e2e-*` directory under `%TEMP%`:

```
(Get-ChildItem $env:TEMP -Directory | Where-Object { $_.Name -like "sora-probe*" -or $_.Name -like "sora-fs-e2e-*" }).Count
0
```

Verdict: **PASS** - zero probe / E2E roots remain. No production sync root was read, modified, or unregistered.

---

## 2. Exact observed test output

`cargo test --manifest-path rust/sora-engine/Cargo.toml` (log `cargo-test-full-stage2a.log`, 21:15:21):

```
     Running unittests src\lib.rs
running 78 tests
test result: ok. 78 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 1.39s

     Running unittests src\main.rs
running 0 tests
test result: ok. 0 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s

     Running tests\e2e_filesystem_tests.rs
running 14 tests
test result: ok. 14 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 4.21s

   Doc-tests sora_engine
running 0 tests
test result: ok. 0 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s
```

Final dedicated E2E run (`e2e_filesystem_tests.log`, 21:14:52):

```
running 14 tests
test result: ok. 14 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 3.83s
```

**Totals: 78 lib + 14 E2E passed, 0 failed, 0 ignored.** The 14 E2E test functions emit 27 `RESULT|item|verdict|detail` records; all 27 are `PASS`.

---

## 3. Real bugs found and fixed in `rust/sora-engine/src/filesystem/mod.rs`

### 3.1 Metadata probes were silently hydrating placeholders (`FILE_READ_ATTRIBUTES` fix)

`get_hydration_status`, `is_placeholder_in_sync` and `try_read_file_identity_windows` open the placeholder to call `CfGetPlaceholderInfo`. They were opening with a data-capable access mask, which makes `cldflt.sys` serve the requested access and **hydrate the file as a side effect**. A pure status query therefore destroyed the dehydrated state being measured.

Probe `zz_probe2.log` shows the before/after directly (`0x00401620` has `FILE_ATTRIBUTE_OFFLINE` set; `0x00000420` has it cleared):

```
== P1 ==   (status() called on a freshly dehydrated placeholder)
fresh:attr=0x00401620(RP=true OFF=true ...)
status(fresh)=HydrationStatus { ... is_fully_hydrated: false ... }
after_status:attr=0x00000420(RP=true OFF=false ...)      <-- status() hydrated it
== P2 ==   (same probes, metadata-only)
fresh:attr=0x00401620(RP=true OFF=true ...)
after_gcfs:attr=0x00401620(...)
after_stdinfo:attr=0x00401620(...)                        <-- still dehydrated
```

Fix: all three paths now call `open_path_handle(path, FILE_READ_ATTRIBUTES)` (`const FILE_READ_ATTRIBUTES: u32 = 0x0000_0080`), i.e. a **metadata-only handle** with `OPEN_EXISTING | FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT`. `get_hydration_status` additionally refuses to treat a reparse point as a CF placeholder unless one of the two metadata probes succeeds, so plain reparse points are not misreported.

Result: status/pin/identity queries no longer change hydration state (verified by `t08` after the fix, and by P2 before/after in the probe).

### 3.2 Win32 calls failed past `MAX_PATH` (`\\?\` verbatim prefix fix)

All Win32 calls went through `wide_path()`, which emits the path unchanged. Any placeholder path longer than 260 characters therefore failed in `CreateFileW` / `GetCompressedFileSizeW` even though Rust `std::fs` worked.

Fix: new `open_wide_path()` helper

```rust
fn open_wide_path(path: &Path) -> Vec<u16> {
    let mut text = path.to_string_lossy().replace('/', "\\");
    if path.is_absolute() && !text.starts_with(r"\\?\") && !text.starts_with(r"\\") {
        text = format!(r"\\?\{}", text);
    }
    text.encode_utf16().chain(std::iter::once(0)).collect()
}
```

It prefixes local absolute paths with `\\?\`, normalises separators, and passes UNC (`\\server\share`) and already-verbatim paths through untouched. It is now used by `open_path_handle` and by `GetCompressedFileSizeW` inside `get_hydration_status`.

Observed at 301-316 chars (`e2e_filesystem_tests.log`):

```
EVIDENCE|t11.create_dir_all|OK depth=11 len=301 ...
EVIDENCE|t11.local_file|OK len=316 sha256=8aeff980...
EVIDENCE|t11.plain_create|OK created=1
EVIDENCE|t11.hydrate_file|via=plain path_len=316 result=OK identity=Some("id-deep")
EVIDENCE|t11.read|via=plain sha256=64d36620... len=32768
RESULT|long_path_cloud_placeholder|PASS|placeholder created + hydrated at 301-char path; SHA-256 matched; provider hydrate_file()=OK
RESULT|long_path_hydrate_file_api|PASS|explicit hydrate_file() succeeded at >260-char path
```

### 3.3 A test assumption, not a product bug: `del` exit code on refusal

The earlier run (`e2e_filesystem_tests_run2.log`) failed:

```
thread 't03_external_rename_delete_callbacks' panicked at ...:1045:5:
delete must fail when the provider ACKs with STATUS_ACCESS_DENIED
test result: FAILED. 13 passed; 1 failed; 0 ignored; ...
```

The provider was correct - the ACK with `STATUS_ACCESS_DENIED` was refused and the file was retained. The wrong assumption was on `del`'s exit code. Probe 4 (`zz_probe4.log`):

```
PROBE|del_refused|exit=Some(0) stdout="...\deny.txt" stderr="The cloud operation was unsuccessful." file_exists=true
PROBE|rename_refused|exit=Some(1) stdout="        0 file(s) moved." stderr="The cloud operation was unsuccessful." src_exists=true
```

`cmd.exe`'s `del` returns **exit 0 even when the delete was refused** (it prints the path plus "The cloud operation was unsuccessful." on stderr); `move` does return exit 1. The assertion was replaced with state-based checks (file kept + SHA-256 unchanged, and a later accepted ACK deletes it), and the ACK mapping is now covered explicitly by `ack_delete_failure_mapping` / `ack_rename_failure_mapping`, both `PASS`.

---

## 4. Validation matrix (27 items, all PASS)

| # | Item | Verdict | Observed |
|---|---|---|---|
| 1 | `create_files_nested_folders_remove_dirs` | **PASS** | Folder + file placeholders at 3 depths, on-demand hydration for both, nested dirs, recursive removal of real dirs and placeholder trees, empty folder placeholder removal |
| 2 | `local_file_create_modify_read` | **PASS** | Create/overwrite/append inside mount, SHA-256 matches |
| 3 | `hydrated_placeholder_local_modify_in_sync` | **PASS** | Bytes read back exactly; `cldflt` cleared `IN_SYNC` on local modify (`t06.write_*_in_sync=false`, then re-synced) |
| 4 | `write_to_dehydrated_placeholder` | **PASS** | Write implicitly hydrated and applied bytes |
| 5 | `read_write_unhydrated_to_hydrated` | **PASS** | 0-byte placeholder (262181) hydrated on demand, full SHA-256 matched, resident bytes present |
| 6 | `external_rename_delete_file_callbacks` | **PASS** | `NOTIFY_RENAME` + `NOTIFY_DELETE` from external `cmd.exe` PID; `ACK_RENAME`/`ACK_DELETE` accepted |
| 7 | `external_rename_delete_folder_callbacks` | **PASS** | Folder rename + recursive delete fired callbacks for folder and nested child |
| 8 | `ack_delete_failure_mapping` | **PASS** | `STATUS_ACCESS_DENIED` reached the external caller, file kept; later accepted ACK deleted it |
| 9 | `ack_rename_failure_mapping` | **PASS** | `STATUS_ACCESS_DENIED` reached the external caller, source kept; later accepted ACK renamed it |
| 10 | `copy_move_sha256` | **PASS** | Placeholder->local copy, nested copy, local move, hydrated-placeholder move all matched SHA-256; moved placeholder kept CFAPI identity |
| 11 | `seek_arbitrary_offsets_dehydrated` | **PASS** | Seeks at 0, 5,000,000, near-EOF, 4 MiB and 8 MiB boundaries from 5 dehydrated placeholders; exact bytes |
| 12 | `seek_arbitrary_offsets_hydrated` | **PASS** | Same cases fully hydrated: exact bytes, **0** additional provider fetch callbacks |
| 13 | `concurrent_reads_same_placeholder` | **PASS** | 8 threads, overlapping + disjoint ranges, final full SHA-256 matched, only 3 fetch callbacks |
| 14 | `concurrent_writes_distinct_files` | **PASS** | 4 threads overwrote distinct hydrated placeholders, all read back with expected SHA-256 |
| 15 | `concurrent_local_file_creation` | **PASS** | 4 threads created distinct 256 KiB local files, byte-identical |
| 16 | `file_locking_share_none` | **PASS** | `FILE_SHARE_NONE` caused `ERROR_SHARING_VIOLATION` (32) on second open; succeeds after drop; shared readers succeed |
| 17 | `enumeration_metadata_timestamps_attributes` | **PASS** | Exact names; `len=98315` logical while dehydrated; FILETIME 1700000000 preserved; OFFLINE set/cleared; PINNED/UNPINNED follow `CfSetPinState` |
| 18 | `dehydrate_rehydrate_cycle` | **PASS** | `CfDehydratePlaceholder` dropped resident bytes (`on_disk=0`, OFFLINE); next read re-streamed identical SHA-256 |
| 19 | `large_file_21mib_cfapi_hydration` | **PASS** | 22,020,873 bytes streamed through live `cldflt.sys`, SHA-256 `6329510c...` matched in **172.36 ms** (6 fetches) |
| 20 | `unicode_filenames_directories` | **PASS** | Accented/CJK/emoji names created, enumerated exactly, hydrated to matching SHA-256 |
| 21 | `long_path_cloud_placeholder` | **PASS** | Placeholder created + hydrated at 301-char path |
| 22 | `long_path_hydrate_file_api` | **PASS** | Explicit `hydrate_file()` at 316-char path |
| 23 | `mmap_hydrated_placeholder` | **PASS** | `CreateFileMappingW` + `MapViewOfFile` on hydrated placeholder returned exact bytes (2,097,185) |
| 24 | `mmap_dehydrated_placeholder` | **PASS** | Mapping a dehydrated placeholder succeeded (implicit full hydration), bytes matched |
| 25 | `disconnect_remount_lifecycle` | **PASS** | `CfDisconnectSyncRoot` released connection; resident data readable offline (0 fetches); reconnect works; new placeholders hydrate |
| 26 | `fetch_placeholders_population` | **PASS** | `read_dir` from an external process triggered `FETCH_PLACEHOLDERS`; provider children appeared and hydrated; `pop_sub` = `[]` |
| 27 | `seek_from_end` / hydrated-seek extra probes | **PASS** | Tail read at 2,097,155 + fetches audited |

Test result line: `test result: ok. 14 passed; 0 failed; 0 ignored` - 27/27 items `PASS`.

---

## 5. Honest limitations, quirks and PARTIAL behaviours

These are behaviours observed during validation that are **not** covered by the 27 PASS items, or that PASS under a narrower condition than the item name suggests.

### 5.1 `cldflt` suppresses same-PID `FETCH_PLACEHOLDERS` -> PARTIAL

`zz_probe3.log` (fresh folder placeholder, provider in the same process):

```
folder fresh:attr=0x00401410(RP=true OFF=true ...)
same-pid read_dir => []
list_calls_after_same_pid=0
PROBE|ext_dir|exit=Some(0) stdout="child_1.txt"
list_calls_after_ext=1
same-pid read_dir after ext => ["child_1.txt"]
```

The kernel only issues `FETCH_PLACEHOLDERS` when the directory is enumerated by a **different process** than the one holding the connected callback table. Same-process `read_dir` against a never-populated folder returns `[]` with **no** upstream list call, and the folder stays OFFLINE. `t14` therefore passes only because it drives `dir` through an external `cmd.exe`.

Verdict: **PARTIAL** - folder population is correct for real (external) consumers; a provider-internal enumeration cannot be used to prove or pre-warm it.

### 5.2 `del` exit code does not reflect refusal -> quirk (documented, not a bug)

Repeatable (`zz_probe4.log` and `e2e_filesystem_tests.log`):

```
EVIDENCE|t03.delete_refused|exit=Some(0) stderr="The cloud operation was unsuccessful." file_retained=true sha256_ok=true
EVIDENCE|external_process|... "move /y ... deny_rename.txt" exit=Some(1) ... stderr="The cloud operation was unsuccessful."
```

`del /f /q` exits 0 on a refused delete (stderr carries the cloud error); `move /y` exits 1. Any automation or installer logic must not rely on `del`'s exit code to detect a refused remote delete - check file existence and/or stderr. Verdict: **PARTIAL** (behaviour is correct, the exit code is uninformative).

### 5.3 `MapViewOfFile` on a dehydrated placeholder forces full hydration -> PARTIAL

`EVIDENCE|t12.mmap_dehydrated|MapViewOfFile OK len=1048583 bytes_match=true status_after=... is_fully_hydrated: true ... on_disk_size: 1048583`

The mapping succeeds and bytes are correct, but `cldflt` hydrates the **entire** file (no sparse/partial map). A mapped multi-GB placeholder will therefore be fetched completely, with disk and fetch-cost proportional to file size, before the first page is touched. This is inherent to the memory-manager path, not a Sora Drive defect, but it must be assumed when sizing caches. Verdict: **PARTIAL**.

### 5.4 Long paths are supported to 316 chars, not proven at the NT limit

Verified: 301-char directory tree (11 segments), 316-char file path, placeholder creation, `hydrate_file()`, read and status. Not verified: paths near the 32,767-char NT limit, or path segments near 255 chars. Also note `cmd.exe` built-ins still reject long paths (`ERROR: The filename, directory name, or volume label syntax is incorrect`, `zz_probe.log` / `zz_probe2.log`), so external shell tests above 260 chars must use PowerShell/.NET or `\\?\` explicitly. Verdict: **PARTIAL**.

### 5.5 `GetCompressedFileSizeW` / attribute settling is not instantaneous

`zz_probe.log` shows allocation and OFFLINE attributes updating asynchronously after `CfDehydratePlaceholder` (`+0 ms` still reported hydrated; correct from `+100 ms`). Any status read immediately after a dehydrate/pin transition can observe the stale value. The E2E tests poll/await rather than assume synchronous visibility; consumers should do the same. Verdict: **PASS with caveat**.

### 5.6 `winfsp`, `winfsp-tests`, `FSX` -> NOT TESTED

This validation targets the native Cloud Filter (`cldflt.sys`) path only. No WinFsp mount, no `winfsp-tests` suite, and no FSX (Microsoft File System eXerciser) run was performed. Those layers remain unvalidated by Stage 2A. Verdict: **NOT TESTED**.

### 5.7 Test data source is in-process, not a live cloud backend -> PARTIAL scope

`tests/e2e_filesystem_tests.rs` uses `TestSource` (line 223), an in-memory `PlaceholderDataSource` implementing `fetch_range` / `list_folder` deterministically, with 4 MiB-aligned fetch accounting. What is proven is the **filesystem/CFAPI layer** (placeholder lifecycle, callbacks, hydration, locking, mapping, long paths). What is not proven here is integration with Google Drive / S3 / SFTP (network errors, throttling, partial ranges from real providers, auth expiry). Those are covered (or not) by the `SoraDrive.CloudProviders` / `SyncEngine` test suites, not by this report. Verdict: **PARTIAL** (explicitly out of scope for Stage 2A filesystem validation).

### 5.8 Unmount/cleanup is not crash-proof

Each test uses a `Drop` guard that unregisters the sync root and deletes the temp tree, and it worked in all 14 tests (`[E2E] unmount+unregister complete` after each). If the test process is killed hard (`TerminateProcess`), a registered root can be left behind; that is exactly how the two `sora-probe-*` roots cleaned in section 1 survived. Verdict: **PASS with caveat**.

---

## 6. Verdict summary

| Area | Verdict |
|---|---|
| `cargo test` lib suite | **PASS** - 78 passed, 0 failed, 0 ignored |
| E2E filesystem suite (live `cldflt.sys`) | **PASS** - 14 tests / 27 items passed, 0 failed, 0 ignored |
| Metadata-only status probes (`FILE_READ_ATTRIBUTES`) | **PASS** - no implicit hydration |
| Long paths (`\\?\` prefix) | **PASS** to 316 chars; **PARTIAL** toward the NT limit |
| Callback + ACK mapping (rename/delete) | **PASS** |
| Dehydration / rehydration / pinning | **PASS** |
| Memory-mapped files | **PASS** for correctness; **PARTIAL** because mapping dehydrates fully |
| Folder population (`FETCH_PLACEHOLDERS`) | **PASS** externally; **PARTIAL** for same-PID reads |
| `del` refusal reporting | **PARTIAL** - state correct, exit code always 0 |
| Live cloud backends | **NOT TESTED** (in-process `TestSource` only) |
| `winfsp` / `winfsp-tests` / `FSX` | **NOT TESTED** |
| Temp-root hygiene | **PASS** - zero `sora-probe*` / `sora-fs-e2e-*` remain; no production root touched |
