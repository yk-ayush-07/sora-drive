//! Windows Cloud Files (`cldflt.sys`) integration via the `windows` crate's
//! `Win32::Storage::CloudFilters` surface (port of `SyncRootRegistrar` +
//! `PlaceholderManager` + `CloudFilterSyncProvider`).
//!
//! Invariants carried over from the .NET engine (see `GEMINI.md`):
//! * Sync roots register with `CF_HYDRATION_POLICY_FULL` +
//!   `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` (never `PARTIAL` /
//!   `PROGRESSIVE`, which stall `.NET`/PowerShell `CreateFile` calls for 60 s
//!   and break `CfDehydratePlaceholder`). Registration is idempotent
//!   (`CfGetSyncRootInfoByPath` check, then `CF_REGISTER_FLAG_UPDATE`, then
//!   unregister-and-retry) and never calls
//!   `StorageProviderSyncRootManager.Register` (that would create a duplicate
//!   Explorer sidebar entry fighting `ExplorerIntegrationManager`).
//! * Placeholder creation is chunked (500 entries per `CfCreatePlaceholders`
//!   call) and skips names that already exist.
//! * Every `CfExecute` uses [`create_operation_info`] (with
//!   `CF_OPERATION_INFO.RequestKey` copied from the callback) and
//!   [`op_param_size`] (`offsetof(Anonymous)` + union-field size); a missing
//!   or wrong `ParamSize`/`RequestKey` makes the kernel silently drop the
//!   completion.
//! * Folder walks never descend into unpopulated `FILE_ATTRIBUTE_OFFLINE`
//!   placeholder directories, so startup/verification never force-hydrates
//!   cloud-only subtrees.

use std::collections::HashSet;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::sync::Arc;

use dashmap::DashMap;
use parking_lot::Mutex;
use serde::{Deserialize, Serialize};

use crate::error::{Result, SoraError};
use crate::telemetry::MetricsCollector;

/// Entries per `CfCreatePlaceholders` call (C# `CreatePlaceholdersBatchAsync`
/// default batch size; the CFAPI per-call entry limit is far above this, but
/// 500 keeps pinned name/identity buffers small and failures attributable).
pub const CREATE_PLACEHOLDER_BATCH_SIZE: usize = 500;
/// Chunk step for `FETCH_DATA` transfers (C# `chunkStep` = 4 MiB).
pub const FETCH_CHUNK_BYTES: i64 = 4 * 1024 * 1024;

const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x0000_0400;
const FILE_ATTRIBUTE_OFFLINE: u32 = 0x0000_1000;
const FILE_ATTRIBUTE_DIRECTORY: u32 = 0x0000_0010;
const FILE_ATTRIBUTE_NORMAL: u32 = 0x0000_0080;
const GENERIC_READ: u32 = 0x8000_0000;
const GENERIC_WRITE: u32 = 0x4000_0000;
/// Metadata-only access right for `CfGetPlaceholderInfo`. Opening a cloud
/// placeholder with `GENERIC_READ` triggers on-demand hydration; the C#
/// engine opens with `FileReadAttributes` so status/identity/in-sync probes
/// stay side-effect free.
const FILE_READ_ATTRIBUTES: u32 = 0x0000_0080;
/// `STATUS_UNSUCCESSFUL` reported to the kernel for failed transfers.
const STATUS_UNSUCCESSFUL: i32 = 0xC000_0001u32 as i32;
/// `STATUS_ACCESS_DENIED` reported for failed rename/delete acks (C# parity).
const STATUS_ACCESS_DENIED: i32 = 0xC000_0022u32 as i32;

/// Compact identity stored inside placeholder metadata (C# `FileIdentity`).
/// Serialized as JSON with PascalCase names, byte-compatible with placeholders
/// created by the .NET engine.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "PascalCase", default)]
pub struct FileIdentity {
    pub provider_id: String,
    pub account_id: String,
    pub file_id: String,
    pub is_encrypted: bool,
    pub plaintext_size: i64,
    pub file_salt_base64: Option<String>,
    /// Object generation pinned at placeholder creation (generation-aware
    /// providers pin range reads to one object version). `None` = untracked.
    pub generation: Option<String>,
}

impl FileIdentity {
    pub fn new(
        provider_id: impl Into<String>,
        account_id: impl Into<String>,
        file_id: impl Into<String>,
    ) -> Self {
        FileIdentity {
            provider_id: provider_id.into(),
            account_id: account_id.into(),
            file_id: file_id.into(),
            ..FileIdentity::default()
        }
    }

    pub fn to_bytes(&self) -> Vec<u8> {
        serde_json::to_vec(self).unwrap_or_default()
    }

    /// Parses identity bytes from placeholder metadata; `None` for empty or
    /// non-JSON payloads (placeholders not created by Sora Drive).
    pub fn from_bytes(bytes: &[u8]) -> Option<FileIdentity> {
        if bytes.is_empty() {
            return None;
        }
        serde_json::from_slice(bytes).ok()
    }
}

/// One remote item to materialize as a placeholder (C# `CloudItem` subset).
#[derive(Debug, Clone, Default)]
pub struct PlaceholderItem {
    pub id: String,
    pub name: String,
    pub size: i64,
    pub is_folder: bool,
    pub is_encrypted: bool,
    pub plaintext_size: Option<i64>,
    pub salt_base64: Option<String>,
    pub generation: Option<String>,
    /// Windows FILETIME (100 ns since 1601-01-01); 0 = use "now".
    pub created_filetime: i64,
    /// Windows FILETIME; 0 = use "now".
    pub modified_filetime: i64,
}

impl PlaceholderItem {
    pub fn file(id: impl Into<String>, name: impl Into<String>, size: i64) -> PlaceholderItem {
        PlaceholderItem {
            id: id.into(),
            name: name.into(),
            size,
            ..PlaceholderItem::default()
        }
    }

    /// Display size used for the placeholder's logical file size.
    pub fn display_size(&self) -> i64 {
        if self.is_encrypted {
            if let Some(plain) = self.plaintext_size {
                return plain;
            }
        }
        self.size
    }
}

/// Hydration state of one path (C# `PlaceholderManager.GetHydrationStatus`).
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct HydrationStatus {
    pub exists: bool,
    pub is_placeholder: bool,
    pub is_pinned: bool,
    pub is_fully_hydrated: bool,
    pub file_size: i64,
    pub on_disk_size: i64,
}

/// Current UTC instant as a Windows FILETIME.
pub fn filetime_now() -> i64 {
    const EPOCH_DIFF_SECS: i64 = 11_644_473_600;
    let unix_nanos = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_nanos() as i128)
        .unwrap_or(0);
    ((unix_nanos / 100 + EPOCH_DIFF_SECS as i128 * 10_000_000) as i64).max(0)
}

/// Sanitizes a display name for use as a single path component (C# parity:
/// invalid filename chars become `_`, trailing spaces/dots are trimmed).
pub fn sanitize_file_name(name: &str) -> String {
    if name.is_empty() {
        return "untitled".to_string();
    }
    const INVALID: &[char] = &['<', '>', ':', '"', '/', '\\', '|', '?', '*'];
    let cleaned: String = name
        .chars()
        .map(|c| {
            if INVALID.contains(&c) || (c as u32) < 0x20 {
                '_'
            } else {
                c
            }
        })
        .collect();
    let trimmed = cleaned.trim_end_matches([' ', '.']);
    if trimmed.is_empty() {
        "untitled".to_string()
    } else {
        trimmed.to_string()
    }
}

fn ensure_unique_batch_name(base_name: &str, item_id: &str, taken: &HashSet<String>) -> String {
    if !taken.contains(&base_name.to_lowercase()) {
        return base_name.to_string();
    }
    let short_id: String = item_id.chars().take(6).collect();
    let (stem, ext) = match base_name.rfind('.') {
        Some(idx) if idx > 0 => (&base_name[..idx], &base_name[idx..]),
        _ => (base_name, ""),
    };
    let mut candidate = format!("{stem} ({short_id}){ext}");
    let mut n = 2u32;
    while taken.contains(&candidate.to_lowercase()) {
        candidate = format!("{stem} ({short_id}-{n}){ext}");
        n += 1;
    }
    candidate
}

#[allow(dead_code)] // used only by #[cfg(not(windows))] fallbacks
fn not_windows(op: &str) -> SoraError {
    SoraError::Internal(format!(
        "{op} requires the Windows Cloud Files API (cldflt.sys)"
    ))
}

// ---------------------------------------------------------------------------
// SyncRootRegistrar
// ---------------------------------------------------------------------------

/// Registers/unregisters a directory as a Windows Cloud Files sync root.
/// Idempotent and free of WinRT `StorageProviderSyncRootManager` side effects.
#[derive(Debug, Default)]
pub struct SyncRootRegistrar;

impl SyncRootRegistrar {
    pub const PROVIDER_NAME: &'static str = "SoraDrive";
    pub const PROVIDER_VERSION: &'static str = "1.0.0";

    pub fn new() -> SyncRootRegistrar {
        SyncRootRegistrar
    }

    /// Registers `sync_root_path` (creating it if needed). Safe to call on
    /// every startup: an already-correct registration is left untouched.
    pub fn register_sync_root(&self, sync_root_path: &Path) -> Result<()> {
        #[cfg(windows)]
        {
            self.register_sync_root_windows(sync_root_path)
        }
        #[cfg(not(windows))]
        {
            let _ = sync_root_path;
            Err(not_windows("CfRegisterSyncRoot"))
        }
    }

    /// Unregisters `sync_root_path` via `CfUnregisterSyncRoot`.
    pub fn unregister_sync_root(&self, sync_root_path: &Path) -> Result<()> {
        #[cfg(windows)]
        {
            self.unregister_sync_root_windows(sync_root_path)
        }
        #[cfg(not(windows))]
        {
            let _ = sync_root_path;
            Err(not_windows("CfUnregisterSyncRoot"))
        }
    }

    #[cfg(windows)]
    fn register_sync_root_windows(&self, sync_root_path: &Path) -> Result<()> {
        use windows::core::{GUID, PCWSTR};
        use windows::Win32::Storage::CloudFilters::{
            CfRegisterSyncRoot, CF_HYDRATION_POLICY, CF_HYDRATION_POLICY_FULL,
            CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED, CF_POPULATION_POLICY,
            CF_POPULATION_POLICY_MODIFIER_NONE, CF_POPULATION_POLICY_PARTIAL,
            CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT, CF_REGISTER_FLAG_UPDATE, CF_SYNC_POLICIES,
            CF_SYNC_REGISTRATION,
        };

        std::fs::create_dir_all(sync_root_path)?;
        if is_registered_to_sora(sync_root_path) {
            return Ok(());
        }

        let path_wide = wide_path(sync_root_path);
        let name_wide = wide_str(Self::PROVIDER_NAME);
        let version_wide = wide_str(Self::PROVIDER_VERSION);
        // Fixed provider GUID so Windows shows one stable "SoraDrive" provider
        // (C# `SoraProviderGuid`).
        let provider_guid = GUID::from_u128(0x8F2C_1B4E_7D3A_4E91_9A2F_5E6C_1D4B_8A10);

        let registration = CF_SYNC_REGISTRATION {
            StructSize: std::mem::size_of::<CF_SYNC_REGISTRATION>() as u32,
            ProviderName: PCWSTR(name_wide.as_ptr()),
            ProviderVersion: PCWSTR(version_wide.as_ptr()),
            ProviderId: provider_guid,
            ..Default::default()
        };
        let policies = CF_SYNC_POLICIES {
            StructSize: std::mem::size_of::<CF_SYNC_POLICIES>() as u32,
            Hydration: CF_HYDRATION_POLICY {
                Primary: CF_HYDRATION_POLICY_FULL,
                Modifier: CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED,
            },
            Population: CF_POPULATION_POLICY {
                Primary: CF_POPULATION_POLICY_PARTIAL,
                Modifier: CF_POPULATION_POLICY_MODIFIER_NONE,
            },
            ..Default::default()
        };

        let path_pc = PCWSTR(path_wide.as_ptr());
        let first = unsafe {
            CfRegisterSyncRoot(
                path_pc,
                &registration,
                &policies,
                CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT,
            )
        };
        if first.is_ok() {
            return Ok(());
        }
        // Already registered (possibly via another provider surface): update
        // the hydration policies in place.
        let second = unsafe {
            CfRegisterSyncRoot(
                path_pc,
                &registration,
                &policies,
                CF_REGISTER_FLAG_UPDATE | CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT,
            )
        };
        if second.is_ok() {
            return Ok(());
        }
        // Stale/corrupt metadata: unregister and register once, cleanly.
        let _ = self.unregister_sync_root_windows(sync_root_path);
        unsafe {
            CfRegisterSyncRoot(
                path_pc,
                &registration,
                &policies,
                CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT,
            )
        }
        .map_err(|e| cf_error("CfRegisterSyncRoot", e))
    }

    #[cfg(windows)]
    fn unregister_sync_root_windows(&self, sync_root_path: &Path) -> Result<()> {
        use windows::core::PCWSTR;
        use windows::Win32::Storage::CloudFilters::CfUnregisterSyncRoot;

        if !sync_root_path.exists() {
            return Ok(());
        }
        let path_wide = wide_path(sync_root_path);
        unsafe { CfUnregisterSyncRoot(PCWSTR(path_wide.as_ptr())) }
            .map_err(|e| cf_error("CfUnregisterSyncRoot", e))
    }
}

#[cfg(windows)]
fn cf_error(op: &str, error: windows::core::Error) -> SoraError {
    SoraError::Internal(format!(
        "{op} failed: {} (code {:?})",
        error.message(),
        error.code()
    ))
}

#[cfg(windows)]
fn wide_str(value: &str) -> Vec<u16> {
    value.encode_utf16().chain(std::iter::once(0)).collect()
}

#[cfg(windows)]
fn wide_path(path: &Path) -> Vec<u16> {
    path.as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect()
}

/// Like [`wide_path`], but prefixes local absolute paths with `\\?\` so
/// Win32 calls are not limited to `MAX_PATH` (260 chars). UNC paths and
/// already-verbatim paths are passed through unchanged.
#[cfg(windows)]
fn open_wide_path(path: &Path) -> Vec<u16> {
    let mut text = path.to_string_lossy().replace('/', "\\");
    if path.is_absolute() && !text.starts_with(r"\\?\") && !text.starts_with(r"\\") {
        text = format!(r"\\?\{}", text);
    }
    text.encode_utf16().chain(std::iter::once(0)).collect()
}

#[cfg(windows)]
use std::os::windows::ffi::OsStrExt;

/// True when `sync_root_path` is already registered with the FULL hydration
/// policy (the idempotency check from C# `IsRegisteredToSoraDrive`).
#[cfg(windows)]
fn is_registered_to_sora(sync_root_path: &Path) -> bool {
    use windows::core::PCWSTR;
    use windows::Win32::Storage::CloudFilters::{
        CfGetSyncRootInfoByPath, CF_HYDRATION_POLICY_FULL,
        CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED, CF_SYNC_ROOT_INFO_STANDARD,
        CF_SYNC_ROOT_STANDARD_INFO,
    };

    let path_wide = wide_path(sync_root_path);
    let mut buffer = vec![0u8; 4096];
    let mut returned: u32 = 0;
    let result = unsafe {
        CfGetSyncRootInfoByPath(
            PCWSTR(path_wide.as_ptr()),
            CF_SYNC_ROOT_INFO_STANDARD,
            buffer.as_mut_ptr() as *mut std::ffi::c_void,
            buffer.len() as u32,
            Some(&mut returned),
        )
    };
    if result.is_err() || returned < std::mem::size_of::<CF_SYNC_ROOT_STANDARD_INFO>() as u32 {
        return false;
    }
    let info = unsafe { &*(buffer.as_ptr() as *const CF_SYNC_ROOT_STANDARD_INFO) };
    info.HydrationPolicy.Primary == CF_HYDRATION_POLICY_FULL
        && (info.HydrationPolicy.Modifier.0 & CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED.0) != 0
}

// ---------------------------------------------------------------------------
// PlaceholderManager
// ---------------------------------------------------------------------------

/// Creates and manages Cloud Filter placeholders (zero-byte creation, pin /
/// hydrate / dehydrate, hydration-status queries, safe folder walks).
#[derive(Debug, Default)]
pub struct PlaceholderManager {
    /// Paths pinned via [`Self::hydrate_file`] (lowercased full paths);
    /// CFAPI exposes no pin-state query, so `GetHydrationStatus` reports
    /// from this tracking set (C# parity).
    pinned_paths: DashMap<String, ()>,
}

impl PlaceholderManager {
    pub fn new() -> PlaceholderManager {
        PlaceholderManager::default()
    }

    /// Creates placeholders for `items` inside `local_directory`, in batches
    /// of [`CREATE_PLACEHOLDER_BATCH_SIZE`]. Existing paths are skipped, so
    /// re-running is idempotent. Returns the number created.
    pub fn create_placeholders(
        &self,
        local_directory: &Path,
        provider_id: &str,
        account_id: &str,
        items: &[PlaceholderItem],
    ) -> Result<usize> {
        self.create_placeholders_batched(
            local_directory,
            provider_id,
            account_id,
            items,
            CREATE_PLACEHOLDER_BATCH_SIZE,
        )
    }

    /// [`Self::create_placeholders`] with an explicit batch size (must be > 0).
    pub fn create_placeholders_batched(
        &self,
        local_directory: &Path,
        provider_id: &str,
        account_id: &str,
        items: &[PlaceholderItem],
        batch_size: usize,
    ) -> Result<usize> {
        if batch_size == 0 {
            return Err(SoraError::InvalidArgument(
                "batch_size must be > 0".to_string(),
            ));
        }
        if items.is_empty() {
            return Ok(0);
        }
        std::fs::create_dir_all(local_directory)?;
        let mut total_created = 0usize;
        for chunk in items.chunks(batch_size) {
            total_created += self.create_batch(local_directory, provider_id, account_id, chunk)?;
        }
        Ok(total_created)
    }

    #[cfg(windows)]
    fn create_batch(
        &self,
        local_directory: &Path,
        provider_id: &str,
        account_id: &str,
        items: &[PlaceholderItem],
    ) -> Result<usize> {
        use windows::core::PCWSTR;
        use windows::Win32::Storage::CloudFilters::{
            CfCreatePlaceholders, CF_CREATE_FLAG_NONE, CF_FS_METADATA,
            CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC, CF_PLACEHOLDER_CREATE_INFO,
        };
        use windows::Win32::Storage::FileSystem::FILE_BASIC_INFO;

        struct Pending<'a> {
            item: &'a PlaceholderItem,
            display_name: String,
            display_size: i64,
        }

        let mut pending: Vec<Pending<'_>> = Vec::with_capacity(items.len());
        let mut batch_names: HashSet<String> = HashSet::new();
        for item in items {
            if item.name.trim().is_empty() {
                continue;
            }
            let base_name = sanitize_file_name(&item.name);
            let display_name = ensure_unique_batch_name(&base_name, &item.id, &batch_names);
            let target = local_directory.join(&display_name);
            if target.exists() {
                continue;
            }
            batch_names.insert(display_name.to_lowercase());
            pending.push(Pending {
                item,
                display_name,
                display_size: item.display_size(),
            });
        }
        if pending.is_empty() {
            return Ok(0);
        }

        // Owned buffers must outlive the CfCreatePlaceholders call: the
        // entries reference wide names and identity JSON by raw pointer.
        let now = filetime_now();
        let mut identity_buffers: Vec<Vec<u8>> = Vec::with_capacity(pending.len());
        let mut name_buffers: Vec<Vec<u16>> = Vec::with_capacity(pending.len());
        let mut entries: Vec<CF_PLACEHOLDER_CREATE_INFO> = Vec::with_capacity(pending.len());
        for p in &pending {
            let identity = FileIdentity {
                provider_id: provider_id.to_string(),
                account_id: account_id.to_string(),
                file_id: p.item.id.clone(),
                is_encrypted: p.item.is_encrypted,
                plaintext_size: p.display_size,
                file_salt_base64: p.item.salt_base64.clone(),
                generation: p.item.generation.clone(),
            };
            identity_buffers.push(identity.to_bytes());
            name_buffers.push(wide_str(&p.display_name));
        }
        for (i, p) in pending.iter().enumerate() {
            let created = if p.item.created_filetime != 0 {
                p.item.created_filetime
            } else {
                now
            };
            let modified = if p.item.modified_filetime != 0 {
                p.item.modified_filetime
            } else {
                now
            };
            entries.push(CF_PLACEHOLDER_CREATE_INFO {
                RelativeFileName: PCWSTR(name_buffers[i].as_ptr()),
                FsMetadata: CF_FS_METADATA {
                    BasicInfo: FILE_BASIC_INFO {
                        CreationTime: created,
                        LastWriteTime: modified,
                        LastAccessTime: modified,
                        ChangeTime: modified,
                        FileAttributes: if p.item.is_folder {
                            FILE_ATTRIBUTE_DIRECTORY
                        } else {
                            FILE_ATTRIBUTE_NORMAL
                        },
                    },
                    FileSize: if p.item.is_folder { 0 } else { p.display_size },
                },
                FileIdentity: identity_buffers[i].as_ptr() as *const std::ffi::c_void,
                FileIdentityLength: identity_buffers[i].len() as u32,
                Flags: CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC,
                ..Default::default()
            });
        }

        let dir_wide = wide_path(local_directory);
        let mut processed: u32 = 0;
        unsafe {
            CfCreatePlaceholders(
                PCWSTR(dir_wide.as_ptr()),
                &mut entries,
                CF_CREATE_FLAG_NONE,
                Some(&mut processed),
            )
        }
        .map_err(|e| cf_error("CfCreatePlaceholders", e))?;
        Ok(processed as usize)
    }

    #[cfg(not(windows))]
    fn create_batch(
        &self,
        _local_directory: &Path,
        _provider_id: &str,
        _account_id: &str,
        _items: &[PlaceholderItem],
    ) -> Result<usize> {
        Err(not_windows("CfCreatePlaceholders"))
    }

    /// Hydrates the whole placeholder and pins it (`CF_PIN_STATE_PINNED`) so
    /// the cloud filter keeps the data resident.
    pub fn hydrate_file(&self, local_path: &Path) -> Result<()> {
        if !local_path.exists() {
            return Err(SoraError::NotFound(format!(
                "cannot hydrate missing file '{}'",
                local_path.display()
            )));
        }
        #[cfg(windows)]
        {
            use windows::Win32::Storage::CloudFilters::{
                CfHydratePlaceholder, CfSetPinState, CF_HYDRATE_FLAG_NONE, CF_PIN_STATE_PINNED,
                CF_SET_PIN_FLAG_NONE,
            };
            let handle = open_path_handle(local_path, GENERIC_READ | GENERIC_WRITE)?;
            unsafe { CfHydratePlaceholder(handle.0, 0, -1, CF_HYDRATE_FLAG_NONE, None) }
                .map_err(|e| cf_error("CfHydratePlaceholder", e))?;
            unsafe { CfSetPinState(handle.0, CF_PIN_STATE_PINNED, CF_SET_PIN_FLAG_NONE, None) }
                .map_err(|e| cf_error("CfSetPinState(PINNED)", e))?;
            self.pinned_paths.insert(normalized_pin_key(local_path), ());
            Ok(())
        }
        #[cfg(not(windows))]
        {
            let _ = local_path;
            Err(not_windows("CfHydratePlaceholder"))
        }
    }

    /// Unpins a placeholder (`CF_PIN_STATE_UNPINNED`), allowing eviction.
    pub fn unpin_file(&self, local_path: &Path) -> Result<()> {
        if !local_path.exists() {
            return Err(SoraError::NotFound(format!(
                "cannot unpin missing file '{}'",
                local_path.display()
            )));
        }
        #[cfg(windows)]
        {
            use windows::Win32::Storage::CloudFilters::{
                CfSetPinState, CF_PIN_STATE_UNPINNED, CF_SET_PIN_FLAG_NONE,
            };
            let handle = open_path_handle(local_path, GENERIC_READ | GENERIC_WRITE)?;
            unsafe { CfSetPinState(handle.0, CF_PIN_STATE_UNPINNED, CF_SET_PIN_FLAG_NONE, None) }
                .map_err(|e| cf_error("CfSetPinState(UNPINNED)", e))?;
            self.pinned_paths.remove(&normalized_pin_key(local_path));
            Ok(())
        }
        #[cfg(not(windows))]
        {
            let _ = local_path;
            Err(not_windows("CfSetPinState"))
        }
    }

    /// Dehydrates a placeholder (drops resident data, keeps the placeholder).
    /// The file must be closed, in-sync, and unpinned.
    pub fn dehydrate_file(&self, local_path: &Path) -> Result<()> {
        if !local_path.exists() {
            return Err(SoraError::NotFound(format!(
                "cannot dehydrate missing file '{}'",
                local_path.display()
            )));
        }
        #[cfg(windows)]
        {
            use windows::Win32::Storage::CloudFilters::{
                CfDehydratePlaceholder, CF_DEHYDRATE_FLAG_NONE,
            };
            let handle = open_path_handle(local_path, GENERIC_READ | GENERIC_WRITE)?;
            unsafe { CfDehydratePlaceholder(handle.0, 0, -1, CF_DEHYDRATE_FLAG_NONE, None) }
                .map_err(|e| cf_error("CfDehydratePlaceholder", e))?;
            self.pinned_paths.remove(&normalized_pin_key(local_path));
            Ok(())
        }
        #[cfg(not(windows))]
        {
            let _ = local_path;
            Err(not_windows("CfDehydratePlaceholder"))
        }
    }

    /// True when this manager pinned `local_path` via [`Self::hydrate_file`].
    pub fn is_pinned(&self, local_path: &Path) -> bool {
        self.pinned_paths
            .contains_key(&normalized_pin_key(local_path))
    }

    /// Reads the `FileIdentity` stored in a placeholder; `None` for regular
    /// files, missing paths, or non-Sora placeholders.
    pub fn try_read_file_identity(&self, local_path: &Path) -> Option<FileIdentity> {
        #[cfg(windows)]
        {
            self.try_read_file_identity_windows(local_path)
        }
        #[cfg(not(windows))]
        {
            let _ = local_path;
            None
        }
    }

    #[cfg(windows)]
    fn try_read_file_identity_windows(&self, local_path: &Path) -> Option<FileIdentity> {
        use windows::Win32::Storage::CloudFilters::{
            CfGetPlaceholderInfo, CF_PLACEHOLDER_INFO_STANDARD, CF_PLACEHOLDER_STANDARD_INFO,
        };

        if !local_path.exists() {
            return None;
        }
        let handle = open_path_handle(local_path, FILE_READ_ATTRIBUTES).ok()?;
        let mut buffer = vec![0u8; 4096];
        let mut returned: u32 = 0;
        let result = unsafe {
            CfGetPlaceholderInfo(
                handle.0,
                CF_PLACEHOLDER_INFO_STANDARD,
                buffer.as_mut_ptr() as *mut std::ffi::c_void,
                buffer.len() as u32,
                Some(&mut returned),
            )
        };
        if result.is_err() {
            return None;
        }
        let info = unsafe { &*(buffer.as_ptr() as *const CF_PLACEHOLDER_STANDARD_INFO) };
        let len = info.FileIdentityLength as usize;
        if len == 0 {
            return None;
        }
        let offset = std::mem::offset_of!(CF_PLACEHOLDER_STANDARD_INFO, FileIdentity);
        if offset + len > buffer.len() {
            return None;
        }
        FileIdentity::from_bytes(&buffer[offset..offset + len])
    }

    /// True when the placeholder is marked IN_SYNC (Windows clears this when
    /// a hydrated placeholder is modified locally).
    pub fn is_placeholder_in_sync(&self, local_path: &Path) -> bool {
        #[cfg(windows)]
        {
            use windows::Win32::Storage::CloudFilters::{
                CfGetPlaceholderInfo, CF_IN_SYNC_STATE_IN_SYNC, CF_PLACEHOLDER_INFO_STANDARD,
                CF_PLACEHOLDER_STANDARD_INFO,
            };
            if !local_path.exists() {
                return false;
            }
            let Ok(handle) = open_path_handle(local_path, FILE_READ_ATTRIBUTES) else {
                return false;
            };
            let mut buffer = vec![0u8; 4096];
            let mut returned: u32 = 0;
            let result = unsafe {
                CfGetPlaceholderInfo(
                    handle.0,
                    CF_PLACEHOLDER_INFO_STANDARD,
                    buffer.as_mut_ptr() as *mut std::ffi::c_void,
                    buffer.len() as u32,
                    Some(&mut returned),
                )
            };
            if result.is_err() {
                return false;
            }
            let info = unsafe { &*(buffer.as_ptr() as *const CF_PLACEHOLDER_STANDARD_INFO) };
            info.InSyncState == CF_IN_SYNC_STATE_IN_SYNC
        }
        #[cfg(not(windows))]
        {
            let _ = local_path;
            false
        }
    }

    /// Reports existence / placeholder / pin / full-hydration state (C# parity:
    /// a placeholder is fully hydrated only when the OFFLINE attribute is
    /// clear and it actually has on-disk allocation).
    #[allow(unused_assignments)]
    pub fn get_hydration_status(&self, local_path: &Path) -> HydrationStatus {
        let link_meta = match std::fs::symlink_metadata(local_path) {
            Ok(m) => m,
            Err(_) => return HydrationStatus::default(),
        };
        #[allow(unused_mut)]
        let mut is_placeholder = false;
        #[allow(unused_mut)]
        let mut file_size: i64 = link_meta.len() as i64;
        #[allow(unused_mut)]
        let mut on_disk_size: i64 = 0;
        #[allow(unused_mut)]
        let mut fully_hydrated = false;

        #[cfg(windows)]
        {
            use std::os::windows::fs::MetadataExt;
            use windows::Win32::Storage::FileSystem::GetCompressedFileSizeW;

            let attrs = link_meta.file_attributes();
            let is_directory = attrs & FILE_ATTRIBUTE_DIRECTORY != 0;
            if let Ok(meta) = std::fs::metadata(local_path) {
                file_size = meta.len() as i64;
            }
            is_placeholder = attrs & FILE_ATTRIBUTE_REPARSE_POINT != 0;
            // Confirm genuine Cloud Filter placeholders (files only) via
            // CfGetPlaceholderInfo — metadata-only (FILE_READ_ATTRIBUTES),
            // never triggers hydration.
            if is_placeholder && !is_directory {
                match open_path_handle(local_path, FILE_READ_ATTRIBUTES) {
                    Ok(_) => {
                        if self.try_read_file_identity(local_path).is_none()
                            && !self.is_placeholder_in_sync(local_path)
                        {
                            // CfGetPlaceholderInfo failed inside both probes:
                            // treat as a plain reparse point, not a CF placeholder.
                            // (Both probes failing on a real placeholder is not
                            // expected; attribute signal stays authoritative on
                            // any single-probe success.)
                            is_placeholder = false;
                        }
                    }
                    Err(_) => is_placeholder = false,
                }
            }
            let wide = open_wide_path(local_path);
            let mut high: u32 = 0;
            let low = unsafe {
                GetCompressedFileSizeW(windows::core::PCWSTR(wide.as_ptr()), Some(&mut high))
            };
            on_disk_size = ((high as i64) << 32) | (low as i64);
            if !is_placeholder {
                fully_hydrated = true;
                on_disk_size = on_disk_size.max(file_size);
            } else {
                fully_hydrated =
                    attrs & FILE_ATTRIBUTE_OFFLINE == 0 && file_size > 0 && on_disk_size > 0;
            }
        }
        #[cfg(not(windows))]
        {
            fully_hydrated = true;
            on_disk_size = file_size;
        }

        HydrationStatus {
            exists: true,
            is_placeholder,
            is_pinned: self.is_pinned(local_path),
            is_fully_hydrated: fully_hydrated,
            file_size,
            on_disk_size,
        }
    }

    /// Walks the folder tree under `root_path` (root first) but never descends
    /// into unpopulated `FILE_ATTRIBUTE_OFFLINE` placeholder directories, so
    /// walking never triggers unwanted hydration (C# parity).
    pub fn walk_populated_folders_safe(&self, root_path: &Path) -> Vec<PathBuf> {
        if !root_path.is_dir() {
            return Vec::new();
        }
        let mut result = Vec::new();
        let mut stack = vec![root_path.to_path_buf()];
        while let Some(current) = stack.pop() {
            result.push(current.clone());
            let Ok(read_dir) = std::fs::read_dir(&current) else {
                continue;
            };
            for entry in read_dir.flatten() {
                let path = entry.path();
                if !path.is_dir() || is_offline_path(&path) {
                    continue;
                }
                stack.push(path);
            }
        }
        result
    }
}

fn normalized_pin_key(path: &Path) -> String {
    // Canonicalize when possible so relative/absolute spellings agree
    // (C# uses Path.GetFullPath); case-insensitive on Windows.
    let resolved = std::fs::canonicalize(path).unwrap_or_else(|_| path.to_path_buf());
    resolved.to_string_lossy().to_lowercase()
}

#[cfg(windows)]
fn is_offline_path(path: &Path) -> bool {
    use std::os::windows::fs::MetadataExt;
    match std::fs::symlink_metadata(path) {
        Ok(meta) => meta.file_attributes() & FILE_ATTRIBUTE_OFFLINE != 0,
        Err(_) => false,
    }
}

#[cfg(not(windows))]
fn is_offline_path(_path: &Path) -> bool {
    false
}

/// RAII wrapper closing a Win32 handle on drop.
#[cfg(windows)]
struct OwnedHandle(windows::Win32::Foundation::HANDLE);

#[cfg(windows)]
impl Drop for OwnedHandle {
    fn drop(&mut self) {
        let _ = unsafe { windows::Win32::Foundation::CloseHandle(self.0) };
    }
}

/// Opens a path with `OPEN_EXISTING | BACKUP_SEMANTICS | OPEN_REPARSE_POINT`
/// (C# `OpenPathHandle` parity: reparse-point placeholders must be opened
/// without following the reparse tag).
#[cfg(windows)]
fn open_path_handle(path: &Path, desired_access: u32) -> Result<OwnedHandle> {
    use windows::core::PCWSTR;
    use windows::Win32::Foundation::HANDLE;
    use windows::Win32::Storage::FileSystem::{
        CreateFileW, FILE_CREATION_DISPOSITION, FILE_FLAGS_AND_ATTRIBUTES,
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_MODE, OPEN_EXISTING,
    };

    let wide = open_wide_path(path);
    let handle = unsafe {
        CreateFileW(
            PCWSTR(wide.as_ptr()),
            desired_access,
            FILE_SHARE_MODE(0x1 | 0x2 | 0x4), // READ | WRITE | DELETE
            None,
            FILE_CREATION_DISPOSITION(OPEN_EXISTING.0),
            FILE_FLAGS_AND_ATTRIBUTES(
                FILE_FLAG_BACKUP_SEMANTICS.0 | FILE_FLAG_OPEN_REPARSE_POINT.0,
            ),
            HANDLE::default(),
        )
    }
    .map_err(|e| SoraError::Io(std::io::Error::from_raw_os_error(e.code().0)))?;
    Ok(OwnedHandle(handle))
}

// ---------------------------------------------------------------------------
// CloudFilterProvider
// ---------------------------------------------------------------------------

/// Data surface the `FETCH_DATA` / `FETCH_PLACEHOLDERS` / notify callbacks
/// drive. Implementations must be `Send + Sync` (callbacks run on kernel
/// worker threads) and `fetch_range` must return exactly the requested
/// sub-range (or fewer bytes only at EOF).
pub trait PlaceholderDataSource: Send + Sync {
    /// Reads `[offset, offset+length)` of the file identified by placeholder
    /// metadata (blocking; called from the fetch worker thread).
    fn fetch_range(&self, identity: &FileIdentity, offset: i64, length: i64) -> Result<Vec<u8>>;

    /// Lists a folder's remote children for `FETCH_PLACEHOLDERS`.
    /// `folder_identity` is `None` for the sync root itself.
    fn list_folder(
        &self,
        folder_identity: Option<&FileIdentity>,
        folder_path: &Path,
    ) -> Result<Vec<PlaceholderItem>>;

    /// A placeholder was deleted locally; propagate remotely. Default: no-op.
    fn on_delete(&self, _identity: &FileIdentity) -> Result<()> {
        Ok(())
    }

    /// A placeholder was renamed/moved locally; propagate remotely.
    fn on_rename(&self, _identity: &FileIdentity, _target_path: &Path) -> Result<()> {
        Ok(())
    }

    /// A placeholder writer handle was closed (`NOTIFY_FILE_CLOSE_COMPLETION`).
    /// Implementations should ignore in-sync placeholders to avoid re-entrant loops.
    fn on_file_close(&self, _identity: &FileIdentity, _local_path: &Path) {}
}

/// Builds a `CF_OPERATION_INFO` for `CfExecute` (GEMINI invariant:
/// `RequestKey` must be copied from the callback info).
#[cfg(windows)]
fn create_operation_info(
    snapshot: &CallbackSnapshot,
    op_type: windows::Win32::Storage::CloudFilters::CF_OPERATION_TYPE,
) -> windows::Win32::Storage::CloudFilters::CF_OPERATION_INFO {
    use windows::Win32::Storage::CloudFilters::CF_OPERATION_INFO;
    CF_OPERATION_INFO {
        StructSize: std::mem::size_of::<CF_OPERATION_INFO>() as u32,
        Type: op_type,
        ConnectionKey: snapshot.connection_key,
        TransferKey: snapshot.transfer_key,
        RequestKey: snapshot.request_key,
        ..Default::default()
    }
}

/// `ParamSize` = offset of the `Anonymous` union + union-field size
/// (GEMINI invariant; wrong sizes make the kernel ignore completions).
#[cfg(windows)]
fn op_param_size<T>() -> u32 {
    use windows::Win32::Storage::CloudFilters::CF_OPERATION_PARAMETERS;
    (std::mem::offset_of!(CF_OPERATION_PARAMETERS, Anonymous) + std::mem::size_of::<T>()) as u32
}

/// Immutable copy of the `CF_CALLBACK_INFO` fields callbacks need after the
/// callback returns (kernel-owned memory is only valid during the call).
#[cfg(windows)]
#[derive(Debug, Clone)]
#[allow(dead_code)] // file_size retained for diagnostics/future range checks
struct CallbackSnapshot {
    connection_key: windows::Win32::Storage::CloudFilters::CF_CONNECTION_KEY,
    transfer_key: i64,
    request_key: i64,
    file_identity: Vec<u8>,
    volume_dos_name: String,
    normalized_path: String,
    file_size: i64,
}

#[cfg(windows)]
unsafe fn snapshot_info(
    info: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_INFO,
) -> CallbackSnapshot {
    let info = &*info;
    let identity_len = info.FileIdentityLength as usize;
    let file_identity = if info.FileIdentity.is_null() || identity_len == 0 {
        Vec::new()
    } else {
        std::slice::from_raw_parts(info.FileIdentity as *const u8, identity_len).to_vec()
    };
    let pcwstr_to_string = |p: windows::core::PCWSTR| -> String {
        if p.is_null() {
            String::new()
        } else {
            p.to_string().unwrap_or_default()
        }
    };
    CallbackSnapshot {
        connection_key: info.ConnectionKey,
        transfer_key: info.TransferKey,
        request_key: info.RequestKey,
        file_identity,
        volume_dos_name: pcwstr_to_string(info.VolumeDosName),
        normalized_path: pcwstr_to_string(info.NormalizedPath),
        file_size: info.FileSize,
    }
}

/// Combines `VolumeDosName` (e.g. `"C:"`) and a normalized path
/// (e.g. `"\Users\HP\SoraDrive\file.txt"`) into a full Windows path.
pub fn resolve_local_path(volume_dos_name: &str, normalized_path: &str) -> String {
    let volume = volume_dos_name.trim_end_matches('\\');
    let normalized = if normalized_path.starts_with('\\') || normalized_path.starts_with('/') {
        normalized_path.to_string()
    } else {
        format!("\\{normalized_path}")
    };
    format!("{volume}{normalized}")
}

#[cfg(windows)]
struct ProviderInner {
    source: Arc<dyn PlaceholderDataSource>,
    placeholders: Arc<PlaceholderManager>,
    provider_id: String,
    account_id: String,
    fetches: Arc<DashMap<i64, Arc<AtomicBool>>>,
    suppressed_deletes: Arc<DashMap<String, ()>>,
    paused: Arc<AtomicBool>,
    metrics: Option<Arc<MetricsCollector>>,
    rename_callback_count: AtomicI64,
    delete_callback_count: AtomicI64,
    close_completion_callback_count: AtomicI64,
    last_rename_identity_len: AtomicI64,
    last_delete_identity_len: AtomicI64,
}

#[cfg(windows)]
impl ProviderInner {
    fn execute_transfer_data(
        &self,
        snapshot: &CallbackSnapshot,
        offset: i64,
        data: Option<&[u8]>,
        success: bool,
    ) {
        use windows::Win32::Foundation::NTSTATUS;
        use windows::Win32::Storage::CloudFilters::{
            CfExecute, CF_OPERATION_PARAMETERS, CF_OPERATION_PARAMETERS_0_6,
            CF_OPERATION_TRANSFER_DATA_FLAG_NONE, CF_OPERATION_TYPE_TRANSFER_DATA,
        };

        let op_info = create_operation_info(snapshot, CF_OPERATION_TYPE_TRANSFER_DATA);
        let mut op_params = CF_OPERATION_PARAMETERS::default();
        // SAFETY (union write): only the TransferData member is touched for
        // CF_OPERATION_TYPE_TRANSFER_DATA, matching the C# implementation.
        unsafe {
            let td = &mut op_params.Anonymous.TransferData;
            td.Flags = CF_OPERATION_TRANSFER_DATA_FLAG_NONE;
            td.CompletionStatus = NTSTATUS(if success { 0 } else { STATUS_UNSUCCESSFUL });
            td.Buffer = data
                .map(|d| d.as_ptr() as *const std::ffi::c_void)
                .unwrap_or(std::ptr::null());
            td.Offset = offset;
            td.Length = data.map(|d| d.len() as i64).unwrap_or(0);
            let _ = std::mem::size_of::<CF_OPERATION_PARAMETERS_0_6>();
        }
        op_params.ParamSize = op_param_size::<CF_OPERATION_PARAMETERS_0_6>();
        if let Err(e) = unsafe { CfExecute(&op_info, &mut op_params) } {
            tracing::warn!(error = %e, offset, success, "CfExecute(TRANSFER_DATA) failed");
        }
    }
}

/// Connects to a registered sync root and services kernel callbacks
/// (`FETCH_DATA`, `CANCEL_FETCH_DATA`, `FETCH_PLACEHOLDERS`, `NOTIFY_DELETE`,
/// `NOTIFY_RENAME`). Dropping disconnects the sync root.
pub struct CloudFilterProvider {
    sync_root: PathBuf,
    source: Arc<dyn PlaceholderDataSource>,
    placeholders: Arc<PlaceholderManager>,
    provider_id: String,
    account_id: String,
    metrics: Option<Arc<MetricsCollector>>,
    paused: Arc<AtomicBool>,
    connected: AtomicBool,
    #[cfg(windows)]
    inner: Mutex<Option<Arc<ProviderInner>>>,
    #[cfg(windows)]
    connection_key: Mutex<Option<windows::Win32::Storage::CloudFilters::CF_CONNECTION_KEY>>,
}

impl CloudFilterProvider {
    pub fn new(
        sync_root: impl Into<PathBuf>,
        source: Arc<dyn PlaceholderDataSource>,
        placeholders: Arc<PlaceholderManager>,
        provider_id: impl Into<String>,
        account_id: impl Into<String>,
    ) -> CloudFilterProvider {
        CloudFilterProvider {
            sync_root: sync_root.into(),
            source,
            placeholders,
            provider_id: provider_id.into(),
            account_id: account_id.into(),
            metrics: None,
            paused: Arc::new(AtomicBool::new(false)),
            connected: AtomicBool::new(false),
            #[cfg(windows)]
            inner: Mutex::new(None),
            #[cfg(windows)]
            connection_key: Mutex::new(None),
        }
    }

    pub fn with_metrics(mut self, metrics: Option<Arc<MetricsCollector>>) -> Self {
        self.metrics = metrics;
        self
    }

    pub fn is_connected(&self) -> bool {
        self.connected.load(Ordering::Relaxed)
    }

    pub fn sync_root(&self) -> &Path {
        &self.sync_root
    }

    /// Pauses hydration: in-flight and new fetches report failure to the
    /// kernel instead of streaming (C# `isPaused` gate).
    pub fn set_paused(&self, paused: bool) {
        self.paused.store(paused, Ordering::Relaxed);
    }

    /// Suppresses the next remote delete for `file_id` (the local placeholder
    /// was deleted programmatically, not by the user).
    pub fn suppress_remote_delete(&self, file_id: &str) {
        #[cfg(windows)]
        if let Some(inner) = self.inner.lock().as_ref() {
            inner.suppressed_deletes.insert(file_id.to_string(), ());
        }
    }

    pub fn rename_callback_count(&self) -> i64 {
        #[cfg(windows)]
        if let Some(inner) = self.inner.lock().as_ref() {
            return inner.rename_callback_count.load(Ordering::Relaxed);
        }
        0
    }

    pub fn delete_callback_count(&self) -> i64 {
        #[cfg(windows)]
        if let Some(inner) = self.inner.lock().as_ref() {
            return inner.delete_callback_count.load(Ordering::Relaxed);
        }
        0
    }

    pub fn close_completion_callback_count(&self) -> i64 {
        #[cfg(windows)]
        if let Some(inner) = self.inner.lock().as_ref() {
            return inner
                .close_completion_callback_count
                .load(Ordering::Relaxed);
        }
        0
    }

    /// Connects to the sync root (`CfConnectSyncRoot`). Idempotent.
    pub fn connect(&self) -> Result<()> {
        #[cfg(windows)]
        {
            self.connect_windows()
        }
        #[cfg(not(windows))]
        {
            Err(not_windows("CfConnectSyncRoot"))
        }
    }

    /// Cancels an in-flight fetch by CFAPI `RequestKey`; returns whether one
    /// was active. Also invoked by the kernel `CANCEL_FETCH_DATA` callback.
    pub fn cancel_fetch_request(&self, request_key: i64) -> bool {
        #[cfg(windows)]
        if let Some(inner) = self.inner.lock().as_ref() {
            if let Some(token) = inner.fetches.get(&request_key) {
                token.store(true, Ordering::Relaxed);
                return true;
            }
        }
        false
    }

    /// Disconnects from the sync root (`CfDisconnectSyncRoot`); safe to call
    /// repeatedly. In-flight fetch workers observe cancellation.
    pub fn disconnect(&self) {
        #[cfg(windows)]
        {
            use windows::Win32::Storage::CloudFilters::CfDisconnectSyncRoot;
            let was_connected = self.connected.swap(false, Ordering::Relaxed);
            if let Some(inner) = self.inner.lock().as_ref() {
                for entry in inner.fetches.iter() {
                    entry.value().store(true, Ordering::Relaxed);
                }
            }
            if was_connected {
                if let Some(key) = self.connection_key.lock().take() {
                    let _ = unsafe { CfDisconnectSyncRoot(key) };
                }
            }
        }
        #[cfg(not(windows))]
        {
            self.connected.store(false, Ordering::Relaxed);
        }
    }

    #[cfg(windows)]
    fn connect_windows(&self) -> Result<()> {
        use std::ffi::c_void;
        use windows::core::PCWSTR;
        use windows::Win32::Storage::CloudFilters::{
            CfConnectSyncRoot, CF_CALLBACK_REGISTRATION, CF_CALLBACK_TYPE_CANCEL_FETCH_DATA,
            CF_CALLBACK_TYPE_FETCH_DATA, CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS,
            CF_CALLBACK_TYPE_NONE, CF_CALLBACK_TYPE_NOTIFY_DELETE,
            CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION, CF_CALLBACK_TYPE_NOTIFY_RENAME,
            CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH,
        };

        if self.connected.load(Ordering::Relaxed) {
            return Ok(());
        }

        let inner = Arc::new(ProviderInner {
            source: self.source.clone(),
            placeholders: self.placeholders.clone(),
            provider_id: self.provider_id.clone(),
            account_id: self.account_id.clone(),
            fetches: Arc::new(DashMap::new()),
            suppressed_deletes: Arc::new(DashMap::new()),
            paused: self.paused.clone(),
            metrics: self.metrics.clone(),
            rename_callback_count: AtomicI64::new(0),
            delete_callback_count: AtomicI64::new(0),
            close_completion_callback_count: AtomicI64::new(0),
            last_rename_identity_len: AtomicI64::new(-1),
            last_delete_identity_len: AtomicI64::new(-1),
        });
        let context = Arc::as_ptr(&inner) as *mut c_void;

        let registrations: [CF_CALLBACK_REGISTRATION; 7] = [
            CF_CALLBACK_REGISTRATION {
                Type: CF_CALLBACK_TYPE_FETCH_DATA,
                Callback: Some(on_fetch_data),
            },
            CF_CALLBACK_REGISTRATION {
                Type: CF_CALLBACK_TYPE_CANCEL_FETCH_DATA,
                Callback: Some(on_cancel_fetch_data),
            },
            CF_CALLBACK_REGISTRATION {
                Type: CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS,
                Callback: Some(on_fetch_placeholders),
            },
            CF_CALLBACK_REGISTRATION {
                Type: CF_CALLBACK_TYPE_NOTIFY_DELETE,
                Callback: Some(on_notify_delete),
            },
            CF_CALLBACK_REGISTRATION {
                Type: CF_CALLBACK_TYPE_NOTIFY_RENAME,
                Callback: Some(on_notify_rename),
            },
            CF_CALLBACK_REGISTRATION {
                Type: CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION,
                Callback: Some(on_notify_file_close_completion),
            },
            CF_CALLBACK_REGISTRATION {
                Type: CF_CALLBACK_TYPE_NONE,
                Callback: None,
            },
        ];

        let root_wide = wide_path(&self.sync_root);
        let key = unsafe {
            CfConnectSyncRoot(
                PCWSTR(root_wide.as_ptr()),
                registrations.as_ptr(),
                Some(context),
                CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH,
            )
        }
        .map_err(|e| cf_error("CfConnectSyncRoot", e))?;

        *self.connection_key.lock() = Some(key);
        *self.inner.lock() = Some(inner);
        self.connected.store(true, Ordering::Relaxed);
        Ok(())
    }
}

impl Drop for CloudFilterProvider {
    fn drop(&mut self) {
        self.disconnect();
    }
}

#[cfg(windows)]
unsafe fn inner_from_context(
    info: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_INFO,
) -> Option<&'static ProviderInner> {
    if info.is_null() {
        return None;
    }
    let callback_context = (*info).CallbackContext;
    if callback_context.is_null() {
        return None;
    }
    // The provider owns the Arc<ProviderInner> for its whole connected
    // lifetime; CfDisconnectSyncRoot synchronizes callback quiescence before
    // disconnect() releases our Arc, and fetch workers clone the shared
    // Arcs they need rather than holding this reference.
    Some(&*(callback_context as *const ProviderInner))
}

#[cfg(windows)]
unsafe extern "system" fn on_fetch_data(
    info: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_INFO,
    params: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_PARAMETERS,
) {
    use windows::Win32::Storage::CloudFilters::CF_OPERATION_TYPE_TRANSFER_DATA;

    let Some(inner) = inner_from_context(info) else {
        return;
    };
    let snapshot = snapshot_info(info);
    let (req_offset, req_length) = unsafe {
        (
            (*params).Anonymous.FetchData.RequiredFileOffset,
            (*params).Anonymous.FetchData.RequiredLength,
        )
    };
    let identity = FileIdentity::from_bytes(&snapshot.file_identity);
    if inner.paused.load(Ordering::Relaxed) || identity.is_none() {
        let _ = CF_OPERATION_TYPE_TRANSFER_DATA;
        inner.execute_transfer_data(&snapshot, req_offset, None, false);
        return;
    }
    let identity = identity.expect("checked above");

    // Per-RequestKey cancellation coalescing: supersede any in-flight fetch
    // for the same RequestKey before starting this one.
    let token = Arc::new(AtomicBool::new(false));
    if let Some(previous) = inner.fetches.insert(snapshot.request_key, token.clone()) {
        previous.store(true, Ordering::Relaxed);
    }

    let source = inner.source.clone();
    let fetches = inner.fetches.clone();
    let metrics = inner.metrics.clone();
    let request_key = snapshot.request_key;
    let _ = std::thread::Builder::new()
        .name("sora-cf-fetch".to_string())
        .spawn(move || {
            let started = std::time::Instant::now();
            if let Some(m) = &metrics {
                m.increment_active_transfers();
            }
            let mut cursor = req_offset;
            let mut remaining = req_length.max(0);
            let mut failed = false;
            while remaining > 0 {
                if token.load(Ordering::Relaxed) {
                    failed = true;
                    break;
                }
                let to_read = remaining.min(FETCH_CHUNK_BYTES);
                match source.fetch_range(&identity, cursor, to_read) {
                    Ok(data) if !data.is_empty() => {
                        // execute_transfer_data needs an inner; use a
                        // lightweight static-free helper via a temp shim:
                        transfer_chunk(&snapshot, cursor, &data);
                        cursor += data.len() as i64;
                        remaining -= data.len() as i64;
                    }
                    Ok(_) => {
                        // Short/empty read before EOF: report failure for the
                        // outstanding range (never hang the kernel read).
                        failed = remaining > 0;
                        break;
                    }
                    Err(e) => {
                        tracing::warn!(error = %e, file_id = %identity.file_id, "fetch_range failed");
                        failed = true;
                        break;
                    }
                }
            }
            if failed && remaining > 0 {
                transfer_chunk(&snapshot, cursor, &[]);
            }
            if let Some(m) = &metrics {
                let transferred = (req_length.max(0) - remaining.max(0)).max(0) as u64;
                if transferred > 0 {
                    m.record_cloud_download(transferred);
                }
                m.record_read_latency(started.elapsed().as_secs_f64() * 1000.0);
                m.decrement_active_transfers();
            }
            // Release only THIS fetch's token entry (never a coalesced newer one).
            let fetches_clone = fetches.clone();
            fetches_clone.remove_if(&request_key, |_, v| Arc::ptr_eq(v, &token));
        });
}

/// `CfExecute(TRANSFER_DATA)` without needing `&ProviderInner` (fetch workers
/// outlive the callback; they own a `CallbackSnapshot` copy).
#[cfg(windows)]
fn transfer_chunk(snapshot: &CallbackSnapshot, offset: i64, data: &[u8]) {
    use windows::Win32::Foundation::NTSTATUS;
    use windows::Win32::Storage::CloudFilters::{
        CfExecute, CF_OPERATION_PARAMETERS, CF_OPERATION_PARAMETERS_0_6,
        CF_OPERATION_TRANSFER_DATA_FLAG_NONE, CF_OPERATION_TYPE_TRANSFER_DATA,
    };

    let op_info = create_operation_info(snapshot, CF_OPERATION_TYPE_TRANSFER_DATA);
    let mut op_params = CF_OPERATION_PARAMETERS::default();
    let success = !data.is_empty();
    unsafe {
        let td = &mut op_params.Anonymous.TransferData;
        td.Flags = CF_OPERATION_TRANSFER_DATA_FLAG_NONE;
        td.CompletionStatus = NTSTATUS(if success { 0 } else { STATUS_UNSUCCESSFUL });
        td.Buffer = if data.is_empty() {
            std::ptr::null()
        } else {
            data.as_ptr() as *const std::ffi::c_void
        };
        td.Offset = offset;
        td.Length = data.len() as i64;
    }
    op_params.ParamSize = op_param_size::<CF_OPERATION_PARAMETERS_0_6>();
    if let Err(e) = unsafe { CfExecute(&op_info, &mut op_params) } {
        tracing::warn!(error = %e, offset, "CfExecute(TRANSFER_DATA) failed");
    }
}

#[cfg(windows)]
unsafe extern "system" fn on_cancel_fetch_data(
    info: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_INFO,
    _params: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_PARAMETERS,
) {
    let Some(inner) = inner_from_context(info) else {
        return;
    };
    let request_key = (*info).RequestKey;
    if let Some(token) = inner.fetches.get(&request_key) {
        token.store(true, Ordering::Relaxed);
    }
}

#[cfg(windows)]
unsafe extern "system" fn on_fetch_placeholders(
    info: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_INFO,
    _params: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_PARAMETERS,
) {
    let Some(inner) = inner_from_context(info) else {
        return;
    };
    let snapshot = snapshot_info(info);
    let folder_identity = FileIdentity::from_bytes(&snapshot.file_identity);
    let folder_path = PathBuf::from(resolve_local_path(
        &snapshot.volume_dos_name,
        &snapshot.normalized_path,
    ));
    let source = inner.source.clone();
    let placeholders = inner.placeholders.clone();
    let provider_id = inner.provider_id.clone();
    let account_id = inner.account_id.clone();
    // Completion needs &ProviderInner for the execute helper; capture the
    // snapshot plus a cloned Arc<ProviderInner> via the fetches-sidecar
    // fields. Simplest correct approach: run inline on a worker thread that
    // temporarily reconstructs execution from the snapshot.
    let _ = std::thread::Builder::new()
        .name("sora-cf-fetch-placeholders".to_string())
        .spawn(move || {
            let success = match source.list_folder(folder_identity.as_ref(), &folder_path) {
                Ok(items) => match placeholders.create_placeholders(
                    &folder_path,
                    &provider_id,
                    &account_id,
                    &items,
                ) {
                    Ok(_) => true,
                    Err(e) => {
                        tracing::warn!(error = %e, "create_placeholders during FETCH_PLACEHOLDERS failed");
                        false
                    }
                },
                Err(e) => {
                    tracing::warn!(error = %e, "list_folder during FETCH_PLACEHOLDERS failed");
                    false
                }
            };
            execute_placeholders_snapshot(&snapshot, success);
        });
}

#[cfg(windows)]
fn execute_placeholders_snapshot(snapshot: &CallbackSnapshot, success: bool) {
    use windows::Win32::Foundation::NTSTATUS;
    use windows::Win32::Storage::CloudFilters::{
        CfExecute, CF_OPERATION_PARAMETERS, CF_OPERATION_PARAMETERS_0_7,
        CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS, CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS,
    };

    let op_info = create_operation_info(snapshot, CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS);
    let mut op_params = CF_OPERATION_PARAMETERS::default();
    unsafe {
        let tp = &mut op_params.Anonymous.TransferPlaceholders;
        tp.Flags = CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS(2);
        tp.CompletionStatus = NTSTATUS(if success { 0 } else { STATUS_UNSUCCESSFUL });
    }
    op_params.ParamSize = op_param_size::<CF_OPERATION_PARAMETERS_0_7>();
    if let Err(e) = unsafe { CfExecute(&op_info, &mut op_params) } {
        tracing::warn!(error = %e, success, "CfExecute(TRANSFER_PLACEHOLDERS) failed");
    }
}

#[cfg(windows)]
unsafe extern "system" fn on_notify_delete(
    info: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_INFO,
    _params: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_PARAMETERS,
) {
    use windows::Win32::Storage::CloudFilters::CF_OPERATION_TYPE_ACK_DELETE;

    let Some(inner) = inner_from_context(info) else {
        return;
    };
    inner.delete_callback_count.fetch_add(1, Ordering::Relaxed);
    inner
        .last_delete_identity_len
        .store((*info).FileIdentityLength as i64, Ordering::Relaxed);
    let snapshot = snapshot_info(info);
    let Some(identity) = FileIdentity::from_bytes(&snapshot.file_identity) else {
        return;
    };
    let source = inner.source.clone();
    let suppressed = inner.suppressed_deletes.clone();
    let _ = std::thread::Builder::new()
        .name("sora-cf-notify-delete".to_string())
        .spawn(move || {
            let success = if suppressed.remove(&identity.file_id).is_some() {
                true
            } else {
                source.on_delete(&identity).is_ok()
            };
            execute_ack_snapshot(&snapshot, CF_OPERATION_TYPE_ACK_DELETE, success);
        });
}

#[cfg(windows)]
unsafe extern "system" fn on_notify_rename(
    info: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_INFO,
    params: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_PARAMETERS,
) {
    use windows::Win32::Storage::CloudFilters::CF_OPERATION_TYPE_ACK_RENAME;

    let Some(inner) = inner_from_context(info) else {
        return;
    };
    inner.rename_callback_count.fetch_add(1, Ordering::Relaxed);
    inner
        .last_rename_identity_len
        .store((*info).FileIdentityLength as i64, Ordering::Relaxed);
    let snapshot = snapshot_info(info);
    let Some(identity) = FileIdentity::from_bytes(&snapshot.file_identity) else {
        return;
    };
    let target_raw = unsafe { (*params).Anonymous.Rename.TargetPath };
    let target_string = if target_raw.is_null() {
        String::new()
    } else {
        target_raw.to_string().unwrap_or_default()
    };
    let target_path = PathBuf::from(resolve_local_path(
        &snapshot.volume_dos_name,
        &target_string,
    ));
    let source = inner.source.clone();
    let _ = std::thread::Builder::new()
        .name("sora-cf-notify-rename".to_string())
        .spawn(move || {
            let success = source.on_rename(&identity, &target_path).is_ok();
            execute_ack_snapshot(&snapshot, CF_OPERATION_TYPE_ACK_RENAME, success);
        });
}

#[cfg(windows)]
unsafe extern "system" fn on_notify_file_close_completion(
    info: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_INFO,
    params: *const windows::Win32::Storage::CloudFilters::CF_CALLBACK_PARAMETERS,
) {
    use windows::Win32::Storage::CloudFilters::CF_CALLBACK_CLOSE_COMPLETION_FLAG_DELETED;

    let inner = &*((*info).CallbackContext as *const ProviderInner);
    inner
        .close_completion_callback_count
        .fetch_add(1, Ordering::Relaxed);

    if (*info).FileIdentityLength == 0 {
        return;
    }

    // Ignore close-after-delete; NOTIFY_DELETE owns remote deletion.
    let flags = (*params).Anonymous.CloseCompletion.Flags;
    if (flags & CF_CALLBACK_CLOSE_COMPLETION_FLAG_DELETED).0 != 0 {
        return;
    }

    let snapshot = snapshot_info(info);
    let Some(identity) = FileIdentity::from_bytes(&snapshot.file_identity) else {
        return;
    };

    let local_path = PathBuf::from(resolve_local_path(
        &snapshot.volume_dos_name,
        &snapshot.normalized_path,
    ));
    let source = inner.source.clone();
    let placeholders = inner.placeholders.clone();
    let _ = std::thread::Builder::new()
        .name("sora-cf-notify-close".to_string())
        .spawn(move || {
            // Re-entrancy guard: skip placeholders already marked IN_SYNC.
            if placeholders.is_placeholder_in_sync(&local_path) {
                return;
            }
            source.on_file_close(&identity, &local_path);
        });
}

#[cfg(windows)]
fn execute_ack_snapshot(
    snapshot: &CallbackSnapshot,
    op_type: windows::Win32::Storage::CloudFilters::CF_OPERATION_TYPE,
    success: bool,
) {
    use windows::Win32::Foundation::NTSTATUS;
    use windows::Win32::Storage::CloudFilters::{
        CfExecute, CF_OPERATION_PARAMETERS, CF_OPERATION_PARAMETERS_0_2,
        CF_OPERATION_PARAMETERS_0_3, CF_OPERATION_TYPE_ACK_DELETE,
    };

    let op_info = create_operation_info(snapshot, op_type);
    let mut op_params = CF_OPERATION_PARAMETERS::default();
    let param_size = {
        let status = NTSTATUS(if success { 0 } else { STATUS_ACCESS_DENIED });
        if op_type == CF_OPERATION_TYPE_ACK_DELETE {
            op_params.Anonymous.AckDelete.CompletionStatus = status;
            std::mem::size_of::<CF_OPERATION_PARAMETERS_0_2>()
        } else {
            op_params.Anonymous.AckRename.CompletionStatus = status;
            std::mem::size_of::<CF_OPERATION_PARAMETERS_0_3>()
        }
    };
    op_params.ParamSize =
        (std::mem::offset_of!(CF_OPERATION_PARAMETERS, Anonymous) + param_size) as u32;
    if let Err(e) = unsafe { CfExecute(&op_info, &mut op_params) } {
        tracing::warn!(error = %e, success, "CfExecute(ACK) failed");
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn unique_temp_dir(test_name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sora-engine-fs-{test_name}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).expect("create temp dir");
        dir
    }

    #[test]
    fn sanitize_and_unique_names() {
        assert_eq!(sanitize_file_name("a/b:c*d?.txt"), "a_b_c_d_.txt");
        assert_eq!(sanitize_file_name(""), "untitled");
        assert_eq!(sanitize_file_name("name...  "), "name");
        let mut taken: HashSet<String> = HashSet::new();
        taken.insert("file.txt".to_string());
        assert_eq!(
            ensure_unique_batch_name("file.txt", "abcdef123", &taken),
            "file (abcdef).txt"
        );
    }

    #[test]
    fn file_identity_json_roundtrip_pascal_case() {
        let identity = FileIdentity {
            provider_id: "gcs".to_string(),
            account_id: "acct-1".to_string(),
            file_id: "file-9".to_string(),
            is_encrypted: true,
            plaintext_size: 42,
            file_salt_base64: Some("c2FsdA==".to_string()),
            generation: Some("7".to_string()),
        };
        let bytes = identity.to_bytes();
        let text = String::from_utf8(bytes.clone()).expect("utf8");
        assert!(text.contains("\"ProviderId\":\"gcs\""), "{text}");
        assert!(text.contains("\"FileId\":\"file-9\""), "{text}");
        assert!(text.contains("\"PlaintextSize\":42"), "{text}");
        assert_eq!(FileIdentity::from_bytes(&bytes), Some(identity));
        assert_eq!(FileIdentity::from_bytes(b""), None);
        assert_eq!(FileIdentity::from_bytes(b"not json"), None);
    }

    #[test]
    fn walk_populated_folders_safe_basic_tree() {
        let root = unique_temp_dir("walk");
        std::fs::create_dir_all(root.join("a/b")).expect("mkdir");
        std::fs::create_dir_all(root.join("c")).expect("mkdir");
        std::fs::write(root.join("a/file.txt"), b"x").expect("write");
        let manager = PlaceholderManager::new();
        let walked = manager.walk_populated_folders_safe(&root);
        let mut names: Vec<String> = walked
            .iter()
            .map(|p| {
                p.strip_prefix(&root)
                    .unwrap_or(p)
                    .to_string_lossy()
                    .replace('\\', "/")
            })
            .collect();
        names.sort();
        assert_eq!(
            names,
            vec![
                "".to_string(),
                "a".to_string(),
                "a/b".to_string(),
                "c".to_string()
            ]
        );
        assert!(manager
            .walk_populated_folders_safe(&root.join("missing"))
            .is_empty());
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn hydration_status_of_regular_file() {
        let root = unique_temp_dir("status");
        let file = root.join("local.txt");
        std::fs::write(&file, b"local-bytes").expect("write");
        let manager = PlaceholderManager::new();
        let status = manager.get_hydration_status(&file);
        assert!(status.exists);
        assert!(!status.is_placeholder);
        assert!(status.is_fully_hydrated);
        assert_eq!(status.file_size, 11);
        assert!(!manager.get_hydration_status(&root.join("nope")).exists);
        assert!(manager.try_read_file_identity(&file).is_none());
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn resolve_local_path_cases() {
        assert_eq!(
            resolve_local_path("C:", "\\Users\\HP\\SoraDrive\\a.txt"),
            "C:\\Users\\HP\\SoraDrive\\a.txt"
        );
        assert_eq!(resolve_local_path("D:\\", "file.txt"), "D:\\file.txt");
    }

    /// Live CFAPI round-trip through `cldflt.sys`: register a temp sync root,
    /// create a placeholder, connect, stream bytes through the provider
    /// callback, hydrate + pin, unpin, dehydrate, and unregister cleanly.
    /// A `Drop` guard guarantees unregistration even on assertion failure.
    #[cfg(windows)]
    #[test]
    fn live_cfapi_register_placeholder_hydrate_roundtrip() {
        struct MemorySource {
            files: DashMap<String, Vec<u8>>,
        }

        impl PlaceholderDataSource for MemorySource {
            fn fetch_range(
                &self,
                identity: &FileIdentity,
                offset: i64,
                length: i64,
            ) -> Result<Vec<u8>> {
                let data = self
                    .files
                    .get(&identity.file_id)
                    .map(|r| r.clone())
                    .ok_or_else(|| SoraError::NotFound(identity.file_id.clone()))?;
                let start = offset.max(0) as usize;
                if start >= data.len() {
                    return Ok(Vec::new());
                }
                let end = (start + length.max(0) as usize).min(data.len());
                Ok(data[start..end].to_vec())
            }

            fn list_folder(
                &self,
                _folder_identity: Option<&FileIdentity>,
                _folder_path: &Path,
            ) -> Result<Vec<PlaceholderItem>> {
                Ok(Vec::new())
            }
        }

        struct SyncRootGuard {
            registrar: SyncRootRegistrar,
            root: PathBuf,
            registered: bool,
        }

        impl Drop for SyncRootGuard {
            fn drop(&mut self) {
                if self.registered {
                    // Best-effort placeholder cleanup, then unregister.
                    let _ = std::fs::remove_file(self.root.join("hello.txt"));
                    let _ = self.registrar.unregister_sync_root(&self.root);
                }
                let _ = std::fs::remove_dir_all(&self.root);
            }
        }

        let root = unique_temp_dir("live");
        let registrar = SyncRootRegistrar::new();
        let mut guard = SyncRootGuard {
            registrar: SyncRootRegistrar::new(),
            root: root.clone(),
            registered: false,
        };

        registrar
            .register_sync_root(&root)
            .expect("CfRegisterSyncRoot on temp dir");
        guard.registered = true;

        // Idempotency: registering again must succeed without error.
        registrar
            .register_sync_root(&root)
            .expect("re-register must be idempotent");

        let content: Vec<u8> = (0..8192u32).map(|i| (i % 251) as u8).collect();
        let source = Arc::new(MemorySource {
            files: DashMap::new(),
        });
        source
            .files
            .insert("file-hello".to_string(), content.clone());

        let placeholders = Arc::new(PlaceholderManager::new());
        let provider = CloudFilterProvider::new(
            root.clone(),
            source.clone() as Arc<dyn PlaceholderDataSource>,
            placeholders.clone(),
            "test-provider",
            "test-account",
        );
        provider.connect().expect("CfConnectSyncRoot");

        let created = placeholders
            .create_placeholders(
                &root,
                "test-provider",
                "test-account",
                &[PlaceholderItem::file(
                    "file-hello",
                    "hello.txt",
                    content.len() as i64,
                )],
            )
            .expect("CfCreatePlaceholders");
        assert_eq!(created, 1);

        let path = root.join("hello.txt");
        let before = placeholders.get_hydration_status(&path);
        assert!(before.exists, "placeholder must exist: {before:?}");
        assert!(
            before.is_placeholder,
            "must be a CF placeholder: {before:?}"
        );
        assert_eq!(before.file_size, content.len() as i64);

        let identity = placeholders
            .try_read_file_identity(&path)
            .expect("identity readable from placeholder");
        assert_eq!(identity.file_id, "file-hello");
        assert_eq!(identity.provider_id, "test-provider");

        // Streaming read through cldflt.sys -> FETCH_DATA callback.
        let read_back = std::fs::read(&path).expect("read placeholder streams provider bytes");
        assert_eq!(
            read_back, content,
            "streamed bytes must match provider content"
        );

        // Hydrate (fetches any remaining range) + pin.
        placeholders
            .hydrate_file(&path)
            .expect("CfHydratePlaceholder + pin");
        assert!(placeholders.is_pinned(&path));
        let hydrated = placeholders.get_hydration_status(&path);
        assert!(
            hydrated.is_fully_hydrated,
            "after hydrate the placeholder must be fully resident: {hydrated:?}"
        );

        // Unpin, then dehydrate (pinned files cannot dehydrate).
        placeholders
            .unpin_file(&path)
            .expect("CfSetPinState UNPINNED");
        assert!(!placeholders.is_pinned(&path));
        placeholders
            .dehydrate_file(&path)
            .expect("CfDehydratePlaceholder after unpin");
        let dehydrated = placeholders.get_hydration_status(&path);
        assert!(
            !dehydrated.is_fully_hydrated,
            "after dehydrate resident data must be gone: {dehydrated:?}"
        );

        // Clean shutdown: disconnect, remove placeholder, unregister.
        provider.disconnect();
        drop(provider);
        std::fs::remove_file(&path).expect("remove placeholder");
        registrar
            .unregister_sync_root(&root)
            .expect("CfUnregisterSyncRoot");
        guard.registered = false;
        let _ = std::fs::remove_dir_all(&root);
    }
}
