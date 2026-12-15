# Contributing to Sora Drive

Thank you for your interest in contributing to Sora Drive!

## Ground Rules & Architecture Invariants

Before modifying `SoraDrive.SyncEngine` or Windows Explorer integration, read [GEMINI.md](GEMINI.md):

- **Per-user desktop packaging**: Keep Sora Drive as a normal per-user Windows installation (`HKCU` + Inno Setup 6). Do not introduce MSIX, Sparse Packages, or Windows Developer Mode requirements.
- **Single Explorer Navigation Pane entry**: Manage File Explorer sidebar and context menu entries exclusively via `ExplorerIntegrationManager`. Never call `StorageProviderSyncRootManager.Register`.
- **Cloud Filter invariants**: Every `CfExecute` call must use `CreateOperationInfo` and `OpParamSize(...)`. Register sync roots with `CF_HYDRATION_POLICY_FULL` + `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED`. Never run `SearchOption.AllDirectories` directly on `SyncRootPath`.
- **UI thread hygiene**: Never block the WPF `DispatcherSynchronizationContext` on async I/O during `--register-explorer` or startup paths.

## Development Setup

1. Install **Windows 10 (1809+) or Windows 11 (`x64`)**.
2. Install the **.NET 8 SDK** (`8.0.x`).
3. Install the **Rust stable toolchain** (`rustup`, `cargo`, `rustfmt`, `clippy`) if working on `rust/sora-engine`.
4. Install **Inno Setup 6** if building the Windows installer (`scripts/Build-Release.ps1`).

## Coding Standards

- **.NET / C#**: Target `net8.0` / `net8.0-windows10.0.22621.0`, `LangVersion 12.0`, nullable enabled. Keep changes focused and add unit tests in the matching `tests/SoraDrive.*.Tests` project.
- **Rust**: Keep `rust/sora-engine` warning-free under `cargo clippy --all-targets -- -D warnings` and formatted with `cargo fmt --all`.

## Running Checks Before Opening a PR

```powershell
# Rust checks
cargo fmt --manifest-path rust/Cargo.toml --all -- --check
cargo clippy --manifest-path rust/Cargo.toml --all-targets -- -D warnings
cargo test --manifest-path rust/Cargo.toml --all

# .NET build & tests
dotnet build SoraDrive.sln --configuration Release
dotnet test SoraDrive.sln --configuration Release --no-build --filter "Category!=CloudFilter"
```

## Security Hygiene

- Never commit service account JSONs, OAuth client secrets, `.env` files, private keys, certificates, or local cache/database artifacts.
- Use `config.example.json` and `oauth-defaults.example.json` for sanitized configuration templates only.
