# Sora Drive Workspace Guidelines

## Packaging & Windows Shell Architecture
- Keep Sora Drive as a **normal per-user Windows desktop installation** (`HKCU` Registry + Inno Setup 6 installer in `installer/SoraDrive.iss`). Never introduce MSIX/Sparse Packages, Windows Developer Mode requirements, or self-signed dev certificates.
- **Single Explorer Navigation Pane entry only**: Manage File Explorer sidebar and right-click menu entries exclusively through `ExplorerIntegrationManager` (`HKCU\...\CLSID\{B7A4D810-4D3C-4B8F-9A12-5E2C8A7F1001}`, `"Sora Drive"`).
- **Never call `StorageProviderSyncRootManager.Register`** inside `SyncRootRegistrar`; doing so creates a duplicate `"SoraDrive"` sidebar entry across 64-bit `HKCU`, 32-bit `WOW6432Node`, and `HKLM\...\SyncRootManager`, and interferes with `CfUnregisterSyncRoot`. Keep `UnregisterWinRtEntryIfPresent` in `SyncRootRegistrar` and `CleanupLegacyWinRtSidebarEntries` in `ExplorerIntegrationManager`.

## Cloud Filter (`cldflt.sys`) & Sync Engine Invariants
- Every `PInvoke.CfExecute` call in `CloudFilterSyncProvider` must use `CreateOperationInfo` (`RequestKey = info.RequestKey`) and `OpParamSize(...)` (`CF_SIZE_OF_OP_PARAM` offset + union field size).
- Register native sync roots with `CF_HYDRATION_POLICY_FULL` + `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` (not `PARTIAL` or `PROGRESSIVE`), which prevents 60-second kernel stalls on `.NET` / PowerShell `CreateFile` calls (`SECURITY_SQOS_PRESENT`) while keeping 0-byte placeholders and `CfDehydratePlaceholder`.
- Make `SyncRootRegistrar.RegisterAsync` idempotent (`CfGetSyncRootInfoByPath` check + `CF_REGISTER_FLAG_UPDATE` + `Unregister` retry).
- Never use `SearchOption.AllDirectories` directly on `SyncRootPath` (as in `RecalculateLocalStats`); skip unpopulated `FileAttributes.Offline` subdirectories inside mount folders so startup never crashes before `CfConnectSyncRoot`.
- Never block the WPF UI thread (`DispatcherSynchronizationContext`) on async `ConfigStore.LoadAsync().GetAwaiter().GetResult()`; use synchronous `ConfigStore.Load()` for `--register-explorer` / CLI paths.

## Local Toolchain & Runtime Hygiene
- Prepend `$env:LocalAppData\Microsoft\dotnet` to `$env:PATH` before running `dotnet` commands.
- Stop any automated/test `SoraDrive.UI.exe` processes when finished so `Local\SoraDrive_UnifiedTrayApp_Mutex` never blocks the user's desktop shortcut launch.
