# Changelog

All notable changes to Sora Drive are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [2.1.0] - 2026-12-15

### Added
- **Rust Storage Engine (`rust/sora-engine`)**: Native Windows storage sidecar (`sora-engine.exe`) communicating over authenticated local named-pipe IPC (`RustEngineIpcClient` / `RustEngineProcessManager`), with modules for CAS caching, adaptive chunking, GCS JSON API v1, Cloud Filter filesystem operations, gaming mode, `SENC` AES-256-GCM integrity, crash-safe write-ahead journaling, sequential prefetching, workload scheduling, and telemetry.
- **Native Google Cloud Storage Provider (`SoraDrive.CloudProviders.Gcs`)**: Full GCS JSON API v1 support with bucket/prefix listing, generation + metageneration + ETag tracking, generation-pinned range reads, create-only (`ifGenerationMatch=0`) uploads, HTTP `412` conflict detection, resumable uploads with `308` offset resume, MD5/CRC32C verification, and external service-account JWT or OAuth bearer token auth.
- **Hybrid Cloud-SSD Cache (`SoraDrive.Cache`)**: L1 in-memory cache + L2 content-addressed disk block store (`ContentAddressedBlockStore`), adaptive chunk tiers (`64 KiB` / `512 KiB` / `4 MiB`), WriteBack and WriteThrough modes, pinned/dirty-aware eviction with a `2 GiB` free-disk safety floor, and optional encryption at rest.
- **Storage Intelligence & Workload Profiles**: 6 tuned profiles (`Balanced`, `Performance`, `Gaming`, `Creator`, `Developer`, `Offline`) with sequential access detection, prefetch scheduling, bandwidth limiting, crash-safe WAL, and a WPF Performance Dashboard (`PerformanceDashboardViewModel`) with CSV/JSON export.
- **Gaming Mode (`GamingModeManager`)**: Pinnable game folders, launch-readiness verification, asset hydration with progress reporting, and passive process-name auto-activation.
- **Expanded Test & Benchmark Suite**: Rust unit + E2E filesystem/GCS/recovery tests, .NET unit + integration tests across Core, Cache, CloudProviders, Crypto, SyncEngine, and UI, plus `tools/SoraDrive.Benchmarks` and `rust/sora-engine/benches/storage_bench.rs`.

### Fixed
- **Placeholder Hydration Detection (`PlaceholderManager.GetHydrationStatus`)**: Added `FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS` (`0x00400000`) and `FILE_ATTRIBUTE_RECALL_ON_OPEN` (`0x00040000`) checks alongside `FileAttributes.ReparsePoint` so unhydrated Cloud Filter placeholders are never misclassified as fully hydrated local files.
- **Security Hardening**: DPAPI-protected OAuth `ClientSecret` storage (`dpapi:` prefix), masked secret inputs in WPF settings, current-user ACL + 64 KiB cap + verb allow-list on `SingleInstancePipe`, mandatory HTTPS + SHA-256 verification in `UpdateChecker`, and credential-redacting log rotation (`LogRedaction`).

## [2.0.0] - 2026-12-04

### Added
- Single-flight OAuth PKCE refresh handling and explicit re-authentication state.
- Delta move/rename sync tracking and resumable encrypted uploads.
- Windows Explorer integration polish and security hardening (HTTPS external links and Authenticode timestamping support).

## [1.0.0] - 2026-12-01

### Added
- Initial open-source release of Sora Drive for Windows 10/11 (`x64`) with Windows Cloud Filter (`cldflt.sys`), `SORAENC1` seekable AES-256-GCM encryption, and Google Drive, OneDrive, Dropbox, S3-compatible, and SFTP providers.
