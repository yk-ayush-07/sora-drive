# Testing & Benchmark Guide

## Automated Test Suites

### Rust (`rust/sora-engine`)

```powershell
$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"

# Formatting & lint (CI checks)
cargo fmt --manifest-path rust/Cargo.toml --all -- --check
cargo clippy --manifest-path rust/Cargo.toml --all-targets -- -D warnings

# Run all unit + E2E filesystem + E2E GCS/cache/recovery tests
cargo test --manifest-path rust/Cargo.toml --all
```

- **Unit tests** (`src/`): 78 tests covering `cache`, `chunk_manager`, `cloud_storage`, `config`, `filesystem`, `gaming`, `integrity`, `io_engine`, `ipc`, `journal`, `prefetch`, `scheduler`, `synchronization`, and `telemetry`.
- **E2E filesystem tests** (`tests/e2e_filesystem_tests.rs`): 14 Windows Cloud Filter tests.
- **E2E GCS, cache & crash-recovery tests** (`tests/e2e_gcs_cache_recovery_tests.rs`): 17 active tests (+ 1 ignored WAL fixture seeder).

### .NET 8 Solution (`SoraDrive.sln`)

```powershell
$env:PATH = "$env:LocalAppData\Microsoft\dotnet;$env:PATH"

# Build Release
dotnet build SoraDrive.sln --configuration Release

# Run non-CFAPI unit tests (matches GitHub Actions windows-latest CI)
dotnet test SoraDrive.sln --configuration Release --no-build --filter "Category!=CloudFilter"

# Run all tests including live Windows Cloud Filter tests (local Windows 10/11)
dotnet test SoraDrive.sln --configuration Release --no-build
```

Test projects:
- `SoraDrive.Core.Tests`
- `SoraDrive.Cache.Tests`
- `SoraDrive.CloudProviders.Tests`
- `SoraDrive.Crypto.Tests`
- `SoraDrive.SyncEngine.Tests`
- `SoraDrive.UI.Tests`

## Benchmarks

- **.NET Hybrid & Physical SSD Benchmark**: `tools/SoraDrive.Benchmarks` — measured results are recorded in [BENCHMARK_REPORT.md](BENCHMARK_REPORT.md).
- **Rust `sora-engine` Benchmark**: `cargo bench --manifest-path rust/Cargo.toml` — measured results are recorded in [RUST_BENCHMARK_REPORT.md](RUST_BENCHMARK_REPORT.md).
- **Consolidated Acceptance & Security Reports**: See [FINAL_ACCEPTANCE_REPORT.md](FINAL_ACCEPTANCE_REPORT.md) and [SECURITY_AUDIT_REPORT.md](SECURITY_AUDIT_REPORT.md).
