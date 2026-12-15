# QA Gap Audit — GCS Support, Security, Dependencies & Test Coverage

- **Date:** 2026-12-14
- **Scope:** Production Readiness Phase 1 — audit only. **No source code was modified.**
- **Method:** Static inspection of the working tree (`src/`, `tests/`, `.gitignore`, CI workflow),
  repo-wide pattern scans (excluding `bin/`, `obj/`, `dist/`), `dotnet list package --vulnerable`,
  and environment presence checks performed without printing any secret values.
- **Environment:** `$env:LocalAppData\Microsoft\dotnet` prepended to `PATH` (`dotnet 8.0.428`).
  `SoraDrive.UI` **was running at audit start (PID 11580)** and was stopped with
  `Stop-Process -Force`, then confirmed not running, per instructions.
- **Repo state caveat:** `HEAD` is `d6b4365` ("Security: enforce HTTPS for external web links and
  Authenticode timestamping"), but the working tree is heavily dirty: 15 tracked files modified
  (`SoraDrive.sln`, `S3CompatibleProvider.cs`, SyncEngine, UI, one test file, …) plus many
  untracked files (entire `docs/`, `tools/`, several new `src/` and `tests/` files).
  **Every finding below describes the working tree as found, not HEAD.** Findings should be
  re-validated after the pending changes are committed.
- **Test execution:** Tests were inventoried statically (235 `[Fact]`/`[Theory]` methods).
  The full suite was **not** run for this audit; one spot-check was executed:
  `SoraDrive.Crypto.Tests` — **Passed 14/14** (7 s). That is the only execution claim made here.

---

## Executive Summary

| Area | Verdict |
|---|---|
| Native Google Cloud Storage provider | **Does not exist.** Only `S3CompatibleProvider` (generic SigV4) + `GoogleDriveProvider` (Drive API). No GCS code, package, endpoint, test, or credential wiring anywhere in the repo. |
| GCS generation preconditions | **Absent.** `CloudItem` tracks no `Generation` / `Metageneration` / `ETag`; no `ifGenerationMatch` / `x-goog-if-generation-match` / `If-Match` anywhere; `ReadRangeAsync` has no generation parameter; no HTTP 412 handling anywhere. |
| Live GCS test environment | **None configured.** `GOOGLE_APPLICATION_CREDENTIALS` unset, `CLOUDSDK_CONFIG` unset, `gcloud` not on PATH (values never printed; variables are simply absent). |
| NuGet vulnerabilities | **Clean.** `dotnet list … package --vulnerable --include-transitive` reports no vulnerable packages for every project checked (exact output in §2.1). |
| Hardcoded secrets in repo | **None found** in tracked files or on-disk source (patterns in §2.2). `oauth-defaults.example.json` contains placeholders only. |
| Real security issues found | Plaintext OAuth `ClientSecret` persisted in `config.json`; client-secret fields are unmasked `TextBox`es; unauthenticated named pipe accepts pin/dehydrate/share commands; updater SHA-256 is optional and no Authenticode check precedes silent install; unbounded `app.log`. Details & severity in §2.3. |
| QA test gaps | Unit/fake-provider coverage is broad (235 tests), but the live-mount suite is excluded from CI, and there is **no** UI/startup/shutdown/mount-lifecycle test, **no** `MemoryMappedFile`/arbitrary-seek-through-mount test, **no** concurrent-writer test, **no** real `.exe` Gaming Mode test, **no** real disk-full or process-kill crash test, **no** HTTP-412 conflict test, and **no** controlled physical-SSD-vs-CFAPI+HybridCache benchmark. Details in §3. |

---

## 1. Google Cloud Storage (GCS) Support

### 1.1 Provider inventory — no native GCS provider

Files under `src/SoraDrive.CloudProviders/`:

```
Dropbox/DropboxOAuthPkceClient.cs, Dropbox/DropboxProvider.cs
GoogleDrive/GoogleDriveProvider.cs, GoogleDrive/GoogleOAuthPkceClient.cs   <- Drive API, not GCS
OneDrive/OneDriveOAuthPkceClient.cs, OneDrive/OneDriveProvider.cs
S3/S3CompatibleProvider.cs                                                  <- only object-store provider
Sftp/SftpProvider.cs
OAuth/OAuthPkceLoopback.cs, HttpConnectionPool.cs, NetworkHealthMonitor.cs, HttpRetryHelper.cs
```

There is **no** `GoogleCloudStorageProvider`, no `Google/` folder for GCS, and no GCS package.
`src/SoraDrive.CloudProviders/SoraDrive.CloudProviders.csproj` references only:

- `Google.Apis.Drive.v3` 1.68.0.3544 (Drive API — used by `GoogleDriveProvider`)
- `SSH.NET` 2026.0.1
- `System.Security.Cryptography.ProtectedData` 8.0.0

The runtime provider factory (`src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs:749-785`,
`CreateProviderForAccount`) switches on exactly five `ProviderId`s:
`google-drive`, `dropbox`, `onedrive`, `s3`, `sftp`. Unknown IDs throw `NotSupportedException`.
`CloudAccountConfig` (`src/SoraDrive.Core/Models/SoraDriveConfig.cs:3-24`) has S3 fields
(`S3Endpoint`, `S3Bucket`, `S3Region`, `S3AccessKeyId`) and SFTP fields, but **no GCS fields**
(project, bucket-as-GCS, service-account path, HMAC key, ADC path).

Repo-wide search (excluding `bin/obj/dist`) for
`GoogleCloudStorage|Google\.Cloud\.Storage|storage\.googleapis|storage\.v1|x-goog|GOOGLE_APPLICATION_CREDENTIALS|ifGenerationMatch`
returns **zero matches**. The README provider matrix (lines 7, 46, 106) lists
"AWS S3, Cloudflare R2, Backblaze B2, MinIO" for the S3 provider; GCS is never mentioned
(Google Cloud Console is referenced only for creating Drive OAuth clients).

**Answer to the audit question: only `S3CompatibleProvider` + `GoogleDriveProvider` exist.**
`GoogleDriveProvider` is a Drive-files API client (OAuth PKCE, `drive` scope,
resumable uploads — `GoogleDriveProvider.cs:165,179-341`); it has nothing to do with
GCS buckets/objects/generations.

### 1.2 `CloudItem` does not track Generation / Metageneration / ETag

`src/SoraDrive.Core/Models/CloudItem.cs:8-22` — the complete field set:

```csharp
Id, Name, ParentId, IsFolder, Size, CreatedTime, ModifiedTime,
MimeType, WebViewLink, IsEncrypted, PlaintextSize, EncryptionSaltBase64
```

No `Generation`, `Metageneration`, `ETag`, `VersionId`, checksum, or storage-class field
exists. The placeholder identity stored in CFAPI (`FileIdentity`, same file lines 27-34:
`ProviderId, AccountId, FileId, IsEncrypted, PlaintextSize, FileSaltBase64`) likewise
carries no generation, so even if a provider returned one, nothing downstream could persist it.

The only "ETag" tokens in `src/` are:

1. Multipart-upload part ETags — a local variable inside
   `S3CompatibleProvider.UploadObjectAsync` (`S3CompatibleProvider.cs:308,326,336`),
   used to build `CompleteMultipartUpload` XML and then discarded. They are **never**
   written to `CloudItem` (the listing/HEAD parsers at lines 181-201 and 223-240 read
   only `Size`/`LastModified`/`Content-Length` and ignore the `ETag` response header).
2. `WriteCacheEngine.ExpectedRemoteETag` — despite the name, this is **not an HTTP ETag**:
   the conflict check compares it against `remote.ModifiedTime.Ticks.ToString("X16")`
   (`src/SoraDrive.SyncEngine/WriteCacheEngine.cs:257`). It is a client-side timestamp
   compare, not a server-side precondition (see §1.3).

### 1.3 No generation precondition / generation-pinned read support

`src/SoraDrive.Core/Interfaces/ICloudProvider.cs` (complete contract, 72 lines):

- `ReadRangeAsync(string fileId, long offset, int length, ct)` (line 22) — **no generation
  parameter**, no optional "read at generation N". A file overwritten between listing and
  reading silently serves the new bytes; there is no way to pin a read.
- `UploadAsync(...)` / `UpdateFileAsync(...)` (lines 24-41) — **no precondition parameter**
  of any kind. The only extensibility hook is `IReadOnlyDictionary<string,string>? appProperties`,
  which `S3CompatibleProvider` **ignores entirely** (its `UploadAsync`/`UpdateFileAsync`
  at lines 257-282 never reference `appProperties`).
- `IResumableCloudProvider.UploadResumableAsync` (lines 61-71) — also no precondition.

In `S3CompatibleProvider` specifically:

- Reads (`ReadRangeAsync`, lines 243-255) send only an HTTP `Range` header
  (`configureHeaders: Range = ...`). No `x-goog-if-generation-match`, no `If-Match`,
  no `generation` query parameter.
- Writes (`UploadObjectAsync`, lines 284-365) send plain SigV4-signed `PUT`/multipart
  with only `host` + `x-amz-date` + `x-amz-content-sha256` signed
  (`SendSignedAsync`, lines 483-495 appends only headers starting `x-amz-`).
  There is no create-only (`ifGenerationMatch=0`) or update-if-unchanged write path,
  so **last-writer-wins is unconditional** at the provider layer.
- Repo-wide: `Generation`, `ifGenerationMatch`, `If-Match`, `x-goog-if*`,
  `PreconditionFailed`, and HTTP `412` return **zero matches in `src/` and zero in `tests/`**.

The near-miss is `WriteCacheEngine`: before uploading dirty blocks it fetches remote
metadata and compares `ModifiedTime` ticks (`WriteCacheEngine.cs:250-274`), returning
`WriteSyncState.Conflict` on mismatch. Two limitations matter for GCS semantics:

1. It is check-then-act with a race window — nothing is enforced atomically by the server.
2. On metadata-fetch failure it **fails open**: "proceed conservatively (upload anyway)"
   (lines 277-280).

A GCS precondition (`ifGenerationMatch` = bulkhead known generation, `0` for create-only)
closes exactly that window, and maps cleanly to `WriteSyncState.Conflict` on HTTP 412 —
but none of that plumbing exists today.

### 1.4 Could the generic S3 provider be pointed at GCS today?

Unverified, and undocumented in-repo. `S3CompatibleProvider` is a hand-rolled
SigV4 (`AWS4-HMAC-SHA256`, credential scope `{date}/{region}/s3/aws4_request`),
path-style (`/{bucket}/{key}`), `list-type=2` + continuation-token, multipart-upload
client (lines 130-210, 302-365, 449-517), with the endpoint as free text
(UI label: "Endpoint URL (AWS / R2 / B2 / MinIO)", `MainWindow.xaml:876`;
default `https://s3.us-east-1.amazonaws.com`, line 877; region defaults to `"auto"`,
orchestrator line 768).

Nothing in the repo — no test, doc, config example, or UI hint — names a GCS endpoint,
and no test exercises this provider against anything but a fake `HttpMessageHandler`
(`tests/SoraDrive.CloudProviders.Tests/S3AndOneDriveProviderTests.cs`). Whether a given
GCS XML/interop endpoint accepts this exact SigV4 + `list-type=2` + multipart dialect
is therefore **an open spike question, not a supported configuration**. Regardless of
that answer, generation preconditions (§1.3) would still be missing, because the S3
code path has no concept of them.

### 1.5 Live GCS test environment — not configured

Checked safely (presence booleans only; no values read or printed):

- `GOOGLE_APPLICATION_CREDENTIALS` — **not set**
- `CLOUDSDK_CONFIG` — **not set**
- `gcloud` on PATH — **not found**

No GCS test bucket, fixture, or environment-gated test was found in the repo either
(the search in §1.1). Any future GCS live test must first provision: a test bucket,
credentials (ADC service-account or HMAC interop key), and a skip-if-unconfigured gate.

### 1.6 What native GCS support would require (Phase-2 input, not done here)

1. **Model:** add `Generation` (nullable `long`), `Metageneration`, `ETag` to `CloudItem`
   (and decide persistence into `FileIdentity`/metadata index — generation must survive
   placeholder dehydration to be useful for preconditions).
2. **Contract:** extend `ICloudProvider` with optional precondition parameters
   (preferably additive default-interface overloads to avoid breaking the five existing
   providers): e.g. `expectedGeneration` on update, `generation` on read-range.
3. **Provider:** new `GoogleCloudStorageProvider` — either `Google.Cloud.Storage.V1`
   (ADC/service-account auth) or hand-rolled JSON/XML API over the existing
   `HttpConnectionPool`/`HttpRetryHelper`; must send
   `ifGenerationMatch` / `x-goog-if-generation-match`, support generation-pinned reads,
   and map HTTP 412 → a typed conflict exception consumed by `WriteCacheEngine`
   (replacing the fail-open timestamp compare for GCS accounts).
4. **Config/UI:** `ProviderId = "gcs"` fields (bucket, project, credential path or
   "use ADC"), factory registration beside `s3` in `CreateProviderForAccount`.
5. **`.gitignore` first:** add patterns for service-account JSON
   (`*service-account*.json`, `credentials.json`, `*.key`, `*.pem`, `.env`) **before**
   any SA key is created on a dev machine — see §2.2.
6. **Tests:** fake-handler tests asserting exact precondition headers/query params and
   412 mapping, plus a live-bucket trait (Category=GCS, skipped unless env configured).

---

## 2. Security & Dependency Vulnerability Audit

### 2.1 NuGet vulnerability scan — clean (exact output)

Command (run with `dotnet 8.0.428`, PATH prepended as instructed):

```
dotnet list SoraDrive.sln package --vulnerable --include-transitive
```

Exact output:

```
The following sources were used:
   https://api.nuget.org/v3/index.json

The given project `SoraDrive.Crypto` has no vulnerable packages given the current sources.
The given project `SoraDrive.SyncEngine` has no vulnerable packages given the current sources.
The given project `SoraDrive.Service` has no vulnerable packages given the current sources.
The given project `SoraDrive.UI` has no vulnerable packages given the current sources.
The given project `SoraDrive.Crypto.Tests` has no vulnerable packages given the current sources.
The given project `SoraDrive.SyncEngine.Tests` has no vulnerable packages given the current sources.
The given project `SoraDrive.Cache.Tests` has no vulnerable packages given the current sources.
The given project `SoraDrive.CloudProviders.Tests` has no vulnerable packages given the current sources.
The given project `SoraDrive.Core.Tests` has no vulnerable packages given the current sources.
The given project `SoraDrive.UI.Tests` has no vulnerable packages given the current sources.
```

Caveats, both verified by running the per-project form:

- `SoraDrive.sln` (as modified in the working tree) lists only the 10 projects above.
  `SoraDrive.Core`, `SoraDrive.Cache`, and `SoraDrive.CloudProviders` are **not solution
  projects** — they are compiled only transitively via project references, and the
  solution-level command therefore skips them. Run individually, all three also report
  no vulnerable packages:
  `SoraDrive.Core`, `SoraDrive.Cache`, `SoraDrive.CloudProviders` — each:
  *"has no vulnerable packages given the current sources."*
- `tools/SoraDrive.Benchmarks` is likewise outside the solution and was not part of the
  requested command.
- This is a point-in-time result against the nuget.org advisory source only;
  it says nothing about transitive risk beyond `--include-transitive` coverage.

Dependency hygiene note: `src/SoraDrive.SyncEngine/SoraDrive.SyncEngine.csproj` floats
`Microsoft.Windows.CsWin32` as `Version="*"` (currently resolves to `0.3.371`).
A floating generator version is a reproducibility/supply-chain smell worth pinning,
independent of the clean advisory result. All other direct references are pinned
(Drive API 1.68.0.3544, SSH.NET 2026.0.1, Argon2 1.3.1, ProtectedData 8.0.0,
Microsoft.Extensions.Hosting.WindowsServices 8.0.1, test stack xunit 2.9.2 /
Microsoft.NET.Test.Sdk 17.11.1).

### 2.2 Hardcoded-secret scan — no hardcoded secrets found

Method: (a) `git ls-files` (90 tracked files) filtered for secret-like filenames;
(b) on-disk filename scan excluding `bin/`, `obj/`, `dist/`, `.git/`;
(c) content patterns for private-key headers, `service_account`, `AIza…`, `ghp_…`,
`AKIA…`, `xox[bpas]-`, and `secret|apikey|password = "…"` literal assignments;
(d) `http://` and debug-endpoint sweep over `src/`.

Results:

- **No content-pattern matches.** Every `ClientSecret`/`secretAccessKey`/`password`
  occurrence in `src/` is a parameter, property, or UI-field read — never a literal
  (e.g. `GoogleOAuthPkceClient.cs:179,202`, `S3CompatibleProvider.cs:43-44`,
  `SoraSyncOrchestrator.cs:1613,1651` pass values through from config/token store).
- **Filenames:** the only sensitive-named file tracked is the template
  `oauth-defaults.example.json`, whose values are all placeholders
  (`YOUR_GOOGLE_DESKTOP_OAUTH_CLIENT_ID…`, `YOUR_OPTIONAL_…_SECRET`, etc.).
  The one sensitive-named file on disk, `src/SoraDrive.Service/appsettings.Development.json`,
  is **untracked and gitignored** (`.gitignore:11`, confirmed via `git check-ignore -v`)
  and contains only a top-level `Logging` key (key names inspected; no values printed).
  Tracked `src/SoraDrive.Service/appsettings.json` likewise has only `Logging`.
- **`.gitignore` (17 lines)** covers `secrets.json`, `oauth-defaults.json`,
  `appsettings.Development.json`, `*.pfx`, `*.p12`, `*.snk`, `*.log`, `bin/obj/dist`.
  **Gap:** no generic patterns for `*service-account*.json`, `credentials.json`,
  `google*.json`, `*.key`, `*.pem`, or `.env` — a GCS service-account key dropped into
  the repo root under a natural name would **not** be ignored and could be committed
  accidentally. This matters directly for §1.6.
- **`http://` sweep:** only XAML namespace URIs, the S3 XML namespace constant
  (`S3CompatibleProvider.cs:21`), a launchSettings schema URL, and the OAuth loopback
  redirect `http://127.0.0.1:{port}/callback/` (`OAuthPkceLoopback.cs:34`). No plaintext
  remote endpoints.
- **Debug endpoints:** none. No `/debug`, Swagger, `MapGet/MapPost`, `0.0.0.0`
  listeners, or fixed localhost ports anywhere in `src/`. The only `HttpListener`
  in the codebase is the PKCE loopback (see §2.3, F-8).

### 2.3 Findings (severity-ordered)

**F-1 (Medium) — OAuth client secrets persisted in plaintext `config.json`.**
`ConfigStore.SaveUnlockedAsync` serializes the entire `SoraDriveConfig` — including
`CloudAccountConfig.ClientSecret` (`SoraDriveConfig.cs:10`, assigned at
`SoraSyncOrchestrator.cs:1544,1567,1590`) — as plain JSON to
`%LocalAppData%\SoraDrive\config.json` with no DPAPI protection
(`src/SoraDrive.Core/Configuration/ConfigStore.cs:89-102`).
Verified on this machine without printing values: `config.json` exists and contains a
non-empty `ClientSecret` property. This is inconsistent with the rest of the secret
handling, which is done properly: S3 secret access keys and SFTP passwords are stored
as `AccessToken` in the DPAPI-protected `FileTokenStore`
(`SoraSyncOrchestrator.cs:1613,1651`), and OAuth refresh/access tokens likewise
(`FileTokenStore`, §F-5). Per-user `LocalAppData` ACLs limit exposure to processes
running as the same user, but any same-user malware/backup/sync of that folder
reads the secret in clear. *Recommendation:* move `ClientSecret` into `FileTokenStore`
(DPAPI) like the S3 secret, or DPAPI-protect the whole config file; migrate existing
plaintext values and scrub on load.

**F-2 (Medium) — Client-secret input fields are unmasked.**
Google (`MainWindow.xaml:662`), Dropbox app secret (`:717`), and OneDrive client
secret (`:855`) are plain `TextBox`es, so the secret is visible on screen and to
screen-sharing/shoulder-surfing. The same window correctly uses `PasswordBox` for
the S3 secret key (`:909`), SFTP password (`:761`), and vault passphrases
(`:986,1024,1028,1059`). The three OAuth secret boxes should match.

**F-3 (Medium) — Unauthenticated single-instance named pipe.**
`SingleInstancePipe` (`src/SoraDrive.UI/SingleInstancePipe.cs`) creates
`NamedPipeServerStream` with **no explicit `PipeSecurity` and no sender authentication**,
then reads the entire incoming stream with unbounded `ReadToEndAsync` (line 46).
Any local process able to connect can send `pin|…`, `dehydrate|…`, `share|…`,
`browser|…` commands with arbitrary existing paths; `App.HandlePipeCommandAsync`
(`App.xaml.cs:193-258`) executes them, including copying a share URL to the clipboard
and displaying it in a balloon tip. The intended senders are the app's own second
instances and Explorer verbs, but nothing enforces that. Severity is bounded by the
local-process threat model, yet the pipe also has no message-size cap (trivial memory
DoS) and the 250 ms retry loop swallows all errors silently (lines 54-57).
*Recommendation:* explicit `PipeSecurity` restricted to the current user, a sane
max-length read, and path validation against configured sync roots.

**F-4 (Medium–Low) — Updater integrity is optional; no Authenticode check before silent install.**
Strengths first (`src/SoraDrive.Core/Services/UpdateChecker.cs`): downloads require
HTTPS (lines 64-68); `IsDirectInstallerUrl` requires absolute HTTPS + `.exe`
(lines 50-54); the temp filename is GUID-randomized with a sanitized version tag
into `Path.GetTempPath()` (lines 70-75) and written with `FileShare.None` (line 91);
partial downloads are deleted on failure (lines 121-129). Gaps:

- SHA-256 verification runs **only if the manifest supplies a hash** (lines 109-116);
  a manifest without `sha256`/`checksum` (parser at lines 179-186) downloads unverified.
- The caller launches the installer `/SILENT /SUPPRESSMSGBOXES /NORESTART
  /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS` (`MainWindow.xaml.cs:190-195`) with
  **no Authenticode/signature verification anywhere in the download path** — TLS +
  optional checksum are the only gates. (HEAD commit message claims Authenticode
  timestamping for release builds; that is a signing-time property, not a runtime check.)
- The non-exe fallback opens the manifest's `downloadUrl`/`html_url` in the browser
  and explicitly allows the `http` scheme (`MainWindow.xaml.cs:161-165`).
- `CheckForUpdateAsync` imposes no scheme requirement on the manifest URL itself
  (lines 20-48); trust anchor is therefore whatever `UpdateManifestUrl` config contains.

**F-5 (Low) — `FileTokenStore`: good DPAPI design with a silent plaintext fallback.**
(`src/SoraDrive.CloudProviders/GoogleDrive/GoogleOAuthPkceClient.cs:36-156`)
Positives: Windows saves are DPAPI-`CurrentUser` protected (lines 86-88); writes are
atomic (GUID `.tmp` beside target + `File.Move(overwrite)`, lines 90-106); on-disk
filenames are truncated SHA-256 hashes of the account ID (lines 129-133); a per-path
`SemaphoreSlim` serializes IO. Gaps: `LoadAsync` does
`TryUnprotect(raw) ?? raw` (line 62) — a legacy **plaintext** token file that fails
unprotection is silently accepted and parsed (lines 139-152), with no warning and no
forced re-save/migration until some future save overwrites it; on non-Windows the
store is plaintext by design (lines 86-88). There is no file-ACL hardening beyond
defaults. Covered by tests (`FileTokenStoreDapapiTests`, including the legacy-migration
behavior asserted at `LoadAsync_MigratesLegacyPlaintextToken_…`), so the fallback is
intentional — it should at least be logged/migrated eagerly.

**F-6 (Low) — `LocalCacheKeyProvider`: sound; minor notes.**
(`src/SoraDrive.Crypto/LocalCacheKeyProvider.cs`) A random 32-byte AES key is
DPAPI-sealed to `%LocalAppData%\SoraDrive\cache-key.sealed` via GUID-`.tmp` + atomic
move under a static lock (lines 34-55, 88-105); sealed bytes are zeroed after save
(line 53); corrupt/unprotectable seals rotate to a fresh key (lines 43-47).
Notes: returned key bytes are caller-owned and not zeroed by the provider (by design);
on non-Windows it returns `null` (line 32), so callers' encryption-at-rest behavior
in that case should be confirmed fail-closed; `.tmp` files inherit directory ACLs
(same as target — acceptable). Tests exist (`LocalCacheKeyProviderTests`, 5 tests).

**F-7 (Low) — Unbounded, unrotated `app.log` with full-exception logging.**
`App.LogApp` appends to `%LocalAppData%\SoraDrive\app.log` with no size cap or
rotation (`App.xaml.cs:161-173`) and logs whole exception objects
(`DispatcherUnhandledException: {ex}`, `Fatal OnStartup error: {ex}`,
`Mount init warning: {ex}` — lines 43, 142, 155), which can embed URLs and paths.
On this machine the file is ~767 KB / 7,851 lines. Content was **not** read for this
audit; word counts only: 0 occurrences of `Authorization`, 0 of `access_token`,
14 of `token`, 2 of `secret` (case-insensitive) — no evidence of credential values
in the log, but with full-exception logging the risk is structural, not hypothetical.
`*.log` is gitignored. *Recommendation:* size-based rotation + exception redaction
review for token-flow call sites. The Windows-service host uses standard `ILogger`
with only a `Logging` config section (`Worker.cs:7-37`; both appsettings files) —
no custom sensitive-data logging found there.

**F-8 (Low/Info) — OAuth loopback listener hygiene.**
`OAuthPkceLoopback` (`src/SoraDrive.CloudProviders/OAuth/OAuthPkceLoopback.cs`) does
the important things right: 127.0.0.1-only ephemeral port, PKCE S256 (lines 36-37),
unguessable `state` verified before code exchange (line 91), HTML-encoded callback
page (lines 79-81), 3-minute timeout (line 61). Residuals: a TOCTOU race between
probing a free port (`GetAvailableLoopbackPort`, lines 193-198) and binding the
`HttpListener` (lines 54-56) — another local process could claim the port in between;
token-endpoint error bodies are embedded verbatim in thrown exceptions (lines 108,
162), which can surface via F-7 logging/UI — bodies should not contain secrets, but
redaction is cheap insurance.

**F-9 (Info) — Temporary-file handling is generally good.**
The only `Path.GetTempPath()` use in `src/` is the updater (F-4, GUID name +
`FileShare.None`). Token/config/cache-key stores all use GUID `.tmp` names beside
the target followed by atomic `Move(overwrite)` and best-effort cleanup — no
predictable temp names, no world-readable staging found. Test fixtures likewise use
GUID temp roots. No insecure-temp-file finding.

### 2.4 `.gitignore` & tracked-file hygiene

- Tracked sensitive filenames: only `oauth-defaults.example.json` (placeholders) —
  see §2.2. `git status` shows no staged secret files; the dirty tree contains code,
  docs, and test files only.
- `oauth-defaults.json` (the real file) is gitignored and loaded from
  `%LocalAppData%\SoraDrive\oauth-defaults.json` (`MainWindow.xaml.cs:256-258`) —
  correct placement. A copy exists on this machine; its contents were not inspected.
- Add-before-GCS patterns (from §2.2): `*service-account*.json`, `credentials.json`,
  `*.key`, `*.pem`, `.env`. Consider also ignoring `config.json` copies and
  `Tokens/` artifacts defensively, since backups of `LocalAppData` are a common
  accidental-commit vector via manual zips.

---

## 3. QA Test Gap Analysis

### 3.0 Inventory (static census of the working tree)

32 test source files (excluding `obj/`), **235 `[Fact]`/`[Theory]` methods**
(234 `[Fact]`, 1 `[Theory]`):

| Project | Files | Tests | Character |
|---|---:|---:|---|
| `SoraDrive.Cache.Tests` | 5 | 29 | HybridCache/CAS unit + 1 benchmark-style fact |
| `SoraDrive.CloudProviders.Tests` | 7 | 47 | Fake-`HttpMessageHandler` provider tests |
| `SoraDrive.Core.Tests` | 3 | 23 | WAL journal, config, metrics |
| `SoraDrive.Crypto.Tests` | 2 | 14 | Seekable crypto, DPAPI key provider (**executed: 14/14 pass**) |
| `SoraDrive.SyncEngine.Tests` | 14 | 112 | Orchestrator/upload/pipeline units + 11 live-CFAPI |
| `SoraDrive.UI.Tests` | 1 | 10 | ViewModel only |
| **Total** | **32** | **235** | |

Cross-cutting observations:

- Only **two classes** carry `[Trait("Category","CloudFilter")]`:
  `CloudFilterIntegrationTests` (11 tests) and two classes in
  `UploadAndOrchestratorTests.cs` (lines 193, 737). **CI explicitly excludes them**:
  `.github/workflows/ci-release.yml` runs
  `dotnet test … --filter "Category!=CloudFilter"` — so the only live-CFAPI tests
  never run in CI. There is no runsettings/`xunit.runner.json` in the repo.
- Almost everything runs against in-memory fakes (`InMemoryCloudProvider`,
  fake handlers, injected delegates). That is appropriate for units, but it means
  *no test in the repo performs a real provider HTTP round-trip*, let alone a live
  cloud bucket.
- Zero tests are skipped via `Skip=`; environment gating, where needed, is absent
  because the gated scenarios (live CFAPI in CI, live buckets, real `.exe`) simply
  do not exist as tests.

The subsections below map to the requested areas: build/startup/shutdown/mount/
unmount/upgrade (§3.1), live-CFAPI filesystem semantics (§3.2), Gaming Mode (§3.3),
stability (§3.4), and the physical-SSD baseline benchmark (§3.5).

### 3.1 Build / Startup / Shutdown / Mount / Unmount / Upgrade

**Covered**

- CI builds the solution (`dotnet build SoraDrive.sln -c Release`, `ci-release.yml`)
  and runs the non-CFAPI tests.
- `SoraSyncOrchestrator.InitializeAsync` is exercised with temp `ConfigStore`/
  `KeyManager` in `UploadAndOrchestratorTests` (7 refs), `…Story4Tests`,
  `…Story6Tests`, and once in the CFAPI suite; vault lifecycle + BIP39 recovery
  end-to-end is one of those tests.
- `SyncRootRegistrar.RegisterAsync/Unregister` are exercised directly by the CFAPI
  tests and by `tools/SoraDrive.Benchmarks`, including double-register idempotency.
- `Dispose()` paths are used as fixture teardown throughout (19 refs).

**Missing**

- **No test ever launches the UI.** `new App`, `MainWindow(`, `Application.Current` —
  0 references in `tests/`. `SoraDrive.UI.Tests` (10 tests) covers only
  `PerformanceDashboardViewModel` logic. Untouched by tests: `App.OnStartup`
  argument handling (`--minimized`, `--register-explorer`/`--unregister-explorer`,
  `--action` — `App.xaml.cs:54-70`), single-instance mutex + pipe activation (F-3),
  tray icon, global hotkey, virtual-drive-letter application at startup
  (`App.xaml.cs:107-120`), and `ShutdownApp` teardown ordering
  (`App.xaml.cs:438-467`).
- **`StartAllMountsAsync`: 0 references in tests.** The entire mount lifecycle —
  orchestrator-level mount → unmount → remount, mount failure surfacing, multiple
  accounts — is untested; the only production caller is the Windows-service
  `Worker` (`Worker.cs:34-35`), whose desktop-mutex stand-by branch (lines 18-31)
  is also untested. (CFAPI tests bypass the orchestrator and drive
  `SyncRootRegistrar` + `CloudFilterSyncProvider.Connect()` directly.)
- **Shutdown is untested as a scenario:** 0 `Shutdown` references; no test disposes
  the orchestrator under load, kills the process mid-sync, or verifies
  restart-then-remount persistence of mounts/index/queue against a still-registered
  sync root (see §3.4 for the simulated-recovery coverage that does exist).
- **Upgrade:** `UpdateCheckerTests` (4 tests) cover manifest parsing, version
  comparison, malformed JSON, and SHA-256 accept/reject against a fake handler.
  Missing: silent Inno install execution, upgrade-over-existing-install (preserving
  `%LocalAppData%\SoraDrive` config/tokens/cache key), version.json→installer
  end-to-end, downgrade/rollback behavior, and the F-4 Authenticode gap — CI builds
  the installer (`scripts/Build-Release.ps1`) but never installs or upgrades it.
- Solution hygiene: `SoraDrive.Core`/`Cache`/`CloudProviders` are not solution
  projects (§2.1), so `dotnet build/test SoraDrive.sln` reaches them only
  transitively; a fresh `dotnet sln` consumer could easily miss them.

### 3.2 Filesystem semantics on the live CFAPI mount

**Covered (live CFAPI, in-memory mock provider)** —
`CloudFilterIntegrationTests`, 11 tests, all registering a real sync root in a temp dir:

- Register + create zero-allocation placeholder (92 GiB logical size), identity round-trip.
- Idempotent re-register; duplicate display names de-duplicated (`notes (id-bbb).txt`).
- Full sequential read through the mount with asserted `FETCH_DATA` chunk offsets
  (4 MiB + remainder), byte-exact.
- Directory→placeholder conversion, nested pin (compressed size > 0) and free-up-space (0 B).
- Encrypted upload→convert→dehydrate→stream-back-plaintext round-trip.
- In-place edit of a hydrated file clears IN_SYNC; `UpdatePlaceholderAndDehydrate`
  restores it at 0 B.
- Batch creation of 700 placeholders + idempotent re-run (0 created).
- Hydrate/pin/dehydrate/unpin lifecycle with `GetHydrationStatus` assertions.
- **20 concurrent full-file readers** observe identical bytes; telemetry recorded.
- Kernel `CANCEL_FETCH_DATA` cleanup of the in-flight request CTS.
- `WalkPopulatedFoldersSafe` skips `FileAttributes.Offline` folders.

**Partial**

- **File locking:** `FileShare.None` appears **once** in the entire test tree —
  as the mode the test itself opens the file with (`CloudFilterIntegrationTests.cs:350`).
  No test asserts the semantics that matter: second-open sharing violation while a
  writer holds the placeholder, read-open during write, delete-of-open-file.
- **Concurrent writes:** 0 tests. Concurrency coverage is readers-only (above) plus
  pipeline-level single-flight dedup in `VirtualReadPipelineTests` /
  `…ExtendedTests` (fake provider, no mount).
- **Rename/delete:** no `File.Move`/`Directory.Move` through the mount in the CFAPI
  suite. The single `File.Delete` (`:374`) runs after `SuppressRemoteDelete("doc-1")`
  purely as cleanup — the delete-propagation path (local delete → provider delete →
  remote delete suppressed/allowed) is not asserted. Rename/move coverage exists only
  at unit level: remote rename via delta (`ApplyDeltaChanges_RemoteRenameAndMove_…`)
  and the S3 `x-amz-copy-source` header (`S3_MoveOrRenameAsync_SignsCopySourceHeader`).
- **Seek:** arbitrary-offset seeking is tested only against the crypto layer
  (`SeekableCryptoTests.EncryptAndSeekableRangeDecrypt_ArbitraryOffsets_…`) and once in
  `UploadAndOrchestratorTests`. Through a live placeholder, every read test is
  sequential (`File.ReadAllBytes` / `File.Read`). No `FileStream.Position` random
  reads, reverse/overlapping seeks, seek-past-EOF, or sparse behavior via CFAPI.

**Missing entirely**

- `MemoryMappedFile` over a placeholder: **0 references** in `tests/` (and none in
  `src/`). MMF is a common game/DB access pattern and interacts with CFAPI hydration
  very differently from cached reads — currently a blind spot.
- Concurrent writers / interleaved read-while-writing on the same placeholder.
- Create-new-file inside the mount → watcher → upload → placeholder conversion as one
  live scenario (pieces exist as isolated units with fakes).
- Truncate/extend a hydrated file to smaller/larger sizes through the mount.
- Long-path, Unicode, trailing-dot/space, and reserved-name (CON, AUX) handling
  through the mount (name de-duping is covered for exact duplicates only).
- Any live-CFAPI test against a **real** provider transport (all use
  `InMemoryCloudProvider`/`DelayedCloudProvider`).

### 3.3 Gaming Mode

**Covered (unit level)** — `GamingModeManagerTests`, 9 tests:

- Readiness reports: nonexistent folder, all-hydrated = ready, unhydrated
  placeholder = missing, zero-byte file = corrupt.
- `HydrateGameAsync` progress reporting (on already-local plain files).
- Pin/unpin persistence into config.
- Watcher state machine with an **injected fake process-name list** on a 50 ms poll:
  name appears → gaming active + pause callback; name disappears → inactive + resume.

**Missing (each was specifically asked about)**

- **Actual disposable `.exe` launch: none.** `Process.Start` has 0 references in
  `tests/`. The watcher tests inject `enumerateProcesses: () => _processNames`
  (`GamingModeManagerTests.cs:51-66`) and add the string `"MyGame"` by hand; the
  production enumerator `DefaultEnumerateProcesses` (`GamingModeManager.cs:411-422`,
  real `Process.GetProcesses()`) is never exercised — including its `.exe`-suffix
  stripping and folder-name matching (`IsGameProcessName`, lines 395-405), protected-
  process exception paths, and the 2 s default poll. A minimal real test would build
  a throwaway `.exe` (e.g. a tiny sleep-and-exit program), pin its folder, launch it
  from inside the mount, and assert activation → asset reads → exit → deactivation.
- **Asset-read benchmark in Gaming Mode: none.** No test times reads from a mounted
  game folder under the Gaming profile (4 MiB chunks, prefetch 8, `WriteThrough` —
  `StorageIntelligenceEngine.cs:159-170`) versus Balanced.
- **Offline check: neither tested nor wired.** The tests construct the manager with
  `enterOfflineMode: null, exitOfflineMode: null` and assert only pause/resume flags.
  In production, `ActivateGamingModeAsync` (`GamingModeManager.cs:367-380`) never
  invokes the `_enterOfflineMode` callback it is handed (the field at line 31 is
  written at line 75 and read nowhere), and the Gaming tuning itself sets
  `OfflineOnly = false` (`StorageIntelligenceEngine.cs:169`) — activation pauses
  background sync but does **not** enter offline mode. Whatever the intended product
  semantics are, they are currently untestable because the seam is dead and the tests
  pass `null` for it.
- `HydrateGameAsync`'s real work (fetching unhydrated placeholders, disk preflight at
  `GamingModeManager.cs:257-286`) is untested: the manager fixture passes
  `cache: null` (test line 56) and the hydrate test hydrates plain local files.
  Relatedly, `VerifyGameReadinessAsync` computes `sufficientDisk` and then discards
  it (`GamingModeManager.cs:222-224`, `_ = sufficientDisk;`) — untested and, by the
  inline comment, intentionally not part of `IsReady`; worth a deliberate decision
  plus a test either way.

### 3.4 Stability: full disk, auth expiration, 412 conflict, crash recovery

**Auth expiration (`CloudReauthRequiredException`) — partially covered.**

- Covered: `OAuthPkceLoopbackTests` (2 tests) — `invalid_grant` on refresh throws
  `CloudReauthRequiredException`; concurrent expired-token calls single-flight one
  refresh. Production catch sites exist in `SoraSyncOrchestrator` (lines 292, 430,
  524, 832) and `CloudFilterSyncProvider` (lines 255, 376, 412, 467).
- Missing: no test drives the exception through the orchestrator/CFAPI layer to
  assert user-visible state (mounts paused vs. torn down, activity-log entry,
  no crash loop on retry); no test for S3/SFTP auth expiry (signature/password
  rejection behavior differs per provider and is untested end-to-end).

**412 PreconditionFailed conflict — not covered, not implemented.**

- `412` / `PreconditionFailed` : **0 matches in `src/` and `tests/`** (grep, §1.3).
- The existing conflict mechanism is `WriteCacheEngine`'s client-side
  `ModifiedTime`-ticks comparison (§1.2/§1.3), tested by
  `WriteBack_Conflict_WhenRemoteModifiedTimeChanged` /
  `…_NoConflict_WhenRemoteModifiedTimeMatches` (`WriteCacheEngineTests.cs:257-287`)
  against a fake provider. The fail-open branch ("can't check metadata → upload
  anyway", `WriteCacheEngine.cs:277-280`) has no dedicated test, and no test
  simulates a server actually rejecting a conditional write with 412 — because no
  provider sends conditional writes. For GCS this is the central missing test (§1.6).

**Nearly-full disk — one simulated eviction test; no real ENOSPC scenario.**

- Covered: `DiskSpaceSafetyFloor_TriggersEviction_WhenFreeSpaceBelowThreshold`
  (`HybridCacheTests.cs:160-178`) passes `minFreeDiskSpaceBytes: long.MaxValue` to
  simulate pressure and asserts cold clean blocks are evicted. Config default
  `MinFreeDiskSpaceBytes = 2 GiB` is asserted in `SoraDriveConfigTests`.
- Missing: no test fills a real (temp) volume until writes fail; no assertions on
  `IOException`/ENOSPC propagation through cache writes, placeholder creation,
  hydration, or `HydrateGameAsync`'s preflight (product checks exist at
  `ContentAddressedBlockStore.cs:529,544`, `GamingModeManager.cs:257-260`,
  `SoraSyncOrchestrator.cs:1885-1906` — none is driven to failure in a test, and
  propagation of the safety floor into CFAPI dehydration is unverified).
  A small fixed-size RAM-disk/tmpfs-style volume or a quota-limited temp dir would
  make this deterministic; a real-disk fill test should never be run against a
  developer's SSD.

**Crash recovery — good simulated coverage; no real kill.**

- Covered at unit level: WAL journal append/replay, concurrent appends, torn-tail
  truncation and checksum-mismatch tolerance, compaction
  (`CrashSafeWriteAheadJournalTests`, 6); metadata-index WAL replay
  (`MetadataIndexStoreCrashRecoveryTests`, 4); write-cache replay of unacked /
  skip acked writes via a **new engine instance** (`WriteCacheEngineTests`, 2 +
  retry/coalesce cases); upload-queue persistence, reload, and resumable-salt
  reuse/tamper invalidation (`UploadQueueManagerStory4Tests`,
  `UploadAndOrchestratorTests`); atomic config/key saves under concurrency;
  kernel-cancel cleanup on the live mount (§3.2).
- Missing: **no test kills a process.** `Process.Kill` / `Environment.FailFast`
  equivalents: 0 references. "Recovery" is universally simulated by constructing a
  new in-process instance over the same files — which does not cover: kill mid-
  hydration/mid-write/mid-multipart-upload, locked files or orphaned GUID `.tmp`
  artifacts after a hard kill, CFAPI sync-root registration surviving process death
  and remounting cleanly, in-flight `FETCH_DATA` abandonment on process death
  (beyond the single in-process cancel test), or power-loss torn writes to the
  placeholder itself. A child-process harness (spawn worker → sync/write → kill -9
  equivalent → restart → assert) is the missing piece.

### 3.5 Physical local SSD baseline vs. mounted CFAPI + HybridCache benchmark

**Covered**

- `CacheBenchmarkTests.Benchmark_ChunkingTiers_And_L1L2_Random4KiBReads` (1 fact):
  times `HybridCacheManager` L1-warm and L2-cold 1000× 4 KiB random reads over a
  64 MiB in-cache file, printing a hard-coded Phase-1 `DiskLruCache` baseline
  (2534 ms) for eyeball comparison. It asserts **byte equality only** — no timing
  assertion, no budget, no regression gate. Numbers go to test output only.
- `tools/SoraDrive.Benchmarks` (1,131-line console suite, **not in the solution,
  not in CI**): plain temp-file sequential read/write and 4 KiB random reads
  (metrics 1–3; OS-cache-warmed, single pass, write flushed), plus
  `BenchmarkLiveCfapiMount` — one 4 MiB file, cold open+hydrate vs. warm re-open
  through a real CFAPI mount with a mock provider (single sample each).
  `docs/BENCHMARK_REPORT.md` (generated 2026-12-11) records one run of this suite.

**Missing — the controlled A/B that was asked about does not exist**

- No single run compares **the same workload** (sequential read/write, 4 KiB
  random read/write, arbitrary seek, `MemoryMappedFile`) against
  (a) a plain file on the physical local SSD and (b) a CFAPI-mounted placeholder
  backed by `HybridCacheManager`, with cold/warm states separated
  (OS page cache vs. L1 vs. L2 vs. provider fetch). The two existing artifacts
  each measure fragments: the cache test never touches CFAPI or a plain file;
  the benchmark tool's plain-file numbers are OS-cache-hot single passes and its
  CFAPI number is a single 4 MiB open — not comparable shapes.
- No repetitions/variance reporting or percentile capture for the mount-vs-SSD
  comparison (percentiles exist in the tool for cache-only paths), no
  BenchmarkDotNet (0 references), and no asserted performance budget anywhere —
  a 10× CFAPI regression would pass every test in the repo today.
- Benchmark inputs use mock providers with zero network latency, so
  "cold" numbers exclude the dominant real-world cost (provider fetch + decrypt);
  encrypted vs. plaintext mount costs are likewise unmeasured side-by-side.

---

## 4. Prioritized Recommendations (for the next phase; nothing changed here)

**Security (fix before release):**

1. Move OAuth `ClientSecret` out of plaintext `config.json` into the DPAPI token
   store (F-1); migrate-and-scrub existing installs.
2. Mask the three OAuth secret fields with `PasswordBox` (F-2).
3. Harden `SingleInstancePipe`: current-user `PipeSecurity`, bounded reads,
   sync-root path validation (F-3).
4. Require SHA-256 in the update manifest (fail closed), verify Authenticode
   before silent install, drop the `http://` browser fallback (F-4).
5. Add `.gitignore` patterns for service-account/credential files **now**,
   before any GCS key exists near the repo (§2.2/§1.6-step 5).

**GCS (new capability):** model + contract + provider + config/UI per §1.6,
with fake-handler precondition/412 tests and an env-gated live-bucket test.
Provision the test bucket and ADC/HMAC credentials first (§1.5).

**QA (close the blind spots, cheapest first):**

6. Promote the CFAPI category into a dedicated CI job (self-hosted Windows runner
   with CFAPI allowed) instead of excluding it (`§3.0`).
7. Add live-mount semantics tests: arbitrary seek reads, `MemoryMappedFile`,
   second-open sharing violation, concurrent writers, rename/delete propagation,
   truncate/extend (§3.2).
8. Gaming Mode: real disposable-`.exe` launch test via the production enumerator,
   asset-read timing under Gaming vs. Balanced profile, and a decision + test for
   the dead `_enterOfflineMode` seam (§3.3).
9. Stability harness: child-process kill-and-restart recovery, quota-volume
   disk-full test, orchestrator-level `CloudReauthRequiredException` behavior,
   and (with GCS) real HTTP-412 conflict tests (§3.4).
10. Controlled SSD-vs-CFAPI+HybridCache A/B benchmark with repetitions,
    percentiles, cold/warm separation, and an asserted regression budget;
    bring `tools/SoraDrive.Benchmarks` into the solution or replace it with
    BenchmarkDotNet (§3.5). Also add `Core`/`Cache`/`CloudProviders` to the
    solution so build/test/vuln commands cover them directly (§3.1).

---

*Audit boundary: this document reports inspection findings only. No source files were
modified, no secrets were printed (presence checks and word-counts only), and no
live cloud endpoint was contacted.*
