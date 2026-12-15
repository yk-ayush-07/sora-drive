# Sora Drive — Installation & User Manual (v1.0.0)

Sora Drive mounts Google Drive, OneDrive, Dropbox, S3-compatible storage, Google Cloud Storage (GCS), and SFTP servers in Windows Explorer as zero-byte Cloud Files (`cldflt.sys`) placeholders, with client-side seekable AES-256-GCM encryption, a hybrid SSD cache, and optional Gaming Mode. It is a normal **per-user** desktop installation (`HKCU` + Inno Setup 6) — no MSIX/Sparse Packages, no Developer Mode, and no administrator rights are required.

## 1. System requirements

- **OS:** Windows 10 (1809+) or Windows 11, `x64`, with the built-in Cloud Files filter (`cldflt.sys`).
- **Runtime:** The release build produced by `scripts/Build-Release.ps1` installs as a framework-dependent publish (`--self-contained:$false` by default); if launching the portable build without the installer reports a missing .NET runtime, install the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0). The installer itself requires no elevation (`PrivilegesRequired=lowest`, `installer/SoraDrive.iss`).
- **Disk:** Local SSD space is used only by the configurable cache (default ceiling 2 GiB, `MaxCacheBytes`; minimum free-space floor 2 GiB, `MinFreeDiskSpaceBytes`). Cloud files themselves occupy 0 bytes as placeholders until hydrated/pinned.
- **Network (per provider):** HTTPS to the provider APIs/endpoints below; GCS/S3 endpoints are configurable in the account settings.

## 2. Clean install

1. Download `dist\SoraDriveSetup-1.0.0.exe` (or the portable `dist\SoraDrive-win-x64.zip`) from the release assets and verify its SHA-256 if you downloaded it outside the in-app updater (the in-app updater now refuses any installer without a manifest SHA-256 and verifies it before launch; see `docs/SECURITY_AUDIT_REPORT.md`).
2. **Installer (recommended):** run `SoraDriveSetup-1.0.0.exe`. It installs per-user into `%LOCALAPPDATA%\Programs\Sora Drive`. Optional tasks: Desktop shortcut (`desktopicon`), Start-minimized-on-login (`startupicon`, writes `HKCU\...\Run\SoraDrive` with `--minimized`), and Explorer integration (`explorer`, registers the single **Sora Drive** Navigation Pane entry `{B7A4D810-4D3C-4B8F-9A12-5E2C8A7F1001}` and the *Send to Sora Drive* menu, then runs `--register-explorer`).
3. **Portable:** extract `SoraDrive-win-x64.zip` anywhere and run `SoraDrive.UI.exe`. Run once with Explorer integration enabled from Settings to register the sidebar entry.
4. Launch Sora Drive, create/unlock your encryption **Vault** passphrase, and save your **24-word BIP39 recovery phrase** offline — it is the only way to recover the vault on a new machine. Connect at least one cloud account (Settings → Accounts).
5. Browse **Sora Drive** in File Explorer (Navigation Pane / This PC / optional virtual drive letter) or press **`Ctrl+Alt+F`** anywhere for Quick Search.

Silent deployment (where policy allows):

```powershell
Start-Process dist\SoraDriveSetup-1.0.0.exe -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/TASKS="desktopicon,startupicon,explorer"' -Wait
```

> Production note (2026-12-14 QA build): interactive clean/upgrade installs were **not executed** in the QA environment — packaging was verified, installation was not (see `docs/FINAL_ACCEPTANCE_REPORT.md`, Release). Test the installer on a clean VM before fleet rollout.

## 3. Upgrade & uninstall

- **In-app:** when a release manifest (HTTPS `UpdateManifestUrl`) advertises a newer version with a SHA-256, Sora Drive downloads the installer to a random temp file, verifies SHA-256, and launches it `/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS`. The app config, DPAPI tokens, and cache key live under `%LOCALAPPDATA%\SoraDrive\` and are not removed by the installer, so upgrades preserve accounts and vault state.
- **Manual:** run the newer `SoraDriveSetup-<version>.exe` over the existing install (same `AppId`); Inno Setup upgrades in place. Stop `SoraDrive.UI` first if it is running.
- **Uninstall:** use Settings → Apps or the uninstaller in `%LOCALAPPDATA%\Programs\Sora Drive`. Uninstall runs `--unregister-explorer`, removes the startup `Run` value, and deletes `%LOCALAPPDATA%\SoraDrive\uploads.json`; your `config.json`, tokens, and cache key are intentionally left in `%LOCALAPPDATA%\SoraDrive\` for a clean reinstall — delete that folder manually for a full wipe (you will lose vault recovery unless you kept the BIP39 phrase).

## 4. Provider setup

Copy `config.example.json` / `oauth-defaults.example.json` as templates — never commit real secrets. Real overrides live in `%LOCALAPPDATA%\SoraDrive\oauth-defaults.json` (gitignored) and `config.json` (OAuth `ClientSecret` values are DPAPI-protected by `ConfigStore`; S3/SFTP secrets are stored as DPAPI tokens).

### 4.1 Google Cloud Storage (GCS)

Example account from `config.example.json`:

```json
{
  "AccountId": "example-gcs",
  "ProviderId": "gcs",
  "DisplayName": "Example Google Cloud Storage",
  "GcsBucket": "YOUR_GCS_BUCKET",
  "GcsPrefix": "sora-drive/",
  "GcsCredentialsPath": "C:\\Users\\YOUR_USERNAME\\.config\\gcloud\\application_default_credentials.json",
  "SyncRootSubfolder": "GCS"
}
```

- The native provider (`GoogleCloudStorageProvider`, JSON API v1) supports generation-pinned reads (`generation=`), create-only uploads (`ifGenerationMatch=0`), generation-checked updates/deletes with HTTP 412 → `CloudPreconditionFailedException`, and resumable uploads (308 status queries). Auth is either an OAuth2 bearer token from the token store **or** a service-account JSON key at `GcsCredentialsPath` exchanged via signed JWT bearer grant — the key file is loaded from that external path only, never embedded.
- **Least privilege:** grant the service account **`roles/storage.objectUser` scoped to that bucket only** (bucket-level IAM), store the key outside the repo, and rotate it. See `docs/SECURITY_AUDIT_REPORT.md` §4.
- No live GCS bucket was exercised in the 2026-12-14 QA environment (no credentials, no `gcloud`); fake-handler tests verify request shapes and 412 mapping. Provision a test bucket before production GCS use.

### 4.2 S3-compatible (AWS S3, R2, B2, MinIO)

Set `S3Endpoint`, `S3Bucket`, `S3Region` (`auto` for R2/B2-style), and `S3AccessKeyId` in the account; enter the secret access key in the masked `S3SecretKeyBox` field — it is stored as a DPAPI token, not in `config.json`.

### 4.3 Google Drive / OneDrive / Dropbox (OAuth PKCE)

Bring your own OAuth clients under **Custom OAuth App** in Settings, or pre-populate `%LOCALAPPDATA%\SoraDrive\oauth-defaults.json` from `oauth-defaults.example.json` (`googleClientId`, `dropboxAppKey`, `onedriveClientId`, …). Use `http://127.0.0.1` loopback redirect URIs. Google Drive tokens issued in **Testing** mode expire after 7 days — publish the consent screen for long-lived refresh tokens. Client-secret fields are masked (`PasswordBox`); refresh tokens are DPAPI-protected. Expired/revoked sessions surface as **Re-sign in needed** instead of failing silently.

### 4.4 SFTP

Set `SftpHost`, `SftpPort`, `SftpRemoteBasePath`, and either a password (masked field, DPAPI-stored) or `SftpPrivateKeyPath`.

## 5. Workload Profiles (all 6)

Select under Performance/Profile settings (`WorkloadProfile` in `config.json`; tuning in `StorageIntelligenceEngine.GetTuningForProfile`):

| Profile | Chunk tier | Prefetch | Concurrency (↓/↑) | Write mode | Background sync | Pinned protection | OfflineOnly |
|---|---|---|---|---|---|---|---|
| Balanced | default tiers | 4 | 4 / 4 | WriteBack | running | yes | false |
| Performance | 4 MiB | 8 | 6 / 6 | WriteBack | running, foreground reads prioritized | yes | false |
| Gaming | 4 MiB | 8 | 4 / 2 | WriteThrough | **paused** | yes | false |
| Creator | 4 MiB | 6 | 4 / 4 | WriteBack | running | yes | false |
| Developer | 64 KiB | 2 | 2 / 2 | WriteBack | running | no | false |
| Offline | default tiers | 0 | 0 / 0 | WriteBack | **paused** | yes | **true** |

Chunk tiers are configurable (`ChunkSizeTierSmallBytes` 64 KiB / `Medium` 512 KiB / `Large` 4 MiB in `config.example.json`).

## 6. Gaming Mode & Launch Readiness

1. **Pin a game folder** (Gaming settings or `PinnedGames` in `config.json`): folder path, game name, enabled flag. Pinning registers the folder/game process name and persists to config; pinning alone does not activate Gaming Mode.
2. **Verify Launch Readiness:** *Verify Game Readiness* walks populated folders only (never descending into unpopulated offline placeholder directories) and reports total/hydrated/missing/corrupt files. `IsReady` is true only when every file is locally hydrated — an unhydrated (cloud-only) placeholder counts as **missing**, a zero-byte regular file as **corrupt**. The free-disk check (volume free space vs. required bytes + `MinFreeDiskSpaceBytes`) is a precondition for hydration, not part of `IsReady`.
3. **Hydrate:** *Hydrate Game* downloads missing assets and reports progress per file. Unhydrated remote files need hydration before they can deliver NVMe-local speeds — a cloud-only placeholder is never as fast as a local file.
4. **Auto-activation:** with auto game detection enabled, the passive watcher (process-name enumeration only — no memory inspection) activates the **Gaming** profile when a pinned game's process starts (pauses background sync, prioritizes foreground reads, protects pinned blocks from eviction, WriteThrough) and restores your previous profile + background sync on exit. Note: Gaming Mode sets `OfflineOnly=false` by design — activation pauses background sync but does not enter offline mode.

## 7. Performance Dashboard

Open the Performance Dashboard to see the live `PerformanceSnapshot`: cache read/write and cloud up/download rates, cache hit ratio, cache used/capacity, available local disk, cached-file and pinned-folder counts, active transfers, pending sync ops and write-back bytes, network latency, read/write latency P50/P95/P99, active workload profile + detected workload type, background-sync status, and Gaming Mode state/active game process. Use **Export CSV/JSON** (`PerformanceDashboardViewModel.ExportMetricsCsv/Json`) to capture a snapshot for support/bug reports — values are genuine runtime counters, never fabricated.

Benchmarks for this release are in `docs/BENCHMARK_REPORT.md` (regenerated 2026-12-14, including Physical Local SSD baselines on `%TEMP%`).

## 8. Troubleshooting quick reference

- **Sidebar entry missing/duplicated:** Sora Drive manages exactly one entry (`{B7A4D810-4D3C-4B8F-9A12-5E2C8A7F1001}`, "Sora Drive") via `ExplorerIntegrationManager`; run `--register-explorer` once. Do not register a WinRT sync-root entry manually (see `GEMINI.md`).
- **App won't start after a crash:** ensure no stale `SoraDrive.UI` process holds `Local\SoraDrive_UnifiedTrayApp_Mutex` (`Get-Process SoraDrive.UI` should be empty before relaunch from a shortcut in QA).
- **Re-sign in needed:** refresh token revoked/expired — use the Re-Sign In pill for that account.
- **Game not ready:** run readiness verification; hydrate missing placeholders; confirm free disk ≥ required + 2 GiB floor.
- **Logs:** `%LOCALAPPDATA%\SoraDrive\app.log` (5 MiB rotating, credential-redacted).
