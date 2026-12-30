//! Google Cloud Storage client over the JSON API v1.
//!
//! The transport is `reqwest` (HTTP/2 via ALPN for HTTPS endpoints) rather
//! than the `google-cloud-storage` gRPC client, because the engine's
//! conflict model is built on the JSON API's generation preconditions
//! (`ifGenerationMatch`) and the resumable-upload protocol's `308 Resume
//! Incomplete` recovery — neither of which the gRPC surface exposes.
//!
//! Authentication is supplied by `google-cloud-auth` (ADC, an explicit
//! service-account JSON file, or a static Bearer token for tests/local
//! proxies); every request carries the `Authorization` header those
//! credentials produce.
//!
//! HTTP 412 responses map to [`SoraError::PreconditionFailed`] and are never
//! retried; 408/429/5xx and transport errors use jittered exponential
//! backoff. Uploads verify the server-returned MD5/CRC32c against the bytes
//! that were sent.

use std::time::Duration;

use async_trait::async_trait;
use base64::{engine::general_purpose::STANDARD, Engine as _};
use md5::{Digest as _, Md5};
use rand::Rng as _;

use crate::error::{Result, SoraError};

pub const DEFAULT_GCS_BASE_URL: &str = "https://storage.googleapis.com";
pub const GCS_READ_WRITE_SCOPE: &str = "https://www.googleapis.com/auth/devstorage.read_write";

/// Metadata returned for a stored object (GCS JSON `objects` resource subset).
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ObjectMetadata {
    pub name: String,
    pub bucket: String,
    pub generation: Option<String>,
    pub metageneration: Option<String>,
    pub md5_hash: Option<String>,
    pub crc32c: Option<String>,
    pub size: Option<u64>,
    pub etag: Option<String>,
}

/// Async cloud-storage surface used by the sync engine (C# `ICloudProvider`
/// generation-aware subset).
#[async_trait]
pub trait CloudStorageClient: Send + Sync {
    /// Creates a new object; fails with precondition (412) when the object
    /// already exists (`ifGenerationMatch=0`).
    async fn upload_new(&self, object: &str, data: Vec<u8>) -> Result<ObjectMetadata>;

    /// Overwrites an object only when its current generation still equals
    /// `expected_generation` (`ifGenerationMatch=<gen>`); HTTP 412 surfaces
    /// as [`SoraError::PreconditionFailed`].
    async fn update_with_generation(
        &self,
        object: &str,
        data: Vec<u8>,
        expected_generation: Option<&str>,
    ) -> Result<ObjectMetadata>;

    /// Reads `[start, end_inclusive]` pinned to an exact generation.
    async fn read_range_from_generation(
        &self,
        object: &str,
        generation: &str,
        start: u64,
        end_inclusive: u64,
    ) -> Result<Vec<u8>>;

    /// Resumable upload of `data` in `chunk_size` slices, recovering from
    /// `308` responses (and dropped connections) by resuming at the
    /// server-acknowledged offset.
    async fn resumable_upload(
        &self,
        object: &str,
        data: Vec<u8>,
        chunk_size: usize,
        expected_generation: Option<&str>,
    ) -> Result<ObjectMetadata>;
}

#[derive(Debug)]
enum Auth {
    None,
    Bearer(String),
    Credentials(google_cloud_auth::credentials::Credentials),
}

/// GCS JSON API client (see module docs).
#[derive(Debug)]
pub struct GcsStorageClient {
    base_url: String,
    bucket: String,
    http: reqwest::Client,
    auth: Auth,
    max_retries: usize,
    retry_base_delay: Duration,
}

impl GcsStorageClient {
    /// Anonymous client (no `Authorization` header) — for local proxies and
    /// the mock-server tests.
    pub fn new(base_url: impl Into<String>, bucket: impl Into<String>) -> Self {
        GcsStorageClient {
            base_url: trim_base(base_url.into()),
            bucket: bucket.into(),
            http: build_http_client(),
            auth: Auth::None,
            max_retries: 4,
            retry_base_delay: Duration::from_millis(200),
        }
    }

    pub fn with_bearer_token(
        base_url: impl Into<String>,
        bucket: impl Into<String>,
        token: impl Into<String>,
    ) -> Self {
        let mut client = GcsStorageClient::new(base_url, bucket);
        client.auth = Auth::Bearer(token.into());
        client
    }

    /// ADC credentials (`google-cloud-auth` `Builder`) scoped for GCS.
    pub fn with_adc(base_url: impl Into<String>, bucket: impl Into<String>) -> Result<Self> {
        let credentials = google_cloud_auth::credentials::Builder::default()
            .with_scopes([GCS_READ_WRITE_SCOPE])
            .build()
            .map_err(|e| {
                SoraError::auth_required(
                    Some("gcs".to_string()),
                    format!("ADC credentials unavailable: {e}"),
                )
            })?;
        let mut client = GcsStorageClient::new(base_url, bucket);
        client.auth = Auth::Credentials(credentials);
        Ok(client)
    }

    /// Credentials from an external service-account JSON key file (never an
    /// embedded secret; the path comes from engine configuration). Non
    /// service-account files fall back to ADC discovery.
    pub fn with_credentials_path(
        base_url: impl Into<String>,
        bucket: impl Into<String>,
        credentials_path: &std::path::Path,
    ) -> Result<Self> {
        let contents = std::fs::read_to_string(credentials_path).map_err(|e| {
            SoraError::auth_required(
                Some("gcs".to_string()),
                format!(
                    "cannot read credentials file {}: {e}",
                    credentials_path.display()
                ),
            )
        })?;
        let json: serde_json::Value = serde_json::from_str(&contents).map_err(|e| {
            SoraError::auth_required(
                Some("gcs".to_string()),
                format!("credentials file is not valid JSON: {e}"),
            )
        })?;
        let credentials = if json.get("type").and_then(|t| t.as_str()) == Some("service_account") {
            google_cloud_auth::credentials::service_account::Builder::new(json)
                .build()
                .map_err(|e| {
                    SoraError::auth_required(
                        Some("gcs".to_string()),
                        format!("service-account credentials invalid: {e}"),
                    )
                })?
        } else {
            google_cloud_auth::credentials::Builder::default()
                .with_scopes([GCS_READ_WRITE_SCOPE])
                .build()
                .map_err(|e| {
                    SoraError::auth_required(
                        Some("gcs".to_string()),
                        format!("ADC credentials unavailable: {e}"),
                    )
                })?
        };
        let mut client = GcsStorageClient::new(base_url, bucket);
        client.auth = Auth::Credentials(credentials);
        Ok(client)
    }

    pub fn with_max_retries(mut self, max_retries: usize) -> Self {
        self.max_retries = max_retries;
        self
    }

    pub fn with_retry_base_delay(mut self, delay: Duration) -> Self {
        self.retry_base_delay = delay;
        self
    }

    pub fn bucket(&self) -> &str {
        &self.bucket
    }

    async fn authorized(
        &self,
        request: reqwest::RequestBuilder,
    ) -> Result<reqwest::RequestBuilder> {
        match &self.auth {
            Auth::None => Ok(request),
            Auth::Bearer(token) => {
                Ok(request.header(reqwest::header::AUTHORIZATION, format!("Bearer {token}")))
            }
            Auth::Credentials(credentials) => {
                let headers = credentials
                    .headers(http::Extensions::new())
                    .await
                    .map_err(|e| {
                        SoraError::auth_required(
                            Some("gcs".to_string()),
                            format!("failed to mint access token: {e}"),
                        )
                    })?;
                match headers {
                    google_cloud_auth::credentials::CacheableResource::New { data, .. } => {
                        let mut request = request;
                        for (name, value) in data.iter() {
                            if let Ok(value) = value.to_str() {
                                request = request.header(name.as_str(), value);
                            }
                        }
                        Ok(request)
                    }
                    google_cloud_auth::credentials::CacheableResource::NotModified => Ok(request),
                }
            }
        }
    }

    fn backoff_delay(&self, attempt: usize) -> Duration {
        let base_ms = self.retry_base_delay.as_millis() as u64;
        let exponential = base_ms.saturating_mul(1u64 << attempt.min(10));
        let jitter = if base_ms == 0 {
            0
        } else {
            rand::thread_rng().gen_range(0..=base_ms)
        };
        Duration::from_millis(exponential.saturating_add(jitter))
    }

    /// Sends `make_request` with jittered exponential backoff on retryable
    /// statuses/transport errors. Non-retryable statuses (including 412) are
    /// returned to the caller immediately.
    async fn send_with_retry<F>(&self, make_request: F) -> Result<reqwest::Response>
    where
        F: Fn() -> reqwest::RequestBuilder,
    {
        let mut attempt = 0usize;
        loop {
            let request = self.authorized(make_request()).await?;
            match request.send().await {
                Ok(response) => {
                    let status = response.status();
                    if is_retryable(status.as_u16()) && attempt < self.max_retries {
                        let delay = self.backoff_delay(attempt);
                        attempt += 1;
                        tokio::time::sleep(delay).await;
                        continue;
                    }
                    return Ok(response);
                }
                Err(error) => {
                    if attempt < self.max_retries {
                        let delay = self.backoff_delay(attempt);
                        attempt += 1;
                        tokio::time::sleep(delay).await;
                        continue;
                    }
                    return Err(SoraError::Internal(format!(
                        "GCS request failed after retries: {error}"
                    )));
                }
            }
        }
    }

    fn upload_url(
        &self,
        object: &str,
        upload_type: &str,
        if_generation_match: Option<&str>,
    ) -> String {
        let mut url = format!(
            "{}/upload/storage/v1/b/{}/o?uploadType={}&name={}",
            self.base_url,
            encode_component(&self.bucket),
            upload_type,
            encode_component(object)
        );
        if let Some(generation) = if_generation_match {
            url.push_str(&format!(
                "&ifGenerationMatch={}",
                encode_component(generation)
            ));
        }
        url
    }

    async fn media_upload(
        &self,
        object: &str,
        data: &[u8],
        if_generation_match: Option<&str>,
    ) -> Result<ObjectMetadata> {
        let url = self.upload_url(object, "media", if_generation_match);
        let body = data.to_vec();
        let response = self
            .send_with_retry(|| {
                self.http
                    .post(&url)
                    .header(reqwest::header::CONTENT_TYPE, "application/octet-stream")
                    .body(body.clone())
            })
            .await?;
        let metadata = expect_metadata(response, object, if_generation_match).await?;
        verify_integrity(data, &metadata, object)?;
        Ok(metadata)
    }

    async fn query_resumable_status(&self, session_uri: &str, total: u64) -> Result<Option<u64>> {
        let request = self
            .http
            .put(session_uri)
            .header("Content-Range", format!("bytes */{total}"))
            .body(Vec::<u8>::new());
        let request = self.authorized(request).await?;
        let response = request
            .send()
            .await
            .map_err(|e| SoraError::Internal(format!("resumable status query failed: {e}")))?;
        match response.status().as_u16() {
            308 => Ok(parse_range_header(response.headers()).map(|(_, end)| end + 1)),
            200 | 201 => Ok(Some(total)),
            _ => Ok(None),
        }
    }
}

#[async_trait]
impl CloudStorageClient for GcsStorageClient {
    async fn upload_new(&self, object: &str, data: Vec<u8>) -> Result<ObjectMetadata> {
        if object.is_empty() {
            return Err(SoraError::InvalidArgument(
                "object name is required".to_string(),
            ));
        }
        self.media_upload(object, &data, Some("0")).await
    }

    async fn update_with_generation(
        &self,
        object: &str,
        data: Vec<u8>,
        expected_generation: Option<&str>,
    ) -> Result<ObjectMetadata> {
        if object.is_empty() {
            return Err(SoraError::InvalidArgument(
                "object name is required".to_string(),
            ));
        }
        self.media_upload(object, &data, expected_generation).await
    }

    async fn read_range_from_generation(
        &self,
        object: &str,
        generation: &str,
        start: u64,
        end_inclusive: u64,
    ) -> Result<Vec<u8>> {
        if object.is_empty() || generation.is_empty() {
            return Err(SoraError::InvalidArgument(
                "object name and generation are required for a pinned read".to_string(),
            ));
        }
        if end_inclusive < start {
            return Err(SoraError::InvalidArgument(format!(
                "range end {end_inclusive} precedes start {start}"
            )));
        }
        let url = format!(
            "{}/storage/v1/b/{}/o/{}?alt=media&generation={}",
            self.base_url,
            encode_component(&self.bucket),
            encode_component(object),
            encode_component(generation)
        );
        let range = format!("bytes={start}-{end_inclusive}");
        let response = self
            .send_with_retry(|| {
                self.http
                    .get(&url)
                    .header(reqwest::header::RANGE, range.clone())
            })
            .await?;
        let status = response.status().as_u16();
        match status {
            200 | 206 => {
                let bytes = response.bytes().await.map_err(|e| {
                    SoraError::Internal(format!("failed to read GCS range body: {e}"))
                })?;
                Ok(bytes.to_vec())
            }
            412 => Err(SoraError::precondition_failed(
                Some(object.to_string()),
                Some(generation.to_string()),
            )),
            401 | 403 => Err(SoraError::auth_required(
                Some("gcs".to_string()),
                format!("GCS range read unauthorized (HTTP {status})"),
            )),
            404 => Err(SoraError::NotFound(format!(
                "GCS object '{object}' generation '{generation}'"
            ))),
            other => Err(SoraError::Internal(format!(
                "GCS range read failed with HTTP {other} for '{object}'"
            ))),
        }
    }

    async fn resumable_upload(
        &self,
        object: &str,
        data: Vec<u8>,
        chunk_size: usize,
        expected_generation: Option<&str>,
    ) -> Result<ObjectMetadata> {
        if object.is_empty() {
            return Err(SoraError::InvalidArgument(
                "object name is required".to_string(),
            ));
        }
        if chunk_size == 0 {
            return Err(SoraError::InvalidArgument(
                "chunk size must be > 0".to_string(),
            ));
        }
        let total = data.len() as u64;

        // 1. Initiate the resumable session.
        let initiate_url = self.upload_url(object, "resumable", expected_generation);
        let metadata_json =
            serde_json::json!({ "name": object, "bucket": self.bucket }).to_string();
        let response = self
            .send_with_retry(|| {
                self.http
                    .post(&initiate_url)
                    .header(reqwest::header::CONTENT_TYPE, "application/json")
                    .header("X-Upload-Content-Type", "application/octet-stream")
                    .header("X-Upload-Content-Length", total.to_string())
                    .body(metadata_json.clone())
            })
            .await?;
        let status = response.status().as_u16();
        if status == 412 {
            return Err(SoraError::precondition_failed(
                Some(object.to_string()),
                expected_generation.map(str::to_string),
            ));
        }
        if status == 401 || status == 403 {
            return Err(SoraError::auth_required(
                Some("gcs".to_string()),
                format!("GCS resumable initiation unauthorized (HTTP {status})"),
            ));
        }
        if !(200..300).contains(&status) {
            let detail = response.text().await.unwrap_or_default();
            return Err(SoraError::Internal(format!(
                "GCS resumable initiation failed with HTTP {status}: {detail}"
            )));
        }
        let session_uri = response
            .headers()
            .get(reqwest::header::LOCATION)
            .and_then(|v| v.to_str().ok())
            .map(str::to_string)
            .ok_or_else(|| {
                SoraError::Internal(
                    "GCS resumable initiation returned no Location session URI".to_string(),
                )
            })?;

        // 2. Upload chunks; on 308 resume at the acknowledged offset, on
        // transport/5xx failure query the session status and resume there.
        let mut offset: u64 = 0;
        let mut recoveries = 0usize;
        loop {
            if total == 0 {
                let response = self
                    .authorized(
                        self.http
                            .put(&session_uri)
                            .header("Content-Range", "bytes */0")
                            .body(Vec::<u8>::new()),
                    )
                    .await?
                    .send()
                    .await
                    .map_err(|e| {
                        SoraError::Internal(format!("GCS empty resumable finalize failed: {e}"))
                    })?;
                let metadata = expect_metadata(response, object, expected_generation).await?;
                verify_integrity(&data, &metadata, object)?;
                return Ok(metadata);
            }
            let chunk_end = (offset + chunk_size as u64).min(total);
            let chunk = data[offset as usize..chunk_end as usize].to_vec();
            let content_range = format!("bytes {}-{}/{}", offset, chunk_end - 1, total);
            let request = self
                .http
                .put(&session_uri)
                .header("Content-Range", &content_range)
                .header(reqwest::header::CONTENT_TYPE, "application/octet-stream")
                .body(chunk);
            let send_result = self.authorized(request).await?.send().await;
            let response = match send_result {
                Ok(response) => response,
                Err(_) => {
                    // Connection dropped mid-chunk: ask the server how much it
                    // committed, then resume from there.
                    recoveries += 1;
                    if recoveries > 10 {
                        return Err(SoraError::Internal(format!(
                            "GCS resumable upload for '{object}' exceeded recovery attempts"
                        )));
                    }
                    if let Some(next) = self.query_resumable_status(&session_uri, total).await? {
                        offset = next.min(total);
                        tokio::time::sleep(self.backoff_delay(recoveries.min(3))).await;
                        continue;
                    }
                    tokio::time::sleep(self.backoff_delay(recoveries.min(3))).await;
                    continue;
                }
            };
            match response.status().as_u16() {
                200 | 201 => {
                    let metadata = expect_metadata(response, object, expected_generation).await?;
                    verify_integrity(&data, &metadata, object)?;
                    return Ok(metadata);
                }
                308 => {
                    // Resume Incomplete: `Range: bytes=0-<committed>` tells us
                    // exactly where the server stopped accepting bytes.
                    match parse_range_header(response.headers()) {
                        Some((_, end)) => offset = (end + 1).min(total),
                        None => offset = chunk_end,
                    }
                }
                412 => {
                    return Err(SoraError::precondition_failed(
                        Some(object.to_string()),
                        expected_generation.map(str::to_string),
                    ));
                }
                401 | 403 => {
                    return Err(SoraError::auth_required(
                        Some("gcs".to_string()),
                        "GCS resumable chunk unauthorized".to_string(),
                    ));
                }
                status if is_retryable(status) => {
                    recoveries += 1;
                    if recoveries > 10 {
                        return Err(SoraError::Internal(format!(
                            "GCS resumable upload for '{object}' failed with HTTP {status} after recovery attempts"
                        )));
                    }
                    if let Some(next) = self.query_resumable_status(&session_uri, total).await? {
                        offset = next.min(total);
                    }
                    tokio::time::sleep(self.backoff_delay(recoveries.min(3))).await;
                }
                other => {
                    let detail = response.text().await.unwrap_or_default();
                    return Err(SoraError::Internal(format!(
                        "GCS resumable chunk failed with HTTP {other} for '{object}': {detail}"
                    )));
                }
            }
        }
    }
}

fn build_http_client() -> reqwest::Client {
    // HTTP/2 is negotiated via ALPN on HTTPS URLs (rustls feature); plain
    // HTTP test servers use HTTP/1.1 on the same client.
    reqwest::Client::builder()
        .http2_adaptive_window(true)
        .connect_timeout(Duration::from_secs(15))
        .build()
        .expect("reqwest client construction cannot fail with static configuration")
}

fn trim_base(mut url: String) -> String {
    while url.ends_with('/') {
        url.pop();
    }
    url
}

fn is_retryable(status: u16) -> bool {
    matches!(status, 408 | 429) || (500..600).contains(&status)
}

async fn expect_metadata(
    response: reqwest::Response,
    object: &str,
    expected_generation: Option<&str>,
) -> Result<ObjectMetadata> {
    let status = response.status().as_u16();
    match status {
        200 | 201 => {
            let text = response.text().await.map_err(|e| {
                SoraError::Internal(format!("failed to read GCS object response: {e}"))
            })?;
            Ok(parse_metadata(&text, object))
        }
        412 => Err(SoraError::precondition_failed(
            Some(object.to_string()),
            expected_generation.map(str::to_string),
        )),
        401 | 403 => Err(SoraError::auth_required(
            Some("gcs".to_string()),
            format!("GCS request unauthorized (HTTP {status})"),
        )),
        404 => Err(SoraError::NotFound(format!("GCS object '{object}'"))),
        other => {
            let detail = response.text().await.unwrap_or_default();
            Err(SoraError::Internal(format!(
                "GCS request failed with HTTP {other} for '{object}': {detail}"
            )))
        }
    }
}

fn parse_metadata(text: &str, fallback_name: &str) -> ObjectMetadata {
    let Ok(value) = serde_json::from_str::<serde_json::Value>(text) else {
        return ObjectMetadata {
            name: fallback_name.to_string(),
            ..ObjectMetadata::default()
        };
    };
    let get_str = |key: &str| value.get(key).and_then(|v| v.as_str()).map(str::to_string);
    ObjectMetadata {
        name: get_str("name").unwrap_or_else(|| fallback_name.to_string()),
        bucket: get_str("bucket").unwrap_or_default(),
        generation: get_str("generation"),
        metageneration: get_str("metageneration"),
        md5_hash: get_str("md5Hash"),
        crc32c: get_str("crc32c"),
        size: value
            .get("size")
            .and_then(|v| v.as_str())
            .and_then(|s| s.parse().ok()),
        etag: get_str("etag"),
    }
}

/// Parses a `Range: bytes=<start>-<end>` response header.
fn parse_range_header(headers: &reqwest::header::HeaderMap) -> Option<(u64, u64)> {
    let raw = headers.get(reqwest::header::RANGE)?.to_str().ok()?;
    let range = raw.strip_prefix("bytes=")?;
    let (start, end) = range.split_once('-')?;
    Some((start.trim().parse().ok()?, end.trim().parse().ok()?))
}

fn encode_component(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    for byte in value.bytes() {
        match byte {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'.' | b'~' => {
                out.push(byte as char)
            }
            _ => out.push_str(&format!("%{byte:02X}")),
        }
    }
    out
}

/// Base64 MD5 of `data` (the form GCS returns in `md5Hash`).
pub fn md5_base64(data: &[u8]) -> String {
    STANDARD.encode(Md5::digest(data))
}

/// Base64 big-endian CRC32C of `data` (the form GCS returns in `crc32c`).
pub fn crc32c_base64(data: &[u8]) -> String {
    STANDARD.encode(crc32c(data).to_be_bytes())
}

/// CRC-32C (Castagnoli, reflected polynomial 0x82F63B78) — the checksum GCS
/// stores per object. Verified against the standard check value in tests.
pub fn crc32c(data: &[u8]) -> u32 {
    let mut crc: u32 = 0xFFFF_FFFF;
    for &byte in data {
        crc ^= byte as u32;
        for _ in 0..8 {
            let mask = (crc & 1).wrapping_neg();
            crc = (crc >> 1) ^ (0x82F6_3B78 & mask);
        }
    }
    !crc
}

/// Verifies server-reported MD5/CRC32c against the uploaded bytes; a
/// mismatch is corruption (bytes in transit were altered), never success.
pub fn verify_integrity(data: &[u8], metadata: &ObjectMetadata, object: &str) -> Result<()> {
    if let Some(expected_md5) = &metadata.md5_hash {
        let actual = md5_base64(data);
        if actual != *expected_md5 {
            return Err(SoraError::corruption(
                None,
                format!("MD5 mismatch for '{object}': uploaded {actual}, server reported {expected_md5}"),
            ));
        }
    }
    if let Some(expected_crc) = &metadata.crc32c {
        let actual = crc32c_base64(data);
        if actual != *expected_crc {
            return Err(SoraError::corruption(
                None,
                format!("CRC32c mismatch for '{object}': uploaded {actual}, server reported {expected_crc}"),
            ));
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use parking_lot::Mutex as StdMutex;
    use std::sync::Arc;
    use tokio::io::{AsyncReadExt as _, AsyncWriteExt as _};
    use tokio::net::TcpListener;

    #[derive(Debug, Clone)]
    struct RecordedRequest {
        method: String,
        path: String,
        headers: Vec<(String, String)>,
        body: Vec<u8>,
    }

    impl RecordedRequest {
        fn header(&self, name: &str) -> Option<&str> {
            self.headers
                .iter()
                .find(|(k, _)| k.eq_ignore_ascii_case(name))
                .map(|(_, v)| v.as_str())
        }
    }

    struct MockResponse {
        status: u16,
        headers: Vec<(String, String)>,
        body: Vec<u8>,
    }

    impl MockResponse {
        fn new(status: u16, body: impl Into<Vec<u8>>) -> Self {
            MockResponse {
                status,
                headers: Vec::new(),
                body: body.into(),
            }
        }

        fn header(mut self, name: &str, value: &str) -> Self {
            self.headers.push((name.to_string(), value.to_string()));
            self
        }
    }

    fn metadata_json(name: &str, generation: &str, data: &[u8]) -> Vec<u8> {
        serde_json::json!({
            "name": name,
            "bucket": "test-bucket",
            "generation": generation,
            "metageneration": "1",
            "md5Hash": md5_base64(data),
            "crc32c": crc32c_base64(data),
            "size": data.len().to_string(),
        })
        .to_string()
        .into_bytes()
    }

    /// Spawns a one-request-per-connection HTTP mock on a loopback port.
    /// Returns `(base_url, recorded_requests, abort_handle)`.
    async fn spawn_mock<F>(
        handler: F,
    ) -> (
        String,
        Arc<StdMutex<Vec<RecordedRequest>>>,
        tokio::task::AbortHandle,
    )
    where
        F: Fn(&RecordedRequest) -> MockResponse + Send + Sync + 'static,
    {
        let listener = TcpListener::bind("127.0.0.1:0")
            .await
            .expect("bind mock server");
        let addr = listener.local_addr().expect("mock addr");
        let recorded: Arc<StdMutex<Vec<RecordedRequest>>> = Arc::new(StdMutex::new(Vec::new()));
        let handler = Arc::new(handler);
        let recorded_clone = recorded.clone();
        let handle = tokio::spawn(async move {
            loop {
                let Ok((mut socket, _)) = listener.accept().await else {
                    break;
                };
                let recorded = recorded_clone.clone();
                let handler = handler.clone();
                tokio::spawn(async move {
                    // Read headers.
                    let mut buffer: Vec<u8> = Vec::new();
                    let mut chunk = [0u8; 4096];
                    let header_end = loop {
                        let n = socket.read(&mut chunk).await.unwrap_or(0);
                        if n == 0 {
                            return;
                        }
                        buffer.extend_from_slice(&chunk[..n]);
                        if let Some(pos) = find_subslice(&buffer, b"\r\n\r\n") {
                            break pos + 4;
                        }
                        if buffer.len() > 1_000_000 {
                            return;
                        }
                    };
                    let header_text = String::from_utf8_lossy(&buffer[..header_end]).into_owned();
                    let mut lines = header_text.lines();
                    let request_line = lines.next().unwrap_or_default().to_string();
                    let mut method = String::new();
                    let mut path = String::new();
                    if let Some((m, rest)) = request_line.split_once(' ') {
                        method = m.to_string();
                        path = rest.split(' ').next().unwrap_or_default().to_string();
                    }
                    let mut headers: Vec<(String, String)> = Vec::new();
                    let mut content_length = 0usize;
                    for line in lines {
                        if let Some((name, value)) = line.split_once(':') {
                            let value = value.trim().to_string();
                            if name.eq_ignore_ascii_case("content-length") {
                                content_length = value.parse().unwrap_or(0);
                            }
                            headers.push((name.trim().to_string(), value));
                        }
                    }
                    let mut body = buffer[header_end..].to_vec();
                    while body.len() < content_length {
                        let n = socket.read(&mut chunk).await.unwrap_or(0);
                        if n == 0 {
                            break;
                        }
                        body.extend_from_slice(&chunk[..n]);
                    }
                    body.truncate(content_length);
                    let request = RecordedRequest {
                        method,
                        path,
                        headers,
                        body,
                    };
                    let response = handler(&request);
                    recorded.lock().push(request);
                    let mut out = format!(
                        "HTTP/1.1 {} X\r\nContent-Length: {}\r\nConnection: close\r\n",
                        response.status,
                        response.body.len()
                    )
                    .into_bytes();
                    for (name, value) in &response.headers {
                        out.extend_from_slice(format!("{name}: {value}\r\n").as_bytes());
                    }
                    out.extend_from_slice(b"\r\n");
                    out.extend_from_slice(&response.body);
                    let _ = socket.write_all(&out).await;
                    let _ = socket.flush().await;
                });
            }
        });
        (format!("http://{addr}"), recorded, handle.abort_handle())
    }

    fn find_subslice(haystack: &[u8], needle: &[u8]) -> Option<usize> {
        haystack.windows(needle.len()).position(|w| w == needle)
    }

    fn test_client(base: String) -> GcsStorageClient {
        GcsStorageClient::new(base, "test-bucket")
            .with_max_retries(3)
            .with_retry_base_delay(Duration::from_millis(1))
    }

    #[test]
    fn crc32c_and_md5_known_vectors() {
        // CRC32C check value for "123456789" is 0xE3069283 (RFC 3720).
        assert_eq!(crc32c(b"123456789"), 0xE306_9283);
        // MD5("abc") base64 is the well-known digest below.
        assert_eq!(md5_base64(b"abc"), "kAFQmDzST7DWlj99KOF/cg==");
        assert_eq!(crc32c_base64(b""), "AAAAAA==");
    }

    #[tokio::test]
    async fn upload_new_sends_if_generation_match_zero() {
        let (base, recorded, abort) = spawn_mock(|req| {
            let name = req
                .path
                .split("name=")
                .nth(1)
                .and_then(|s| s.split('&').next())
                .unwrap_or("obj")
                .to_string();
            MockResponse::new(200, metadata_json(&name, "111", &req.body))
        })
        .await;
        let client = test_client(base);
        let metadata = client
            .upload_new("new/file.txt", b"hello gcs".to_vec())
            .await
            .expect("upload_new");
        assert_eq!(metadata.generation.as_deref(), Some("111"));
        let requests = recorded.lock();
        assert_eq!(requests.len(), 1);
        assert_eq!(requests[0].method, "POST");
        assert!(
            requests[0].path.contains("ifGenerationMatch=0"),
            "create must be preconditioned on absence: {}",
            requests[0].path
        );
        assert!(requests[0].path.contains("uploadType=media"));
        assert_eq!(requests[0].body, b"hello gcs");
        abort.abort();
    }

    #[tokio::test]
    async fn update_with_generation_sends_expected_generation_and_maps_412() {
        // Success path: the expected generation travels in the URL.
        let (base, recorded, abort) =
            spawn_mock(|req| MockResponse::new(200, metadata_json("obj", "43", &req.body))).await;
        let client = test_client(base);
        let metadata = client
            .update_with_generation("obj", b"v2".to_vec(), Some("42"))
            .await
            .expect("update_with_generation");
        assert_eq!(metadata.generation.as_deref(), Some("43"));
        // Same client but server now reports the object moved on -> 412.
        drop(recorded);
        abort.abort();

        let (base, recorded, abort) =
            spawn_mock(|_req| MockResponse::new(412, b"precondition failed".to_vec())).await;
        let client = test_client(base);
        let error = client
            .update_with_generation("obj", b"v2".to_vec(), Some("42"))
            .await
            .expect_err("412 must surface as an error");
        assert!(
            matches!(error, SoraError::PreconditionFailed { .. }),
            "got {error:?}"
        );
        assert!(error.is_precondition_failed());
        if let SoraError::PreconditionFailed {
            file_id,
            expected_generation,
            ..
        } = &error
        {
            assert_eq!(file_id.as_deref(), Some("obj"));
            assert_eq!(expected_generation.as_deref(), Some("42"));
        } else {
            unreachable!()
        }
        // 412 is deterministic: exactly one attempt, no blind retry overwrite.
        assert_eq!(recorded.lock().len(), 1);
        abort.abort();

        // upload_new against an existing object is likewise a 412 conflict.
        let (base, _recorded, abort) =
            spawn_mock(|_req| MockResponse::new(412, b"exists".to_vec())).await;
        let client = test_client(base);
        let error = client
            .upload_new("obj", b"x".to_vec())
            .await
            .expect_err("exists");
        assert!(error.is_precondition_failed());
        abort.abort();
    }

    #[tokio::test]
    async fn generation_pinned_range_read_sends_generation_and_range() {
        let object_bytes: Vec<u8> = (0..100u8).collect();
        let expected = object_bytes.clone();
        let (base, recorded, abort) = spawn_mock(move |req| {
            let range = req.header("Range").unwrap_or("").to_string();
            // bytes=10-19
            let start: usize = range
                .strip_prefix("bytes=")
                .and_then(|r| r.split('-').next())
                .and_then(|s| s.parse().ok())
                .unwrap_or(0);
            let end: usize = range
                .split('-')
                .nth(1)
                .and_then(|s| s.parse().ok())
                .unwrap_or(0);
            MockResponse::new(206, expected[start..=end].to_vec())
        })
        .await;
        let client = test_client(base);
        let bytes = client
            .read_range_from_generation("obj.bin", "7", 10, 19)
            .await
            .expect("range read");
        assert_eq!(bytes, object_bytes[10..=19].to_vec());
        let requests = recorded.lock();
        assert_eq!(requests.len(), 1);
        assert!(
            requests[0].path.contains("generation=7"),
            "pinned generation in URL: {}",
            requests[0].path
        );
        assert!(requests[0].path.contains("alt=media"));
        assert_eq!(requests[0].header("Range"), Some("bytes=10-19"));
        abort.abort();
    }

    #[tokio::test]
    async fn resumable_upload_recovers_from_308_rewind() {
        // Data 10 bytes, chunk 4. The server acknowledges only the first
        // 2 bytes of the first chunk (308 Range: bytes=0-1), so the client
        // must resume at offset 2 rather than blindly continuing at 4.
        let committed = Arc::new(StdMutex::new(Vec::<u8>::new()));
        let committed_clone = committed.clone();
        let (base, recorded, abort) = spawn_mock(move |req| {
            if req.method == "POST" {
                // Initiation: hand back an absolute session URI built from
                // the request Host header, like real GCS does.
                let host = req.header("Host").unwrap_or("127.0.0.1").to_string();
                return MockResponse::new(200, b"{}".to_vec())
                    .header("Location", &format!("http://{host}/upload/session/abc"));
            }
            let range = req.header("Content-Range").unwrap_or("").to_string();
            let mut store = committed_clone.lock();
            if range == "bytes 0-3/10" {
                store.extend_from_slice(&req.body[..2]);
                MockResponse::new(308, Vec::new()).header("Range", "bytes=0-1")
            } else if range == "bytes 2-5/10" {
                store.extend_from_slice(&req.body);
                MockResponse::new(308, Vec::new()).header("Range", "bytes=0-5")
            } else if range == "bytes 6-9/10" {
                store.extend_from_slice(&req.body);
                let all = store.clone();
                MockResponse::new(200, metadata_json("obj", "99", &all))
            } else {
                MockResponse::new(400, format!("unexpected range {range}").into_bytes())
            }
        })
        .await;
        let client = test_client(base);
        let metadata = client
            .resumable_upload("obj", b"0123456789".to_vec(), 4, Some("0"))
            .await
            .expect("resumable upload with 308 recovery");
        assert_eq!(metadata.generation.as_deref(), Some("99"));
        assert_eq!(committed.lock().as_slice(), b"0123456789");
        let puts: Vec<String> = recorded
            .lock()
            .iter()
            .filter(|r| r.method == "PUT")
            .map(|r| r.header("Content-Range").unwrap_or("").to_string())
            .collect();
        assert_eq!(puts, vec!["bytes 0-3/10", "bytes 2-5/10", "bytes 6-9/10"]);
        abort.abort();
    }

    #[tokio::test]
    async fn integrity_mismatch_is_corruption_not_success() {
        let (base, _recorded, abort) = spawn_mock(|req| {
            // Wrong MD5 on purpose.
            let body = serde_json::json!({
                "name": "obj", "generation": "5", "md5Hash": "AAAAAAAAAAAAAAAAAAAAAA==",
            })
            .to_string()
            .into_bytes();
            let _ = req;
            MockResponse::new(200, body)
        })
        .await;
        let client = test_client(base);
        let error = client
            .upload_new("obj", b"data".to_vec())
            .await
            .expect_err("mismatch");
        assert!(
            matches!(error, SoraError::Corruption { .. }),
            "got {error:?}"
        );
        abort.abort();
    }

    #[tokio::test]
    async fn transient_5xx_is_retried_with_backoff() {
        let attempts = Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let attempts_clone = attempts.clone();
        let (base, _recorded, abort) = spawn_mock(move |req| {
            let n = attempts_clone.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
            if n < 2 {
                MockResponse::new(503, b"unavailable".to_vec())
            } else {
                MockResponse::new(200, metadata_json("obj", "3", &req.body))
            }
        })
        .await;
        let client = test_client(base);
        let metadata = client
            .upload_new("obj", b"retry-me".to_vec())
            .await
            .expect("eventual success");
        assert_eq!(metadata.generation.as_deref(), Some("3"));
        assert_eq!(attempts.load(std::sync::atomic::Ordering::Relaxed), 3);
        abort.abort();
    }

    #[tokio::test]
    async fn bearer_token_is_sent() {
        let (base, recorded, abort) =
            spawn_mock(|req| MockResponse::new(200, metadata_json("obj", "1", &req.body))).await;
        let client = GcsStorageClient::with_bearer_token(base, "test-bucket", "secret-token")
            .with_retry_base_delay(Duration::from_millis(1));
        client
            .upload_new("obj", b"x".to_vec())
            .await
            .expect("upload");
        assert_eq!(
            recorded.lock()[0].header("Authorization"),
            Some("Bearer secret-token")
        );
        abort.abort();
    }
}
