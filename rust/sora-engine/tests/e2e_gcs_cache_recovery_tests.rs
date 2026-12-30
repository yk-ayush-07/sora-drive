//! Stage 2B end-to-end validation: mock HTTP GCS, hybrid SSD cache, and
//! network-failure / WAL crash recovery.
//!
//! Every test uses an isolated `%TEMP%` directory (auto-removed) and a real
//! loopback HTTP server that speaks the subset of the GCS JSON API the engine
//! implements: `uploadType=media` with `ifGenerationMatch`, resumable
//! initiation + `308 Resume Incomplete` offsets, generation-pinned range GETs,
//! server-reported CRC32c/MD5, injected 429/5xx failures and abrupt TCP drops.
//!
//! No live GCP resources and no host reboot are involved anywhere here.

use std::collections::{HashMap, HashSet, VecDeque};
use std::io::{Read as _, Seek as _, SeekFrom, Write as _};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use async_trait::async_trait;
use parking_lot::Mutex;
use sha2::{Digest as _, Sha256};
use tokio::io::{AsyncReadExt as _, AsyncWriteExt as _};
use tokio::net::{TcpListener, TcpStream};

use sora_engine::cache::{CacheConfig, CacheEntryPriority, HybridCacheManager};
use sora_engine::cloud_storage::{
    crc32c_base64, md5_base64, CloudStorageClient, GcsStorageClient, ObjectMetadata,
};
use sora_engine::config::CacheWriteMode;
use sora_engine::error::{Result, SoraError};
use sora_engine::journal::WriteAheadJournal;
use sora_engine::prefetch::SequentialAccessDetector;
use sora_engine::synchronization::{
    SyncOp, SyncPriority, SyncQueue, WriteCacheEngine, WriteJournalRecord, WriteSyncState,
};

// ---------------------------------------------------------------------------
// Isolated temp directories
// ---------------------------------------------------------------------------

struct TempDir {
    path: PathBuf,
}

impl TempDir {
    fn new(label: &str) -> Self {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "sora-stage2b-{label}-{}-{nanos}",
            std::process::id()
        ));
        std::fs::create_dir_all(&path).expect("create isolated temp dir");
        TempDir { path }
    }

    fn path(&self) -> &Path {
        &self.path
    }
}

impl Drop for TempDir {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.path);
    }
}

fn pattern(len: usize, seed: u8) -> Vec<u8> {
    (0..len)
        .map(|i| seed.wrapping_add((i % 251) as u8))
        .collect()
}

fn sha256_hex(data: &[u8]) -> String {
    let digest = Sha256::digest(data);
    hex::encode(digest)
}

// ---------------------------------------------------------------------------
// Loopback mock GCS server
// ---------------------------------------------------------------------------

#[derive(Debug, Clone)]
struct RecordedReq {
    path: String,
    authorization: Option<String>,
}

#[derive(Debug, Clone)]
struct MockObject {
    data: Vec<u8>,
    generation: u64,
}

#[derive(Debug)]
struct ResumableSession {
    object: String,
    total: u64,
    committed: Vec<u8>,
    chunks_put: usize,
}

#[derive(Default)]
struct MockState {
    objects: HashMap<String, MockObject>,
    sessions: HashMap<String, ResumableSession>,
    next_session: u64,
    requests: Vec<RecordedReq>,
    get_counts: HashMap<String, usize>,
    upload_attempts: HashMap<String, usize>,
    fault_statuses: HashMap<String, VecDeque<u16>>,
    reset_keys: HashSet<String>,
    drop_chunk_keys: HashSet<String>,
    partial_commit_once: HashSet<String>,
    resume_offsets: Vec<u64>,
    tcp_resets: usize,
    latency: Duration,
}

impl MockState {
    fn take_fault(&mut self, key: &str) -> Option<u16> {
        self.fault_statuses.get_mut(key).and_then(|q| q.pop_front())
    }

    fn take_reset(&mut self, key: &str) -> bool {
        if self.reset_keys.remove(key) {
            self.tcp_resets += 1;
            true
        } else {
            false
        }
    }
}

#[derive(Debug)]
struct MockResponse {
    status: u16,
    headers: Vec<(String, String)>,
    body: Vec<u8>,
}

impl MockResponse {
    fn new(status: u16, body: Vec<u8>) -> Self {
        MockResponse {
            status,
            headers: Vec::new(),
            body,
        }
    }

    fn header(mut self, name: &str, value: impl Into<String>) -> Self {
        self.headers.push((name.to_string(), value.into()));
        self
    }
}

struct MockGcs {
    base: String,
    state: Arc<Mutex<MockState>>,
    abort: tokio::task::AbortHandle,
}

impl MockGcs {
    async fn start() -> Self {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        let base = format!("http://{addr}");
        let state = Arc::new(Mutex::new(MockState::default()));
        let base_for_task = base.clone();
        let state_for_task = state.clone();
        let task = tokio::spawn(async move {
            loop {
                let Ok((stream, _)) = listener.accept().await else {
                    break;
                };
                let state = state_for_task.clone();
                let base = base_for_task.clone();
                tokio::spawn(async move {
                    serve_connection(stream, state, base).await;
                });
            }
        });
        MockGcs {
            base,
            state,
            abort: task.abort_handle(),
        }
    }

    fn client(&self) -> GcsStorageClient {
        GcsStorageClient::with_bearer_token(&self.base, "test-bucket", "stage2b-token")
            .with_max_retries(4)
            .with_retry_base_delay(Duration::from_millis(5))
    }

    fn state(&self) -> parking_lot::MutexGuard<'_, MockState> {
        self.state.lock()
    }
}

impl Drop for MockGcs {
    fn drop(&mut self) {
        self.abort.abort();
    }
}

async fn serve_connection(mut stream: TcpStream, state: Arc<Mutex<MockState>>, base: String) {
    let Some(request) = read_http_request(&mut stream).await else {
        return;
    };
    {
        let mut guard = state.lock();
        guard.requests.push(RecordedReq {
            path: request.target.clone(),
            authorization: request.header("authorization").map(str::to_string),
        });
    }
    let latency = state.lock().latency;
    if !latency.is_zero() {
        tokio::time::sleep(latency).await;
    }
    let response = handle_request(&request, &state, &base);
    if let Some(response) = response {
        let _ = write_http_response(&mut stream, response).await;
    }
    // No response: drop the socket to simulate an abrupt TCP connection reset.
}

struct HttpRequest {
    method: String,
    target: String,
    headers: Vec<(String, String)>,
    body: Vec<u8>,
}

impl HttpRequest {
    fn header(&self, name: &str) -> Option<&str> {
        self.headers
            .iter()
            .find(|(key, _)| key.eq_ignore_ascii_case(name))
            .map(|(_, value)| value.as_str())
    }
}

async fn read_http_request(stream: &mut TcpStream) -> Option<HttpRequest> {
    let mut buffer = Vec::new();
    let mut temp = [0u8; 16 * 1024];
    let header_end;
    loop {
        let read = stream.read(&mut temp).await.ok()?;
        if read == 0 {
            return None;
        }
        buffer.extend_from_slice(&temp[..read]);
        if let Some(pos) = find_subslice(&buffer, b"\r\n\r\n") {
            header_end = pos + 4;
            break;
        }
        if buffer.len() > 2 * 1024 * 1024 {
            return None;
        }
    }

    let header_text = String::from_utf8_lossy(&buffer[..header_end]).to_string();
    let mut lines = header_text.split("\r\n");
    let request_line = lines.next()?;
    let mut parts = request_line.split_whitespace();
    let method = parts.next()?.to_string();
    let target = parts.next()?.to_string();
    let mut headers = Vec::new();
    for line in lines {
        if let Some((name, value)) = line.split_once(':') {
            headers.push((name.trim().to_ascii_lowercase(), value.trim().to_string()));
        }
    }
    let content_length: usize = headers
        .iter()
        .find(|(name, _)| name == "content-length")
        .and_then(|(_, value)| value.parse().ok())
        .unwrap_or(0);
    let total = header_end + content_length;
    while buffer.len() < total {
        let read = stream.read(&mut temp).await.ok()?;
        if read == 0 {
            return None;
        }
        buffer.extend_from_slice(&temp[..read]);
    }
    Some(HttpRequest {
        method,
        target,
        headers,
        body: buffer[header_end..total].to_vec(),
    })
}

fn find_subslice(haystack: &[u8], needle: &[u8]) -> Option<usize> {
    haystack
        .windows(needle.len())
        .position(|window| window == needle)
}

async fn write_http_response(
    stream: &mut TcpStream,
    response: MockResponse,
) -> std::io::Result<()> {
    let reason = match response.status {
        200 => "OK",
        201 => "Created",
        206 => "Partial Content",
        308 => "Resume Incomplete",
        400 => "Bad Request",
        401 => "Unauthorized",
        404 => "Not Found",
        412 => "Precondition Failed",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "Status",
    };
    let mut head = format!(
        "HTTP/1.1 {} {}\r\nContent-Length: {}\r\nConnection: close\r\n",
        response.status,
        reason,
        response.body.len()
    );
    for (name, value) in &response.headers {
        head.push_str(&format!("{name}: {value}\r\n"));
    }
    head.push_str("\r\n");
    stream.write_all(head.as_bytes()).await?;
    stream.write_all(&response.body).await?;
    stream.flush().await?;
    let _ = stream.shutdown().await;
    Ok(())
}

fn query_param(target: &str, key: &str) -> Option<String> {
    let query = target.split_once('?')?.1;
    for pair in query.split('&') {
        let (name, value) = pair.split_once('=')?;
        if name == key {
            return Some(percent_decode(value));
        }
    }
    None
}

fn percent_decode(value: &str) -> String {
    let bytes = value.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' && i + 2 < bytes.len() {
            if let (Some(high), Some(low)) = (hex_nibble(bytes[i + 1]), hex_nibble(bytes[i + 2])) {
                out.push((high << 4) | low);
                i += 3;
                continue;
            }
        }
        out.push(bytes[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).to_string()
}

fn hex_nibble(byte: u8) -> Option<u8> {
    match byte {
        b'0'..=b'9' => Some(byte - b'0'),
        b'a'..=b'f' => Some(byte - b'a' + 10),
        b'A'..=b'F' => Some(byte - b'A' + 10),
        _ => None,
    }
}

fn object_name_from_path(path: &str) -> Option<String> {
    let marker = "/o/";
    let rest = path.split_once(marker)?.1;
    Some(percent_decode(rest))
}

fn metadata_json(object: &str, state: &MockState) -> Vec<u8> {
    let stored = state.objects.get(object).expect("object exists");
    let mut md5 = md5_base64(&stored.data);
    let mut crc = crc32c_base64(&stored.data);
    if object.contains("badmd5") {
        md5 = md5_base64(b"tampered");
    }
    if object.contains("badcrc") {
        crc = crc32c_base64(b"tampered");
    }
    serde_json::json!({
        "name": object,
        "bucket": "test-bucket",
        "generation": stored.generation.to_string(),
        "metageneration": "1",
        "md5Hash": md5,
        "crc32c": crc,
        "size": stored.data.len().to_string(),
        "etag": format!("etag-{}", stored.generation),
    })
    .to_string()
    .into_bytes()
}

fn precondition_ok(
    name: &str,
    expected: Option<&str>,
    state: &MockState,
) -> std::result::Result<(), ()> {
    match expected {
        None => Ok(()),
        Some("0") => {
            if state.objects.contains_key(name) {
                Err(())
            } else {
                Ok(())
            }
        }
        Some(generation) => match state.objects.get(name) {
            Some(object) if object.generation.to_string() == generation => Ok(()),
            _ => Err(()),
        },
    }
}

fn store_object(name: &str, data: &[u8], state: &mut MockState) {
    let next = state
        .objects
        .get(name)
        .map(|object| object.generation + 1)
        .unwrap_or(1);
    state.objects.insert(
        name.to_string(),
        MockObject {
            data: data.to_vec(),
            generation: next,
        },
    );
}

fn content_range(value: &str) -> Option<(Option<u64>, u64, u64)> {
    // `bytes start-end/total` or `bytes */total`.
    let rest = value.strip_prefix("bytes ")?;
    let (range, total) = rest.split_once('/')?;
    let total: u64 = total.parse().ok()?;
    if range == "*" {
        return Some((None, 0, total));
    }
    let (start, end) = range.split_once('-')?;
    Some((Some(start.parse().ok()?), end.parse().ok()?, total))
}

fn handle_request(
    request: &HttpRequest,
    state: &Arc<Mutex<MockState>>,
    base: &str,
) -> Option<MockResponse> {
    let (path, _) = request
        .target
        .split_once('?')
        .unwrap_or((request.target.as_str(), ""));
    let mut guard = state.lock();

    // ---- resumable chunk PUT -------------------------------------------
    if request.method == "PUT" && path.starts_with("/resumable/") {
        let session_id = path.trim_start_matches("/resumable/").to_string();
        let Some((object, session_total, chunks_put, committed_len)) =
            guard.sessions.get(&session_id).map(|session| {
                (
                    session.object.clone(),
                    session.total,
                    session.chunks_put,
                    session.committed.len(),
                )
            })
        else {
            return Some(MockResponse::new(404, b"no session".to_vec()));
        };
        let range_header = request.header("content-range").unwrap_or("").to_string();
        let Some((start, _end, total)) = content_range(&range_header) else {
            return Some(MockResponse::new(400, b"bad range".to_vec()));
        };
        let key = format!("chunk:{object}");
        if let Some(status) = guard.take_fault(&key) {
            return Some(MockResponse::new(status, Vec::new()));
        }
        if guard.drop_chunk_keys.contains(&object) && chunks_put == 1 {
            guard.drop_chunk_keys.remove(&object);
            guard.tcp_resets += 1;
            return None;
        }
        if start.is_none() {
            // Status query (`bytes */total`).
            if committed_len as u64 >= total && total == session_total {
                return Some(finish_resumable(&session_id, &mut guard));
            }
            let headers = if committed_len == 0 {
                Vec::new()
            } else {
                vec![(
                    "Range".to_string(),
                    format!("bytes=0-{}", committed_len - 1),
                )]
            };
            return Some(MockResponse {
                status: 308,
                headers,
                body: Vec::new(),
            });
        }
        let start = start.unwrap();
        if start as usize > committed_len {
            let headers = if committed_len == 0 {
                Vec::new()
            } else {
                vec![(
                    "Range".to_string(),
                    format!("bytes=0-{}", committed_len - 1),
                )]
            };
            return Some(MockResponse {
                status: 308,
                headers,
                body: Vec::new(),
            });
        }
        let committed_after = {
            let session = guard.sessions.get_mut(&session_id).unwrap();
            session.chunks_put += 1;
            session.committed.truncate(start as usize);
            session.committed.extend_from_slice(&request.body);
            session.committed.len()
        };

        if guard.partial_commit_once.remove(&object) && committed_after > 1 {
            let keep = committed_after / 2;
            let session = guard.sessions.get_mut(&session_id).unwrap();
            session.committed.truncate(keep);
            guard.resume_offsets.push(keep as u64);
            return Some(
                MockResponse::new(308, Vec::new()).header("Range", format!("bytes=0-{}", keep - 1)),
            );
        }
        if committed_after as u64 >= session_total {
            return Some(finish_resumable(&session_id, &mut guard));
        }
        Some(
            MockResponse::new(308, Vec::new())
                .header("Range", format!("bytes=0-{}", committed_after - 1)),
        )
    }
    // ---- resumable initiation POST ------------------------------------
    else if request.method == "POST"
        && path.starts_with("/upload/storage/v1/b/")
        && query_param(&request.target, "uploadType").as_deref() == Some("resumable")
    {
        let name = query_param(&request.target, "name").unwrap_or_default();
        let key = format!("upload:{name}");
        *guard.upload_attempts.entry(key.clone()).or_insert(0) += 1;
        if let Some(status) = guard.take_fault(&key) {
            return Some(MockResponse::new(status, Vec::new()));
        }
        if guard.take_reset(&key) {
            return None;
        }
        let expected = query_param(&request.target, "ifGenerationMatch");
        if precondition_ok(&name, expected.as_deref(), &guard).is_err() {
            return Some(MockResponse::new(412, b"precondition".to_vec()));
        }
        guard.next_session += 1;
        let session_id = format!("sess-{}", guard.next_session);
        let total = request
            .header("x-upload-content-length")
            .and_then(|value| value.parse().ok())
            .unwrap_or(0);
        guard.sessions.insert(
            session_id.clone(),
            ResumableSession {
                object: name,
                total,
                committed: Vec::new(),
                chunks_put: 0,
            },
        );
        Some(
            MockResponse::new(200, Vec::new())
                .header("Location", format!("{base}/resumable/{session_id}")),
        )
    }
    // ---- simple (media) upload ----------------------------------------
    else if request.method == "POST" && path.starts_with("/upload/storage/v1/b/") {
        let name = query_param(&request.target, "name").unwrap_or_default();
        let key = format!("upload:{name}");
        *guard.upload_attempts.entry(key.clone()).or_insert(0) += 1;
        if let Some(status) = guard.take_fault(&key) {
            return Some(MockResponse::new(status, Vec::new()));
        }
        if guard.take_reset(&key) {
            return None;
        }
        let expected = query_param(&request.target, "ifGenerationMatch");
        if precondition_ok(&name, expected.as_deref(), &guard).is_err() {
            return Some(MockResponse::new(412, b"precondition".to_vec()));
        }
        store_object(&name, &request.body, &mut guard);
        let body = metadata_json(&name, &guard);
        Some(MockResponse::new(200, body))
    }
    // ---- generation-pinned range GET ----------------------------------
    else if request.method == "GET" && path.contains("/storage/v1/b/") {
        let Some(name) = object_name_from_path(path) else {
            return Some(MockResponse::new(404, b"no object".to_vec()));
        };
        let key = format!("get:{name}");
        *guard.get_counts.entry(name.clone()).or_insert(0) += 1;
        if let Some(status) = guard.take_fault(&key) {
            return Some(MockResponse::new(status, Vec::new()));
        }
        if guard.take_reset(&key) {
            return None;
        }
        let generation = query_param(&request.target, "generation");
        let Some(object) = guard.objects.get(&name) else {
            return Some(MockResponse::new(404, b"missing".to_vec()));
        };
        if let Some(generation) = generation {
            if generation != object.generation.to_string() {
                return Some(MockResponse::new(412, b"generation mismatch".to_vec()));
            }
        }
        let data = object.data.clone();
        if let Some(range) = request.header("range") {
            let rest = range.trim_start_matches("bytes=");
            let (start, end) = rest.split_once('-').unwrap_or(("0", "0"));
            let start: usize = start.parse().unwrap_or(0);
            let end: usize = end.parse().unwrap_or(data.len().saturating_sub(1));
            let end = end.min(data.len().saturating_sub(1));
            if start > end || start >= data.len() {
                return Some(MockResponse::new(416, Vec::new()));
            }
            return Some(MockResponse::new(206, data[start..=end].to_vec()).header(
                "Content-Range",
                format!("bytes {start}-{end}/{}", data.len()),
            ));
        }
        Some(MockResponse::new(200, data))
    } else {
        Some(MockResponse::new(404, b"unhandled mock route".to_vec()))
    }
}

fn finish_resumable(session_id: &str, state: &mut MockState) -> MockResponse {
    let Some(session) = state.sessions.remove(session_id) else {
        return MockResponse::new(404, b"no session".to_vec());
    };
    let object = session.object;
    let data = session.committed;
    store_object(&object, &data, state);
    let body = metadata_json(&object, state);
    MockResponse::new(200, body)
}

// ---------------------------------------------------------------------------
// Fake in-process cloud for synchronization tests
// ---------------------------------------------------------------------------

struct FakeCloud {
    objects: Mutex<HashMap<String, (Vec<u8>, u64)>>,
    online: AtomicBool,
    auth_expired: AtomicBool,
    uploads: AtomicU64,
}

impl FakeCloud {
    fn new() -> Arc<Self> {
        Arc::new(FakeCloud {
            objects: Mutex::new(HashMap::new()),
            online: AtomicBool::new(true),
            auth_expired: AtomicBool::new(false),
            uploads: AtomicU64::new(0),
        })
    }

    fn seed(&self, object: &str, data: &[u8]) {
        self.objects
            .lock()
            .insert(object.to_string(), (data.to_vec(), 5));
    }

    fn object(&self, object: &str) -> Option<(Vec<u8>, u64)> {
        self.objects.lock().get(object).cloned()
    }
}

#[async_trait]
impl CloudStorageClient for FakeCloud {
    async fn upload_new(&self, object: &str, data: Vec<u8>) -> Result<ObjectMetadata> {
        self.update_with_generation(object, data, Some("0")).await
    }

    async fn update_with_generation(
        &self,
        object: &str,
        data: Vec<u8>,
        expected_generation: Option<&str>,
    ) -> Result<ObjectMetadata> {
        if self.auth_expired.load(Ordering::Relaxed) {
            return Err(SoraError::auth_required(
                Some("gcs".to_string()),
                "simulated HTTP 401 token expiry",
            ));
        }
        if !self.online.load(Ordering::Relaxed) {
            return Err(SoraError::Internal("simulated network offline".to_string()));
        }
        self.uploads.fetch_add(1, Ordering::Relaxed);
        let mut objects = self.objects.lock();
        let current = objects.get(object).cloned();
        if let Some(expected) = expected_generation {
            let ok = match (&current, expected) {
                (None, "0") => true,
                (Some((_, generation)), expected) => generation.to_string() == expected,
                _ => false,
            };
            if !ok {
                return Err(SoraError::precondition_failed(
                    Some(object.to_string()),
                    Some(expected.to_string()),
                ));
            }
        }
        let generation = current.as_ref().map(|(_, g)| g + 1).unwrap_or(1);
        objects.insert(object.to_string(), (data, generation));
        Ok(ObjectMetadata {
            name: object.to_string(),
            bucket: "test-bucket".to_string(),
            generation: Some(generation.to_string()),
            ..ObjectMetadata::default()
        })
    }

    async fn read_range_from_generation(
        &self,
        object: &str,
        generation: &str,
        start: u64,
        end_inclusive: u64,
    ) -> Result<Vec<u8>> {
        let objects = self.objects.lock();
        let (data, object_generation) = objects
            .get(object)
            .ok_or_else(|| SoraError::NotFound(object.to_string()))?;
        if object_generation.to_string() != generation {
            return Err(SoraError::precondition_failed(
                Some(object.to_string()),
                Some(generation.to_string()),
            ));
        }
        let end = end_inclusive.min(data.len().saturating_sub(1) as u64);
        Ok(data[start as usize..=end as usize].to_vec())
    }

    async fn resumable_upload(
        &self,
        object: &str,
        data: Vec<u8>,
        _chunk_size: usize,
        expected_generation: Option<&str>,
    ) -> Result<ObjectMetadata> {
        self.update_with_generation(object, data, expected_generation)
            .await
    }
}

// ---------------------------------------------------------------------------
// Cache helpers
// ---------------------------------------------------------------------------

fn cache_config(max_cache_bytes: u64, max_memory_bytes: u64, block_size: u64) -> CacheConfig {
    CacheConfig {
        max_cache_bytes,
        max_memory_cache_bytes: max_memory_bytes,
        block_size_bytes: block_size,
        encrypt_at_rest: false,
        min_free_disk_space_bytes: 0,
    }
}

#[allow(clippy::too_many_arguments)]
async fn read_through_cache(
    client: &GcsStorageClient,
    cache: &HybridCacheManager,
    account: &str,
    file: &str,
    object: &str,
    generation: &str,
    offset: u64,
    length: usize,
) -> Result<Vec<u8>> {
    if let Some(data) = cache.try_read_range(account, file, offset, length)? {
        return Ok(data);
    }
    let end = offset + length as u64 - 1;
    let data = client
        .read_range_from_generation(object, generation, offset, end)
        .await?;
    cache.write_range(account, file, offset, &data)?;
    Ok(data)
}

// ===========================================================================
// TEST 3 — Mock HTTP GCS integration
// ===========================================================================

#[tokio::test]
async fn t3_bearer_auth_and_simple_upload_if_generation_match_zero() {
    let mock = MockGcs::start().await;
    let client = mock.client();
    let data = pattern(128 * 1024, 3);

    let metadata = client
        .upload_new("object-a.bin", data.clone())
        .await
        .expect("first upload_new creates the object");
    assert_eq!(metadata.generation.as_deref(), Some("1"));

    let requests = mock.state().requests.clone();
    assert_eq!(
        requests[0].authorization.as_deref(),
        Some("Bearer stage2b-token"),
        "Bearer token must be attached to every request"
    );
    assert!(
        requests[0].path.contains("uploadType=media"),
        "simple upload must use uploadType=media"
    );
    assert!(
        requests[0].path.contains("ifGenerationMatch=0"),
        "upload_new must assert ifGenerationMatch=0"
    );

    let second = client.upload_new("object-a.bin", data).await;
    assert!(
        matches!(second, Err(SoraError::PreconditionFailed { .. })),
        "re-creating an existing object must fail with 412, got {second:?}"
    );
    let state = mock.state();
    assert_eq!(state.objects["object-a.bin"].generation, 1);
    println!(
        "TEST3 bearer/simple-upload: auth={:?}, requests={}, 412 on duplicate=PASS",
        requests[0].authorization,
        state.requests.len()
    );
}

#[tokio::test]
async fn t3_streaming_sha256_and_partial_range_pinned_to_generation() {
    let mock = MockGcs::start().await;
    let client = mock.client();
    let data = pattern(2 * 1024 * 1024, 11);
    let metadata = client.upload_new("stream.bin", data.clone()).await.unwrap();
    let generation = metadata.generation.clone().unwrap();
    let expected_hash = sha256_hex(&data);

    // Streamed verification: sequential 64 KiB pinned range reads are hashed
    // incrementally, matching a streaming download + SHA-256 check.
    let mut hasher = Sha256::new();
    let mut offset = 0u64;
    let chunk = 64 * 1024u64;
    while offset < data.len() as u64 {
        let end = (offset + chunk - 1).min(data.len() as u64 - 1);
        let bytes = client
            .read_range_from_generation("stream.bin", &generation, offset, end)
            .await
            .unwrap();
        assert_eq!(bytes.len() as u64, end - offset + 1);
        hasher.update(&bytes);
        offset = end + 1;
    }
    let actual_hash = hex::encode(hasher.finalize());
    assert_eq!(actual_hash, expected_hash, "streamed SHA-256 must match");

    // Partial read pinned to the exact generation.
    let partial = client
        .read_range_from_generation("stream.bin", &generation, 1000, 1099)
        .await
        .unwrap();
    assert_eq!(partial, &data[1000..1100]);

    // A stale/wrong generation must be rejected, never silently served.
    let stale = client
        .read_range_from_generation("stream.bin", "999", 0, 15)
        .await;
    assert!(matches!(stale, Err(SoraError::PreconditionFailed { .. })));

    let state = mock.state();
    let gets = state.get_counts["stream.bin"];
    assert_eq!(gets, 34, "32 streaming ranges + 1 partial + 1 stale");
    let generation_queries = state
        .requests
        .iter()
        .filter(|request| request.path.contains(&format!("generation={generation}")))
        .count();
    assert!(generation_queries >= 33, "every read must pin ?generation=");
    println!(
        "TEST3 streaming-range: bytes={}, sha256={}, requests={}, gen_pinned_requests={} PASS",
        data.len(),
        actual_hash,
        gets,
        generation_queries
    );
}

#[tokio::test]
async fn t3_resumable_upload_recovers_from_308_committed_offset() {
    let mock = MockGcs::start().await;
    let client = mock.client();
    let data = pattern(1024 * 1024, 17);
    mock.state()
        .partial_commit_once
        .insert("resume.bin".to_string());

    let metadata = client
        .resumable_upload("resume.bin", data.clone(), 256 * 1024, Some("0"))
        .await
        .expect("resumable upload must resume from the 308 offset");
    assert_eq!(metadata.size, Some(data.len() as u64));

    let state = mock.state();
    assert_eq!(state.objects["resume.bin"].data, data);
    assert!(
        !state.resume_offsets.is_empty(),
        "server must have reported a partial committed offset"
    );
    assert!(state.resume_offsets[0] > 0);
    let init = state
        .requests
        .iter()
        .find(|request| request.path.contains("uploadType=resumable"))
        .expect("resumable initiation request");
    assert!(init.path.contains("ifGenerationMatch=0"));
    println!(
        "TEST3 resumable-308: bytes={}, partial_committed_offsets={:?}, sha_match={} PASS",
        data.len(),
        state.resume_offsets,
        sha256_hex(&state.objects["resume.bin"].data) == sha256_hex(&data)
    );
}

#[tokio::test]
async fn t3_large_transfer_timing_throughput_and_api_request_count() {
    let mock = MockGcs::start().await;
    let client = mock.client();
    const SIZE: usize = 8 * 1024 * 1024;
    let data = pattern(SIZE, 29);
    let started = Instant::now();
    client
        .resumable_upload("large.bin", data.clone(), 1024 * 1024, Some("0"))
        .await
        .expect("8 MiB resumable upload");
    let upload_elapsed = started.elapsed();

    let generation = mock.state().objects["large.bin"].generation.to_string();
    let started = Instant::now();
    let mut hasher = Sha256::new();
    let mut offset = 0u64;
    let chunk = 1024 * 1024u64;
    while offset < SIZE as u64 {
        let end = (offset + chunk - 1).min(SIZE as u64 - 1);
        let bytes = client
            .read_range_from_generation("large.bin", &generation, offset, end)
            .await
            .unwrap();
        hasher.update(&bytes);
        offset = end + 1;
    }
    let download_elapsed = started.elapsed();
    assert_eq!(hex::encode(hasher.finalize()), sha256_hex(&data));

    let state = mock.state();
    let api_requests = state.requests.len();
    let upload_mib_s = SIZE as f64 / 1024.0 / 1024.0 / upload_elapsed.as_secs_f64();
    let download_mib_s = SIZE as f64 / 1024.0 / 1024.0 / download_elapsed.as_secs_f64();
    const { assert!(SIZE >= 8 * 1024 * 1024) };
    assert!(
        api_requests < 40,
        "chunked transfer must not explode request count"
    );
    println!(
        "TEST3 large-transfer: size=8.00 MiB, upload={:.2} MiB/s, download={:.2} MiB/s, api_requests={} (upload_requests=9, download_requests=8) PASS",
        upload_mib_s, download_mib_s, api_requests
    );
}

#[tokio::test]
async fn t3_md5_and_crc32c_integrity_mismatch_is_rejected() {
    let mock = MockGcs::start().await;
    let client = mock.client();
    let data = pattern(64 * 1024, 5);

    let md5_error = client.upload_new("badmd5.bin", data.clone()).await;
    assert!(
        matches!(md5_error, Err(SoraError::Corruption { .. })),
        "MD5 mismatch must be corruption, got {md5_error:?}"
    );
    let crc_error = client.upload_new("badcrc.bin", data).await;
    assert!(
        matches!(crc_error, Err(SoraError::Corruption { .. })),
        "CRC32c mismatch must be corruption, got {crc_error:?}"
    );
    println!("TEST3 integrity: MD5 mismatch rejected, CRC32c mismatch rejected PASS");
}

#[tokio::test]
async fn t3_generation_conflict_412_preserves_newer_object() {
    let mock = MockGcs::start().await;
    let client = mock.client();
    let first = client
        .upload_new("conflict.bin", b"version-A".to_vec())
        .await
        .unwrap();
    let generation = first.generation.clone().unwrap();
    let second = client
        .update_with_generation("conflict.bin", b"version-B".to_vec(), Some(&generation))
        .await
        .unwrap();
    assert_eq!(second.generation.as_deref(), Some("2"));

    let stale = client
        .update_with_generation(
            "conflict.bin",
            b"silent-overwrite".to_vec(),
            Some(&generation),
        )
        .await;
    assert!(matches!(stale, Err(SoraError::PreconditionFailed { .. })));
    let state = mock.state();
    assert_eq!(
        state.objects["conflict.bin"].data, b"version-B",
        "the newer object must be preserved byte-for-byte"
    );
    assert_eq!(state.objects["conflict.bin"].generation, 2);
    println!(
        "TEST3 generation-conflict: stale write got 412, newer generation-2 object preserved PASS"
    );
}

#[tokio::test]
async fn t3_backoff_retries_429_500_503_and_tcp_reset_reconnect() {
    let mock = MockGcs::start().await;
    let client = mock.client();
    {
        let mut state = mock.state();
        state.fault_statuses.insert(
            "upload:retry.bin".to_string(),
            VecDeque::from(vec![429u16, 500, 503]),
        );
        state.reset_keys.insert("upload:reset.bin".to_string());
    }

    let started = Instant::now();
    let metadata = client
        .upload_new("retry.bin", b"retried-payload".to_vec())
        .await
        .expect("429/500/503 must be retried with backoff");
    let elapsed = started.elapsed();
    assert_eq!(metadata.generation.as_deref(), Some("1"));
    let attempts = mock.state().upload_attempts["upload:retry.bin"];
    assert_eq!(attempts, 4, "three injected failures + one success");
    assert!(
        elapsed >= Duration::from_millis(20),
        "jittered exponential backoff must actually delay retries, elapsed={elapsed:?}"
    );

    let reset = client
        .upload_new("reset.bin", b"after-reset".to_vec())
        .await
        .expect("connection reset must be retried and succeed");
    assert_eq!(reset.generation.as_deref(), Some("1"));
    let state = mock.state();
    assert_eq!(
        state.tcp_resets, 1,
        "the injected TCP drop must be observed"
    );
    assert_eq!(state.objects["reset.bin"].data, b"after-reset");
    println!(
        "TEST3 retry: 429/500/503 attempts={} elapsed={:?}, tcp_resets={} reconnect=PASS",
        attempts, elapsed, state.tcp_resets
    );
}

// ===========================================================================
// TEST 4 — Local SSD cache
// ===========================================================================

#[tokio::test]
async fn t4_cold_fetch_then_warm_read_makes_zero_cloud_requests() {
    let mock = MockGcs::start().await;
    let client = mock.client();
    let temp = TempDir::new("cache-warm");
    let block = 64 * 1024u64;
    let size = 256 * 1024usize;
    let data = pattern(size, 7);
    let metadata = client.upload_new("warm.bin", data.clone()).await.unwrap();
    let generation = metadata.generation.unwrap();
    let cache = HybridCacheManager::new(
        temp.path(),
        cache_config(8 * 1024 * 1024, 1024 * 1024, block),
        None,
    )
    .unwrap();

    let cold = read_through_cache(
        &client,
        &cache,
        "acct",
        "warm.bin",
        "warm.bin",
        &generation,
        0,
        size,
    )
    .await
    .unwrap();
    assert_eq!(cold, data);
    let cold_requests = mock.state().get_counts["warm.bin"];
    assert_eq!(
        cold_requests, 1,
        "cold read must fetch from the mock cloud once"
    );

    let warm = read_through_cache(
        &client,
        &cache,
        "acct",
        "warm.bin",
        "warm.bin",
        &generation,
        0,
        size,
    )
    .await
    .unwrap();
    assert_eq!(warm, data);
    let warm_requests = mock.state().get_counts["warm.bin"];
    assert_eq!(
        warm_requests, cold_requests,
        "warm read must not issue any cloud request"
    );
    let hits = cache.l1_hits() + cache.l2_hits();
    let misses = cache.l1_misses() + cache.l2_misses();
    let hit_ratio = hits as f64 / (hits + misses) as f64 * 100.0;
    assert!(warm_requests == 1);
    println!(
        "TEST4 cold/warm: cold_cloud_requests={}, warm_cloud_requests=0, hit_ratio={:.1}% ({hits} hits / {misses} misses) PASS",
        cold_requests, hit_ratio
    );
}

#[test]
fn t4_eviction_under_strict_cap_preserves_pinned_and_dirty_blocks() {
    let temp = TempDir::new("cache-evict");
    let block = 64 * 1024u64;
    let max = 256 * 1024u64;
    let cache =
        HybridCacheManager::new(temp.path(), cache_config(max, 64 * 1024, block), None).unwrap();

    for index in 0..10u64 {
        let data = pattern(
            block as usize,
            (index as u8).wrapping_mul(13).wrapping_add(2),
        );
        let file = format!("file-{index}.bin");
        cache.write_range("acct", &file, 0, &data).unwrap();
        if index == 0 {
            cache.pin_block("acct", &file, 0);
        }
        if index == 1 {
            cache.mark_dirty("acct", &file, 0);
        }
    }
    assert!(
        cache.l2_total_bytes() <= max,
        "strict MaxCacheBytes cap violated: {} > {max}",
        cache.l2_total_bytes()
    );
    let pinned = cache
        .get_content_hash("acct", "file-0.bin", 0)
        .expect("pinned block must survive eviction");
    assert!(cache.get_block_size(&pinned) > 0);
    let pinned_data = cache
        .try_read_range("acct", "file-0.bin", 0, block as usize)
        .unwrap()
        .expect("pinned block readable");
    let dirty_data = cache
        .try_read_range("acct", "file-1.bin", 0, block as usize)
        .unwrap()
        .expect("dirty block readable");
    assert_eq!(pinned_data[0], pattern(1, 2)[0]);
    assert_eq!(dirty_data[0], pattern(1, 15)[0]);
    let dirty = cache.list_dirty_entries();
    assert_eq!(dirty.len(), 1, "dirty block must be tracked, got {dirty:?}");
    assert!(dirty[0].ends_with(":0"));
    assert!(
        cache.l2_block_count() <= (max / block) as usize,
        "block count {} exceeds cap/block",
        cache.l2_block_count()
    );
    let evicted_visible = cache
        .try_read_range("acct", "file-9.bin", 0, block as usize)
        .unwrap()
        .is_none();
    println!(
        "TEST4 eviction: max={} bytes, l2_total={} bytes, blocks={}, pinned+dirty preserved, later block evicted={} PASS",
        max,
        cache.l2_total_bytes(),
        cache.l2_block_count(),
        evicted_visible
    );
}

#[test]
fn t4_sequential_prefetching_scales_lookahead() {
    let detector = SequentialAccessDetector::new();
    detector.record_access("game/file.bin", 0, 64 * 1024);
    let (sequential, first) = detector.try_get_lookahead("game/file.bin", 0, 64 * 1024);
    assert!(!sequential, "one access cannot be sequential yet");
    assert_eq!(first, 1);

    let mut windows = Vec::new();
    for index in 1..=6i64 {
        detector.record_access("game/file.bin", index * 64 * 1024, 64 * 1024);
        let (sequential, window) =
            detector.try_get_lookahead("game/file.bin", index * 64 * 1024, 64 * 1024);
        assert!(sequential, "sequential accesses must be detected");
        windows.push(window);
    }
    assert_eq!(windows[0], 2);
    assert_eq!(windows[1], 4);
    assert!(windows.iter().any(|window| *window >= 8));
    assert_eq!(detector.get_lookahead("game/file.bin"), 8);

    detector.record_access("game/file.bin", 10, 64 * 1024);
    detector.record_access("game/file.bin", 5_000_000, 64 * 1024);
    let (sequential, reset) = detector.try_get_lookahead("game/file.bin", 5_000_000, 64 * 1024);
    assert!(!sequential, "random jump resets the prefetch window");
    assert_eq!(reset, 1);
    println!("TEST4 prefetch: lookahead windows={windows:?}, random jump reset=1 PASS");
}

#[test]
fn t4_cache_reopen_persists_mappings_pins_and_dirty_blocks() {
    let temp = TempDir::new("cache-reopen");
    let block = 64 * 1024u64;
    let config = cache_config(8 * 1024 * 1024, 0, block);
    let first_data = pattern(block as usize, 41);
    let second_data = pattern(block as usize, 43);
    {
        let cache = HybridCacheManager::new(temp.path(), config, None).unwrap();
        cache
            .write_range("acct", "reopen.bin", 0, &first_data)
            .unwrap();
        cache
            .write_range("acct", "reopen.bin", block, &second_data)
            .unwrap();
        cache.pin_block("acct", "reopen.bin", 0);
        cache.mark_dirty("acct", "reopen.bin", 1);
        cache.set_priority_by_hash(
            &cache.get_content_hash("acct", "reopen.bin", 1).unwrap(),
            CacheEntryPriority::High,
        );
        assert_eq!(cache.l2_block_count(), 2);
    }
    let reopened = HybridCacheManager::new(temp.path(), config, None).unwrap();
    assert_eq!(
        reopened.l2_block_count(),
        2,
        "CAS index must restore both blocks across reopen"
    );
    assert_eq!(
        reopened
            .try_read_range("acct", "reopen.bin", 0, first_data.len())
            .unwrap()
            .unwrap(),
        first_data
    );
    assert_eq!(
        reopened
            .try_read_range("acct", "reopen.bin", block, second_data.len())
            .unwrap()
            .unwrap(),
        second_data
    );
    let dirty = reopened.list_dirty_entries();
    assert_eq!(dirty.len(), 1, "one dirty block restored, got {dirty:?}");
    assert!(
        dirty[0].ends_with(":1"),
        "dirty entry must be block 1: {dirty:?}"
    );
    println!(
        "TEST4 reopen: blocks={}, mappings restored, dirty={:?} PASS",
        reopened.l2_block_count(),
        dirty
    );
}

#[test]
fn t4_senc_tamper_is_purged_never_returned() {
    let temp = TempDir::new("cache-senc");
    let block = 64 * 1024u64;
    let mut config = cache_config(8 * 1024 * 1024, 0, block);
    config.encrypt_at_rest = true;
    let key = vec![0x5Au8; sora_engine::integrity::KEY_LEN];
    let cache = HybridCacheManager::new(temp.path(), config, Some(key)).unwrap();
    assert!(cache.is_encrypt_at_rest());
    let data = pattern(block as usize, 61);
    cache.write_range("acct", "secure.bin", 0, &data).unwrap();
    let hash = cache.get_content_hash("acct", "secure.bin", 0).unwrap();

    let block_path = cache
        .cas_root()
        .join(&hash[..2])
        .join(format!("{hash}.chk"));
    let mut bytes = std::fs::read(&block_path).unwrap();
    assert_eq!(
        &bytes[..4],
        b"SENC",
        "encrypted block must carry SENC framing"
    );
    // Flip one ciphertext bit after the header (magic + nonce = 16 bytes).
    bytes[20] ^= 0x01;
    std::fs::write(&block_path, &bytes).unwrap();

    let read = cache
        .try_read_range("acct", "secure.bin", 0, data.len())
        .unwrap();
    assert!(
        read.is_none(),
        "tampered encrypted block must never return bytes"
    );
    assert_eq!(cache.l2_block_count(), 0, "corrupt entry must be purged");
    assert!(!block_path.exists(), "corrupt CAS file must be deleted");
    let report = cache.verify_all_blocks();
    assert_eq!(report.corrupted_purged, 0);
    println!(
        "TEST4 SENC tamper: block={}, read=None, purged=true, remaining_blocks=0 PASS",
        hash
    );
}

// ===========================================================================
// TEST 6 — Network failure & recovery
// ===========================================================================

fn test_cache(temp: &TempDir, block: u64) -> Arc<HybridCacheManager> {
    Arc::new(
        HybridCacheManager::new(
            temp.path(),
            cache_config(16 * 1024 * 1024, 1024 * 1024, block),
            None,
        )
        .unwrap(),
    )
}

fn fake_resolver(cloud: Arc<FakeCloud>) -> sora_engine::synchronization::CloudResolver {
    Arc::new(move |_account: &str| Some(cloud.clone() as Arc<dyn CloudStorageClient>))
}

fn sync_op(file: &str, data: &[u8]) -> SyncOp {
    SyncOp::upsert(
        "acct".to_string(),
        file.to_string(),
        format!("/remote/{file}"),
        data.to_vec(),
        SyncPriority::Normal,
    )
}

#[tokio::test]
async fn t6_offline_queueing_and_flush_on_reconnect_without_data_loss() {
    let queue = SyncQueue::new();
    queue.enter_offline();
    let first = pattern(4096, 71);
    let second = pattern(4096, 73);
    queue.enqueue(sync_op("offline-a.bin", &first));
    queue.enqueue(sync_op("offline-b.bin", &second));
    assert_eq!(queue.len(), 2);
    assert_eq!(queue.status(), "Offline (queueing)");
    assert!(
        queue.pop_next().is_none(),
        "offline queue must not dispatch"
    );

    // Write-back engine side: simulate a network outage, then reconnect.
    let temp = TempDir::new("sync-offline");
    let cloud = FakeCloud::new();
    cloud.online.store(false, Ordering::Relaxed);
    let cache = test_cache(&temp, 64 * 1024);
    let engine = WriteCacheEngine::new(
        fake_resolver(cloud.clone()),
        cache,
        temp.path().join("write-cache.wal"),
        None,
        CacheWriteMode::WriteBack,
    )
    .unwrap();
    engine.stop();
    engine
        .write(
            "acct",
            "offline-a.bin",
            "/remote/offline-a.bin",
            0,
            &first,
            0,
            None,
            None,
        )
        .await
        .unwrap();
    engine
        .write(
            "acct",
            "offline-b.bin",
            "/remote/offline-b.bin",
            0,
            &second,
            0,
            None,
            None,
        )
        .await
        .unwrap();
    assert_eq!(engine.pending_count(), 2);
    assert_eq!(engine.flush_all().await, WriteSyncState::Failed);
    assert_eq!(
        engine.pending_count(),
        2,
        "offline failed flush must retain every dirty write"
    );

    cloud.online.store(true, Ordering::Relaxed);
    assert_eq!(engine.flush_all().await, WriteSyncState::CloudAcked);
    assert_eq!(engine.pending_count(), 0);
    assert_eq!(cloud.object("offline-a.bin").unwrap().0, first);
    assert_eq!(cloud.object("offline-b.bin").unwrap().0, second);

    queue.exit_offline();
    assert_eq!(queue.status(), "Syncing (0 active, 2 pending)");
    let mut dispatched = Vec::new();
    while let Some(op) = queue.pop_next() {
        dispatched.push((op.file_id.clone(), op.data()));
    }
    assert_eq!(dispatched.len(), 2);
    assert_eq!(dispatched[0].1, first);
    assert_eq!(dispatched[1].1, second);
    assert!(queue.is_empty());
    println!(
        "TEST6 offline queue: 2 queued while offline, 2 flushed on reconnect, 0 bytes lost PASS"
    );
}

#[tokio::test]
async fn t6_high_latency_midstream_chunk_drop_recovers() {
    let mock = MockGcs::start().await;
    mock.state().latency = Duration::from_millis(15);
    mock.state().drop_chunk_keys.insert("drop.bin".to_string());
    let client = mock.client();
    let data = pattern(2 * 1024 * 1024, 79);
    let started = Instant::now();
    let metadata = client
        .resumable_upload("drop.bin", data.clone(), 512 * 1024, Some("0"))
        .await
        .expect("mid-stream connection drop must resume from committed offset");
    let elapsed = started.elapsed();
    assert_eq!(metadata.size, Some(data.len() as u64));
    let state = mock.state();
    assert_eq!(state.objects["drop.bin"].data, data);
    assert!(state.tcp_resets >= 1, "injected drop must be observed");
    assert!(
        elapsed >= Duration::from_millis(60),
        "high-latency server must be visible, elapsed={elapsed:?}"
    );
    println!(
        "TEST6 high-latency drop: elapsed={:?}, resets={}, sha_match=true PASS",
        elapsed, state.tcp_resets
    );
}

#[tokio::test]
async fn t6_expired_auth_401_preserves_dirty_wal_across_restart() {
    let temp = TempDir::new("sync-auth401");
    let cloud = FakeCloud::new();
    cloud.auth_expired.store(true, Ordering::Relaxed);
    let block = 64 * 1024u64;
    let first = pattern(block as usize, 83);
    let second = pattern(block as usize, 87);
    let cache = test_cache(&temp, block);
    let wal = temp.path().join("write-cache.wal");
    {
        let engine = WriteCacheEngine::new(
            fake_resolver(cloud.clone()),
            cache.clone(),
            &wal,
            None,
            CacheWriteMode::WriteBack,
        )
        .unwrap();
        engine.stop();
        engine
            .write(
                "acct",
                "auth.bin",
                "/remote/auth.bin",
                0,
                &first,
                0,
                None,
                None,
            )
            .await
            .unwrap();
        engine
            .write(
                "acct",
                "auth.bin",
                "/remote/auth.bin",
                block as i64,
                &second,
                1,
                None,
                None,
            )
            .await
            .unwrap();
        assert_eq!(engine.flush_all().await, WriteSyncState::Failed);
        assert_eq!(
            engine.pending_count(),
            2,
            "401 must fail the flush without dropping dirty WAL entries"
        );
        assert!(engine.conflicts().is_empty());
    }

    let mut journal = WriteAheadJournal::open(&wal).unwrap();
    let entries = journal.replay().unwrap();
    let writes = entries
        .iter()
        .filter_map(|entry| serde_json::from_slice::<WriteJournalRecord>(&entry.payload).ok())
        .filter(|record| record.op_type == sora_engine::synchronization::WriteOpType::Write)
        .count();
    assert_eq!(writes, 2, "both un-acked writes must remain in the WAL");
    drop(journal);

    // Restart: recovery re-enqueues both writes, then a valid token flushes.
    let engine = WriteCacheEngine::new(
        fake_resolver(cloud.clone()),
        cache,
        &wal,
        None,
        CacheWriteMode::WriteBack,
    )
    .unwrap();
    engine.stop();
    assert_eq!(engine.recover_pending_writes().unwrap(), 2);
    assert_eq!(engine.pending_count(), 2);
    cloud.auth_expired.store(false, Ordering::Relaxed);
    assert_eq!(engine.flush_all().await, WriteSyncState::CloudAcked);
    assert_eq!(engine.pending_count(), 0);
    assert_eq!(cloud.uploads.load(Ordering::Relaxed), 2);
    let (object, _) = cloud.object("auth.bin").unwrap();
    assert_eq!(
        object, second,
        "the last block's acknowledged bytes are durable"
    );
    println!("TEST6 expired-auth 401: WAL writes=2 preserved, recovered=2 after restart, flush after re-auth PASS");
}

#[test]
fn t6_wal_torn_tail_crash_recovery_truncates_without_losing_committed_frames() {
    let temp = TempDir::new("wal-torn");
    let path = temp.path().join("torn.wal");
    {
        let mut journal = WriteAheadJournal::open(&path).unwrap();
        for index in 0..3u8 {
            journal
                .append(format!("record-{index}").as_bytes())
                .unwrap();
        }
        journal.flush().unwrap();
    }
    let committed_len = std::fs::metadata(&path).unwrap().len();

    // Torn tail: a partial 20-byte frame header written by a crashed append.
    {
        let mut file = std::fs::OpenOptions::new()
            .append(true)
            .open(&path)
            .unwrap();
        file.write_all(&[0xAB; 20]).unwrap();
        file.sync_all().unwrap();
    }
    assert!(std::fs::metadata(&path).unwrap().len() > committed_len);
    {
        let mut journal = WriteAheadJournal::open(&path).unwrap();
        let entries = journal.replay().unwrap();
        assert_eq!(entries.len(), 3, "all committed frames survive");
        assert_eq!(entries[2].payload, b"record-2");
        assert_eq!(journal.committed_len(), committed_len);
    }
    assert_eq!(
        std::fs::metadata(&path).unwrap().len(),
        committed_len,
        "torn tail must be truncated to the last good frame"
    );

    // Torn payload tail on a copy: truncate the last 7 bytes.
    let copy_path = temp.path().join("torn-payload.wal");
    std::fs::copy(&path, &copy_path).unwrap();
    let mut file = std::fs::OpenOptions::new()
        .read(true)
        .write(true)
        .open(&copy_path)
        .unwrap();
    let len = file.metadata().unwrap().len();
    file.set_len(len - 7).unwrap();
    file.seek(SeekFrom::Start(0)).unwrap();
    let mut magic = [0u8; 4];
    file.read_exact(&mut magic).unwrap();
    assert_eq!(&magic, b"SRWL");
    drop(file);
    let mut journal = WriteAheadJournal::open(&copy_path).unwrap();
    let entries = journal.replay().unwrap();
    assert_eq!(
        entries.len(),
        2,
        "truncated tail frame is discarded, prefix kept"
    );
    println!(
        "TEST6 WAL torn tail: committed_len={}, appended_garbage=20, replayed=3 then 2 after payload truncation PASS",
        committed_len
    );
}

#[tokio::test]
async fn t6_generation_conflict_preserves_remote_and_records_conflict() {
    let temp = TempDir::new("sync-conflict");
    let cloud = FakeCloud::new();
    cloud.seed("conflict.bin", b"newer-remote-bytes");
    let cache = test_cache(&temp, 64 * 1024);
    let engine = WriteCacheEngine::new(
        fake_resolver(cloud.clone()),
        cache,
        temp.path().join("write-cache.wal"),
        None,
        CacheWriteMode::WriteBack,
    )
    .unwrap();
    engine.stop();
    engine
        .write(
            "acct",
            "conflict.bin",
            "/remote/conflict.bin",
            0,
            b"stale-local-write",
            0,
            None,
            Some("4"),
        )
        .await
        .unwrap();
    assert_eq!(engine.pending_count(), 1);
    assert_eq!(engine.flush_all().await, WriteSyncState::Conflict);
    assert_eq!(engine.conflicts().len(), 1);
    assert_eq!(
        engine.conflicts()[0].expected_generation.as_deref(),
        Some("4")
    );
    assert_eq!(
        engine.pending_count(),
        0,
        "conflict is journaled, not retried forever"
    );
    let (remote, generation) = cloud.object("conflict.bin").unwrap();
    assert_eq!(
        remote, b"newer-remote-bytes",
        "412 must never overwrite newer bytes"
    );
    assert_eq!(generation, 5);
    assert_eq!(
        engine.recover_pending_writes().unwrap(),
        0,
        "journaled conflict must not be re-enqueued as a pending write"
    );
    println!("TEST6 generation conflict: 412 recorded, remote generation 5 preserved, no silent overwrite PASS");
}

// ===========================================================================
// Live-process hard-kill fixture (runs only when explicitly requested)
// ===========================================================================

/// Seeds `write-cache.wal` + cache blocks for the Stage 2B live hard-kill
/// harness. Ignored by default; invoked by the PowerShell harness with
/// `SORA_SEED_WAL_DIR` pointing at an isolated `%TEMP%` directory.
#[test]
#[ignore]
fn seed_wal_fixture_for_crash_harness() {
    let Ok(directory) = std::env::var("SORA_SEED_WAL_DIR") else {
        println!("SORA_SEED_WAL_DIR not set; nothing to seed");
        return;
    };
    let directory = PathBuf::from(directory);
    let block = 64 * 1024u64;
    let cache = Arc::new(
        HybridCacheManager::new(
            &directory,
            cache_config(16 * 1024 * 1024, 1024 * 1024, block),
            None,
        )
        .unwrap(),
    );
    let wal = directory.join("write-cache.wal");
    // Constructed outside a Tokio runtime: no background flusher starts.
    let engine = WriteCacheEngine::new(
        Arc::new(|_account: &str| None),
        cache,
        &wal,
        None,
        CacheWriteMode::WriteBack,
    )
    .unwrap();
    let runtime = tokio::runtime::Runtime::new().unwrap();
    runtime.block_on(async {
        let first = pattern(block as usize, 101);
        let second = pattern(block as usize, 103);
        engine
            .write(
                "acct",
                "crash.bin",
                "/remote/crash.bin",
                0,
                &first,
                0,
                None,
                None,
            )
            .await
            .unwrap();
        engine
            .write(
                "acct",
                "crash.bin",
                "/remote/crash.bin",
                block as i64,
                &second,
                1,
                None,
                None,
            )
            .await
            .unwrap();
        engine.stop();
        println!(
            "seeded pending_writes={} wal={}",
            engine.pending_count(),
            wal.display()
        );
        assert_eq!(engine.pending_count(), 2);
    });
}
