<div align="center">

# Sora Drive

**Zero-disk-footprint Windows Cloud Filter virtual drive with client-side seekable AES-256-GCM encryption.**

Mount **Google Drive**, **OneDrive**, **Dropbox**, **S3-compatible** (AWS S3, Cloudflare R2, Backblaze B2, MinIO), and **SFTP** servers natively in Windows Explorer as zero-byte on-demand placeholders — with streaming playback, zero-staging encrypted uploads, two-way edit sync, and instant cross-cloud search.

[![Build, Test & Release (Windows)](https://github.com/yk-ayush-07/sora-drive/actions/workflows/ci-release.yml/badge.svg)](https://github.com/yk-ayush-07/sora-drive/actions/workflows/ci-release.yml)
[![Latest Release](https://img.shields.io/github/v/release/yk-ayush-07/sora-drive?display_name=tag&color=3b82f6)](https://github.com/yk-ayush-07/sora-drive/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%2F%2011%20(x64)-0078D6?logo=windows)](https://github.com/yk-ayush-07/sora-drive/releases/latest)
[![.NET 8](https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?logo=dotnet)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![License: MIT](https://img.shields.io/badge/license-MIT-22c55e)](LICENSE)

[Download Latest Release](https://github.com/yk-ayush-07/sora-drive/releases/latest) · [Features](#-what-sora-drive-offers) · [Supported Providers](#-supported-cloud--storage-providers) · [Architecture](#-architecture--security) · [Build from Source](#-build-test--package-windows)

</div>

---

## ✨ What Sora Drive Offers

Sora Drive turns multiple remote clouds into a single unified **Windows Cloud Files (`cldflt.sys`)** drive without wasting local SSD space or trusting cloud providers with plaintext data.

| Capability | What It Does |
| :--- | :--- |
| **Native Windows Explorer Integration** | Zero-byte on-demand placeholders (`CF_HYDRATION_POLICY_FULL`) in File Explorer, pinned once in the Navigation Pane & **This PC**, with a per-user **Send to Sora Drive** context menu and optional custom **Drive Letter** (`DefineDosDeviceW`, e.g. `S:\`). No Developer Mode, admin rights, or MSIX required. |
| **Byte-Range Media Streaming** | Scrub 4K videos, read archives, and open large documents directly from the cloud using HTTP `Range` requests / SFTP `Seek` + 4 MiB aligned read-ahead chunks and live Windows Explorer progress reporting. |
| **Zero-Staging Encrypted Uploads** | `SeekableEncryptingStream` encrypts 4 MiB chunks on the fly directly into cloud upload streams — zero `%TEMP%` bloat — and auto-dehydrates completed files back to `0 B` on disk. |
| **Restart-Resumable Uploads** | Interrupted uploads (Google Drive & OneDrive) resume seamlessly across app restarts using deterministic `HMAC-SHA256` chunk nonces and source `SHA-256` verification. |
| **Two-Way Sync & Delta Move Tracking** | Locally saved edits re-upload automatically (including atomic editor save-and-rename writes) and re-dehydrate; remote renames, folder moves, and deletions clean up stale placeholders automatically while preserving conflict copies. |
| **End-to-End Zero-Knowledge Encryption** | `SORAENC1` seekable chunked AES-256-GCM encryption with Argon2id key wrapping, Windows DPAPI session unlock, a 24-word BIP39 recovery phrase, optional filename encryption, and opt-in folder name encryption. |
| **Resilient Multi-Account OAuth** | Per-account single-flight token refresh prevents concurrent refresh races; revoked/expired `invalid_grant` sessions enter a **Re-sign in needed** state with a one-click **Re-Sign In** pill rather than failing silently. |
| **Unified `Ctrl+Alt+F` Quick Search Palette** | Global hotkey palette across all connected accounts showing file sizes, encryption lock badges, and cloud provider pills, with `↑`/`↓` keyboard navigation and `Enter` to reveal/open in Explorer. |
| **Liquid-Glass WPF UI & Tray Experience** | Hardware-accelerated dark glass interface with native Media Foundation video backdrop, System Tray quick controls, drag-and-drop Quick Drop target, and configurable LRU local disk cache (`512 MB` – `10 GB`, default `2 GB`). |

---

## ☁️ Supported Cloud & Storage Providers

| Provider | Auth / Protocol | Byte-Range Streaming | Resumable Uploads | Live Quota & Delta Sync |
| :--- | :--- | :---: | :---: | :---: |
| **Google Drive** | OAuth 2.0 PKCE Loopback | ✅ HTTP `Range` | ✅ Session `308` Resume | ✅ `about` + `changes` |
| **Microsoft OneDrive** | OAuth 2.0 PKCE Loopback | ✅ HTTP `Range` | ✅ `nextExpectedRanges` | ✅ `drive` + `delta` |
| **Dropbox** | OAuth 2.0 PKCE Loopback | ✅ HTTP `Range` | ✅ Upload Session | ✅ `get_space_usage` + `continue` |
| **S3-Compatible** *(AWS S3, Cloudflare R2, Backblaze B2, MinIO)* | AWS SigV4 (`HMAC-SHA256`) | ✅ HTTP `Range` | ✅ Multipart Upload | ✅ Bucket Listing |
| **SFTP / SSH Servers** | SSH.NET (Password / Key) | ✅ Remote `Seek` | ✅ Truncated Stream Write | ✅ Directory Sync |

---

## 🔐 Architecture & Security

### How Data Flows

```mermaid
flowchart LR
    Explorer["Windows Explorer\n(0 B Placeholders + This PC / S:)"] <-->|CFAPI Callbacks & Progress| SyncEngine["SoraDrive.SyncEngine\n(Sync Orchestrator + Upload Queue)"]
    SyncEngine <-->|4 MiB Aligned Chunks| Cache["SoraDrive.Cache\n(Thread-Safe LRU Disk Cache)"]
    SyncEngine <-->|SORAENC1 AES-256-GCM\nDeterministic & Seekable| Crypto["SoraDrive.Crypto\n(Argon2id + DPAPI + BIP39)"]
    Crypto <-->|OAuth PKCE / SigV4 / SFTP| Cloud["Cloud Providers\n(GDrive · OneDrive · Dropbox · S3 · SFTP)"]
```

### Encryption Specification (`SORAENC1`)

- **Cipher**: Seekable chunked **AES-256-GCM** (`4 MiB` plaintext chunks) enabling random-access reads and byte-range video scrubbing without downloading whole files.
- **Key Management**: Master key protected via **Argon2id** passphrase derivation, **Windows DPAPI** local session caching, atomic keystore persistence (`keystore.json`), and **24-word BIP39** recovery phrases.
- **Zero-Knowledge Filenames**: Optional file encryption and opt-in **EncryptFolderNames** encrypt metadata before anything leaves your PC.

### Solution Layout

| Project | Responsibility |
| :--- | :--- |
| [`SoraDrive.Core`](src/SoraDrive.Core) | Shared models, configuration store, provider interfaces, `CloudReauthRequiredException` |
| [`SoraDrive.Crypto`](src/SoraDrive.Crypto) | `SORAENC1` seekable AES-256-GCM streams, Argon2id/DPAPI `KeyManager`, BIP39 recovery |
| [`SoraDrive.Cache`](src/SoraDrive.Cache) | Thread-safe LRU read cache with configurable disk ceiling |
| [`SoraDrive.CloudProviders`](src/SoraDrive.CloudProviders) | Google Drive, OneDrive, Dropbox, S3/R2 SigV4, SFTP, and single-flight OAuth loopback |
| [`SoraDrive.SyncEngine`](src/SoraDrive.SyncEngine) | Native `cldflt.sys` (`CsWin32`) filter callbacks, placeholder hydration/dehydration, upload queue |
| [`SoraDrive.UI`](src/SoraDrive.UI) | Liquid-glass WPF desktop + tray app, Quick Drop, `Ctrl+Alt+F` palette, Explorer & virtual drive integration |
| [`SoraDrive.Service`](src/SoraDrive.Service) | Optional headless Windows service host with tray mutex awareness |
| [`tests/`](tests) | Unit & Windows Cloud Filter integration tests (`69` tests across Cache, CloudProviders, Crypto, SyncEngine) |

---

## 🚀 Quick Start (Users)

### Option 1 — Windows Installer (Recommended)
1. Download **`SoraDriveSetup-1.0.0.exe`** (or **`SoraDrive-win-x64.zip`** portable build) from [**Releases**](https://github.com/yk-ayush-07/sora-drive/releases/latest).
2. Run the per-user installer — installs cleanly into `%LOCALAPPDATA%\Programs\Sora Drive` with **no Administrator elevation**, **no Developer Mode**, and **no MSIX packages**.
3. Unlock/create your encryption Vault passphrase, save your 24-word recovery phrase, and connect your cloud account(s).
4. Press **`Ctrl+Alt+F`** anywhere in Windows to open Quick Search, or browse **Sora Drive** directly in File Explorer / **This PC**.

### System Requirements
- **OS**: Windows 10 (1809+) or Windows 11 (`x64`) with built-in Cloud Files filter (`cldflt.sys`)
- **Installer**: Zero extra runtime dependencies required (self-contained `.NET 8` release build)

---

## 🔑 Personal / Open-Source OAuth Setup

Bring your own OAuth client IDs (or paste them under **Custom OAuth App** in Settings):

1. **Google Drive**: Create a Desktop OAuth Client in [Google Cloud Console](https://console.cloud.google.com/) (Testing mode + add your email under Test users).
   - *Note*: Refresh tokens in Google **Testing** mode expire after 7 days. Publish your consent screen to **In production** (and complete OAuth verification if distributing publicly) for long-lived tokens.
2. **Dropbox**: Create a Scoped App in the [Dropbox App Console](https://www.dropbox.com/developers/apps) with `http://127.0.0.1` redirect URI and scopes `files.content.read`, `files.content.write`, `files.metadata.read`, `sharing.write`.
3. **OneDrive**: Register a Desktop/Mobile public client app in Microsoft Entra ID (`http://127.0.0.1` redirect, `Files.ReadWrite offline_access User.Read`).
4. **S3 / Cloudflare R2 / Backblaze B2 / SFTP**: Connect directly using endpoint, bucket, and access keys or SSH credentials.
5. *(Optional)* Copy [`oauth-defaults.example.json`](oauth-defaults.example.json) to `%LOCALAPPDATA%\SoraDrive\oauth-defaults.json` to pre-populate one-click sign-in buttons (never commit real secrets).

---

## 🛠️ Build, Test & Package (Developers)

**Prerequisites**: Windows 10/11 (`x64`), [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), and [Inno Setup 6](https://jrsoftware.org/isinfo.php) (for building the `.exe` installer).

```powershell
$env:PATH = "$env:LocalAppData\Microsoft\dotnet;$env:PATH"

# Restore, build, and run all unit + Cloud Filter integration tests
dotnet build SoraDrive.sln
dotnet test SoraDrive.sln --no-build --verbosity normal

# Run only non-CFAPI unit tests (matches GitHub Actions CI runner)
dotnet test SoraDrive.sln --configuration Release --filter "Category!=CloudFilter"

# Package self-contained portable ZIP + Inno Setup 6 Windows installer into dist/
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\Build-Release.ps1"
```

---

## 🤝 Contributing

Contributions, bug reports, and feature PRs are welcome! Please read [GEMINI.md](GEMINI.md) for Windows shell & `cldflt.sys` invariants before modifying `SyncEngine` or `ExplorerIntegrationManager`, and make sure `dotnet test SoraDrive.sln` passes before opening a PR.

---

## 📄 License

Licensed under the **MIT License** — see [LICENSE](LICENSE).

---

## 🙏 Contributors & Acknowledgments

Built with contributions and engineering assistance from:
- **Antigravity**
- **Gemini** (`@google` / `gemini-code-assist@google.com`)
- **Claude** (`@anthropic` / `noreply@anthropic.com`)
