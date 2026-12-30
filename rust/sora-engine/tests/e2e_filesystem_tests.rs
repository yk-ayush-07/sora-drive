//! Stage 2A / TEST 2 — live Windows Cloud Filter (`cldflt.sys`) filesystem
//! end-to-end validation for [`sora_engine::filesystem::CloudFilterProvider`].
//!
//! Every test mounts a *real, isolated* CFAPI sync root under
//! `%TEMP%\sora-fs-e2e-*` using `CfRegisterSyncRoot` + `CfConnectSyncRoot`
//! (never `StorageProviderSyncRootManager.Register`, never WinFsp). A `Drop`
//! guard removes placeholders, unregisters the sync root and deletes the temp
//! tree even when an assertion panics.
//!
//! Output is machine-readable: every validation item prints
//! `RESULT|<item>|<PASS|PARTIAL|FAIL|NOT TESTED>|<detail>` so the written
//! report can quote exact evidence. `EVIDENCE|...` lines carry raw
//! observations (hashes, callback counts, Win32 errors).
//!
//! Run single-threaded so CFAPI registrations never contend:
//! `cargo test --test e2e_filesystem_tests -- --test-threads=1 --nocapture`

#![cfg(windows)]

use std::collections::BTreeSet;
use std::fs::{File, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicI64, AtomicU64, Ordering};
use std::sync::{Arc, Barrier, Mutex};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use dashmap::DashMap;
use sha2::{Digest, Sha256};

use sora_engine::error::{Result, SoraError};
use sora_engine::filesystem::{
    CloudFilterProvider, FileIdentity, PlaceholderDataSource, PlaceholderItem, PlaceholderManager,
    SyncRootRegistrar,
};

const PROVIDER_ID: &str = "sora-e2e";
const ACCOUNT_ID: &str = "e2e-account";
const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x0000_0400;
const FILE_ATTRIBUTE_OFFLINE: u32 = 0x0000_1000;
const FILE_ATTRIBUTE_PINNED: u32 = 0x0008_0000;
const FILE_ATTRIBUTE_UNPINNED: u32 = 0x0010_0000;
const ERROR_SHARING_VIOLATION: i32 = 32;

// ---------------------------------------------------------------------------
// Reporting helpers
// ---------------------------------------------------------------------------

fn report(item: &str, verdict: &str, detail: impl AsRef<str>) {
    println!("RESULT|{item}|{verdict}|{}", detail.as_ref());
}

fn evidence(item: &str, detail: impl AsRef<str>) {
    println!("EVIDENCE|{item}|{}", detail.as_ref());
}

// ---------------------------------------------------------------------------
// Deterministic data + hashing helpers
// ---------------------------------------------------------------------------

fn pattern(len: usize, seed: u64) -> Vec<u8> {
    let mut x = seed | 1;
    let mut out = Vec::with_capacity(len + 8);
    while out.len() < len {
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        out.extend_from_slice(&x.to_le_bytes());
    }
    out.truncate(len);
    out
}

fn sha256_hex(data: &[u8]) -> String {
    hex::encode(Sha256::digest(data))
}

fn file_sha256(path: &Path) -> String {
    let bytes = std::fs::read(path)
        .unwrap_or_else(|e| panic!("read {} for hashing failed: {e}", path.display()));
    sha256_hex(&bytes)
}

fn assert_bytes_eq(label: &str, expected: &[u8], actual: &[u8]) {
    assert_eq!(
        expected.len(),
        actual.len(),
        "{label}: length mismatch expected={} actual={}",
        expected.len(),
        actual.len()
    );
    if expected != actual {
        let pos = expected
            .iter()
            .zip(actual.iter())
            .position(|(a, b)| a != b)
            .unwrap_or(0);
        panic!(
            "{label}: byte mismatch at offset {pos} (expected 0x{:02x}, actual 0x{:02x}); \
             sha256(expected)={} sha256(actual)={}",
            expected[pos],
            actual[pos],
            sha256_hex(expected),
            sha256_hex(actual)
        );
    }
}

fn assert_file_matches(path: &Path, expected: &[u8], label: &str) {
    let actual = std::fs::read(path)
        .unwrap_or_else(|e| panic!("{label}: read {} failed: {e}", path.display()));
    assert_bytes_eq(label, expected, &actual);
    evidence(
        label,
        format!(
            "path={} size={} sha256={}",
            path.display(),
            actual.len(),
            sha256_hex(&actual)
        ),
    );
}

fn read_names(dir: &Path) -> Vec<String> {
    let mut names: Vec<String> = std::fs::read_dir(dir)
        .unwrap_or_else(|e| panic!("read_dir {} failed: {e}", dir.display()))
        .flatten()
        .map(|e| e.file_name().to_string_lossy().to_string())
        .collect();
    names.sort();
    names
}

fn wait_for(timeout: Duration, mut cond: impl FnMut() -> bool) -> bool {
    let start = Instant::now();
    loop {
        if cond() {
            return true;
        }
        if start.elapsed() >= timeout {
            return cond();
        }
        std::thread::sleep(Duration::from_millis(25));
    }
}

/// Runs a `cmd.exe` builtin in a *separate process* (cldflt suppresses
/// NOTIFY_RENAME / NOTIFY_DELETE / FETCH_PLACEHOLDERS callbacks for the
/// provider's own PID). `raw_arg` appends the command line verbatim; passing
/// it as a normal `arg` makes Rust quote the whole string (including its own
/// quotes), which cmd parses as invalid syntax.
fn cmd_run(command_line: &str) -> std::process::Output {
    use std::os::windows::process::CommandExt;
    let output = std::process::Command::new("cmd.exe")
        .args(["/d", "/c"])
        .raw_arg(command_line)
        .output()
        .unwrap_or_else(|e| panic!("spawn cmd.exe /c {command_line:?} failed: {e}"));
    evidence(
        "external_process",
        format!(
            "cmdline={command_line:?} exit={:?} stdout={:?} stderr={:?}",
            output.status.code(),
            String::from_utf8_lossy(&output.stdout),
            String::from_utf8_lossy(&output.stderr)
        ),
    );
    output
}

fn norm_path(path: &Path) -> String {
    path.to_string_lossy()
        .replace('/', "\\")
        .trim_end_matches('\\')
        .to_lowercase()
}

fn filetime_from_unix_secs(secs: i64) -> i64 {
    const EPOCH_DIFF_SECS: i64 = 11_644_473_600;
    (secs + EPOCH_DIFF_SECS) * 10_000_000
}

fn unix_secs_of(time: SystemTime) -> i64 {
    match time.duration_since(UNIX_EPOCH) {
        Ok(d) => d.as_secs() as i64,
        Err(_) => -1,
    }
}

fn verbatim_path(path: &Path) -> PathBuf {
    let text = path.to_string_lossy();
    if text.starts_with(r"\\?\") {
        PathBuf::from(text.to_string())
    } else {
        PathBuf::from(format!(r"\\?\{text}"))
    }
}

fn item_file(id: &str, name: &str, size: i64) -> PlaceholderItem {
    PlaceholderItem {
        id: id.to_string(),
        name: name.to_string(),
        size,
        ..PlaceholderItem::default()
    }
}

fn item_folder(id: &str, name: &str) -> PlaceholderItem {
    PlaceholderItem {
        id: id.to_string(),
        name: name.to_string(),
        is_folder: true,
        ..PlaceholderItem::default()
    }
}

// ---------------------------------------------------------------------------
// In-memory remote source driven by the live CFAPI callbacks
// ---------------------------------------------------------------------------

#[derive(Default)]
struct TestSource {
    files: DashMap<String, Arc<Vec<u8>>>,
    folders: DashMap<String, Vec<PlaceholderItem>>,
    deleted: DashMap<String, ()>,
    renamed: DashMap<String, PathBuf>,
    fetch_calls: AtomicI64,
    fetch_bytes: AtomicI64,
    folder_list_calls: AtomicI64,
    delete_handler_calls: AtomicI64,
    rename_handler_calls: AtomicI64,
    fail_fetch: AtomicBool,
    fail_delete: AtomicBool,
    fail_rename: AtomicBool,
    fetch_log: Mutex<Vec<String>>,
    folder_log: Mutex<Vec<String>>,
}

impl TestSource {
    fn add(&self, id: &str, data: &Arc<Vec<u8>>) {
        self.files.insert(id.to_string(), data.clone());
    }

    fn fetch_log_tail(&self, n: usize) -> Vec<String> {
        let log = self.fetch_log.lock().unwrap();
        log.iter().rev().take(n).rev().cloned().collect()
    }
}

impl PlaceholderDataSource for TestSource {
    fn fetch_range(&self, identity: &FileIdentity, offset: i64, length: i64) -> Result<Vec<u8>> {
        self.fetch_calls.fetch_add(1, Ordering::SeqCst);
        {
            let mut log = self.fetch_log.lock().unwrap();
            if log.len() < 2000 {
                log.push(format!("{}@{}+{}", identity.file_id, offset, length));
            }
        }
        if self.fail_fetch.load(Ordering::SeqCst) {
            return Err(SoraError::Internal("injected fetch failure".to_string()));
        }
        let data = self
            .files
            .get(&identity.file_id)
            .map(|entry| entry.clone())
            .ok_or_else(|| {
                SoraError::NotFound(format!("no remote data for file_id {}", identity.file_id))
            })?;
        if offset < 0 {
            return Err(SoraError::InvalidArgument(format!(
                "negative fetch offset {offset}"
            )));
        }
        let start = offset as usize;
        if start >= data.len() {
            return Ok(Vec::new());
        }
        let end = start.saturating_add(length.max(0) as usize).min(data.len());
        self.fetch_bytes
            .fetch_add((end - start) as i64, Ordering::SeqCst);
        Ok(data[start..end].to_vec())
    }

    fn list_folder(
        &self,
        folder_identity: Option<&FileIdentity>,
        folder_path: &Path,
    ) -> Result<Vec<PlaceholderItem>> {
        self.folder_list_calls.fetch_add(1, Ordering::SeqCst);
        let key = folder_identity
            .map(|id| id.file_id.clone())
            .unwrap_or_else(|| "__root__".to_string());
        {
            let mut log = self.folder_log.lock().unwrap();
            if log.len() < 200 {
                log.push(format!("{key} => {}", folder_path.display()));
            }
        }
        Ok(self
            .folders
            .get(&key)
            .map(|items| items.clone())
            .unwrap_or_default())
    }

    fn on_delete(&self, identity: &FileIdentity) -> Result<()> {
        self.delete_handler_calls.fetch_add(1, Ordering::SeqCst);
        self.deleted.insert(identity.file_id.clone(), ());
        if self.fail_delete.load(Ordering::SeqCst) {
            Err(SoraError::Internal("injected delete failure".to_string()))
        } else {
            Ok(())
        }
    }

    fn on_rename(&self, identity: &FileIdentity, target_path: &Path) -> Result<()> {
        self.rename_handler_calls.fetch_add(1, Ordering::SeqCst);
        self.renamed
            .insert(identity.file_id.clone(), target_path.to_path_buf());
        if self.fail_rename.load(Ordering::SeqCst) {
            Err(SoraError::Internal("injected rename failure".to_string()))
        } else {
            Ok(())
        }
    }
}

// ---------------------------------------------------------------------------
// Isolated live sync-root mount with a panic-safe Drop guard
// ---------------------------------------------------------------------------

static ROOT_COUNTER: AtomicU64 = AtomicU64::new(0);

fn unique_root(tag: &str) -> PathBuf {
    let temp = std::env::temp_dir();
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    let root = temp.join(format!(
        "sora-fs-e2e-{tag}-{}-{}-{nanos}",
        std::process::id(),
        ROOT_COUNTER.fetch_add(1, Ordering::SeqCst)
    ));
    assert!(
        root.starts_with(&temp),
        "sync root must stay inside %TEMP%: {}",
        root.display()
    );
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(&root).expect("create isolated sync root");
    root
}

struct Mount {
    root: PathBuf,
    registrar: SyncRootRegistrar,
    placeholders: Arc<PlaceholderManager>,
    source: Arc<TestSource>,
    provider: Option<CloudFilterProvider>,
    registered: bool,
}

impl Mount {
    fn new(tag: &str) -> Mount {
        let root = unique_root(tag);
        println!("\n[E2E] mount tag={tag} root={}", root.display());
        let registrar = SyncRootRegistrar::new();
        registrar
            .register_sync_root(&root)
            .unwrap_or_else(|e| panic!("CfRegisterSyncRoot({}) failed: {e}", root.display()));
        let source = Arc::new(TestSource::default());
        let placeholders = Arc::new(PlaceholderManager::new());
        let provider = CloudFilterProvider::new(
            root.clone(),
            source.clone() as Arc<dyn PlaceholderDataSource>,
            placeholders.clone(),
            PROVIDER_ID,
            ACCOUNT_ID,
        );
        provider
            .connect()
            .unwrap_or_else(|e| panic!("CfConnectSyncRoot({}) failed: {e}", root.display()));
        Mount {
            root,
            registrar,
            placeholders,
            source,
            provider: Some(provider),
            registered: true,
        }
    }

    fn provider(&self) -> &CloudFilterProvider {
        self.provider.as_ref().expect("provider present")
    }

    fn create_in(&self, dir: &Path, items: &[PlaceholderItem]) -> usize {
        self.placeholders
            .create_placeholders(dir, PROVIDER_ID, ACCOUNT_ID, items)
            .unwrap_or_else(|e| panic!("CfCreatePlaceholders in {} failed: {e}", dir.display()))
    }

    fn create_file(&self, dir: &Path, id: &str, name: &str, data: &Arc<Vec<u8>>) -> PathBuf {
        self.source.add(id, data);
        let created = self.create_in(dir, &[item_file(id, name, data.len() as i64)]);
        assert_eq!(
            created,
            1,
            "expected one placeholder created in {}",
            dir.display()
        );
        dir.join(name)
    }

    fn path(&self, rel: &str) -> PathBuf {
        self.root.join(rel)
    }

    fn status(&self, path: &Path) -> sora_engine::filesystem::HydrationStatus {
        self.placeholders.get_hydration_status(path)
    }

    fn in_sync(&self, path: &Path) -> bool {
        self.placeholders.is_placeholder_in_sync(path)
    }

    /// Clean mount -> disconnect -> remount lifecycle on the same sync root.
    fn remount(&mut self) {
        if let Some(provider) = self.provider.take() {
            provider.disconnect();
            drop(provider);
        }
        let provider = CloudFilterProvider::new(
            self.root.clone(),
            self.source.clone() as Arc<dyn PlaceholderDataSource>,
            self.placeholders.clone(),
            PROVIDER_ID,
            ACCOUNT_ID,
        );
        provider
            .connect()
            .unwrap_or_else(|e| panic!("remount CfConnectSyncRoot failed: {e}"));
        self.provider = Some(provider);
    }
}

impl Drop for Mount {
    fn drop(&mut self) {
        if let Some(provider) = self.provider.take() {
            provider.disconnect();
            drop(provider);
        }
        if !self.registered {
            let _ = std::fs::remove_dir_all(&self.root);
            return;
        }
        let mut cleaned = false;
        for _ in 0..40 {
            match std::fs::remove_dir_all(&self.root) {
                Ok(()) => {
                    cleaned = true;
                    break;
                }
                Err(_) => std::thread::sleep(Duration::from_millis(50)),
            }
        }
        if !cleaned {
            let leftover = std::fs::read_dir(&self.root)
                .map(|rd| {
                    rd.flatten()
                        .map(|e| e.file_name().to_string_lossy().to_string())
                        .collect::<Vec<_>>()
                })
                .unwrap_or_else(|_| Vec::new());
            eprintln!(
                "[E2E] cleanup warning: could not remove {} (leftover={leftover:?})",
                self.root.display()
            );
        }
        if let Err(e) = self.registrar.unregister_sync_root(&self.root) {
            eprintln!(
                "[E2E] cleanup error: CfUnregisterSyncRoot({}) failed: {e}",
                self.root.display()
            );
        }
        self.registered = false;
        let _ = std::fs::remove_dir_all(&self.root);
        println!(
            "[E2E] unmount+unregister complete root={}",
            self.root.display()
        );
    }
}

// ---------------------------------------------------------------------------
// Win32 memory-mapping probe (CreateFileMappingW / MapViewOfFile)
// ---------------------------------------------------------------------------

/// Maps `path` read-only through Win32 and copies the mapped view out.
/// Returns `Err((win32_code, message))` on any Win32 failure.
fn mmap_read(path: &Path) -> std::result::Result<Vec<u8>, (i32, String)> {
    use std::os::windows::io::AsRawHandle;

    use windows::core::PCWSTR;
    use windows::Win32::Foundation::{CloseHandle, HANDLE};
    use windows::Win32::System::Memory::{
        CreateFileMappingW, MapViewOfFile, UnmapViewOfFile, FILE_MAP_READ, PAGE_READONLY,
    };

    fn win32_code(error: &windows::core::Error) -> i32 {
        (error.code().0 as u32 & 0xFFFF) as i32
    }

    let file = File::open(path).map_err(|e| {
        (
            e.raw_os_error().unwrap_or(-1),
            format!("CreateFile/File::open failed: {e}"),
        )
    })?;
    let len = file
        .metadata()
        .map_err(|e| (-1, format!("metadata failed: {e}")))?
        .len() as usize;
    if len == 0 {
        return Ok(Vec::new());
    }
    let handle = HANDLE(file.as_raw_handle());
    let mapping = unsafe { CreateFileMappingW(handle, None, PAGE_READONLY, 0, 0, PCWSTR::null()) }
        .map_err(|e| (win32_code(&e), format!("CreateFileMappingW failed: {e}")))?;
    let view = unsafe { MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, 0) };
    if view.Value.is_null() {
        let code = std::io::Error::last_os_error().raw_os_error().unwrap_or(-1);
        let message = format!("MapViewOfFile failed: {}", std::io::Error::last_os_error());
        let _ = unsafe { CloseHandle(mapping) };
        return Err((code, message));
    }
    let mut out = vec![0u8; len];
    unsafe {
        std::ptr::copy_nonoverlapping(view.Value as *const u8, out.as_mut_ptr(), len);
    }
    let _ = unsafe { UnmapViewOfFile(view) };
    let _ = unsafe { CloseHandle(mapping) };
    Ok(out)
}

// ===========================================================================
// T01 — create files & nested folders; remove directories
// ===========================================================================

#[test]
fn t01_create_files_nested_folders_and_remove_dirs() {
    let m = Mount::new("create");
    let data_a = Arc::new(pattern(64 * 1024, 11));
    let data_b = Arc::new(pattern(128 * 1024, 12));

    // Cloud folder placeholder at the root, a file placeholder inside it, and
    // a nested folder placeholder inside that.
    assert_eq!(
        m.create_in(&m.root, &[item_folder("id-docs", "docs")]),
        1,
        "folder placeholder docs"
    );
    let docs = m.path("docs");
    assert!(
        docs.is_dir(),
        "folder placeholder must exist as a directory"
    );
    let a = m.create_file(&docs, "id-a", "a.bin", &data_a);
    assert_eq!(
        m.create_in(&docs, &[item_folder("id-inner", "inner")]),
        1,
        "nested folder placeholder docs/inner"
    );
    let b = m.create_file(&docs.join("inner"), "id-b", "b.bin", &data_b);

    // Placeholders carry their identity in every nesting level.
    let folder_identity = m
        .placeholders
        .try_read_file_identity(&docs)
        .expect("folder placeholder identity");
    assert_eq!(folder_identity.file_id, "id-docs");
    assert_eq!(folder_identity.provider_id, PROVIDER_ID);
    let file_identity = m
        .placeholders
        .try_read_file_identity(&a)
        .expect("file placeholder identity");
    assert_eq!(file_identity.file_id, "id-a");
    assert_eq!(file_identity.plaintext_size, data_a.len() as i64);
    evidence(
        "t01.identities",
        format!(
            "folder=id-docs provider={} file=id-a account={} size={}",
            folder_identity.provider_id, file_identity.account_id, file_identity.plaintext_size
        ),
    );

    // Directory enumeration of the sync root and of real/nested dirs.
    assert_eq!(read_names(&m.root), vec!["docs".to_string()]);
    let docs_names = read_names(&docs);
    evidence("t01.read_dir.docs", format!("{docs_names:?}"));
    assert!(docs_names.contains(&"a.bin".to_string()));
    assert!(docs_names.contains(&"inner".to_string()));
    assert_eq!(read_names(&docs.join("inner")), vec!["b.bin".to_string()]);

    // On-demand hydration through cldflt for both nested placeholders.
    assert_file_matches(&a, &data_a, "t01.docs/a.bin");
    assert_file_matches(&b, &data_b, "t01.docs/inner/b.bin");

    // New *local* files in nested real directories inside the mount.
    let plain_dir = m.path("plain").join("x").join("y");
    std::fs::create_dir_all(&plain_dir).expect("create plain nested dirs");
    let plain_file = plain_dir.join("local.txt");
    std::fs::write(&plain_file, &data_a[..4096]).expect("write local file");
    assert_file_matches(&plain_file, &data_a[..4096], "t01.plain/x/y/local.txt");
    let plain_status = m.status(&plain_file);
    assert!(!plain_status.is_placeholder);
    assert!(plain_status.is_fully_hydrated);

    // Remove a recursively nested real directory.
    std::fs::remove_dir_all(m.path("plain")).expect("remove plain directory tree");
    assert!(!m.path("plain").exists());
    evidence("t01.remove_plain_dir", "plain/x/y removed (recursive)");

    // Remove a folder placeholder that contains placeholders (delete tree).
    let deletes_before = m.provider().delete_callback_count();
    std::fs::remove_dir_all(&docs).expect("remove folder placeholder tree docs/");
    assert!(!docs.exists(), "folder placeholder tree must be gone");
    let deletes_after = m.provider().delete_callback_count();
    evidence(
        "t01.remove_placeholder_tree",
        format!(
            "docs/ removed; delete_callback_count {deletes_before} -> {deletes_after}, \
             source.on_delete calls={}",
            m.source.delete_handler_calls.load(Ordering::SeqCst)
        ),
    );

    // Remove an empty folder placeholder directly.
    assert_eq!(
        m.create_in(&m.root, &[item_folder("id-empty", "emptydir")]),
        1
    );
    std::fs::remove_dir(m.path("emptydir")).expect("remove empty folder placeholder");
    assert!(!m.path("emptydir").exists());
    evidence(
        "t01.remove_empty_dir",
        "emptydir removed with std::fs::remove_dir",
    );

    report(
        "create_files_nested_folders_remove_dirs",
        "PASS",
        "folder+file placeholders at 3 depths, on-demand hydration for both, local nested dirs, \
         recursive removal of real dirs and placeholder trees, empty folder placeholder removal",
    );
}

// ===========================================================================
// T02 — read & write files (0-byte placeholder -> hydration; local writes)
// ===========================================================================

#[test]
fn t02_read_write_and_local_modification() {
    let m = Mount::new("readwrite");

    // (A) Unhydrated placeholder: logical size N, zero resident bytes.
    let data = Arc::new(pattern(256 * 1024 + 37, 21));
    let placeholder = m.create_file(&m.root, "id-rw", "rw.bin", &data);
    let before = m.status(&placeholder);
    evidence(
        "t02.before_hydration",
        format!(
            "exists={} is_placeholder={} file_size={} on_disk={} fully_hydrated={}",
            before.exists,
            before.is_placeholder,
            before.file_size,
            before.on_disk_size,
            before.is_fully_hydrated
        ),
    );
    assert!(before.exists && before.is_placeholder);
    assert_eq!(before.file_size, data.len() as i64);
    assert_eq!(
        before.on_disk_size, 0,
        "an unhydrated placeholder must hold 0 resident bytes"
    );
    assert!(!before.is_fully_hydrated);
    assert_eq!(
        std::fs::metadata(&placeholder).expect("metadata").len(),
        data.len() as u64,
        "logical file size must be reported while dehydrated"
    );

    let streamed = std::fs::read(&placeholder).expect("on-demand hydration read");
    assert_bytes_eq("t02.on_demand_hydration", &data, &streamed);
    let after = m.status(&placeholder);
    evidence(
        "t02.after_hydration",
        format!(
            "on_disk={} fully_hydrated={} in_sync={} fetches={} fetch_bytes={}",
            after.on_disk_size,
            after.is_fully_hydrated,
            m.in_sync(&placeholder),
            m.source.fetch_calls.load(Ordering::SeqCst),
            m.source.fetch_bytes.load(Ordering::SeqCst)
        ),
    );
    assert!(
        after.is_fully_hydrated,
        "reading must hydrate the placeholder"
    );
    assert!(
        after.on_disk_size >= data.len() as i64,
        "hydrated placeholder must allocate its bytes (on_disk={})",
        after.on_disk_size
    );
    assert!(
        m.in_sync(&placeholder),
        "an untouched hydrated placeholder must remain IN_SYNC"
    );

    // (B) Local file creation + modification inside the sync root.
    let local = m.path("local_created.txt");
    std::fs::write(&local, b"local-payload").expect("create local file");
    assert_file_matches(&local, b"local-payload", "t02.local_created");
    let local_status = m.status(&local);
    assert!(!local_status.is_placeholder);
    assert!(local_status.is_fully_hydrated);
    assert!(m.placeholders.try_read_file_identity(&local).is_none());

    std::fs::write(&local, b"local-payload-modified").expect("rewrite local file");
    assert_file_matches(&local, b"local-payload-modified", "t02.local_modified");
    {
        let mut f = OpenOptions::new()
            .append(true)
            .open(&local)
            .expect("append local file");
        f.write_all(b"+appended").expect("append bytes");
        f.sync_all().expect("flush append");
    }
    assert_file_matches(
        &local,
        b"local-payload-modified+appended",
        "t02.local_appended",
    );
    report(
        "local_file_create_modify_read",
        "PASS",
        "created/overwrote/appended a non-placeholder file inside the live mount; SHA-256 matches",
    );

    // (C) Local modification of a hydrated placeholder: read back exact bytes
    // and observe whether cldflt clears the IN_SYNC flag.
    let original = Arc::new(pattern(64 * 1024, 22));
    let mod_path = m.create_file(&m.root, "id-mod", "mod.bin", &original);
    std::fs::read(&mod_path).expect("hydrate mod.bin");
    let in_sync_before = m.in_sync(&mod_path);
    assert!(in_sync_before, "fresh placeholder must be IN_SYNC");
    let replacement = pattern(4096, 99);
    {
        let mut f = OpenOptions::new()
            .write(true)
            .open(&mod_path)
            .expect("open hydrated placeholder for write");
        f.seek(SeekFrom::Start(1000))
            .expect("seek into placeholder");
        f.write_all(&replacement)
            .expect("overwrite placeholder range");
        f.sync_all().expect("flush placeholder write");
    }
    let mut expected = (*original).clone();
    expected[1000..1000 + replacement.len()].copy_from_slice(&replacement);
    let actual = std::fs::read(&mod_path).expect("read back modified placeholder");
    assert_bytes_eq("t02.modified_placeholder", &expected, &actual);
    let in_sync_after = m.in_sync(&mod_path);
    evidence(
        "t02.in_sync_after_modify",
        format!("before={in_sync_before} after={in_sync_after}"),
    );
    if in_sync_after {
        report(
            "hydrated_placeholder_local_modify_in_sync",
            "PARTIAL",
            "modified bytes read back exactly, but cldflt kept the placeholder IN_SYNC \
             (no dirty/sync-pending flag observed)",
        );
    } else {
        report(
            "hydrated_placeholder_local_modify_in_sync",
            "PASS",
            "modified bytes read back exactly AND cldflt cleared IN_SYNC on local modification",
        );
    }

    // (D) Observational: writing to a *dehydrated* placeholder.
    let dry = Arc::new(pattern(64 * 1024, 23));
    let dry_path = m.create_file(&m.root, "id-dry", "write_dry.bin", &dry);
    match OpenOptions::new().write(true).open(&dry_path) {
        Ok(mut f) => {
            let prefix = pattern(16, 7);
            match f.write_all(&prefix) {
                Ok(()) => {
                    f.sync_all().ok();
                    drop(f);
                    let read_back = std::fs::read(&dry_path).expect("read after dry write");
                    let mut expected_dry = (*dry).clone();
                    expected_dry[..prefix.len()].copy_from_slice(&prefix);
                    let bytes_ok = read_back == expected_dry;
                    evidence(
                        "t02.write_dehydrated",
                        format!(
                            "open-for-write succeeded, first 16 bytes applied={} status={:?}",
                            bytes_ok,
                            m.status(&dry_path)
                        ),
                    );
                    if bytes_ok {
                        report(
                            "write_to_dehydrated_placeholder",
                            "PASS",
                            "writing to a dehydrated placeholder implicitly hydrated and applied bytes",
                        );
                    } else {
                        report(
                            "write_to_dehydrated_placeholder",
                            "FAIL",
                            "write to dehydrated placeholder reported success but read-back differs",
                        );
                    }
                }
                Err(e) => {
                    evidence(
                        "t02.write_dehydrated",
                        format!("open ok, write_all failed: {e:?}"),
                    );
                    report(
                        "write_to_dehydrated_placeholder",
                        "PARTIAL",
                        format!("open succeeded but write failed: {e}"),
                    );
                }
            }
        }
        Err(e) => {
            evidence(
                "t02.write_dehydrated",
                format!(
                    "open-for-write failed: {e:?} raw_os_error={:?}",
                    e.raw_os_error()
                ),
            );
            report(
                "write_to_dehydrated_placeholder",
                "PARTIAL",
                format!(
                    "Windows refused write-open of a dehydrated placeholder (os error {:?}); \
                     callers must hydrate first",
                    e.raw_os_error()
                ),
            );
        }
    }

    report(
        "read_write_unhydrated_to_hydrated",
        "PASS",
        format!(
            "0-byte placeholder ({}) hydrated on demand; full SHA-256 matched and resident bytes present",
            data.len()
        ),
    );
}

// ===========================================================================
// T03 — external-process rename/delete -> NOTIFY_RENAME / NOTIFY_DELETE
// ===========================================================================

#[test]
fn t03_external_rename_delete_callbacks() {
    let m = Mount::new("rename-delete");

    // ---- file rename ------------------------------------------------------
    let data = Arc::new(pattern(128 * 1024, 31));
    let src = m.create_file(&m.root, "id-ren", "ren_src.txt", &data);
    m.placeholders
        .hydrate_file(&src)
        .expect("hydrate ren_src.txt");
    let dst = m.path("ren_dst.txt");
    let renames_before = m.provider().rename_callback_count();
    let move_out = cmd_run(&format!(
        "move /y \"{}\" \"{}\"",
        src.display(),
        dst.display()
    ));
    assert!(
        move_out.status.success(),
        "external move failed: {:?}",
        String::from_utf8_lossy(&move_out.stderr)
    );
    let rename_fired = wait_for(Duration::from_secs(20), || {
        m.provider().rename_callback_count() > renames_before
    });
    assert!(rename_fired, "NOTIFY_RENAME callback never fired for file");
    assert!(!src.exists(), "source must be gone after external move");
    assert_file_matches(&dst, &data, "t03.renamed_file");
    let renamed_target = m
        .source
        .renamed
        .get("id-ren")
        .map(|e| e.clone())
        .expect("on_rename must record the file target");
    evidence(
        "t03.rename_file_target",
        format!(
            "recorded={} expected={} rename_callbacks={} on_rename_calls={}",
            renamed_target.display(),
            dst.display(),
            m.provider().rename_callback_count(),
            m.source.rename_handler_calls.load(Ordering::SeqCst)
        ),
    );
    assert_eq!(
        norm_path(&renamed_target),
        norm_path(&dst),
        "on_rename target path mismatch"
    );
    assert_eq!(
        m.placeholders
            .try_read_file_identity(&dst)
            .expect("identity after rename")
            .file_id,
        "id-ren",
        "placeholder identity must survive an external rename"
    );

    // ---- file delete ------------------------------------------------------
    let del_data = Arc::new(pattern(64 * 1024, 32));
    let del_path = m.create_file(&m.root, "id-del", "del_me.txt", &del_data);
    m.placeholders
        .hydrate_file(&del_path)
        .expect("hydrate del_me.txt");
    let deletes_before = m.provider().delete_callback_count();
    let del_out = cmd_run(&format!("del /f /q \"{}\"", del_path.display()));
    assert!(
        del_out.status.success(),
        "external del failed: {:?}",
        String::from_utf8_lossy(&del_out.stderr)
    );
    let delete_fired = wait_for(Duration::from_secs(20), || {
        m.provider().delete_callback_count() > deletes_before
    });
    assert!(delete_fired, "NOTIFY_DELETE callback never fired for file");
    assert!(
        !del_path.exists(),
        "file must be gone after external delete"
    );
    assert!(
        m.source.deleted.contains_key("id-del"),
        "on_delete must receive the deleted file identity"
    );
    evidence(
        "t03.delete_file",
        format!(
            "delete_callbacks={} on_delete_calls={} identity=id-del",
            m.provider().delete_callback_count(),
            m.source.delete_handler_calls.load(Ordering::SeqCst)
        ),
    );
    report(
        "external_rename_delete_file_callbacks",
        "PASS",
        "NOTIFY_RENAME + NOTIFY_DELETE fired from cmd.exe (external PID) and both operations \
         completed, proving ACK_RENAME/ACK_DELETE were accepted",
    );

    // ---- folder rename (with a child placeholder) -------------------------
    assert_eq!(
        m.create_in(&m.root, &[item_folder("id-extdir", "ext_dir")]),
        1
    );
    let child_data = Arc::new(pattern(32 * 1024, 33));
    let child = m.create_file(&m.path("ext_dir"), "id-child", "child.bin", &child_data);
    m.placeholders
        .hydrate_file(&child)
        .expect("hydrate child.bin");
    let dir_dst = m.path("ext_dir_renamed");
    let dir_renames_before = m.provider().rename_callback_count();
    let dir_move = cmd_run(&format!(
        "move /y \"{}\" \"{}\"",
        m.path("ext_dir").display(),
        dir_dst.display()
    ));
    assert!(
        dir_move.status.success(),
        "external folder move failed: {:?}",
        String::from_utf8_lossy(&dir_move.stderr)
    );
    assert!(
        wait_for(Duration::from_secs(20), || {
            m.provider().rename_callback_count() > dir_renames_before
        }),
        "NOTIFY_RENAME never fired for folder"
    );
    assert!(dir_dst.is_dir(), "renamed folder must exist");
    assert_file_matches(
        &dir_dst.join("child.bin"),
        &child_data,
        "t03.folder_rename_child",
    );
    let dir_target = m
        .source
        .renamed
        .get("id-extdir")
        .map(|e| e.clone())
        .expect("on_rename must record folder target");
    assert_eq!(
        norm_path(&dir_target),
        norm_path(&dir_dst),
        "folder rename target mismatch"
    );
    evidence(
        "t03.rename_folder_target",
        format!(
            "recorded={} expected={}",
            dir_target.display(),
            dir_dst.display()
        ),
    );

    // ---- folder delete (recursive, external) ------------------------------
    let folder_deletes_before = m.provider().delete_callback_count();
    let rmdir = cmd_run(&format!("rmdir /s /q \"{}\"", dir_dst.display()));
    assert!(
        rmdir.status.success(),
        "external rmdir failed: {:?}",
        String::from_utf8_lossy(&rmdir.stderr)
    );
    assert!(!dir_dst.exists(), "folder tree must be gone");
    let both_deleted = wait_for(Duration::from_secs(20), || {
        m.source.deleted.contains_key("id-child") && m.source.deleted.contains_key("id-extdir")
    });
    assert!(
        both_deleted,
        "NOTIFY_DELETE must fire for both folder and nested file"
    );
    evidence(
        "t03.delete_folder",
        format!(
            "delete_callbacks {} -> {}, folder=id-extdir child=id-child both recorded",
            folder_deletes_before,
            m.provider().delete_callback_count()
        ),
    );
    report(
        "external_rename_delete_folder_callbacks",
        "PASS",
        "folder rename + recursive folder delete from cmd.exe fired notify callbacks for both \
         the folder and its nested placeholder child, and the ACK completions succeeded",
    );

    // ---- ACK failure mapping (delete) -------------------------------------
    let deny_data = Arc::new(pattern(8 * 1024, 34));
    let deny = m.create_file(&m.root, "id-deny", "deny_delete.txt", &deny_data);
    m.placeholders
        .hydrate_file(&deny)
        .expect("hydrate deny_delete.txt");
    m.source.fail_delete.store(true, Ordering::SeqCst);
    let denied = cmd_run(&format!("del /f /q \"{}\"", deny.display()));
    let denied_stderr = String::from_utf8_lossy(&denied.stderr).to_ascii_lowercase();
    // `cmd`'s `del` reports errorlevel 0 even when Cloud Filter refuses the
    // deletion, so the authoritative signals are the retained file plus the
    // "cloud operation was unsuccessful" diagnostic surfaced from the
    // provider's STATUS_ACCESS_DENIED ack.
    assert!(
        !denied.status.success()
            || denied_stderr.contains("cloud operation was unsuccessful")
            || denied_stderr.contains("access is denied"),
        "delete must surface the provider's STATUS_ACCESS_DENIED refusal (exit={:?} stderr={:?})",
        denied.status.code(),
        String::from_utf8_lossy(&denied.stderr)
    );
    assert!(deny.exists(), "file must survive a refused delete");
    assert_file_matches(&deny, &deny_data, "t03.delete_refused_payload");
    evidence(
        "t03.delete_refused",
        format!(
            "exit={:?} stderr={:?} file_retained=true sha256_ok=true",
            denied.status.code(),
            String::from_utf8_lossy(&denied.stderr)
        ),
    );
    m.source.fail_delete.store(false, Ordering::SeqCst);
    let retry = cmd_run(&format!("del /f /q \"{}\"", deny.display()));
    assert!(
        retry.status.success(),
        "delete must succeed after clearing failure injection"
    );
    assert!(!deny.exists());
    report(
        "ack_delete_failure_mapping",
        "PASS",
        "STATUS_ACCESS_DENIED ack propagated to the external caller (delete failed, file kept), \
         and a subsequent accepted ack deleted it",
    );

    // ---- ACK failure mapping (rename) -------------------------------------
    let deny_ren_data = Arc::new(pattern(8 * 1024, 35));
    let deny_ren = m.create_file(&m.root, "id-denyren", "deny_rename.txt", &deny_ren_data);
    m.placeholders
        .hydrate_file(&deny_ren)
        .expect("hydrate deny_rename.txt");
    m.source.fail_rename.store(true, Ordering::SeqCst);
    let deny_dst = m.path("deny_rename_denied.txt");
    let denied_move = cmd_run(&format!(
        "move /y \"{}\" \"{}\"",
        deny_ren.display(),
        deny_dst.display()
    ));
    assert!(
        !denied_move.status.success(),
        "rename must fail when the provider ACKs with STATUS_ACCESS_DENIED"
    );
    assert!(deny_ren.exists() && !deny_dst.exists());
    evidence(
        "t03.rename_refused",
        format!(
            "exit={:?} stderr={:?}",
            denied_move.status.code(),
            String::from_utf8_lossy(&denied_move.stderr)
        ),
    );
    m.source.fail_rename.store(false, Ordering::SeqCst);
    let allowed_move = cmd_run(&format!(
        "move /y \"{}\" \"{}\"",
        deny_ren.display(),
        deny_dst.display()
    ));
    assert!(allowed_move.status.success());
    assert!(deny_dst.exists());
    report(
        "ack_rename_failure_mapping",
        "PASS",
        "STATUS_ACCESS_DENIED ack propagated to the external caller (rename failed, source kept), \
         and a subsequent accepted ack renamed it",
    );
}

// ===========================================================================
// T04 — copy & move inside the mount, SHA-256 verification
// ===========================================================================

#[test]
fn t04_copy_and_move_checksums() {
    let m = Mount::new("copy-move");
    let data = Arc::new(pattern(1024 * 1024 + 123, 41));
    let src = m.create_file(&m.root, "id-copy-src", "copy_src.bin", &data);
    let before = m.status(&src);
    assert!(!before.is_fully_hydrated, "copy source starts dehydrated");

    // std::fs::copy of an (unhydrated) cloud placeholder -> local regular file.
    let copied = m.path("copy_dst.bin");
    let bytes_copied = std::fs::copy(&src, &copied).expect("copy placeholder to local file");
    assert_eq!(bytes_copied, data.len() as u64);
    assert_file_matches(&copied, &data, "t04.copy_dst.bin");
    assert_file_matches(&src, &data, "t04.copy_src.bin");
    let copied_status = m.status(&copied);
    assert!(
        !copied_status.is_placeholder,
        "copy destination must be a plain local file"
    );
    assert!(m.placeholders.try_read_file_identity(&copied).is_none());
    let src_after_copy = m.status(&src);
    evidence(
        "t04.copy",
        format!(
            "src_sha256={} dst_sha256={} src_hydrated_after_copy={} dst_is_placeholder={}",
            file_sha256(&src),
            file_sha256(&copied),
            src_after_copy.is_fully_hydrated,
            copied_status.is_placeholder
        ),
    );

    // Copy into a nested real directory inside the mount.
    let nested = m.path("nested_plain").join("deep");
    std::fs::create_dir_all(&nested).expect("create nested dir");
    let nested_copy = nested.join("copy2.bin");
    std::fs::copy(&copied, &nested_copy).expect("copy into nested dir");
    assert_file_matches(&nested_copy, &data, "t04.nested_copy");

    // Move a local regular file within the mount.
    let local_src = m.path("mv_local_src.txt");
    std::fs::write(&local_src, &data[..8192]).expect("write local move source");
    let local_dst = m.path("mv_local_dst.txt");
    std::fs::rename(&local_src, &local_dst).expect("rename local file");
    assert!(!local_src.exists());
    assert_file_matches(&local_dst, &data[..8192], "t04.mv_local_dst.txt");

    // Move a hydrated placeholder within the mount (provider's own PID).
    let cloud_dst = m.path("moved_placeholder.bin");
    std::fs::rename(&src, &cloud_dst).expect("rename hydrated placeholder");
    assert!(!src.exists());
    assert_file_matches(&cloud_dst, &data, "t04.moved_placeholder.bin");
    let moved_status = m.status(&cloud_dst);
    assert!(
        moved_status.is_placeholder,
        "a placeholder moved inside the sync root must remain a placeholder"
    );
    assert_eq!(
        m.placeholders
            .try_read_file_identity(&cloud_dst)
            .expect("identity after intra-root move")
            .file_id,
        "id-copy-src"
    );
    evidence(
        "t04.move_placeholder",
        format!(
            "src_sha256={} moved_sha256={} moved_is_placeholder={}",
            sha256_hex(&data),
            file_sha256(&cloud_dst),
            moved_status.is_placeholder
        ),
    );
    report(
        "copy_move_sha256",
        "PASS",
        "placeholder -> local copy, nested copy, local move and hydrated-placeholder move all \
         matched SHA-256; moved placeholder kept its CFAPI identity",
    );
}

// ===========================================================================
// T05 — seeking to arbitrary offsets (dehydrated + hydrated placeholders)
// ===========================================================================

#[test]
fn t05_seek_offsets() {
    let m = Mount::new("seek");
    const MIB: i64 = 1024 * 1024;
    let data = Arc::new(pattern((10 * MIB + 1234) as usize, 51));
    let size = data.len() as i64;

    let cases: &[(&str, i64, usize)] = &[
        ("seek_start", 0, 4096),
        ("seek_middle_5mb", 5_000_000, 65_536),
        ("seek_near_eof", size - 1000, 1000),
        ("seek_4mib_chunk_straddle", 4 * MIB - 777, 2000),
        ("seek_8mib_chunk_straddle", 8 * MIB - 5, 100),
    ];

    let mut first_path: Option<PathBuf> = None;
    for (index, (name, offset, len)) in cases.iter().enumerate() {
        let id = format!("id-{name}");
        let path = m.create_file(&m.root, &id, &format!("{name}.bin"), &data);
        if index == 0 {
            first_path = Some(path.clone());
        }
        let before = m.status(&path);
        assert!(
            !before.is_fully_hydrated,
            "{name}: placeholder must start dehydrated: {before:?}"
        );
        let mut file = File::open(&path).expect("open placeholder");
        file.seek(SeekFrom::Start(*offset as u64))
            .expect("seek into placeholder");
        let mut buf = vec![0u8; *len];
        file.read_exact(&mut buf)
            .unwrap_or_else(|e| panic!("{name}: read_exact at {offset}+{len} failed: {e}"));
        assert_bytes_eq(name, &data[*offset as usize..*offset as usize + *len], &buf);
        let after = m.status(&path);
        evidence(
            &format!("t05.{name}"),
            format!(
                "offset={offset} len={len} sha256={} fully_hydrated_after_read={} on_disk={} \
                 last_fetches={:?}",
                sha256_hex(&buf),
                after.is_fully_hydrated,
                after.on_disk_size,
                m.source.fetch_log_tail(3)
            ),
        );
    }
    report(
        "seek_arbitrary_offsets_dehydrated",
        "PASS",
        "start/middle/near-EOF/4MiB-boundary/8MiB-boundary seeks from 5 independent dehydrated \
         placeholders all returned exact bytes",
    );

    // SeekFrom::End on a fresh dehydrated placeholder.
    let tail_data = Arc::new(pattern((2 * MIB + 3) as usize, 52));
    let tail_path = m.create_file(&m.root, "id-tail", "tail_seek.bin", &tail_data);
    let mut tail_file = File::open(&tail_path).expect("open tail_seek.bin");
    tail_file
        .seek(SeekFrom::End(-257))
        .expect("seek from end on dehydrated placeholder");
    let mut tail = Vec::new();
    tail_file.read_to_end(&mut tail).expect("read tail");
    assert_eq!(tail.len(), 257);
    assert_bytes_eq(
        "t05.seek_from_end",
        &tail_data[tail_data.len() - 257..],
        &tail,
    );
    evidence(
        "t05.seek_from_end",
        format!(
            "size={} tail_len={} sha256={} fetches={:?}",
            tail_data.len(),
            tail.len(),
            sha256_hex(&tail),
            m.source.fetch_log_tail(3)
        ),
    );

    // Fully hydrate one placeholder, then repeat every seek against resident
    // data (kernel must answer from cache without provider fetches).
    let hydrated_path = first_path.expect("first seek path");
    let full = std::fs::read(&hydrated_path).expect("full hydrate");
    assert_bytes_eq("t05.full_read", &data, &full);
    let status = m.status(&hydrated_path);
    assert!(status.is_fully_hydrated, "full read must fully hydrate");
    let fetches_at_hydration = m.source.fetch_calls.load(Ordering::SeqCst);
    for (name, offset, len) in cases {
        let mut file = File::open(&hydrated_path).expect("open hydrated");
        file.seek(SeekFrom::Start(*offset as u64))
            .expect("seek hydrated");
        let mut buf = vec![0u8; *len];
        file.read_exact(&mut buf).expect("read hydrated");
        assert_bytes_eq(
            &format!("{name}_hydrated"),
            &data[*offset as usize..*offset as usize + *len],
            &buf,
        );
    }
    let extra_fetches = m.source.fetch_calls.load(Ordering::SeqCst) - fetches_at_hydration;
    evidence(
        "t05.hydrated_seeks",
        format!(
            "full_sha256={} fetch_calls_during_hydrated_seeks={extra_fetches}",
            sha256_hex(&full)
        ),
    );
    assert_eq!(
        extra_fetches, 0,
        "reads of fully hydrated ranges must not hit the provider again"
    );
    report(
        "seek_arbitrary_offsets_hydrated",
        "PASS",
        "repeated all seek cases against the fully hydrated placeholder: exact bytes and 0 \
         additional provider fetch callbacks",
    );
}

// ===========================================================================
// T06 — concurrent reads + concurrent writes
// ===========================================================================

#[test]
fn t06_concurrent_access() {
    let m = Mount::new("concurrent");
    const MIB: usize = 1024 * 1024;
    let data = Arc::new(pattern(8 * MIB + 77, 61));
    let path = m.create_file(&m.root, "id-conc", "concurrent.bin", &data);
    let before = m.status(&path);
    assert!(!before.is_fully_hydrated);

    // 8 threads: 4 read disjoint ranges, 4 read an overlapping middle range.
    let barrier = Arc::new(Barrier::new(8));
    let mut readers = Vec::new();
    for i in 0..8usize {
        let path = path.clone();
        let barrier = barrier.clone();
        let data = data.clone();
        readers.push(std::thread::spawn(
            move || -> std::result::Result<(), String> {
                let (start, len) = if i % 2 == 0 {
                    (3 * MIB + 100 * i, 2 * MIB)
                } else {
                    ((i / 2) * MIB, 512 * 1024)
                };
                barrier.wait();
                let mut file = File::open(&path).map_err(|e| format!("thread {i} open: {e}"))?;
                file.seek(SeekFrom::Start(start as u64))
                    .map_err(|e| format!("thread {i} seek: {e}"))?;
                let mut buf = vec![0u8; len];
                file.read_exact(&mut buf)
                    .map_err(|e| format!("thread {i} read {start}+{len}: {e}"))?;
                if buf != data[start..start + len] {
                    return Err(format!("thread {i} data mismatch at {start}+{len}"));
                }
                Ok(())
            },
        ));
    }
    let mut failures = Vec::new();
    for handle in readers {
        match handle.join() {
            Ok(Ok(())) => {}
            Ok(Err(e)) => failures.push(e),
            Err(_) => failures.push("reader thread panicked".to_string()),
        }
    }
    assert!(
        failures.is_empty(),
        "concurrent read failures: {failures:#?}"
    );
    let full = std::fs::read(&path).expect("read concurrent.bin");
    assert_bytes_eq("t06.concurrent_reads", &data, &full);
    evidence(
        "t06.concurrent_reads",
        format!(
            "threads=8 ranges=overlapping+disjoint sha256={} fetches={} fetch_bytes={}",
            sha256_hex(&full),
            m.source.fetch_calls.load(Ordering::SeqCst),
            m.source.fetch_bytes.load(Ordering::SeqCst)
        ),
    );
    report(
        "concurrent_reads_same_placeholder",
        "PASS",
        "8 threads read overlapping + disjoint ranges from one placeholder; all bytes matched and \
         the final full SHA-256 matched",
    );

    // 4 threads writing distinct hydrated placeholders concurrently.
    let mut targets = Vec::new();
    for i in 0..4usize {
        let data = Arc::new(pattern(128 * 1024, 70 + i as u64));
        let path = m.create_file(
            &m.root,
            &format!("id-w{i}"),
            &format!("write_{i}.bin"),
            &data,
        );
        m.placeholders
            .hydrate_file(&path)
            .unwrap_or_else(|e| panic!("hydrate write_{i}.bin failed: {e}"));
        let new_data = Arc::new(pattern(128 * 1024, 800 + i as u64));
        targets.push((i, path, new_data));
    }
    let write_barrier = Arc::new(Barrier::new(4));
    let mut writers = Vec::new();
    for (i, path, new_data) in targets.clone() {
        let barrier = write_barrier.clone();
        writers.push(std::thread::spawn(
            move || -> std::result::Result<(), String> {
                barrier.wait();
                let mut file = OpenOptions::new()
                    .write(true)
                    .open(&path)
                    .map_err(|e| format!("writer {i} open: {e}"))?;
                file.write_all(&new_data)
                    .map_err(|e| format!("writer {i} write: {e}"))?;
                file.sync_all()
                    .map_err(|e| format!("writer {i} flush: {e}"))?;
                Ok(())
            },
        ));
    }
    let mut failures = Vec::new();
    for handle in writers {
        match handle.join() {
            Ok(Ok(())) => {}
            Ok(Err(e)) => failures.push(e),
            Err(_) => failures.push("writer thread panicked".to_string()),
        }
    }
    assert!(
        failures.is_empty(),
        "concurrent write failures: {failures:#?}"
    );
    for (i, path, new_data) in &targets {
        assert_file_matches(path, new_data, &format!("t06.write_{i}_after"));
        evidence(
            &format!("t06.write_{i}_in_sync"),
            format!("in_sync_after_local_write={}", m.in_sync(path)),
        );
    }
    report(
        "concurrent_writes_distinct_files",
        "PASS",
        "4 threads concurrently overwrote distinct hydrated placeholders; every file read back \
         with the expected SHA-256",
    );

    // 4 threads creating distinct brand-new local files concurrently.
    let local_barrier = Arc::new(Barrier::new(4));
    let mut creators = Vec::new();
    for i in 0..4usize {
        let root = m.root.clone();
        let barrier = local_barrier.clone();
        creators.push(std::thread::spawn(
            move || -> std::result::Result<(), String> {
                let payload = pattern(256 * 1024, 900 + i as u64);
                let path = root.join(format!("local_thread_{i}.bin"));
                barrier.wait();
                let mut file = File::create(&path).map_err(|e| format!("creator {i}: {e}"))?;
                for chunk in payload.chunks(16 * 1024) {
                    file.write_all(chunk)
                        .map_err(|e| format!("creator {i} write: {e}"))?;
                }
                file.sync_all()
                    .map_err(|e| format!("creator {i} flush: {e}"))?;
                let read_back =
                    std::fs::read(&path).map_err(|e| format!("creator {i} read: {e}"))?;
                if read_back != payload {
                    return Err(format!("creator {i} data mismatch"));
                }
                Ok(())
            },
        ));
    }
    let mut failures = Vec::new();
    for handle in creators {
        match handle.join() {
            Ok(Ok(())) => {}
            Ok(Err(e)) => failures.push(e),
            Err(_) => failures.push("creator thread panicked".to_string()),
        }
    }
    assert!(
        failures.is_empty(),
        "concurrent local create failures: {failures:#?}"
    );
    report(
        "concurrent_local_file_creation",
        "PASS",
        "4 threads created distinct 256 KiB local files inside the mount concurrently and read \
         them back byte-identical",
    );
}

// ===========================================================================
// T07 — file locking / sharing violations
// ===========================================================================

#[test]
fn t07_file_locking() {
    let m = Mount::new("locking");
    let data = Arc::new(pattern(128 * 1024, 71));
    let path = m.create_file(&m.root, "id-lock", "locked.bin", &data);
    std::fs::read(&path).expect("hydrate locked.bin");

    let exclusive = OpenOptions::new()
        .read(true)
        .share_mode(0)
        .open(&path)
        .expect("open with FILE_SHARE_NONE");
    let second = OpenOptions::new().read(true).open(&path);
    let err = second.expect_err("second open must be refused while FILE_SHARE_NONE is held");
    let code = err.raw_os_error();
    evidence(
        "t07.sharing_violation",
        format!("error={err} raw_os_error={code:?} kind={:?}", err.kind()),
    );
    assert_eq!(
        code,
        Some(ERROR_SHARING_VIOLATION),
        "expected ERROR_SHARING_VIOLATION (32), got {code:?} ({err})"
    );

    drop(exclusive);
    let reopened = OpenOptions::new()
        .read(true)
        .open(&path)
        .expect("open must succeed after the exclusive handle is dropped");
    drop(reopened);

    let shared = OpenOptions::new()
        .read(true)
        .share_mode(0x1 | 0x2 | 0x4)
        .open(&path)
        .expect("open shared read handle");
    let shared_second = OpenOptions::new()
        .read(true)
        .open(&path)
        .expect("concurrent shared readers must be allowed");
    drop(shared_second);
    drop(shared);
    report(
        "file_locking_share_none",
        "PASS",
        "FILE_SHARE_NONE handle caused ERROR_SHARING_VIOLATION (32) on a second open; opening \
         succeeded after drop; concurrent shared readers succeed",
    );
}

// ===========================================================================
// T08 — enumeration, metadata, timestamps, attributes, dehydrate/rehydrate
// ===========================================================================

#[test]
fn t08_metadata_timestamps_and_dehydrate_rehydrate() {
    let m = Mount::new("metadata");
    assert_eq!(
        m.create_in(&m.root, &[item_folder("id-meta-dir", "meta_dir")]),
        1
    );
    let data = Arc::new(pattern(96 * 1024 + 11, 81));
    m.source.add("id-meta", &data);
    const KNOWN_UNIX: i64 = 1_700_000_000; // 2023-11-14T22:13:20Z
    let known_ft = filetime_from_unix_secs(KNOWN_UNIX);
    let created = m.create_in(
        &m.root,
        &[PlaceholderItem {
            id: "id-meta".to_string(),
            name: "meta.txt".to_string(),
            size: data.len() as i64,
            created_filetime: known_ft,
            modified_filetime: known_ft,
            ..PlaceholderItem::default()
        }],
    );
    assert_eq!(created, 1);
    let path = m.path("meta.txt");

    // Directory enumeration sees the placeholder names exactly.
    let mut expected_names = BTreeSet::new();
    expected_names.insert("meta_dir".to_string());
    expected_names.insert("meta.txt".to_string());
    let names: BTreeSet<String> = read_names(&m.root).into_iter().collect();
    assert_eq!(names, expected_names);
    evidence("t08.read_dir", format!("{names:?}"));

    // Logical size and timestamps.
    let meta = std::fs::metadata(&path).expect("metadata on placeholder");
    let attrs = meta.file_attributes();
    let modified_unix = unix_secs_of(meta.modified().expect("modified time"));
    let created_unix = unix_secs_of(meta.created().expect("created time"));
    evidence(
        "t08.metadata_before",
        format!(
            "len={} attributes=0x{attrs:08x} modified_unix={modified_unix} created_unix={created_unix} \
             expected_unix={KNOWN_UNIX}",
            meta.len()
        ),
    );
    assert_eq!(meta.len(), data.len() as u64);
    assert_ne!(
        attrs & FILE_ATTRIBUTE_REPARSE_POINT,
        0,
        "placeholder reparse point"
    );
    assert_ne!(
        attrs & FILE_ATTRIBUTE_OFFLINE,
        0,
        "dehydrated placeholder is OFFLINE"
    );
    assert!(
        (modified_unix - KNOWN_UNIX).abs() <= 2,
        "modified timestamp mismatch: {modified_unix} vs {KNOWN_UNIX}"
    );
    assert!(
        (created_unix - KNOWN_UNIX).abs() <= 2,
        "created timestamp mismatch: {created_unix} vs {KNOWN_UNIX}"
    );

    // Pin -> attributes PINNED; unpin -> attributes UNPINNED.
    m.placeholders
        .hydrate_file(&path)
        .expect("hydrate + pin meta.txt");
    let pinned_attrs = std::fs::metadata(&path)
        .expect("metadata pinned")
        .file_attributes();
    let pinned_status = m.status(&path);
    evidence(
        "t08.pinned",
        format!(
            "attributes=0x{pinned_attrs:08x} pinned_attr={} unpinned_attr={} fully_hydrated={}",
            pinned_attrs & FILE_ATTRIBUTE_PINNED != 0,
            pinned_attrs & FILE_ATTRIBUTE_UNPINNED != 0,
            pinned_status.is_fully_hydrated
        ),
    );
    assert_ne!(
        pinned_attrs & FILE_ATTRIBUTE_PINNED,
        0,
        "CfSetPinState(PINNED) must set FILE_ATTRIBUTE_PINNED"
    );
    assert_eq!(
        pinned_attrs & FILE_ATTRIBUTE_OFFLINE,
        0,
        "hydrated file is not OFFLINE"
    );
    assert!(pinned_status.is_fully_hydrated);

    m.placeholders.unpin_file(&path).expect("unpin meta.txt");
    let unpinned_attrs = std::fs::metadata(&path)
        .expect("metadata unpinned")
        .file_attributes();
    evidence(
        "t08.unpinned",
        format!(
            "attributes=0x{unpinned_attrs:08x} pinned_attr={} unpinned_attr={}",
            unpinned_attrs & FILE_ATTRIBUTE_PINNED != 0,
            unpinned_attrs & FILE_ATTRIBUTE_UNPINNED != 0
        ),
    );
    assert_ne!(
        unpinned_attrs & FILE_ATTRIBUTE_UNPINNED,
        0,
        "CfSetPinState(UNPINNED) must set FILE_ATTRIBUTE_UNPINNED"
    );

    m.placeholders
        .dehydrate_file(&path)
        .expect("dehydrate meta.txt");
    let after_dehydrate = m.status(&path);
    let dehydrated_attrs = std::fs::metadata(&path)
        .expect("metadata dehydrated")
        .file_attributes();
    evidence(
        "t08.dehydrated",
        format!(
            "attributes=0x{dehydrated_attrs:08x} offline={} file_size={} on_disk={} fully_hydrated={}",
            dehydrated_attrs & FILE_ATTRIBUTE_OFFLINE != 0,
            after_dehydrate.file_size,
            after_dehydrate.on_disk_size,
            after_dehydrate.is_fully_hydrated
        ),
    );
    assert_ne!(
        dehydrated_attrs & FILE_ATTRIBUTE_OFFLINE,
        0,
        "dehydrated is OFFLINE"
    );
    assert!(!after_dehydrate.is_fully_hydrated);
    assert_eq!(after_dehydrate.file_size, data.len() as i64);
    assert_eq!(after_dehydrate.on_disk_size, 0);

    // Rehydrate after dehydrate and verify the full SHA-256 again.
    assert_file_matches(&path, &data, "t08.rehydrated");
    let rehydrated = m.status(&path);
    assert!(rehydrated.is_fully_hydrated);
    let rehydrated_attrs = std::fs::metadata(&path)
        .expect("metadata rehydrated")
        .file_attributes();
    assert_eq!(rehydrated_attrs & FILE_ATTRIBUTE_OFFLINE, 0);
    evidence(
        "t08.rehydrated",
        format!(
            "sha256={} attributes=0x{rehydrated_attrs:08x} on_disk={}",
            sha256_hex(&data),
            rehydrated.on_disk_size
        ),
    );

    report(
        "enumeration_metadata_timestamps_attributes",
        "PASS",
        format!(
            "read_dir exact names; len={} logical while dehydrated; created/modified preserved from \
             FILETIME ({KNOWN_UNIX}); OFFLINE set/cleared on dehydrate/rehydrate; PINNED/UNPINNED \
             attributes follow CfSetPinState",
            data.len()
        ),
    );
    report(
        "dehydrate_rehydrate_cycle",
        "PASS",
        "CfDehydratePlaceholder dropped resident bytes (on_disk=0, OFFLINE) and the next read \
         streamed the identical SHA-256 back through FETCH_DATA",
    );
}

// ===========================================================================
// T09 — large file (> 20 MiB) hydration with full SHA-256 verification
// ===========================================================================

#[test]
fn t09_large_file_hydration() {
    let m = Mount::new("large");
    let size = 21 * 1024 * 1024 + 777;
    let data = Arc::new(pattern(size, 91));
    let path = m.create_file(&m.root, "id-large", "large_21mib.bin", &data);
    let before = m.status(&path);
    assert!(before.is_placeholder);
    assert!(!before.is_fully_hydrated);
    assert_eq!(before.file_size, size as i64);
    assert_eq!(before.on_disk_size, 0);

    let started = Instant::now();
    let read_back = std::fs::read(&path).expect("hydrate 21 MiB placeholder");
    let elapsed = started.elapsed();
    assert_bytes_eq("t09.large_file", &data, &read_back);
    let after = m.status(&path);
    assert!(after.is_fully_hydrated);
    evidence(
        "t09.large_file",
        format!(
            "size={size} expected_sha256={} observed_sha256={} elapsed_ms={} fetches={} fetch_bytes={} \
             on_disk={}",
            sha256_hex(&data),
            sha256_hex(&read_back),
            elapsed.as_millis(),
            m.source.fetch_calls.load(Ordering::SeqCst),
            m.source.fetch_bytes.load(Ordering::SeqCst),
            after.on_disk_size
        ),
    );
    assert!(
        m.source.fetch_bytes.load(Ordering::SeqCst) >= size as i64,
        "provider must have supplied at least the whole file"
    );
    report(
        "large_file_21mib_cfapi_hydration",
        "PASS",
        format!(
            "{} bytes streamed through live cldflt.sys; SHA-256 {} matched original in {:?}",
            size,
            sha256_hex(&data),
            elapsed
        ),
    );
}

// ===========================================================================
// T10 — Unicode file and directory names
// ===========================================================================

#[test]
fn t10_unicode_names() {
    let m = Mount::new("unicode");
    let names = [
        ("id-uni1", "テスト_café_🚀.bin"),
        ("id-uni2", "naïve_résumé.txt"),
        ("id-uni3", "文件_δ.dat"),
    ];
    let mut expected = BTreeSet::new();
    let mut created = Vec::new();
    for (index, (id, name)) in names.iter().enumerate() {
        let data = Arc::new(pattern(32 * 1024 + index, 120 + index as u64));
        let path = m.create_file(&m.root, id, name, &data);
        assert_file_matches(&path, &data, &format!("t10.file.{index}"));
        let identity = m
            .placeholders
            .try_read_file_identity(&path)
            .unwrap_or_else(|| panic!("identity missing for {name}"));
        assert_eq!(identity.file_id, *id);
        evidence(
            &format!("t10.file.{index}"),
            format!(
                "name={name} size={} sha256={} identity_file_id={}",
                data.len(),
                sha256_hex(&data),
                identity.file_id
            ),
        );
        expected.insert(name.to_string());
        created.push((path, data));
    }

    // Unicode directory placeholder + unicode child.
    let folder_name = "资料_📁";
    assert_eq!(
        m.create_in(&m.root, &[item_folder("id-uni-dir", folder_name)]),
        1
    );
    let folder_path = m.path(folder_name);
    assert!(folder_path.is_dir());
    let child_data = Arc::new(pattern(48 * 1024, 130));
    let child = m.create_file(
        &folder_path,
        "id-uni-child",
        "写真_日本語_🎨.png",
        &child_data,
    );
    assert_file_matches(&child, &child_data, "t10.unicode_child");
    expected.insert(folder_name.to_string());

    let observed: BTreeSet<String> = read_names(&m.root).into_iter().collect();
    assert_eq!(
        observed, expected,
        "unicode names must round-trip through read_dir"
    );
    assert_eq!(
        read_names(&folder_path),
        vec!["写真_日本語_🎨.png".to_string()]
    );
    evidence(
        "t10.read_dir",
        format!("root={observed:?} child={:?}", read_names(&folder_path)),
    );
    report(
        "unicode_filenames_directories",
        "PASS",
        "accented/CJK/emoji file and directory names created as placeholders, enumerated with \
         exact names, and hydrated to matching SHA-256",
    );
}

// ===========================================================================
// T11 — long paths (> 260 chars): honest PASS / PARTIAL / FAIL probe
// ===========================================================================

#[test]
fn t11_long_paths_probe() {
    let m = Mount::new("long-path");
    let mut rel = PathBuf::new();
    let mut index = 0usize;
    while m.root.join(&rel).to_string_lossy().len() <= 300 && index < 40 {
        rel.push(format!("deep_segment_{index:02}_xyz"));
        index += 1;
    }
    let deep = m.root.join(&rel);
    let deep_len = deep.to_string_lossy().len();
    println!("MARKER|long_path_len={deep_len}");
    assert!(
        deep_len > 280,
        "probe path must exceed 280 chars, got {deep_len}"
    );

    let deep_dir = match std::fs::create_dir_all(&deep) {
        Ok(()) => {
            evidence(
                "t11.create_dir_all",
                format!("OK depth={index} len={deep_len} path={}", deep.display()),
            );
            deep.clone()
        }
        Err(e) => {
            report(
                "long_path_creation",
                "FAIL",
                format!("std::fs::create_dir_all failed at len={deep_len}: {e}"),
            );
            return;
        }
    };

    // Plain (non-CFAPI) long-path file through Rust std (verbatim internally).
    let local_path = deep_dir.join("deep_local.txt");
    let local_payload = b"long-path-local-payload".to_vec();
    if let Err(e) = std::fs::write(&local_path, &local_payload) {
        report(
            "long_path_local_file",
            "FAIL",
            format!(
                "std::fs::write at len={} failed: {e}",
                local_path.to_string_lossy().len()
            ),
        );
        return;
    }
    match std::fs::read(&local_path) {
        Ok(bytes) if bytes == local_payload => evidence(
            "t11.local_file",
            format!(
                "OK len={} sha256={}",
                local_path.to_string_lossy().len(),
                sha256_hex(&bytes)
            ),
        ),
        Ok(bytes) => {
            report(
                "long_path_local_file",
                "FAIL",
                format!("long local file read back {} bytes (mismatch)", bytes.len()),
            );
            return;
        }
        Err(e) => {
            report(
                "long_path_local_file",
                "FAIL",
                format!("std::fs::read at long path failed: {e}"),
            );
            return;
        }
    }

    // Now try to place a *cloud* placeholder at the long path.
    let payload = Arc::new(pattern(32 * 1024, 141));
    m.source.add("id-deep", &payload);
    let item = item_file("id-deep", "deep_cloud.bin", payload.len() as i64);
    let plain_attempt = m.placeholders.create_placeholders(
        &deep_dir,
        PROVIDER_ID,
        ACCOUNT_ID,
        std::slice::from_ref(&item),
    );
    let mut created_via = "plain";
    let mut plain_error = String::new();
    let created = match plain_attempt {
        Ok(n) => {
            evidence("t11.plain_create", format!("OK created={n}"));
            n == 1
        }
        Err(e) => {
            plain_error = format!("{e}");
            evidence("t11.plain_create", format!("ERR {e}"));
            let verbatim = verbatim_path(&deep_dir);
            match m
                .placeholders
                .create_placeholders(&verbatim, PROVIDER_ID, ACCOUNT_ID, &[item])
            {
                Ok(n) => {
                    created_via = "verbatim";
                    evidence(
                        "t11.verbatim_create",
                        format!("OK created={n} path={}", verbatim.display()),
                    );
                    n == 1
                }
                Err(e2) => {
                    evidence("t11.verbatim_create", format!("ERR {e2}"));
                    report(
                        "long_path_placeholder_creation",
                        "FAIL",
                        format!(
                            "CfCreatePlaceholders failed for both plain and \\\\?\\ paths \
                             (len={deep_len}); plain error: {plain_error}; verbatim error: {e2}"
                        ),
                    );
                    return;
                }
            }
        }
    };
    assert!(created, "placeholder creation reported 0 entries");

    let placeholder = deep_dir.join("deep_cloud.bin");
    let identity = m
        .placeholders
        .try_read_file_identity(&placeholder)
        .map(|id| id.file_id);
    // hydrate_file() uses the provider's own Win32 open (plain path, no \\?\).
    let hydrate_result = m.placeholders.hydrate_file(&placeholder);
    let hydrate_detail = match &hydrate_result {
        Ok(()) => "OK".to_string(),
        Err(e) => format!("ERR {e}"),
    };
    evidence(
        "t11.hydrate_file",
        format!(
            "via={created_via} path_len={} result={hydrate_detail} identity={identity:?}",
            placeholder.to_string_lossy().len()
        ),
    );
    if let Ok(()) = &hydrate_result {
        let status = m.status(&placeholder);
        evidence("t11.hydrate_status", format!("{status:?}"));
    }

    // Full read (Rust std, internally \\?\)-driven hydration through CFAPI.
    match std::fs::read(&placeholder) {
        Ok(bytes) if bytes == *payload => {
            evidence(
                "t11.read",
                format!(
                    "via={created_via} sha256={} len={}",
                    sha256_hex(&bytes),
                    bytes.len()
                ),
            );
            if created_via == "plain" {
                report(
                    "long_path_cloud_placeholder",
                    "PASS",
                    format!(
                        "placeholder created + hydrated at {deep_len}-char path; SHA-256 matched; \
                         provider hydrate_file()={hydrate_detail}"
                    ),
                );
            } else {
                report(
                    "long_path_cloud_placeholder",
                    "PARTIAL",
                    format!(
                        "{deep_len}-char path: plain-path CfCreatePlaceholders FAILED \
                         ({plain_error}); \\\\?\\-prefixed create succeeded and hydration SHA-256 \
                         matched. Provider needs long-path normalization in create_batch."
                    ),
                );
            }
        }
        Ok(bytes) => report(
            "long_path_cloud_placeholder",
            "FAIL",
            format!(
                "placeholder created via {created_via} but read back {} bytes (expected {})",
                bytes.len(),
                payload.len()
            ),
        ),
        Err(e) => report(
            "long_path_cloud_placeholder",
            "FAIL",
            format!(
                "created via {created_via} at len={} but std::fs::read failed: {e}",
                placeholder.to_string_lossy().len()
            ),
        ),
    }

    if hydrate_result.is_err() {
        report(
            "long_path_hydrate_file_api",
            "PARTIAL",
            format!(
                "CfHydratePlaceholder via open_path_handle failed on a >260-char path: \
                 {hydrate_detail}; on-demand reads still hydrate correctly"
            ),
        );
    } else {
        report(
            "long_path_hydrate_file_api",
            "PASS",
            "explicit hydrate_file() succeeded at >260-char path",
        );
    }
}

// ===========================================================================
// T12 — memory-mapped files (hydrated + dehydrated)
// ===========================================================================

#[test]
fn t12_memory_mapped_files() {
    let m = Mount::new("mmap");
    let data = Arc::new(pattern(2 * 1024 * 1024 + 33, 111));
    let hydrated = m.create_file(&m.root, "id-mmap", "mmap_hydrated.bin", &data);
    std::fs::read(&hydrated).expect("hydrate mmap_hydrated.bin");
    assert!(m.status(&hydrated).is_fully_hydrated);

    match mmap_read(&hydrated) {
        Ok(mapped) => {
            assert_bytes_eq("t12.mmap_hydrated", &data, &mapped);
            evidence(
                "t12.mmap_hydrated",
                format!(
                    "CreateFileMappingW+MapViewOfFile OK len={} sha256={}",
                    mapped.len(),
                    sha256_hex(&mapped)
                ),
            );
            report(
                "mmap_hydrated_placeholder",
                "PASS",
                "read-only Win32 memory mapping of a hydrated placeholder returned exact bytes",
            );
        }
        Err((code, message)) => {
            evidence("t12.mmap_hydrated", format!("ERR code={code} {message}"));
            report(
                "mmap_hydrated_placeholder",
                "FAIL",
                format!("memory mapping hydrated placeholder failed: win32={code} {message}"),
            );
        }
    }

    // Dehydrated placeholder: observe whether mapping implicitly hydrates.
    let dry = Arc::new(pattern(1024 * 1024 + 7, 112));
    let dry_path = m.create_file(&m.root, "id-mmap-dry", "mmap_dehydrated.bin", &dry);
    let before = m.status(&dry_path);
    assert!(!before.is_fully_hydrated);
    match mmap_read(&dry_path) {
        Ok(mapped) => {
            let bytes_ok = mapped == *dry;
            let after = m.status(&dry_path);
            evidence(
                "t12.mmap_dehydrated",
                format!(
                    "MapViewOfFile OK len={} bytes_match={bytes_ok} status_after={after:?} sha256={}",
                    mapped.len(),
                    sha256_hex(&mapped)
                ),
            );
            if bytes_ok {
                report(
                    "mmap_dehydrated_placeholder",
                    "PASS",
                    "mapping a dehydrated placeholder succeeded (implicit full hydration) and bytes \
                     matched",
                );
            } else {
                report(
                    "mmap_dehydrated_placeholder",
                    "FAIL",
                    "mapping a dehydrated placeholder returned mismatched bytes",
                );
            }
        }
        Err((code, message)) => {
            let after = m.status(&dry_path);
            evidence(
                "t12.mmap_dehydrated",
                format!("ERR code={code} {message} status_after={after:?}"),
            );
            report(
                "mmap_dehydrated_placeholder",
                "PARTIAL",
                format!(
                    "Windows refused to map an unhydrated placeholder (win32={code} {message}); \
                     mapping still works once hydrated"
                ),
            );
        }
    }
    // Whatever the mapping outcome, an ordinary read must still be correct.
    assert_file_matches(&dry_path, &dry, "t12.after_mmap_read");
}

// ===========================================================================
// T13 — mount -> disconnect/unmount -> remount on the same sync root
// ===========================================================================

#[test]
fn t13_disconnect_remount_lifecycle() {
    let mut m = Mount::new("remount");
    let data = Arc::new(pattern(512 * 1024 + 9, 151));
    let persisted = m.create_file(&m.root, "id-persist", "persist.bin", &data);
    assert_file_matches(&persisted, &data, "t13.before_disconnect");
    assert!(m.status(&persisted).is_fully_hydrated);
    assert!(m.provider().is_connected());

    let fetches_before = m.source.fetch_calls.load(Ordering::SeqCst);
    m.provider().disconnect();
    assert!(
        !m.provider().is_connected(),
        "disconnect must clear connected state"
    );
    let resident = std::fs::read(&persisted).expect("read hydrated file while disconnected");
    assert_bytes_eq("t13.disconnected_read", &data, &resident);
    let fetches_while_disconnected = m.source.fetch_calls.load(Ordering::SeqCst) - fetches_before;
    evidence(
        "t13.disconnected",
        format!(
            "is_connected=false read_ok=true sha256={} fetches_while_disconnected={fetches_while_disconnected}",
            sha256_hex(&resident)
        ),
    );
    assert_eq!(
        fetches_while_disconnected, 0,
        "resident file reads must not need the disconnected provider"
    );

    m.remount();
    assert!(m.provider().is_connected(), "remount must reconnect");
    assert_file_matches(&persisted, &data, "t13.after_remount");
    assert_eq!(
        m.placeholders
            .try_read_file_identity(&persisted)
            .expect("identity after remount")
            .file_id,
        "id-persist"
    );

    // A placeholder created *after* the remount must hydrate normally.
    let new_data = Arc::new(pattern(384 * 1024 + 3, 152));
    let new_path = m.create_file(&m.root, "id-after-remount", "after_remount.bin", &new_data);
    assert_file_matches(&new_path, &new_data, "t13.after_remount_new_placeholder");
    let fetch_count = m.source.fetch_calls.load(Ordering::SeqCst);
    evidence(
        "t13.remounted",
        format!(
            "is_connected=true new_placeholder_sha256={} total_fetches={fetch_count}",
            sha256_hex(&new_data)
        ),
    );

    // Registration survives disconnect (idempotent re-register).
    m.registrar
        .register_sync_root(&m.root)
        .expect("idempotent re-register after remount");
    report(
        "disconnect_remount_lifecycle",
        "PASS",
        "CfDisconnectSyncRoot released the connection; resident data stayed readable; reconnecting \
         on the same sync root worked and new placeholders hydrated with matching SHA-256",
    );
}

// ===========================================================================
// T14 — FETCH_PLACEHOLDERS on-demand folder population (observational probe)
// ===========================================================================

#[test]
fn t14_fetch_placeholders_population_probe() {
    use std::sync::mpsc;

    let m = Mount::new("populate");
    let a_data = Arc::new(pattern(16 * 1024, 121));
    let b_data = Arc::new(pattern(24 * 1024, 122));
    m.source.add("id-pop-a", &a_data);
    m.source.add("id-pop-b", &b_data);
    m.source.folders.insert(
        "id-pop".to_string(),
        vec![
            item_file("id-pop-a", "pop_a.txt", a_data.len() as i64),
            item_file("id-pop-b", "pop_b.txt", b_data.len() as i64),
            item_folder("id-pop-sub", "pop_sub"),
        ],
    );
    assert_eq!(
        m.create_in(&m.root, &[item_folder("id-pop", "populated")]),
        1
    );
    let dir = m.path("populated");
    assert!(dir.is_dir());

    // cldflt suppresses FETCH_PLACEHOLDERS for the provider's own PID (same as
    // NOTIFY_RENAME/NOTIFY_DELETE), so the initial enumeration must come from a
    // separate process. `cmd.exe /c dir /b` returns only after the provider has
    // serviced the callback, so the children are published when it exits.
    let (tx, rx) = mpsc::channel();
    let watch_dir = dir.clone();
    std::thread::spawn(move || {
        use std::os::windows::process::CommandExt;
        let result = std::process::Command::new("cmd.exe")
            .args(["/d", "/c"])
            .raw_arg(format!("dir /b \"{}\"", watch_dir.display()))
            .output();
        let info = match result {
            Ok(o) => format!(
                "exit={:?} stdout={:?} stderr={:?}",
                o.status.code(),
                String::from_utf8_lossy(&o.stdout),
                String::from_utf8_lossy(&o.stderr)
            ),
            Err(e) => format!("spawn error: {e}"),
        };
        let _ = tx.send(info);
    });
    let first = match rx.recv_timeout(Duration::from_secs(20)) {
        Ok(info) => info,
        Err(_) => {
            m.provider().disconnect();
            evidence(
                "t14.first_external_dir",
                "BLOCKED >20s (watchdog timeout); disconnected provider to cancel",
            );
            report(
                "fetch_placeholders_population",
                "FAIL",
                "first external `dir` on a folder placeholder blocked for >20s \
                 (FETCH_PLACEHOLDERS completion did not unblock the kernel); provider disconnected",
            );
            return;
        }
    };
    evidence("t14.first_external_dir", &first);
    let callback_fired = m.source.folder_list_calls.load(Ordering::SeqCst) > 0;
    if !callback_fired {
        let waited = wait_for(Duration::from_secs(10), || {
            m.source.folder_list_calls.load(Ordering::SeqCst) > 0
        });
        if !waited {
            evidence(
                "t14.callback",
                "FETCH_PLACEHOLDERS/list_folder never invoked after external dir",
            );
            report(
                "fetch_placeholders_population",
                "FAIL",
                "external dir returned without ever invoking the provider FETCH_PLACEHOLDERS callback",
            );
            return;
        }
    }
    let folder_log = m.source.folder_log.lock().unwrap().clone();
    evidence(
        "t14.callback",
        format!(
            "folder_list_calls={} log={folder_log:?}",
            m.source.folder_list_calls.load(Ordering::SeqCst)
        ),
    );

    // Children are created by the callback *before* it acknowledges, so poll a
    // fresh read_dir handle for them (watchdogged to avoid a second hang).
    let mut last_names = Vec::new();
    let mut appeared = false;
    for attempt in 0..3 {
        let (tx, rx) = mpsc::channel();
        let poll_dir = dir.clone();
        std::thread::spawn(move || {
            let names = std::fs::read_dir(&poll_dir)
                .map(|rd| {
                    let mut names: Vec<String> = rd
                        .flatten()
                        .map(|e| e.file_name().to_string_lossy().to_string())
                        .collect();
                    names.sort();
                    names
                })
                .map_err(|e| e.to_string());
            let _ = tx.send(names);
        });
        match rx.recv_timeout(Duration::from_secs(10)) {
            Ok(Ok(names)) => {
                evidence(&format!("t14.poll.{attempt}"), format!("{names:?}"));
                appeared = ["pop_a.txt", "pop_b.txt", "pop_sub"]
                    .iter()
                    .all(|expected| names.iter().any(|n| n == expected));
                last_names = names;
                if appeared {
                    break;
                }
            }
            Ok(Err(e)) => {
                evidence(&format!("t14.poll.{attempt}"), format!("read_dir ERR {e}"));
            }
            Err(_) => {
                evidence(
                    &format!("t14.poll.{attempt}"),
                    "BLOCKED >10s (watchdog timeout)",
                );
                m.provider().disconnect();
                break;
            }
        }
        std::thread::sleep(Duration::from_millis(250));
    }

    if !appeared {
        report(
            "fetch_placeholders_population",
            "FAIL",
            format!(
                "FETCH_PLACEHOLDERS callback fired (folder_list_calls={}) but folder contents never \
                 appeared through read_dir (last_names={last_names:?}); the callback creates \
                 placeholders via CfCreatePlaceholders and completes TRANSFER_PLACEHOLDERS with 0 \
                 entries, which does not publish the enumerated children",
                m.source.folder_list_calls.load(Ordering::SeqCst)
            ),
        );
        return;
    }

    // Children exist: verify identity, hydration SHA-256, and nested folder.
    let mut all_ok = true;
    for (id, name, data) in [
        ("id-pop-a", "pop_a.txt", &a_data),
        ("id-pop-b", "pop_b.txt", &b_data),
    ] {
        let path = dir.join(name);
        match std::fs::read(&path) {
            Ok(bytes) if bytes == **data => {
                evidence(
                    &format!("t14.read.{name}"),
                    format!(
                        "sha256={} identity={:?}",
                        sha256_hex(&bytes),
                        m.placeholders
                            .try_read_file_identity(&path)
                            .map(|i| i.file_id)
                    ),
                );
                assert_eq!(
                    m.placeholders
                        .try_read_file_identity(&path)
                        .map(|i| i.file_id)
                        .as_deref(),
                    Some(id)
                );
            }
            Ok(bytes) => {
                all_ok = false;
                evidence(
                    &format!("t14.read.{name}"),
                    format!(
                        "MISMATCH len={} expected_sha={} actual_sha={}",
                        bytes.len(),
                        sha256_hex(data),
                        sha256_hex(&bytes)
                    ),
                );
            }
            Err(e) => {
                all_ok = false;
                evidence(&format!("t14.read.{name}"), format!("READ ERR {e}"));
            }
        }
    }
    let sub_names = read_names(&dir.join("pop_sub"));
    evidence("t14.sub_folder", format!("pop_sub={sub_names:?}"));
    if all_ok {
        report(
            "fetch_placeholders_population",
            "PASS",
            format!(
                "read_dir triggered FETCH_PLACEHOLDERS; provider-created children appeared \
                 (pop_a.txt, pop_b.txt, pop_sub) and both files hydrated to matching SHA-256; \
                 pop_sub entries={sub_names:?}"
            ),
        );
    } else {
        report(
            "fetch_placeholders_population",
            "FAIL",
            "children appeared after FETCH_PLACEHOLDERS but at least one failed to hydrate/verify",
        );
    }
}
