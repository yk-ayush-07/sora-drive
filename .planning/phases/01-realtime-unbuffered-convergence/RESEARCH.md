# Phase 01: Realtime Unbuffered Convergence into Cloud - Research

**Researched:** 2026-12-31
**Domain:** Windows 11 Cloud Filter (`cldflt.sys`), C# (.NET 8) Sync Engine, Rust (`sora-engine`) Storage Engine, GCS / Google Drive / S3-compatible object storage
**Confidence:** HIGH (all codebase claims verified by direct file reads this session)

## Summary

Today, Sora Drive does **not** achieve realtime unbuffered convergence to cloud storage on either the production C# stack (`src/`) or the opt-in Rust sidecar (`rust/sora-engine/`). Between an application write/close inside the sync root and durable cloud acknowledgement sit multiple **timers, polling loops, full-file SHA-256 pre-scans, debounce delays, intermediate L1/L2 cache copies, and whole-object `byte[]` / `MemoryStream` / `Vec<u8>` buffers**. Furthermore, the Rust sidecar (`UseRustEngine`) currently wires a stub `CloudResolver` returning `None` for every account, so no live cloud uploads flow through Rust yet.

The single highest-leverage vertical slice (tracer) to move toward realtime convergence without buffering is on the **C# production path** (`CloudFilterSyncProvider` -> `SoraSyncOrchestrator` -> `UploadQueueManager` -> `GoogleCloudStorageProvider` / `WriteCacheEngine`):
1. Replace the `FileSystemWatcher` + `400 ms` delay + `WaitForFileReadyAsync` (`150 ms x 15` polling) trigger with immediate **`CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION`** (keeping `FileSystemWatcher` only as a fallback for brand-new non-placeholder files not yet converted).
2. Remove the **full-file `ReadAllBytesAsync` / `MemoryStream` / `data.ToArray()`** buffering inside `GoogleCloudStorageProvider.UploadMediaAsync` and `WriteCacheEngine.UploadBlockAsyncCore` — stream directly from `FileStream` / `Stream` into the resumable upload session with server-side `ifGenerationMatch` preconditions.
3. Skip the **redundant full-file SHA-256 pre-scan** on fresh single-shot uploads inside `UploadQueueManager.ExecuteSingleUploadAsync` (compute hash incrementally during streaming upload instead).

**Primary recommendation:** Deliver a C# tracer slice first that streams a closed modified file directly from `FileStream` to GCS with `ifGenerationMatch` on `NOTIFY_FILE_CLOSE_COMPLETION` without `MemoryStream`/`ReadAllBytesAsync` full buffering or debounce/polling timers, then expand to S3/Drive streaming, Rust live `CloudResolver` wiring, and sub-second push-based remote-to-local convergence.

---

## Project Constraints (from GEMINI.md)

Every plan for this phase MUST preserve these invariants `[VERIFIED: GEMINI.md:1-17]`:
- **Per-user desktop install only**: Keep `HKCU` Registry + Inno Setup 6 (`installer/SoraDrive.iss`). Never introduce MSIX/Sparse Packages, Windows Developer Mode requirements, WinFsp kernel drivers, or self-signed dev certificates.
- **Single Explorer Navigation Pane entry**: Exclusively managed through `ExplorerIntegrationManager` (`HKCU\...\CLSID\{B7A4D810-4D3C-4B8F-9A12-5E2C8A7F1001}`, `"Sora Drive"`).
- **Never call `StorageProviderSyncRootManager.Register`** inside `SyncRootRegistrar`. Keep `UnregisterWinRtEntryIfPresent` and `CleanupLegacyWinRtSidebarEntries`.
- **`CfExecute` contract**: Every `PInvoke.CfExecute` call in `CloudFilterSyncProvider` must use `CreateOperationInfo` (`RequestKey = info.RequestKey`) and `OpParamSize(...)`.
- **Hydration policy**: Register native sync roots with `CF_HYDRATION_POLICY_FULL` + `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` (never `PARTIAL` or `PROGRESSIVE`).
- **Idempotent registration**: Keep `SyncRootRegistrar.RegisterAsync` idempotent (`CfGetSyncRootInfoByPath` check + `CF_REGISTER_FLAG_UPDATE` + `Unregister` retry).
- **Offline directory safety**: Never use `SearchOption.AllDirectories` directly on `SyncRootPath`; skip unpopulated `FileAttributes.Offline` subdirectories.
- **WPF UI thread safety**: Never block the WPF UI thread (`DispatcherSynchronizationContext`) on async `ConfigStore.LoadAsync().GetAwaiter().GetResult()`; use synchronous `ConfigStore.Load()` for `--register-explorer` / CLI paths.
- **Toolchain hygiene**: Prepend `$env:LocalAppData\Microsoft\dotnet` to `$env:PATH` before running `dotnet`. Stop any automated/test `SoraDrive.UI.exe` processes when finished so `Local\SoraDrive_UnifiedTrayApp_Mutex` never blocks desktop launch.

---

## Architectural Responsibility Map

| Capability | Primary Tier | Secondary Tier | Rationale |
|------------|-------------|----------------|-----------|
| Local close/write detection (`NOTIFY_FILE_CLOSE_COMPLETION`) | Windows CFAPI (`cldflt.sys`) / `CloudFilterSyncProvider` | `FileSystemWatcher` (new non-placeholder files) | Kernel delivers exact close completion with `FileIdentity`, eliminating polling/debounce races |
| Streaming upload & generation-pinned commit | Cloud Provider (`GoogleCloudStorageProvider`, `S3CompatibleProvider`, `GoogleDriveProvider`) | `UploadQueueManager` / `WriteCacheEngine` | Providers own HTTP chunking, `ifGenerationMatch`, MD5/CRC32C verification, and `308` resume |
| Crash durability / conflict state | WAL (`CrashSafeWriteAheadJournal` / `WriteAheadJournal`) | `UploadQueueManager` persistence | Never report `CloudAcked` before server HTTP 2xx durable ack |
| Remote-to-local convergence | `SoraSyncOrchestrator` + Cloud Provider | — | Currently 45 s delta polling; push (Pub/Sub / webhooks / long-poll) belongs in provider/orchestrator adapter |
| Sidecar IPC control plane | `sora-engine` (`ipc/mod.rs`) | `SoraSyncOrchestrator` | Opt-in via `UseRustEngine = false` default; currently mirrors profile/pin/pause gates only |

---

## 1. Current Write & Upload Buffering Points

### 1.1 C# Production Stack (`src/`)

Every buffer, timer, polling delay, memory copy, and queue between an app write/close and durable cloud acknowledgement:

| Component | Exact Location | Mechanism / Default | Latency / Buffer Impact |
|-----------|----------------|---------------------|-------------------------|
| Config default write mode | `src/SoraDrive.Core/Models/SoraDriveConfig.cs:49` | `public CacheWriteMode WriteMode { get; init; } = CacheWriteMode.WriteBack;` | Defaults to deferred write-back rather than write-through. |
| Config default Rust flag | `src/SoraDrive.Core/Models/SoraDriveConfig.cs:71` | `public bool UseRustEngine { get; init; } = false;` | Opt-in sidecar disabled by default. |
| Explorer edit debounce | `src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs:1017-1019` | `await Task.Delay(400);` inside `QueueLocalEditSync` | Fixed 400 ms wait before even checking if file is ready. |
| Explorer folder delay | `src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs:1068` | `await Task.Delay(500);` inside `QueueLocalCreationSync` | Fixed 500 ms wait on directory creation. |
| File stability polling | `src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs:1096-1122` | `WaitForFileReadyAsync`: `for (int i = 0; i < 15; i++)` with `await Task.Delay(150);` | Requires two identical `probe.Length` reads 150 ms apart (minimum 150 ms, up to 2.25 s; fails open/false after 15 tries). |
| Missing close callback | `src/SoraDrive.SyncEngine/CloudFilterSyncProvider.cs:126-135` | Registers only `FETCH_DATA`, `CANCEL_FETCH_DATA`, `FETCH_PLACEHOLDERS`, `NOTIFY_DELETE`, `NOTIFY_RENAME` | No `CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION` registered; edits rely entirely on `FileSystemWatcher`. |
| Unbounded upload queue | `src/SoraDrive.SyncEngine/UploadQueueManager.cs:24` | `Channel.CreateUnbounded<UploadTaskItem>()` with `int maxConcurrency = 4` (line 61) | All uploads pass through in-memory channel before worker pickup. |
| Upload persistence debounce | `src/SoraDrive.SyncEngine/UploadQueueManager.cs:76, 370-377` | `_persistTimer?.Change(500, Timeout.Infinite);` | 500 ms debounce timer for `uploads.json` + `uploads-wal.jsonl` (separate from immediate `PersistPendingAsync` on resumable updates at lines 501, 521). |
| Full-file SHA-256 pre-scan | `src/SoraDrive.SyncEngine/UploadQueueManager.cs:487-492, 620-625` | `ComputeFileSha256HexAsync` reads the entire file on disk before upload starts | Doubles disk I/O and delays first byte sent to cloud proportionally to file size. |
| Full-file encrypt? | `src/SoraDrive.SyncEngine/UploadQueueManager.cs:568-570` | `CreateDeterministicEncryptingReadStream` | Actually **streams** encryption on the fly (good — no full-file buffer here). |
| `WriteCacheEngine` flush timer | `src/SoraDrive.SyncEngine/WriteCacheEngine.cs:126` | `_flushInterval = flushInterval ?? TimeSpan.FromMilliseconds(250);` | Background `FlusherLoopAsync` polls every 250 ms (lines 410-427). |
| `WriteCacheEngine` memory copy (WriteThrough & WriteBack) | `src/SoraDrive.SyncEngine/WriteCacheEngine.cs:175, 224, 549` | `data.ToArray()` (lines 175, 224) and `using var ms = new MemoryStream(data);` (line 549) | Copies every written block onto managed heap and wraps in `MemoryStream` even in `WriteThrough` mode. |
| `WriteCacheEngine` L1/L2 double write | `src/SoraDrive.SyncEngine/WriteCacheEngine.cs:165` + `src/SoraDrive.Cache/HybridCacheManager.cs:157-196` | `WriteRangeAsync` copies to `blockData = ...ToArray()`, writes L1 RAM **and** L2 CAS disk, and calls `EvictIfNeededAsync` | For partial blocks, also performs read-modify-write via `ReadBlockAsync`. |
| `WriteCacheEngine` retry backoff | `src/SoraDrive.SyncEngine/WriteCacheEngine.cs:518-534` | `const int maxAttempts = 5;` with `Math.Pow(2, attempt)` seconds (2, 4, 8, 16 s) | Long stall on transient failure; no jitter. |
| `UploadQueueManager` retry backoff | `src/SoraDrive.SyncEngine/UploadQueueManager.cs:456-470` | `const int maxAttempts = 5;` with `Math.Pow(2, attempt)` seconds | Same 2/4/8/16 s backoff without jitter. |
| Remote-to-local delta polling | `src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs:474` | `await Task.Delay(TimeSpan.FromSeconds(45), ct);` | **45-second** polling interval for remote changes. No push listener exists. |
| Folder-name cache TTL | `src/SoraDrive.SyncEngine/UploadQueueManager.cs:22` | `FolderNameCacheTtl = TimeSpan.FromSeconds(15);` | Conflict-safe naming may miss concurrent remote creates for up to 15 s (until server 412). |
| Offline/background poll wait | `src/SoraDrive.SyncEngine/UploadQueueManager.cs:288` | `await Task.Delay(50, serviceCt);` | 50 ms busy-poll loop while paused/offline instead of async signal. |
| Post-upload dehydration | `src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs:1224-1231` | `ConvertToPlaceholder` + `DehydratePlaceholder` / `UpdatePlaceholderAndDehydrate` | Runs only after full upload completes; catches and swallows all exceptions (line 1257). |

Verbatim `WriteSyncState` enum `[VERIFIED: src/SoraDrive.SyncEngine/WriteCacheEngine.cs:14-24]`:
```csharp
public enum WriteSyncState
{
    /// <summary>Written locally only; dirty and pending cloud upload (WriteBack mode).</summary>
    PendingLocalDirty,
    /// <summary>Durably uploaded and server acknowledged.</summary>
    CloudAcked,
    /// <summary>Remote ETag/ModifiedUtc diverged; write-back blocked by conflict.</summary>
    Conflict,
    /// <summary>Upload failed after exhausting retries.</summary>
    Failed
}
```

### 1.2 Rust Storage Engine (`rust/sora-engine/src/`)

| Component | Exact Location | Mechanism / Default | Latency / Buffer Impact |
|-----------|----------------|---------------------|-------------------------|
| Stub `CloudResolver` | `rust/sora-engine/src/main.rs:304` | `let resolver: CloudResolver = Arc::new(|_account_id: &str| None);` | **No live cloud client wired**; comment (lines 300-303) explicitly states wiring live GCS clients is a later phase. |
| Flush interval ticker | `rust/sora-engine/src/synchronization/mod.rs:146, 189-199` | `flush_interval: Duration::from_millis(250)` with `tokio::time::interval(interval)` | 250 ms polling ticker for WriteBack flushing. |
| WAL base64 full-payload copy | `rust/sora-engine/src/synchronization/mod.rs:78, 260, 274` | `data_base64: STANDARD.encode(data)` + `data: data.to_vec()` | Encodes entire block as base64 in JSON inside WAL frame, plus clones raw `Vec<u8>` into `pending` HashMap. |
| Synchronous `sync_all()` per frame | `rust/sora-engine/src/journal/mod.rs:163` | `file.sync_all()?;` (`FlushFileBuffers` on Windows) | Strong crash durability, but serializes every append behind disk flush. |
| `WriteCacheEngine` WriteThrough copy | `rust/sora-engine/src/synchronization/mod.rs:265, 571` | Writes L1/L2 cache first, WAL `sync_all()`, then `data.to_vec()` on every upload retry attempt | Extra clone + local disk round-trip before network send. |
| `GcsStorageClient` buffered uploads | `rust/sora-engine/src/cloud_storage/mod.rs:297-318, 397-415` | `media_upload` clones `body = data.to_vec()`; `resumable_upload` takes `data: Vec<u8>` and copies `chunk = data[offset..chunk_end].to_vec()` | Entire object must reside in memory as `Vec<u8>`; no streaming `AsyncRead` / `reqwest::Body::wrap_stream`. |
| Missing close callback in Rust CFAPI | `rust/sora-engine/src/filesystem/mod.rs:1257-1305` | Registers only `FETCH_DATA`, `CANCEL_FETCH_DATA`, `FETCH_PLACEHOLDERS`, `NOTIFY_DELETE`, `NOTIFY_RENAME` | No `CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION` registered. |
| Sequential IPC server | `rust/sora-engine/src/ipc/mod.rs:15-17, 502` | `DEFAULT_PIPE_NAME = r"\\.\pipe\SoraDrive.Engine.v1"`, `MAX_FRAME_BYTES = 64 * 1024` | Serves one client sequentially; control-plane RPC only (no data streaming methods). |

Verbatim `IpcRequest` methods `[VERIFIED: rust/sora-engine/src/ipc/mod.rs:47-74]`:
```rust
pub enum IpcRequest {
    Ping,
    GetStatus,
    GetPerformanceSnapshot,
    SetWorkloadProfile { profile: String },
    PinGame { folder_path: String, game_name: String },
    UnpinGame { folder_path: String },
    VerifyGameReadiness { folder_path: String, game_name: String },
    HydrateGame { folder_path: String },
    PauseBackgroundSync,
    ResumeBackgroundSync,
    EnterOfflineMode,
    ExitOfflineMode,
    VerifyCacheIntegrity,
    Shutdown,
}
```
Notice there are **no** `WriteFile`, `FlushFile`, or `SyncNow` IPC methods yet.

---

## 2. Cloud Backend Streaming & Realtime Capabilities

| Provider | Interfaces Implemented | Upload Path (Buffered vs Streaming) | Resumable / Part Size | Generation Precondition | Delta / Push Support |
|----------|------------------------|-------------------------------------|-----------------------|-------------------------|----------------------|
| **GCS** (`GoogleCloudStorageProvider.cs`) | `IGenerationAwareCloudProvider`, `IResumableCloudProvider` (line 25) | `UploadMediaAsync` **buffers entire stream** via `ReadAllBytesAsync` -> `MemoryStream` -> `ToArray()` (lines 516, 1026-1031). `UploadResumableAsync` reads chunk-by-chunk via `ReadChunkAtAsync` into `byte[chunkLength]` (line 605). | `ResumableChunkBytes = 256 * 1024` (256 KiB, line 30) | **Yes**: `ifGenerationMatch=0` on create (lines 384, 557); `ifGenerationMatch=<gen>` on update/delete; HTTP 412 -> `CloudPreconditionFailedException` (line 1011). Note: `UploadResumableAsync` passes `ifGenerationMatch = null` when `existingRemoteFileId != null` (line 557) — **gap** for race-free updates! | **None**: does not override `GetDeltaChangesAsync` (inherits default `null` from `ICloudProvider.cs:45`). No Pub/Sub listener. |
| **Google Drive** (`GoogleDriveProvider.cs`) | `IResumableCloudProvider` (line 15) | `UploadResumableCoreAsync` **streams** in fixed chunks from `Stream` (lines 281-319), no full-file `MemoryStream`. | `UploadChunkBytes = 8 * 1024 * 1024` (8 MiB, line 20) | **No** (`ifGenerationMatch` unsupported on Drive API v3). | **Polling only**: overrides `GetDeltaChangesAsync` (line 497) using `changes/startPageToken` + `changes?pageToken=`. No Drive webhook/channel push. |
| **S3-compatible** (`S3CompatibleProvider.cs`) | `ICloudProvider` only (line 17) | Single-shot `<= 8 MiB` buffers `ReadExactOrLessAsync` -> `byte[]` (line 286). Multipart `> 8 MiB` reads `8 MiB` parts into `byte[] buffer` (lines 300-318). **Does not implement `IResumableCloudProvider`** (no persisted session resume on crash). | `MultipartThresholdBytes = 8 * 1024 * 1024`, `UploadPartBytes = 8 * 1024 * 1024` (lines 19-20) | **No** (`If-Match` / `If-None-Match` not sent). | **None**: inherits default `null` for `GetDeltaChangesAsync`. No S3 event/SQS listener. |
| **Dropbox / OneDrive** | `DropboxProvider.cs:391`, `OneDriveProvider.cs:430` | Both implement `GetDeltaChangesAsync` (found via grep; internals not audited this phase). | — | — | Polling via `SoraSyncOrchestrator.DeltaSyncLoopAsync` (45 s). |

### Notable GCS Bugs / Gaps Discovered
1. `GoogleCloudStorageProvider.UploadResumableAsync` (`src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs:557`) sets:
   `string? ifGenerationMatch = existingRemoteFileId is null ? "0" : null;`
   So updating an existing file via the resumable path does **not** carry the placeholder's `expectedGeneration`, allowing silent clobber on concurrent writers.
2. `GoogleCloudStorageProvider.ResumableChunkBytes` is `256 * 1024` (256 KiB, line 30). For multi-megabyte files, 256 KiB per HTTP `PUT` incurs massive per-request round-trip latency; GCS allows any multiple of 256 KiB (e.g., adaptive 256 KiB for the first fast chunk / small files, scaling up to 4–8 MiB for sustained streams).
3. `GoogleCloudStorageProvider` has **no `GetDeltaChangesAsync`**, so remote GCS changes are invisible until manual refresh / folder re-list.
4. `GoogleCloudStorageProvider.UploadMediaAsync` (line 516) buffers the entire object in RAM via `ReadAllBytesAsync`, and calls `VerifyMd5` after full upload.

---

## 3. CFAPI (`cldflt.sys`) & Immutable Object Storage Reality Check

### What "Realtime Convergence Without Buffer" CAN Achieve
1. **Eliminate write-back timer & polling delays**: Register `CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION` in `CloudFilterSyncProvider` so Windows immediately notifies Sora Drive the instant a modified placeholder or file handle closes — removing the `400 ms` delay and `150 ms x 15` `WaitForFileReadyAsync` polling loop.
2. **Eliminate intermediate RAM/cache copies on upload**: Stream directly from `FileStream` (or `PipeStream`/decrypt-on-the-fly `Stream` wrapper) into HTTP resumable upload requests (`HttpContent` subclass or chunked `PUT` streaming) instead of `ReadAllBytesAsync`, `MemoryStream`, `data.ToArray()`, or base64-in-JSON WAL payloads.
3. **Stream resumable chunks as bytes arrive**: Send adaptive chunks (starting at 256 KiB for immediate time-to-first-byte on GCS, scaling up to 4–8 MiB) over pooled HTTP/2 keep-alive connections (`HttpConnectionPool.Shared`).
4. **Atomic generation-preconditioned commits**: Pass `expectedGeneration` (`ifGenerationMatch=<gen>`) through `UploadResumableAsync` / `UpdateWithGenerationAsync` so concurrent writers fail cleanly with HTTP 412 (`CloudPreconditionFailedException`) instead of silently overwriting.
5. **Sub-second remote-to-local convergence**: Replace the fixed 45-second `DeltaSyncLoopAsync` timer with provider-appropriate low-latency signals (e.g., GCS Pub/Sub pull subscription or short-interval object-generation check; Drive Changes API push channel / adaptive backoff polling; S3 event queue where configured).

### What CANNOT Be Done (Physics & API Constraints)
1. **True remote POSIX random byte-range in-place writes**: GCS, S3, and Google Drive expose **immutable object semantics** (creating a new object generation on commit). Modifying 4 KiB at offset 1 MiB cannot mutate those bytes in place remotely without either re-uploading the full object or uploading a delta part + server-side `compose`/multipart copy.
2. **Reporting `CloudAcked` before server durable acknowledgement**: `WriteSyncState.CloudAcked` MUST only be emitted after HTTP 200/201 from the object store. Any local-only write before server ack must remain `PendingLocalDirty` (never fake zero-latency durability).
3. **Zero-copy bypass of local NTFS before close on CFAPI**: Windows `cldflt.sys` writes go to the local NTFS file first; the provider receives `NOTIFY_FILE_CLOSE_COMPLETION` when the writer closes its handle (not per-`WriteFile` syscall). Real-time per-byte intercept before close would require a kernel filesystem minifilter or WinFsp driver, which violates `GEMINI.md` constraints.

---

## 4. Don't Hand-Roll

| Problem | Don't Build | Use Instead | Why |
|---------|-------------|-------------|-----|
| Atomic conditional overwrites | Client-side `GetMetadataAsync` check-then-PUT race | GCS `ifGenerationMatch` + HTTP 412 (`IGenerationAwareCloudProvider`) | TOCTOU race between metadata GET and upload PUT; server enforces atomicity. |
| Resumable upload crash recovery | Custom chunk bitmap + temp file stitching | GCS `308 Resume Incomplete` / Drive resumable session / S3 Multipart | Already implemented in `GoogleCloudStorageProvider` and `GoogleDriveProvider`. |
| Per-user OS file-close hooks | Polling `FileSystemWatcher` + `WaitForFileReadyAsync` length probes | CFAPI `CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION` | Kernel-exact signal with `FileIdentity`, zero wasted I/O or 400 ms–2.25 s delays. |
| Cross-process control plane | Custom socket protocol | Existing `\\.\pipe\SoraDrive.Engine.v1` length-prefixed JSON-RPC (`rust/sora-engine/src/ipc/mod.rs`) | Already has current-user-SID DACL security descriptor. |

---

## 5. Recommended Architecture & Tracer-First Scope

### System Data Flow (Target Tracer)

```text
App writes & closes file inside Sync Root
  └─> cldflt.sys fires CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION
        └─> CloudFilterSyncProvider.OnNotifyFileCloseCompletion (reads FileIdentity + Generation)
              └─> SoraSyncOrchestrator (bypasses 400ms delay & 150msx15 WaitForFileReadyAsync)
                    └─> UploadQueueManager (skips pre-upload full-file SHA-256 scan; hashes incrementally)
                          └─> FileStream (direct read, optional SeekableAesGcmCrypto streaming wrapper)
                                └─> GoogleCloudStorageProvider.UploadResumableAsync
                                      (ifGenerationMatch=<expectedGen>, adaptive 256 KiB -> 4 MiB chunks)
                                      └─> HTTP 200/201 -> CloudAcked + UpdatePlaceholderAndDehydrate (new Generation)
                                      └─> HTTP 412     -> Conflict (PreserveConflictCopy, never overwrite)
```

### Phase Slices (Dependency-Ordered)

1. **Tracer Slice (Smallest High-Impact Vertical Slice — C# + GCS)**:
   - Wire `CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION` in `src/SoraDrive.SyncEngine/CloudFilterSyncProvider.cs` and expose an event consumed by `src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs` to enqueue modified placeholders immediately (0 ms debounce, no `WaitForFileReadyAsync` polling).
   - Add `expectedGeneration` parameter (or overload) to `IResumableCloudProvider.UploadResumableAsync` (`src/SoraDrive.Core/Interfaces/ICloudProvider.cs`) and honor it in `src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs` (fixing the `null` precondition gap on line 557).
   - Remove `ReadAllBytesAsync` full-file buffering in `GoogleCloudStorageProvider.UploadMediaAsync` (stream directly from `Stream` via `StreamContent` or route through streaming `UploadResumableAsync`).
   - Add unit tests in `tests/SoraDrive.CloudProviders.Tests/` and `tests/SoraDrive.SyncEngine.Tests/` proving: (a) close completion triggers immediate upload without 400 ms delay, (b) `ifGenerationMatch` is sent on resumable update and HTTP 412 yields conflict without clobbering, (c) zero `MemoryStream` full-object buffering on the upload path.

2. **Expansion Slice A (Eliminate Queue/Cache Redundant Buffering & Hashing — C#)**:
   - In `src/SoraDrive.SyncEngine/UploadQueueManager.cs`: replace pre-upload `ComputeFileSha256HexAsync` full-file scan with incremental hashing during streaming upload (only needed for resumable session invalidation on retry).
   - Replace the 50 ms polling loop (`UploadQueueManager.cs:288`) with a `SemaphoreSlim` / `TaskCompletionSource` wake-up signal.
   - Remove `data.ToArray()` + `MemoryStream` in `src/SoraDrive.SyncEngine/WriteCacheEngine.cs` (`WriteThrough` mode) by uploading directly from `ReadOnlyMemory<byte>` / `Stream` or `ReadOnlyMemoryContent`.

3. **Expansion Slice B (Multi-Provider Parity — GCS Chunking, S3 Resumable, Delta/Push)**:
   - Scale GCS resumable chunk size adaptively (start at `256 KiB` for low TTFB, ramp to `4 MiB` / `8 MiB`).
   - Implement `IResumableCloudProvider` + optional `If-Match` / `If-None-Match` in `src/SoraDrive.CloudProviders/S3/S3CompatibleProvider.cs`.
   - Implement `GetDeltaChangesAsync` (or Pub/Sub push adapter) for `GoogleCloudStorageProvider` and replace fixed 45 s `DeltaSyncLoopAsync` delay in `SoraSyncOrchestrator.cs` with adaptive/push wake-up.

4. **Expansion Slice C (Rust Engine Parity — Only if migrating off C#)**:
   - Replace stub `CloudResolver` (`rust/sora-engine/src/main.rs:304`) with live `GcsStorageClient`.
   - Refactor `CloudStorageClient::resumable_upload` (`rust/sora-engine/src/cloud_storage/mod.rs`) to accept a streaming reader instead of `Vec<u8>`.
   - Stop storing full `data_base64` inside JSON WAL frames for large writes (store content hash + offset referencing local file/CAS block).
   - Register `CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION` in `rust/sora-engine/src/filesystem/mod.rs`.

---

## Common Pitfalls

- **Breaking `CF_OPERATION_INFO` on new CFAPI callback**: Remember `NOTIFY_FILE_CLOSE_COMPLETION` is a notification callback — check `cfapi.h` / CsWin32 signature carefully; do not call `CfExecute` with wrong `OpParamSize`.
- **Re-entrant close notifications**: When Sora Drive itself calls `UpdatePlaceholderAndDehydrate` after upload completes, Windows may fire another close notification. Guard using `IsPlaceholderInSync(fullPath)` (already used in `SoraSyncOrchestrator.cs:1027`) so clean in-sync placeholders are ignored.
- **GCS resumable 256 KiB alignment**: Non-final chunks sent to GCS resumable uploads MUST be exact multiples of `256 * 1024` bytes (`GoogleCloudStorageProvider.cs:30`).
- **Rust `SRWL` vs C# `SORA` WAL magic**: Never point both engines at the same WAL file (`rust/sora-engine/src/journal/mod.rs:19-21`).
- **Over-optimizing `WriteBack` durability**: Do not remove `flushToDisk: true` / `sync_all()` from WAL appends before reporting durability; crash recovery depends on it.

---

## Environment Availability

Verified in this session:

| Dependency | Available | Version |
|------------|-----------|---------|
| `.NET SDK` (`$env:LocalAppData\Microsoft\dotnet`) | ✓ | `8.0.428` |
| `cargo` (Rust toolchain) | ✓ | `1.101.0 (6b5fa4792 2026-12-16)` |

---

## Validation Architecture

### Existing Test Suites & Commands
- **C# solution tests**:
  ```powershell
  $env:PATH = "$env:LocalAppData\Microsoft\dotnet;" + $env:PATH
  dotnet test "tests\SoraDrive.CloudProviders.Tests\SoraDrive.CloudProviders.Tests.csproj"
  dotnet test "tests\SoraDrive.SyncEngine.Tests\SoraDrive.SyncEngine.Tests.csproj"
  dotnet test "tests\SoraDrive.Cache.Tests\SoraDrive.Cache.Tests.csproj"
  dotnet test "tests\SoraDrive.Core.Tests\SoraDrive.Core.Tests.csproj"
  ```
- **Rust engine tests & lint**:
  ```powershell
  cargo test --manifest-path "rust\Cargo.toml"
  cargo clippy --manifest-path "rust\Cargo.toml" --all-targets
  ```

---

## Sources

### Primary (In-Repo Code Verified This Session)
- `GEMINI.md:1-17`
- `src/SoraDrive.Core/Models/SoraDriveConfig.cs:1-131`
- `src/SoraDrive.Core/Interfaces/ICloudProvider.cs:1-102`
- `src/SoraDrive.SyncEngine/WriteCacheEngine.cs:1-635`
- `src/SoraDrive.SyncEngine/UploadQueueManager.cs:1-774`
- `src/SoraDrive.SyncEngine/PlaceholderManager.cs:1-612`
- `src/SoraDrive.SyncEngine/CloudFilterSyncProvider.cs:1-630`
- `src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs:1-2367`
- `src/SoraDrive.Cache/HybridCacheManager.cs:1-300`
- `src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs:1-1049`
- `src/SoraDrive.CloudProviders/GoogleDrive/GoogleDriveProvider.cs:1-706`
- `src/SoraDrive.CloudProviders/S3/S3CompatibleProvider.cs:1-594`
- `rust/sora-engine/src/synchronization/mod.rs:1-800`
- `rust/sora-engine/src/journal/mod.rs:1-538`
- `rust/sora-engine/src/cloud_storage/mod.rs:1-800`
- `rust/sora-engine/src/filesystem/mod.rs:1-800, 1255-1315`
- `rust/sora-engine/src/ipc/mod.rs:1-800`
- `rust/sora-engine/src/main.rs:1-419`

## Metadata

**Research date:** 2026-12-31
**Valid until:** 30 days (codebase-grounded; re-verify after any phase modifies these files)
