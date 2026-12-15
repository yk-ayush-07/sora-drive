# URGENT DIAGNOSTIC AUDIT — Sora Drive S: Drive / GCS Mount Failure

**Host:** `HP` (user `HP`)  
**Diagnostic source:** `C:\Users\HP\AppData\Local\Temp\sora_host_diag.txt` (read-only)  
**App log:** `C:\Users\HP\AppData\Local\SoraDrive\app.log` (read-only, redacted)  
**Config:** `C:\Users\HP\AppData\Local\SoraDrive\config.json` (non-secret keys only)  
**Source tree:** `C:\Users\HP\OneDrive\Desktop\Sora drive\src\` (read-only)  
**Date:** Tue Dec 15 2026  
**Status:** AWAITING USER APPROVAL before touching Registry, installed app, or config.  
**Read-only pledge:** No source file, registry key, or running app was modified during this audit.

---

## Executive Summary

Sora Drive is **partially installed and partially configured**, but the account that matters (`Accounts[0]`) is provisioned as **`google-drive` (Google Drive consumer API)**, **NOT `gcs` (Google Cloud Storage JSON API)**. As a result:

1. The **S: drive exists** but is only a `subst`/DefineDosDevice alias pointing at `C:\Users\HP\SoraDrive` — it is **not** a CFAPI cloud volume and **not** backed by GCS.
2. The **GCS provider (`GoogleCloudStorageProvider`) is never instantiated** on this host — there is no `AddGcsAccountAsync` code path, and `config.json` sets `ProviderId=google-drive` with an empty `GcsBucket` and no credentials path.
3. The app crashes on startup with a fatal `IOException` enumerating `C:\Users\HP\SoraDrive\Google Drive\ayush-agency_edits` during `RecalculateLocalStats()` (placeholder enumeration), seen in `app.log` dated 2026-12-02.

**Bottom line:** The user is asking about GCS, but the host is configured for Google Drive. Every GCS-specific break (bucket, credentials, auth, listing, mount) is moot because the GCS provider is never reached. The real, reproducible break is the Google Drive mount + placeholder-enumeration crash at startup.

---

## Phase 1 — What creates "Sora Drive" under Devices and drives vs Navigation Pane vs duplicate entry vs S: drive

### 1a. The S: drive (drive letter) — `ExplorerIntegrationManager`

**File:** `src/SoraDrive.UI/ExplorerIntegrationManager.cs`

The S: drive is created by **`ApplyVirtualDriveLetter(...)`** (lines 223-254), which calls the Win32 API:

```csharp
[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
private static extern bool DefineDosDeviceW(uint dwFlags, string lpDeviceName, string? lpTargetPath);
```

Call site (line 246):
```csharp
if (!DefineDosDeviceW(0, deviceName, normSyncRoot))
    throw new InvalidOperationException($"Could not assign virtual drive {deviceName} (Win32 error {err}).");
```

- `deviceName` = `"S:"` (normalized by `NormalizeDriveLetter`, lines 272-286, which permits letters `D`-`Z`).
- `lpTargetPath` = the sync root path (e.g. `C:\Users\HP\SoraDrive`).
- Flags `0` = define a new DOS device mapping (a `subst`-style alias).

**Host evidence (diag.txt §3):**
```
subst output: S:\: => C:\Users\HP\SoraDrive
PSDrive S: Root=S:\ Used=316481245184 Free=194071453696 Provider=Microsoft.PowerShell.Core\FileSystem
Disk: C: Type=3 ... Size=510552698880 Free=194070011904
Disk: S: Type=3 ... Size=510552698880 Free=194070011904
```

### Why S: mirrors C: capacity exactly

S: is **not a real volume** and **not a CFAPI sync root**. It is a DOS device alias created by `DefineDosDeviceW` that redirects `S:` to the directory `C:\Users\HP\SoraDrive` on the **same NTFS volume as C:**. Because both drive letters resolve to the same underlying NTFS partition, they report identical size (510,552,698,880 bytes) and identical free space (194,070,011,904 bytes). Writing to `S:\x` writes to `C:\Users\HP\SoraDrive\x`. There is no cloud tiering, no placeholder reparse logic, and no GCS behind `S:` itself.

### 1b. Navigation Pane + "This PC" entry — `ExplorerIntegrationManager.RegisterExplorerIntegration`

**File:** `src/SoraDrive.UI/ExplorerIntegrationManager.cs` (lines 54-107)

Registers per-user (HKCU, no admin required) Registry entries:

| Registry path | Value | Purpose |
|---|---|---|
| `HKCU\Software\Classes\CLSID\{B7A4D810-...}` | Default="Sora Drive" | CLSID registration |
| `...\CLSID\{...}\Instance\InitPropertyBag` | `TargetFolderPath=C:\Users\HP\SoraDrive` | Points to sync root |
| `HKCU\...\Explorer\Desktop\NameSpace\{B7A4D810-...}` | "Sora Drive" | **Left Navigation Pane** |
| `HKCU\...\Explorer\MyComputer\NameSpace\{B7A4D810-...}` | "Sora Drive" | **"This PC" / Devices and drives** |
| `HKCU\...\Explorer\HideDesktopIcons\NewStartPanel` | `{...}=1` | Desktop icon visibility |

**Host evidence (diag.txt §4):**
```
CLSID Hit: ...\{B7A4D810-4D3C-4B8F-9A12-5E2C8A7F1001} Default=Sora Drive IsPinned=1 TargetFolder=C:\Users\HP\SoraDrive
NameSpace Hit: ...\Desktop\NameSpace\{B7A4D810-...} = Sora Drive
NameSpace Hit: ...\MyComputer\NameSpace\{B7A4D810-...} = Sora Drive
```

So **"Sora Drive" appears in BOTH the Navigation Pane and "This PC"** — these are two separate registrations of the same CLSID, not a duplicate of two different providers. This is intentional by design (one CLSID, two namespace keys).

### 1c. CFAPI sync root (cloud placeholder mount) — `SyncRootRegistrar`

**File:** `src/SoraDrive.SyncEngine/SyncRootRegistrar.cs`

Registers `C:\Users\HP\SoraDrive\Google Drive` as a native Windows Cloud Files (CFAPI / `cldflt.sys`) sync root via `CfRegisterSyncRoot`:
- Provider name: `"SoraDrive"`, version `1.0.0`
- ProviderId GUID: `8F2C1B4E-7D3A-4E91-9A2F-5E6C1D4B8A10`
- Hydration: FULL primary + STREAMING_ALLOWED modifier
- Population: PARTIAL (placeholders)

**Host evidence (diag.txt §4):**
```
SyncRootMgr: ...\SyncRootManager\SoraDrive!gdrive-main CLSID={03C98465-F89B-4999-B558-8D3E4EA8EA34}
  Roots=[S-1-5-21-...-1001=C:\Users\HP\SoraDrive\Google Drive]
```

So the **CFAPI cloud mount point is `C:\Users\HP\SoraDrive\Google Drive`** (account id `gdrive-main`), NOT `S:`. The S: drive and the CFAPI sync root are two independent mechanisms layered on the same directory tree.

### 1d. Duplicate-entry concern

`SyncRootRegistrar.UnregisterWinRtEntryIfPresent` (lines 33-48) explicitly removes legacy WinRT `StorageProviderSyncRootManager` entries to **avoid** a duplicate "Sora Drive" sidebar entry alongside `ExplorerIntegrationManager`'s unified entry. No duplicate CLSID was observed in the host diag — only one CLSID `{B7A4D810-...}` and one SyncRootMgr entry `SoraDrive!gdrive-main`.

---

## Phase 2 — Complete flow trace: File Explorer → Windows CFAPI/subst → Sora Drive engine → Cache → GCS (every break pinpointed)

```
File Explorer (user clicks "Sora Drive" in Nav Pane / This PC)
        │
        ▼
Explorer shell resolves CLSID {B7A4D810-...} → TargetFolderPath = C:\Users\HP\SoraDrive
        │  (Registry HKCU, set by ExplorerIntegrationManager.RegisterExplorerIntegration)
        ▼
┌──────────────────────────────────────────────────────────────────────────┐
│  TWO INDEPENDENT LAYERS on C:\Users\HP\SoraDrive:                        │
│                                                                          │
│  LAYER A (drive letter): S:  → DefineDosDeviceW("S:", C:\Users\HP\SoraDrive)│
│          [ExplorerIntegrationManager.ApplyVirtualDriveLetter]             │
│          → plain directory; no cloud logic; mirrors C: capacity           │
│                                                                          │
│  LAYER B (CFAPI cloud root): C:\Users\HP\SoraDrive\Google Drive          │
│          [SyncRootRegistrar.RegisterAsync → CfRegisterSyncRoot]          │
│          → placeholder reparse points; hydration via cldflt.sys          │
└──────────────────────────────────────────────────────────────────────────┘
        │
        ▼  (LAYER B only)
CFAPI filter (cldflt.sys) intercepts file open → CloudFilterSyncProvider.Connect()
        │
        ▼
SoraSyncOrchestrator.MountAccountAsync(account)  [src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs:328]
        │
        ├─► CreateProviderForAccount(account)  [line 767]
        │     switch (account.ProviderId):
        │       "google-drive" → GoogleDriveProvider  (needs ClientId)
        │       "gcs"          → GoogleCloudStorageProvider (needs GcsBucket)  ← DEAD on this host
        │       "dropbox"/"onedrive"/"s3"/"sftp" → respective providers
        │
        ├─► provider.AuthenticateAsync()  [line 331]  ← OAuth / token flow
        │
        ├─► _registrar.RegisterAsync(mountPath, ...)  [line 340]  ← CFAPI register
        │
        ├─► provider.ListFolderAsync("root")  [line 342]  ← CLOUD LISTING (GCS: GET /b/{bucket}/o)
        │
        ├─► PopulatePlaceholders(mountPath, provider, rootItems)  [line 343]
        │     → PlaceholderManager.CreatePlaceholders (0-byte offline placeholders)
        │
        └─► CloudFilterSyncProvider.Connect()  [line 394]  ← CFAPI hydration wiring
```

### Break #1 — Account is `google-drive`, not `gcs` (config level)

**File:** `src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs`, `CreateProviderForAccount` (lines 767-812)

```csharp
"gcs" => !string.IsNullOrWhiteSpace(account.GcsBucket)
    ? new GoogleCloudStorageProvider(...)
    : throw new InvalidOperationException("GCS bucket must be configured."),
```

`config.json` non-secret structure (diag.txt §5):
```
Account: Id= Provider=google-drive Bucket= Project= Region= MountFolder= Enabled= CredPathSet=False ClientIdSet=True CustomEndpoint=
```

- `ProviderId = "google-drive"` → the `"gcs"` branch is **not taken**.
- `GcsBucket` is empty → even if ProviderId were `"gcs"`, it would throw `"GCS bucket must be configured."`
- `CredPathSet = False` → no `GcsCredentialsPath` → no service-account key file configured.
- There is **no `AddGcsAccountAsync` method** anywhere in the orchestrator (only `AddGoogleDriveAccountAsync`, `AddDropboxAccountAsync`, `AddOneDriveAccountAsync`, `AddS3AccountAsync`, `AddSftpAccountAsync`). There is **no UI/code path** that ever sets `ProviderId="gcs"`.

**Conclusion:** `GoogleCloudStorageProvider` is **never instantiated** on this host. All GCS-specific concerns (bucket, project, credentials, signing, listing `GET /b/{bucket}/o`) are unreachable dead code for `Accounts[0]`.

### Break #2 — Startup fatal crash in placeholder enumeration (app.log)

**app.log (2026-12-02 18:29:58):**
```
Fatal OnStartup error: System.IO.IOException: An invalid name request was made.
The name requested cannot be retrieved at this time. :
  'C:\Users\HP\SoraDrive\Google Drive\ayush-agency_edits'
   at SoraDrive.SyncEngine.SoraSyncOrchestrator.RecalculateLocalStats() ...:line 641
   at SoraDrive.SyncEngine.SoraSyncOrchestrator.InitializeAsync() ...:line 93
   at SoraDrive.UI.App.OnStartup(StartupEventArgs e) ...:line 81
```

Note: current source has `RecalculateLocalStats` at line 1398 (the installed build is dated 12/05/2026 and differs from the current source tree — line numbers shifted). The **semantics are unchanged**: during `InitializeAsync` → `RecalculateLocalStats()`, enumerating the mount folder `C:\Users\HP\SoraDrive\Google Drive` hits an offline placeholder (`ayush-agency_edits`) whose reparse data cannot be read → `IOException` "invalid name request" → startup fails.

This is a **real, reproducible break** in Layer B (CFAPI placeholder mount), independent of GCS.

### Break #3 — Other non-fatal errors in app.log (redacted)

| Timestamp | Error | Component | Severity |
|---|---|---|---|
| 2026-12-02 18:29:58 | `IOException` invalid name request on `...\ayush-agency_edits` | `RecalculateLocalStats` / `InitializeAsync` | **FATAL — startup crash** |
| 2026-12-02 21:38:36 | `InvalidWmpVersionException` WMP v10 required (0x88980507) | `VideoBackdropRenderer` | Non-fatal (backdrop) |
| 2026-12-02 21:41:15 | `COMException` 0xC00D36B4 SetCurrentMediaType(RGB32) | `VideoBackdropRenderer.DecodeLoop` | Non-fatal (backdrop) |
| 2026-12-02 23:14:07 | `XamlParseException` TwoWay binding on read-only `ProgressPercent` | UI data binding | Non-fatal (UI) |

None of these are GCS-related. The fatal one is the placeholder-enumeration crash.

---

## Phase 3 — Exact GCS configuration / credential / auth status on this host

All values below are from `config.json` non-secret metadata (diag.txt §5) and source inspection — **no secrets printed**.

| Config field | Value (redacted/non-secret) | Status |
|---|---|---|
| `SyncRootPath` | `C:\Users\HP\SoraDrive` | Set |
| `VirtualDriveLetter` | (empty in diag output; S: exists via DefineDosDevice at runtime) | S: active via subst |
| `UseRustEngine` | (empty) | Not enabled |
| `Accounts[0].ProviderId` | `google-drive` | **NOT gcs** |
| `Accounts[0].Bucket` | (empty) | Empty |
| `Accounts[0].Project` | (empty) | Empty |
| `Accounts[0].Region` | (empty) | Empty |
| `Accounts[0].MountFolder` | (empty) | Empty |
| `Accounts[0].Enabled` | (empty) | Not explicitly set |
| `Accounts[0].CredPathSet` | `False` | **No GCS service-account key file** |
| `Accounts[0].ClientIdSet` | `True` | Google OAuth client ID present (for Google Drive provider) |
| `CustomEndpoint` | (empty) | Empty |

**Auth status:**
- GCS auth paths in `GoogleCloudStorageProvider` (src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs):
  - OAuth bearer from `ITokenStore` (`GetAccessTokenAsync`, lines 141-170) — requires a stored token; not reached because provider isn't created.
  - Service-account JWT from `GcsCredentialsPath` (lines 172-254) — `CredPathSet=False`, so no credentials file path; `GetServiceAccountAccessTokenAsync` would throw `FileNotFoundException` if reached.
- `Accounts[0]` has `ClientIdSet=True` → the `google-drive` branch of `CreateProviderForAccount` passes its ClientId check, so a `GoogleDriveProvider` would be instantiated (GCS is bypassed entirely).
- No GCS access token, no service-account key, no bucket, no project → **GCS is not authenticated and not configured on this host.**

**Top-level config keys (diag.txt §5):**
```
SyncRootPath, MaxCacheBytes, ReadAheadBytes, EncryptionEnabled, IsSyncPaused,
EnableVideoBackdrop, VirtualDriveLetter, UpdateManifestUrl, Accounts
```

---

## Phase 4 — Exact safe remediation plan (awaiting user approval)

**No changes have been made and none will be made without your explicit approval.** This section is a plan only.

### Root cause (single statement)

`Accounts[0]` is configured as `ProviderId=google-drive` (Google Drive consumer API), not `gcs` (Google Cloud Storage). The GCS provider class exists and is fully implemented, but it is never instantiated: there is no `AddGcsAccountAsync` code path, `GcsBucket` is empty, and `CredPathSet=False`. Separately, the CFAPI placeholder mount (`C:\Users\HP\SoraDrive\Google Drive`) crashes at startup during placeholder enumeration (`IOException` on `ayush-agency_edits`).

### Recommended remediation (in order, each gated on your approval)

**Step 1 — Confirm intent.** Verify you want a GCS (Google Cloud Storage) backend rather than Google Drive. If you want Google Drive, the existing `google-drive` account just needs the placeholder-enumeration crash fixed; if you want GCS, proceed to Step 2.

**Step 2 — Add GCS account provisioning (code change, requires build/reinstall).**
- Add `AddGcsAccountAsync(displayName, bucket, prefix, credentialsPath, encryptByDefault, ...)` to `SoraSyncOrchestrator`, creating a `CloudAccountConfig` with `ProviderId="gcs"`, `GcsBucket`, `GcsPrefix`, `GcsCredentialsPath`.
- Save to `config.json` via `_configStore.SaveAsync`, then `MountAccountAsync`.
- **Registry/touch:** None. This is source + config only. Requires rebuilding `SoraDrive.SyncEngine.dll` and reinstalling.

**Step 3 — Provide GCS credentials (config, no registry).**
- Place a service-account JSON key file outside the installer (e.g. `C:\Users\HP\AppData\Local\SoraDrive\gcs-service-account.json`), set `GcsCredentialsPath` in `config.json`, and set `GcsBucket`.
- **Never embed the private key in source or installer.** `CredPathSet` would become `True`.
- **Registry/touch:** Config file only.

**Step 4 — Fix the fatal placeholder-enumeration crash (code change).**
- Harden `RecalculateLocalStats` / placeholder enumeration to tolerate offline reparse points that fail with `ERROR_INVALID_NAME` ("invalid name request") instead of crashing `InitializeAsync`.
- Wrap per-file `fi.Length` access in try/catch (the directory-enumeration catch already exists; the file-length read at line ~1420 needs one).
- **Registry/touch:** Source + rebuild only.

**Step 5 — Verify end-to-end.**
- Launch app → no fatal `IOException` on startup.
- Confirm `Accounts[0].ProviderId == "gcs"`, `GcsBucket` set, `CredPathSet == True`.
- Confirm `GoogleCloudStorageProvider.AuthenticateAsync()` succeeds (GCS `GET /b/{bucket}/o` returns 200).
- Confirm placeholders populate under `C:\Users\HP\SoraDrive\Google Drive` and hydration works via CFAPI.
- Confirm `S:` drive still resolves to `C:\Users\HP\SoraDrive` (unchanged behavior).

### What will NOT be touched (read-only commitment)

- No Windows Registry keys will be added, deleted, or modified.
- No installed DLLs/executables will be overwritten.
- No running app/process will be killed or restarted.
- No secrets (`client_secret`, `private_key`, Bearer tokens) will be printed or logged.
- No user data under `C:\Users\HP\SoraDrive\` or `C:\Users\HP\AppData\Local\SoraDrive\` will be modified.

### Approval requested

Please confirm: (1) whether you want GCS vs Google Drive as the backend, and (2) approval to proceed with the corresponding code/config changes above. I will make zero changes until you explicitly approve.

---
*End of audit. All findings are evidence-backed from sora_host_diag.txt, app.log (redacted), config.json (non-secret keys only), and the read-only C# source tree.*