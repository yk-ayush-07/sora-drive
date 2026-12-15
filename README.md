<div align="center">

# Sora Drive

**Hybrid Cloud-SSD virtual drive for Windows 10/11 with local NVMe caching, Google Cloud Storage & multi-cloud sync, optional Rust storage engine, and client-side AES-256-GCM encryption.**

Mount **Google Cloud Storage (GCS)**, **Google Drive**, **OneDrive**, **Dropbox**, **S3-compatible** (AWS S3, Cloudflare R2, Backblaze B2, MinIO), and **SFTP** servers natively in Windows File Explorer as zero-byte on-demand placeholders backed by a tiered local SSD cache.

[![Build, Test & Release (Windows)](https://github.com/yk-ayush-07/sora-drive/actions/workflows/ci-release.yml/badge.svg)](https://github.com/yk-ayush-07/sora-drive/actions/workflows/ci-release.yml)
[![Latest Release](https://img.shields.io/github/v/release/yk-ayush-07/sora-drive?display_name=tag&color=3b82f6)](https://github.com/yk-ayush-07/sora-drive/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%2F%2011%20(x64)-0078D6?logo=windows)](https://github.com/yk-ayush-07/sora-drive/releases/latest)
[![.NET 8](https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?logo=dotnet)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![Rust](https://img.shields.io/badge/Rust-sora--engine-orange?logo=rust)](rust/sora-engine)
[![License: MIT](https://img.shields.io/badge/license-MIT-22c55e)](LICENSE)

[Download Latest Release](https://github.com/yk-ayush-07/sora-drive/releases/latest) · [Architecture](docs/architecture.md) · [Installation](docs/installation.md) · [Testing & Benchmarks](docs/testing.md) · [Changelog](CHANGELOG.md)

</div>

---

## 1. Project Introduction

Sora Drive transforms remote object and file storage into a unified, mounted Windows folder (`Sora Drive`) integrated with the Windows Cloud Files Mini-Filter (`cldflt.sys`). Instead of downloading entire cloud libraries upfront or paying cloud round-trip latency on every read, Sora Drive combines zero-byte on-demand placeholders with a tiered local NVMe/SSD cache, adaptive chunking, and optional client-side encryption.

## 2. Product Overview

- **Mounted Cloud-SSD Folder**: Appears natively in Windows File Explorer (`HKCU` namespace registration, single sidebar entry `"Sora Drive"`, optional custom drive letter via `DefineDosDeviceW`).
- **Multi-Cloud & Object Storage**: Native **Google Cloud Storage** (JSON API v1), **Google Drive**, **OneDrive**, **Dropbox**, **S3-compatible**, and **SFTP** providers.
- **Hybrid .NET 8 + Rust Architecture**: WPF desktop shell and Cloud Filter orchestrator paired with an optional native Rust sidecar (`sora-engine.exe`) over authenticated named-pipe IPC.
- **Six Workload Profiles**: `Balanced`, `Performance`, `Gaming`, `Creator`, `Developer`, and `Offline` tuned via `StorageIntelligenceEngine`.
- **Gaming Mode**: Pinnable game folders, launch-readiness checks, asset hydration progress, and passive process-name detection.
- **Zero-Knowledge Encryption**: `SORAENC1` seekable AES-256-GCM encryption (`4 MiB` chunks) with Argon2id, Windows DPAPI, and 24-word BIP39 recovery phrases.

## 3. Hybrid Architecture

```mermaid
flowchart LR
    Explorer["Windows File Explorer\n(0 B Placeholders + Optional Drive Letter)"] <-->|CFAPI Callbacks| SyncEngine["SoraDrive.SyncEngine\n(Orchestrator, WAL, Gaming Mode)"]
    SyncEngine <-->|Named Pipe IPC (Optional)| RustEngine["rust/sora-engine.exe\n(Native Rust Storage Sidecar)"]
    SyncEngine <-->|L1 RAM + L2 CAS Blocks| Cache["SoraDrive.Cache\n(HybridCacheManager)"]
    SyncEngine <-->|SORAENC1 / SENC AES-256-GCM| Crypto["SoraDrive.Crypto\n(Argon2id + DPAPI + BIP39)"]
    Crypto <-->|TLS / OAuth / SigV4 / JWT| Cloud["Cloud Backends\n(GCS · Drive · OneDrive · Dropbox · S3 · SFTP)"]
```

For module-level details, see [docs/architecture.md](docs/architecture.md).

## 4. Rust Storage Engine (`rust/sora-engine`)

The optional `sora-engine` sidecar (`rust/sora-engine`) is built in Rust (edition 2021) with Tokio, `windows` / `windows-sys`, `aes-gcm`, `reqwest` (`rustls-tls`), and `google-cloud-auth`:

| Module | Responsibility |
| :--- | :--- |
| `cache` | L1 in-memory + L2 content-addressed block store (`CAS`), pin/dirty/lease eviction |
| `chunk_manager` | Adaptive chunk planning (`64 KiB`, `512 KiB`, `4 MiB`) and manifest tracking |
| `cloud_storage` | GCS JSON API v1 client, `ifGenerationMatch` preconditions, `308` resumable resume, MD5/CRC32C |
| `filesystem` | Windows Cloud Filter (`cldflt.sys`) sync root and placeholder operations |
| `gaming` | Game folder pinning, hydration, readiness verification, process detection |
| `integrity` | `SENC` AES-256-GCM block encryption/verification, SHA-256, DPAPI, secure delete |
| `io_engine` | Bounded-concurrency async I/O primitives |
| `ipc` | Local named-pipe JSON server (`ping`, `snapshot`, `profile`, `shutdown`) |
| `journal` | Crash-safe write-ahead log (`WriteAheadJournal`) with torn-tail truncation |
| `prefetch` | Sequential/strided access detection and bounded lookahead prefetching |
| `scheduler` | Six workload profiles and file temperature/extension classification |
| `synchronization` | Coalesced sync queue, WriteBack/WriteThrough paths, HTTP `412` conflict preservation |
| `telemetry` | Lock-free counters and bounded ring-buffer P50/P95/P99 latency snapshots |

In Release benchmarks (`docs/RUST_BENCHMARK_REPORT.md`), `sora-engine.exe` measured `2,558,464 bytes` (`2.44 MiB`), `2464.46 MiB/s` L1 sequential read (64 MiB), `1.411 ms` sum-of-ops for 1000× 4 KiB L1 warm random reads (`87.577 ms` L2 NVMe cold-L1), `41.589 ms` WAL crash recovery for 100 dirty blocks, and `10.302%` normalized CPU with `144.543 MB` peak working set.

## 5. Local SSD Caching

Both the .NET cache (`SoraDrive.Cache`) and Rust cache implement a two-tier hybrid cache:

- **L1 Memory Cache**: Fast in-RAM block cache for hot reads (`11.643 ms` for 1000× 4 KiB reads in .NET `docs/BENCHMARK_REPORT.md`; `1.411 ms` in Rust).
- **L2 Content-Addressed Disk Store (`CAS`)**: Deduplicated local NVMe/SSD blocks with SHA-256 addressing, optional `SENC` AES-256-GCM encryption at rest, and a `2 GiB` free-disk safety floor.
- **Adaptive Chunking**: Automatically selects `64 KiB`, `512 KiB`, or `4 MiB` chunk tiers based on file size and workload profile.
- **Write Modes**: Supports **WriteThrough** (upload and ack before returning) and **WriteBack** (durable WAL append + background flush).

## 6. Google Cloud Storage Integration

`GoogleCloudStorageProvider` (`src/SoraDrive.CloudProviders/Gcs`) and Rust `cloud_storage` speak the **GCS JSON API v1** and resumable upload protocol directly over HTTPS:

- **Optimistic Concurrency**: Tracks GCS `generation`, `metageneration`, and `ETag` on `CloudItem`; uses `ifGenerationMatch=0` for create-only uploads and `ifGenerationMatch=<gen>` for updates/deletes, mapping HTTP `412` to `CloudPreconditionFailedException`.
- **Resumable Uploads**: Queries `308 Resume Incomplete` byte offsets to resume interrupted uploads cleanly.
- **Authentication**: Uses an external Google Cloud service-account JSON path (for JWT token exchange) or OAuth bearer tokens stored via DPAPI — never embedded in the repository or binaries.
- **Additional Providers**: Also supports Google Drive, Microsoft OneDrive, Dropbox, S3-compatible stores, and SFTP.

## 7. Filesystem Implementation

Sora Drive uses the Windows **Cloud Files API (`cldflt.sys`)**:

- Sync roots are registered idempotently via `CfRegisterSyncRoot` with `CF_HYDRATION_POLICY_FULL` + `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` (no MSIX, Sparse Package, or Developer Mode required).
- Cloud files appear as **0-byte placeholders** (`FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS` / `ReparsePoint`) until opened or pinned.
- Single Explorer Navigation Pane entry (`"Sora Drive"`, `CLSID {B7A4D810-4D3C-4B8F-9A12-5E2C8A7F1001}`) managed exclusively by `ExplorerIntegrationManager`.

## 8. Gaming Mode

`GamingModeManager` optimizes local SSD hydration for game directories:

- **Pin & Hydrate**: Pin a game folder to keep assets hydrated and protected from LRU cache eviction.
- **Readiness Verification**: `VerifyGameReadinessAsync` checks disk space preflight and reports hydrated, unhydrated, missing, or corrupt files before launch.
- **Passive Process Detection**: Automatically activates the `Gaming` workload profile (pauses background sync, prioritizes foreground reads, switches to `WriteThrough`) when configured game executables are running.

## 9. Installation Instructions

1. Download **`SoraDriveSetup-2.1.0.exe`** (per-user Inno Setup 6 installer) or **`SoraDrive-win-x64.zip`** (portable) from [GitHub Releases](https://github.com/yk-ayush-07/sora-drive/releases/latest).
2. Run `SoraDriveSetup-2.1.0.exe` — installs to `%LOCALAPPDATA%\Programs\Sora Drive` without Administrator elevation or Developer Mode.
3. Configure your Vault passphrase, save your 24-word recovery phrase, and connect your GCS bucket or cloud provider.

See [docs/installation.md](docs/installation.md) for detailed setup, `config.example.json` options, and upgrade notes.

## 10. Development Setup

- **OS**: Windows 10 (1809+) or Windows 11 (`x64`) with `cldflt.sys`
- **.NET SDK**: [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (`8.0.x`)
- **Rust Toolchain**: [rustup](https://rustup.rs/) stable (`rustc`, `cargo`, `rustfmt`, `clippy`)
- **Installer (optional)**: [Inno Setup 6](https://jrsoftware.org/isinfo.php)

```powershell
$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:LocalAppData\Microsoft\dotnet;$env:PATH"
```

## 11. Build Instructions

```powershell
# Build .NET solution (Release)
dotnet build SoraDrive.sln --configuration Release

# Build Rust storage engine (Release)
cargo build --manifest-path rust/Cargo.toml --release

# Package portable ZIP + Inno Setup 6 installer into dist/
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\Build-Release.ps1"
```

## 12. Testing Instructions

```powershell
# Run Rust unit + E2E filesystem + E2E GCS/cache/recovery tests
cargo test --manifest-path rust/Cargo.toml --all

# Run .NET non-CFAPI unit tests (matches GitHub Actions CI)
dotnet test SoraDrive.sln --configuration Release --filter "Category!=CloudFilter"

# Run full .NET test suite including live Windows Cloud Filter tests
dotnet test SoraDrive.sln --configuration Release
```

See [docs/testing.md](docs/testing.md) for test categories, benchmark harnesses, and measured results.

## 13. Security Architecture

- **Client-Side Encryption**: `SORAENC1` seekable AES-256-GCM (`4 MiB` chunks), Argon2id key derivation, 24-word BIP39 recovery phrase, and optional filename/folder encryption.
- **Credential Storage**: OAuth tokens and client secrets protected via Windows **DPAPI** (`CurrentUser`); GCS service-account JSON files remain external.
- **Transport & Updates**: HTTPS enforced across cloud transports and `UpdateChecker`, which requires a matching **SHA-256** checksum before launching any installer.
- **IPC & Logging**: `SingleInstancePipe` and `sora-engine` named pipes enforce current-user SID ACLs; `LogRedaction` strips tokens and secrets from rotated `app.log` files.

See [SECURITY.md](SECURITY.md) for vulnerability reporting.

## 14. Known Limitations

- **Cold Reads Pay Cloud Latency**: Unhydrated 0-byte placeholders require fetching and decrypting from the cloud on first read; warm/hydrated reads run at local SSD/RAM speed.
- **GCS Live Bucket Verification**: Automated GCS tests run against local mock HTTP handlers (`FakeCloud` / `MockHttpMessageHandler`); live GCS bucket credentials are not embedded in the repo or CI.
- **CI Excludes Live CFAPI Tests**: GitHub-hosted `windows-latest` CI runs `--filter "Category!=CloudFilter"`; full `cldflt.sys` integration tests are executed locally on Windows 10/11.
- **Unsigned Open-Source Installers**: Release artifacts built without a code-signing certificate are unsigned (`NotSigned`); verify downloads using `SHA256SUMS.txt`.
- **Gaming Mode `OfflineOnly`**: Activating Gaming Mode pauses background sync and prioritizes foreground reads, but leaves `OfflineOnly=false` by design.

## 15. Roadmap

- Interactive in-app UI controls for toggling `UseRustEngine` and viewing live Rust sidecar telemetry.
- Code-signed Windows installer releases via Authenticode CI secrets.
- Expanded live-bucket GCS integration test suite for self-hosted Windows runners.
- Pinned `Microsoft.Windows.CsWin32` package version for bit-for-bit reproducible builds.

## 16. UI Overview

The WPF desktop application (`SoraDrive.UI`) provides:
- **Account & Mount Management**: Connect GCS, Google Drive, OneDrive, Dropbox, S3, and SFTP accounts with single-click Explorer mounting.
- **Performance Dashboard** (`PerformanceDashboardViewModel`): Live cache hit ratio, P50/P95/P99 latency, workload profile selector, and CSV/JSON snapshot export.
- **Quick Search (`Ctrl+Alt+F`) & System Tray**: Instant cross-cloud search palette, Quick Drop upload target, and Gaming Mode status controls.

---

## License

Licensed under the [MIT License](LICENSE).
