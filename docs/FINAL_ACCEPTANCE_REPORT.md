# Sora Drive — Final Acceptance Report (Production Readiness Steps 4 & 5)

- **Date:** 2026-12-14 · **Version:** 1.0.0 Hybrid Cloud-SSD
- **Inputs:** `GEMINI.md`, `.agents/skills/sora-drive-release/SKILL.md`, `docs/QA_GAP_AUDIT.md`, `config.example.json`, `oauth-defaults.example.json`
- **Environment:** `dotnet 8.0.428` (`$env:LocalAppData\Microsoft\dotnet` prepended to `PATH`); `SoraDrive.UI` stopped before/after every run (final process count `0`).
- **Truthfulness rule applied:** every number below is an exact measured output from this session. Where a thing was not executed, it is labelled **NOT TESTED**, never extrapolated.

Label legend: **PASS** = executed and observed passing · **FAIL** = executed/inspected and observed not meeting the feature · **PARTIAL** = partly verified, or verified with caveats/flakiness · **NOT TESTED** = not executed in this session/environment.

---

## 1. `BUILD STATUS`

- Release solution build (`dotnet build SoraDrive.sln -c Release`) — **PASS** — `Build succeeded. 0 Warning(s), 0 Error(s)`, elapsed `00:00:20.73`, exit code `0`.
- Warning-free build — **PASS** — 0 warnings observed in the Release build above.
- Test-project compilation (as part of build/test runs) — **PASS** — all 6 test projects compiled and ran (see §8 counts).

## 2. `FILESYSTEM STATUS`

- CFAPI sync-root register / 0-byte placeholder creation on a real per-user mount (mock provider) — **PASS** — `CloudFilterIntegrationTests`/`CfapiFilesystemQaTests` are part of the SyncEngine suite that passed 137/137 on the clean run; benchmark Live CFAPI row: cold (open+hydrate) `9874.00 ms`, warm re-open `3.14 ms`, `bytesMatch=True`, sync root unregistered in `finally`.
- Sequential read through the mount (asserted FETCH_DATA offsets in suite) — **PASS** — via the 137/137 clean SyncEngine run (individual assertions not re-enumerated this session).
- Pin / hydrate / dehydrate / unpin lifecycle — **PASS** — via the same clean suite run.
- Rename/delete propagation through the mount — **PARTIAL** — covered at unit/QA level inside the passing suite; no per-test breakdown was captured this session.
- Arbitrary-seek / overlapping-seek reads through a live placeholder — **NOT TESTED** — no such test was executed this session (seek coverage exists at crypto layer; see QA_GAP_AUDIT §3.2).
- `MemoryMappedFile` over a placeholder — **NOT TESTED** — 0 references in `tests/` (QA_GAP_AUDIT §3.2); not exercised here.
- Concurrent writers on one placeholder — **NOT TESTED** — concurrency evidence this session is readers/stress via fakes (§8), not same-file writers through the mount.
- Real provider transport through the mount — **NOT TESTED** — all live-mount evidence uses in-memory/mock providers; no live cloud round-trip was performed.
- Single Explorer Navigation Pane entry — **PASS** — `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace` contains exactly one Sora entry `{B7A4D810-4D3C-4B8F-9A12-5E2C8A7F1001}` = `"Sora Drive"` (alongside unrelated OneDrive/Dropbox entries); no `WOW6432Node\...\Desktop\NameSpace` key present. No `StorageProviderSyncRootManager.Register` call is used by `SyncRootRegistrar` (GEMINI.md invariant; benchmark header confirms untouched).

## 3. `GCS INTEGRATION STATUS`

- Native `GoogleCloudStorageProvider` exists and is factory-registered (`ProviderId = "gcs"`) — **PASS** — `src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs`, `SoraSyncOrchestrator.cs:773-777`, config fields `GcsBucket`/`GcsPrefix`/`GcsCredentialsPath` (`config.example.json:43-53`).
- Generation/Metageneration/ETag/MD5 tracking on `CloudItem` — **PASS** — populated in `ParseObject` (generation, metageneration, etag, md5Hash).
- Generation-pinned range reads + create-only uploads + HTTP 412 → `CloudPreconditionFailedException` — **PASS (mock-HTTP-verified)** — fake-handler tests in `GoogleCloudStorageProviderTests.cs` passed inside the CloudProviders 55/55 clean run.
- Resumable upload (308 status query + resume, MD5 verify) — **PASS (mock-HTTP-verified)** — same suite/run as above.
- Service-account JWT exchange code path — **PARTIAL** — code present and inspected (RS256 JWT bearer grant from external key path); live token exchange **NOT TESTED** (no credentials in this environment).
- Live GCS bucket (list/read/write/delete against a real bucket) — **NOT TESTED** — `GOOGLE_APPLICATION_CREDENTIALS` unset, `CLOUDSDK_CONFIG` unset, `gcloud` not on PATH (verified by presence checks only).

## 4. `CACHE STATUS`

- Hybrid L1/L2 cache behaviour (byte-exact reads, hit ratios) — **PASS** — Cache.Tests 29/29 on the clean run; benchmark: L1-warm 4 KiB random read ×1000 = `11.643 ms`, warm hit ratio `100.00%` (1000/1000), mixed `55.70%`.
- Nearly-full eviction (pinned/dirty preserved, cold evicted) — **PASS** — benchmark row 22 (64 KiB blocks / 4 MiB cap, fixed loop): `pinned survived=16/16, dirty survived=16/16, cold survived=0/16`.
- WriteBack vs WriteThrough modes — **PARTIAL** — measured (`WriteBack=2596.49 ms, WriteThrough=1705.53 ms, ratio=1.52x`, 500 ops) and suite-passing on the clean run, but the WriteBack retry test failed on the first run (§8).
- Encryption-at-rest block store + crypto throughput — **PASS** — benchmark row 14: plaintext block store `27.72 ms`, SENC AES-256-GCM `76.12 ms`, `SeekableAesGcmCrypto` encrypt (64 MiB) `484.161 MB/s`; Crypto.Tests 14/14.
- Disk-full safety floor (simulated pressure eviction) — **PASS (simulated)** — suite-tested; a real volume-fill/ENOSPC scenario — **NOT TESTED**.

## 5. `GAMING MODE STATUS`

- Six Workload Profiles with explicit tuning — **PASS** — `StorageIntelligenceEngine.GetTuningForProfile` (Balanced/Performance/Gaming/Creator/Developer/Offline; see Installation Manual §5), suite-passing on the clean run.
- Pin/unpin game + persistence — **PASS** — `GamingModeManagerTests` passed on the clean run (137/137 suite).
- Launch Readiness (hydrated/missing/corrupt classification) — **PARTIAL** — passed on the clean full run, **failed** on the first same-day run and again in an isolated re-run: `VerifyGameReadinessAsync_UnhydratedPlaceholder_IsNotReadyWithMissingFiles` — `Assert.False() Failure, Expected: False, Actual: True` (`GamingModeManagerTests.cs:128`). Likely placeholder-info timing (see §8).
- Real disposable-`.exe` launch (QA harness copies `ping.exe` to a renamed test exe, production `DefaultEnumerateProcesses`) — **PASS (suite-level)** — `GamingModeQaTests` is inside the 137/137 clean SyncEngine run; no per-test output was captured separately this session.
- Hydration of missing game assets with progress — **PARTIAL** — manager/QA tests passed on the clean run; the classic manager tests hydrate plain local files (`cache: null`), so full placeholder-fetch hydration is only QA-harness-covered.
- Gaming activation enters offline mode (`OfflineOnly`) — **FAIL** — by design/code inspection: Gaming tuning sets `OfflineOnly = false` (`StorageIntelligenceEngine.cs:169`), and `ActivateGamingModeAsync` never invokes the stored `_enterOfflineMode` callback (field written at construction, read nowhere in activation). Activation pauses background sync instead. Only the Offline profile sets `OfflineOnly = true`.
- Gaming-vs-Balanced asset-read benchmark — **NOT TESTED** — no such row exists in `docs/BENCHMARK_REPORT.md`.

## 6. `SECURITY STATUS`

Full detail: `docs/SECURITY_AUDIT_REPORT.md`.

- NuGet vulnerabilities (`--vulnerable --include-transitive`, solution + Core/Cache/CloudProviders) — **PASS** — every checked project: *"has no vulnerable packages given the current sources."*
- Hardcoded-secret scan (ASCII + validated UTF-16LE, `src/`+`tests/`+`dist/SoraDrive-win-x64/`, 165 files) — **PASS** — 0 findings in `src/` and `dist/`; 3 findings, all synthetic test fixtures in `tests/`; 0 sensitive filenames.
- `ConfigStore` DPAPI `ClientSecret` (`dpapi:` CurrentUser, legacy re-protection) — **PASS** — source-verified + `SecurityRegressionTests` inside Core.Tests 29/29 clean run.
- `SingleInstancePipe` ACL (current-user SID) + 64 KiB size cap + verb allow-list — **PASS** — source-verified (`SingleInstancePipe.cs`), suite-passing on the clean run.
- `UpdateChecker` HTTPS (manifest + installer) + mandatory SHA-256 (fail-closed, unconditional verify) — **PASS** — source-verified (`UpdateChecker.cs:29-34,71-82,123-131`), update tests in the clean run.
- UI secret masking (`PasswordBox` for Google/Dropbox/OneDrive client secrets) — **PASS** — `MainWindow.xaml:662,717,855`.
- `LogRedaction` (credential patterns + 5 MiB rotation, wired into `App.LogApp`) — **PASS** — source-verified.
- `.gitignore` credential patterns (`*service-account*.json`, `credentials.json`, `*.key`, `*.pem`, `.env`, …) — **PASS**.
- Runtime Authenticode verification before silent install — **FAIL** — not implemented (0 `WinVerifyTrust`/signature-check matches in `src/`); trust rests on HTTPS + mandatory SHA-256.
- Signed release artifacts — **FAIL** — `Get-AuthenticodeSignature` = `NotSigned` for both `SoraDriveSetup-1.0.0.exe` and `SoraDrive.UI.exe` (no certificate supplied to `Build-Release.ps1` this session).
- Reproducible dependency pinning — **PARTIAL** — advisory-clean, but `Microsoft.Windows.CsWin32` is still `Version="*"`.
- Least-privilege GCS IAM (`roles/storage.objectUser` bucket-scoped) — **NOT TESTED** — documented recommendation only; no live IAM was provisioned/verified in this environment.

## 7. `PERFORMANCE STATUS`

Benchmark command executed: `dotnet run -c Release --project tools/SoraDrive.Benchmarks/SoraDrive.Benchmarks.csproj` — exit `0`, regenerated `docs/BENCHMARK_REPORT.md` (Generated `2026-12-14T12:17:59Z`, 29 measured rows). Headline measured rows (exact; full table in the benchmark report):

| # | Metric | Measured |
|---|---|---|
| 1 | Sequential read (64 MiB), Hybrid | 1551.651 MB/s |
| 2 | Sequential write (64 MiB), Hybrid | 93.712 MB/s |
| 3 | 4 KiB random read ×1000 (L1 warm) | 11.643 ms |
| 4 | 4 KiB random write WriteBack/WriteThrough (500 ops) | 2596.487 ms (WB 2596.49 / WT 1705.53) |
| 7 | Read latency P50/P95/P99 (2000 ops) | 0.022 / 0.037 / 0.067 ms |
| 8 | Cold vs Warm (8 MiB) | Cold 16704.18 ms, Warm 8.58 ms |
| 14 | Crypto encrypt (64 MiB) | 484.161 MB/s |
| 19 | Live CFAPI cold vs warm (4 MiB) | Cold 9874.00 ms, Warm 3.14 ms |
| 22 | Nearly-full eviction | pinned 16/16, dirty 16/16, cold 0/16 |
| 23 | Concurrent stress (8 tasks) | 2000 ops, 0 errors, 6192 ms |
| 24 | Large-file streaming encrypt+transfer (64 MiB) | 274.185 MB/s (233.42 ms) |

- Physical Local SSD baselines (rows 25–29, `%TEMP%`, genuine `FileStream`/`RandomAccess`) — **PASS (measured)**: Sequential Read **1957.091 MB/s** (P50 latency 29.661 ms); Sequential Write **554.938 MB/s** (P50 latency 113.808 ms, `Flush(true)`); 4 KiB Random Read ×1000 **18.675 ms** (P50 0.011 ms/op); 4 KiB Random Write ×500 `Flush(false)` **8.154 ms** (P50 0.014 ms/op); `Flush(true)` **398.244 ms** (P50 0.687 ms/op).
- Hybrid sequential write/regression budget — **PARTIAL** — the single-sample Hybrid sequential-write row (93.712 MB/s incl. flush) sits far below the physical-SSD median (554.938 MB/s) this run; no asserted performance budget exists, so no regression gate fired. Do not quote it as an SLA.
- Native-tool benchmarks — **NOT TESTED**: `diskspd.exe` absent; `winsat disk` requires elevation (observed: *"The requested operation requires elevation"*); no `fsutil` disk benchmark taken.
- Live-cloud performance (real GCS/S3/Drive latency) — **NOT TESTED** — cloud rows use mock providers; cold numbers exclude real network/provider latency.

## 8. `STABILITY STATUS`

Exact test evidence — `dotnet test SoraDrive.sln --no-restore --verbosity minimal` (all 6 projects):

**Run 1 (first full run): 280 passed, 2 failed, 282 total**

| Project | Passed | Failed | Total |
|---|---:|---:|---:|
| SoraDrive.Core.Tests | 29 | 0 | 29 |
| SoraDrive.Cache.Tests | 29 | 0 | 29 |
| SoraDrive.CloudProviders.Tests | 55 | 0 | 55 |
| SoraDrive.Crypto.Tests | 14 | 0 | 14 |
| SoraDrive.SyncEngine.Tests | 135 | 2 | 137 |
| SoraDrive.UI.Tests | 18 | 0 | 18 |

Run-1 failures (exact):
`GamingModeManagerTests.VerifyGameReadinessAsync_UnhydratedPlaceholder_IsNotReadyWithMissingFiles` — `Assert.False() Failure, Expected: False, Actual: True` (line 128);
`WriteCacheEngineTests.WriteBack_RetryOnTransientFailure_RetainsDirtyState` — `Assert.Equal() Failure, Expected: 3, Actual: 4` (line 181). Exit code `1`.

Isolated re-run of those two tests: WriteBack **passed**, Gaming readiness **failed again** (1 failed / 1 passed).

**Run 2 (clean re-run, same day, same command): 282 passed, 0 failed, 0 skipped** — Core 29, Cache 29, CloudProviders 55, Crypto 14, SyncEngine 137, UI 18. Exit code `0`.

- Full-suite green on a clean run — **PASS** (Run 2), with flakiness caveat below.
- Test flakiness (Gaming readiness placeholder detection; WriteBack retry count) — **PARTIAL** — failed Run 1 and one isolated re-run, passed Run 2. This is a real stability risk, reported not hidden.
- Offline hydrated reads + queued writes resume — **PASS** — benchmark row 18 (`Offline: hydrated local reads succeed = 1.000 bool`) + suite coverage.
- Concurrent readers/writers stress (fakes) — **PASS** — benchmark row 23: 2000 ops, `errors=0`.
- Crash recovery (simulated: WAL replay, new-instance-over-same-files, torn-tail tolerance) — **PASS** — suite coverage inside the clean run.
- Real process-kill recovery (child-process kill/restart harness) — **NOT TESTED** — no such harness was executed this session.
- Auth expiration (`CloudReauthRequiredException`) — **PARTIAL** — unit/single-flight coverage passed in-suite; orchestrator-level user-visible behaviour not separately exercised this session.
- HTTP 412 conflict handling — **PARTIAL** — GCS fake-handler 412 → typed conflict **PASS** (§3); live-server 412 **NOT TESTED**; `WriteCacheEngine` timestamp check-then-act retains its documented fail-open branch for non-GCS providers.
- Real disk-full (ENOSPC) propagation — **NOT TESTED** (simulated eviction only, §4).

## 9. `RELEASE STATUS`

- `scripts\Build-Release.ps1` portable ZIP + Inno Setup installer — **PASS** — `dist\SoraDrive-win-x64.zip` (25,537,001 bytes, SHA-256 `474AE753A8ECD52BCEDEE8D7B6F94754AC85EF541169505CFB511015E80ACEAA`) and `dist\SoraDriveSetup-1.0.0.exe` (23,633,834 bytes, SHA-256 `94D6EBD48AF478D30704EBFF316198467A2A91FBBAEB8A56D44AB1F5AD2C1851`); Inno Setup 6.7.3, *Successful compile (12.640 sec)*, exit `0`.
- Explorer single-entry + process hygiene after packaging — **PASS** — §2 registry evidence; `Get-Process SoraDrive.UI` count `0`.
- Interactive clean install — **NOT TESTED** — the installer was compiled but not executed in this session.
- Silent install (skill step 4) — **NOT TESTED** — not executed this session; a prior per-user install evidently exists on this machine (registry entry present), but that is not this session's test evidence.
- Upgrade-over-existing / downgrade-rollback — **NOT TESTED**.
- Uninstall — **NOT TESTED**.
- Release documentation — **PASS** — `docs/INSTALLATION_AND_USER_MANUAL.md` and `docs/RELEASE_NOTES.md` written this session; `docs/SECURITY_AUDIT_REPORT.md` written this session.

---

## Remaining blockers / limitations (consolidated)

1. Flaky Gaming-readiness detection (failed Run 1 + isolated re-run; passed Run 2) — harden before calling Gaming readiness stable.
2. No live GCS bucket test (no credentials/`gcloud` here) — GCS is mock-verified only.
3. No interactive/silent install or upgrade executed — installer compile PASS, install NOT TESTED.
4. Unsigned artifacts + no runtime Authenticode verification (HTTPS + mandatory SHA-256 only).
5. CI excludes `Category=CloudFilter` — live-CFAPI tests do not gate CI.
6. Gaming `OfflineOnly=false` by design; `_enterOfflineMode` seam dead — do not market Gaming Mode as offline mode.
7. `diskspd` absent, `winsat` needs elevation; Hybrid sequential-write single-sample variance (93.712 MB/s this run).
8. Floating `Microsoft.Windows.CsWin32` `Version="*"`; MMF/concurrent-writer/seek-through-mount and real kill/ENOSPC harnesses still absent.

## Production-readiness verdict

**PARTIAL — CONDITIONAL PASS for staged rollout, not an unconditional production sign-off.**

Build, packaging, vulnerability/secret scans, mock-verified GCS+generation semantics, and a clean 282/282 test run are genuinely observed PASS. But live GCS, real install/upgrade, artifact signing/Authenticode, and the flaky Gaming-readiness test remain open (§§3,5,6,8,9). Recommended gate before general production release: (a) live-bucket GCS smoke test with bucket-scoped `roles/storage.objectUser`; (b) clean-VM interactive + upgrade install test; (c) fix/de-flake the Gaming readiness test and promote `Category=CloudFilter` to a dedicated CI job; (d) sign artifacts and add runtime Authenticode verification (or formally accept HTTPS+SHA-256-only trust); (e) pin `CsWin32`.

`SoraDrive.UI` confirmed **not running** (count `0`) at the end of this session.
