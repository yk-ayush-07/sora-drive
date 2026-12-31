---
phase: 01-realtime-unbuffered-convergence
plan: 01
type: execute
wave: 1-3 (single cohesive phase plan, tracer-first)
depends_on: []
files_modified:
  - src/SoraDrive.Core/Interfaces/ICloudProvider.cs
  - src/SoraDrive.Core/Models/SoraDriveConfig.cs
  - src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs
  - src/SoraDrive.SyncEngine/CloudFilterSyncProvider.cs
  - src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs
  - src/SoraDrive.SyncEngine/UploadQueueManager.cs
  - src/SoraDrive.SyncEngine/WriteCacheEngine.cs
  - tests/SoraDrive.CloudProviders.Tests/GoogleCloudStorageProviderTests.cs
  - tests/SoraDrive.SyncEngine.Tests/UploadAndOrchestratorTests.cs
  - tests/SoraDrive.SyncEngine.Tests/WriteCacheEngineTests.cs
autonomous: true
requirements:
  - RT-01-CLOSE-NOTIFY
  - RT-02-GEN-PRECOND
  - RT-03-STREAM-MEDIA
  - RT-04-INLINE-SHA256
  - RT-05-WRITETHROUGH-STREAM
  - RT-06-ADAPTIVE-GCS-CHUNKS
  - RT-07-ADAPTIVE-DELTA-POLL
  - RT-08-RUST-PARITY-SCOPED
must_haves:
  truths:
    - "Closing a modified cloud placeholder inside the sync root triggers immediate upload enqueue via CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION without waiting for the 400 ms FileSystemWatcher delay or 150 ms x 15 WaitForFileReadyAsync polling."
    - "Re-entrant close notifications fired by UpdatePlaceholderAndDehydrate are ignored when IsPlaceholderInSync(fullPath) is true, and FileSystemWatcher cannot double-enqueue the same dirty file."
    - "Resumable updates to existing GCS objects send ifGenerationMatch=<expectedGeneration> when provided; HTTP 412 throws CloudPreconditionFailedException and never silently overwrites remote data."
    - "GoogleCloudStorageProvider.UploadMediaAsync streams directly from the input Stream without calling ReadAllBytesAsync or allocating a full-file MemoryStream/byte[] buffer."
    - "UploadQueueManager computes SHA-256 incrementally during streaming upload on fresh single-shot uploads instead of executing a separate full-file ComputeFileSha256HexAsync pre-scan."
    - "WriteCacheEngine honors CacheWriteMode.WriteThrough via a direct unbuffered stream/ReadOnlyMemory upload path without data.ToArray() + MemoryStream double-buffering, and never emits CloudAcked before durable HTTP 2xx acknowledgement."
    - "GCS resumable chunk sizing is configurable and workload-profile-aware in exact multiples of 256 KiB (256 KiB to 8 MiB) instead of hard-coded 256 KiB."
    - "DeltaSyncLoopAsync preserves its 45 s default interval while exposing an adaptive/signal-driven wake-up seam for faster remote-to-local convergence."
  artifacts:
    - path: "src/SoraDrive.SyncEngine/CloudFilterSyncProvider.cs"
      provides: "CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION registration and FileCloseCompleted event"
    - path: "src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs"
      provides: "Immediate close-triggered upload enqueue with re-entrancy guard and adaptive delta wake-up seam"
    - path: "src/SoraDrive.Core/Interfaces/ICloudProvider.cs"
      provides: "Backward-compatible expectedGeneration overload on IResumableCloudProvider"
    - path: "src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs"
      provides: "Generation-pinned resumable updates, streaming UploadMediaAsync, adaptive >=256 KiB-multiple chunks"
    - path: "src/SoraDrive.SyncEngine/UploadQueueManager.cs"
      provides: "Inline/incremental SHA-256 hashing during upload, expectedGeneration forwarding, event-driven pause wake-up"
    - path: "src/SoraDrive.SyncEngine/WriteCacheEngine.cs"
      provides: "Zero-copy WriteThrough upload path without unnecessary L1/L2 double-buffering or MemoryStream wrapping"
  key_links:
    - from: "src/SoraDrive.SyncEngine/CloudFilterSyncProvider.cs"
      to: "src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs"
      via: "FileCloseCompleted event invoked from OnNotifyFileCloseCompletion"
    - from: "src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs"
      to: "src/SoraDrive.SyncEngine/UploadQueueManager.cs"
      via: "EnqueueUpload passing existingRemoteFileId and expectedGeneration from FileIdentity"
    - from: "src/SoraDrive.SyncEngine/UploadQueueManager.cs"
      to: "src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs"
      via: "IResumableCloudProvider.UploadResumableAsync with expectedGeneration and streaming FileStream"
---

<objective>
Deliver **real-time, unbuffered, generation-safe cloud convergence** on Sora Drive's live C# production stack (`UseRustEngine = false`) using a **tracer-first** rollout across Waves 1–2, plus an explicitly scoped Wave 3 roadmap for Rust sidecar parity (Phase 02 candidate).

Purpose: Eliminate timer-driven write-back delays (`400 ms` + `150 ms x 15` polling), redundant full-file memory buffers (`ReadAllBytesAsync`, `MemoryStream`, `data.ToArray()`), redundant full-file SHA-256 pre-scans, and the silent-overwrite `ifGenerationMatch = null` race on GCS resumable updates — without violating Windows CFAPI or `GEMINI.md` invariants.
Output: Executable Wave 1 tracer slice, Wave 2 buffering/latency elimination tasks, Wave 3 scoped Rust parity roadmap, honest physics/API boundaries, STRIDE threat model, and verified acceptance criteria.
</objective>

<execution_context>
@~/.gemini/antigravity/gsd-core/workflows/execute-plan.md
@~/.gemini/antigravity/gsd-core/templates/summary.md
</execution_context>

<context>
@.planning/phases/01-realtime-unbuffered-convergence/RESEARCH.md
@GEMINI.md
@src/SoraDrive.Core/Interfaces/ICloudProvider.cs
@src/SoraDrive.Core/Models/SoraDriveConfig.cs
@src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs
@src/SoraDrive.SyncEngine/CloudFilterSyncProvider.cs
@src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs
@src/SoraDrive.SyncEngine/UploadQueueManager.cs
@src/SoraDrive.SyncEngine/WriteCacheEngine.cs
</context>

## Honest Technical Boundaries (What Cannot Be Eliminated)

These constraints stem from Windows CFAPI (`cldflt.sys`), immutable object storage semantics, and `GEMINI.md` project rules. No task in this phase attempts to bypass them:

1. **No remote in-place random byte-range writes on object storage**: GCS, S3, and Google Drive are immutable object stores. Mutating 4 KiB at offset 1 MiB requires writing a new object generation (full object rewrite or multipart/compose delta). "Unbuffered convergence" means zero unnecessary full-file RAM buffering and zero artificial timer/polling delays — not mutating immutable cloud objects in place.
2. **Never report `CloudAcked` before durable server acknowledgement**: `WriteSyncState.CloudAcked` MUST only be emitted after an HTTP `200`/`201` (or equivalent durable server commit) from the cloud provider. Any local-only write before server ack remains `PendingLocalDirty`.
3. **No per-`WriteFile` syscall intercept before handle close on CFAPI**: Windows `cldflt.sys` directs writes to the local NTFS file first and notifies the sync provider on `CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION` when the writer closes its handle. Intercepting individual pre-close byte writes would require a kernel minifilter or WinFsp driver, which is explicitly forbidden by `GEMINI.md`.
4. **No new kernel drivers, MSIX, or duplicate Explorer entries**: All changes stay within the per-user `HKCU` + Inno Setup 6 desktop architecture and the single `ExplorerIntegrationManager` entry (`{B7A4D810-4D3C-4B8F-9A12-5E2C8A7F1001}`).

## GEMINI.md Invariant Checklist (Applies to Every Wave)

- [ ] No MSIX/Sparse Packages, Windows Developer Mode, WinFsp, or self-signed dev certificates introduced.
- [ ] Single Explorer Navigation Pane entry preserved (`ExplorerIntegrationManager` only).
- [ ] `StorageProviderSyncRootManager.Register` is NEVER called; `UnregisterWinRtEntryIfPresent` and `CleanupLegacyWinRtSidebarEntries` remain untouched.
- [ ] Every `PInvoke.CfExecute` call in `CloudFilterSyncProvider` uses `CreateOperationInfo` (`RequestKey = info.RequestKey`) and `OpParamSize(...)`. (Note: `NOTIFY_FILE_CLOSE_COMPLETION` is a notification callback with no required `CfExecute` reply unless explicitly specified by `cfapi.h`; verify CsWin32 struct shape before coding.)
- [ ] Sync root registration keeps `CF_HYDRATION_POLICY_FULL` + `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` and idempotent `SyncRootRegistrar.RegisterAsync`.
- [ ] No `SearchOption.AllDirectories` directly on `SyncRootPath` (offline subdirectories skipped).
- [ ] No blocking `ConfigStore.LoadAsync().GetAwaiter().GetResult()` on the WPF UI thread.
- [ ] Prepend `$env:LocalAppData\Microsoft\dotnet` to `$env:PATH` before running `dotnet`. Stop any automated/test `SoraDrive.UI.exe` processes after verification.

---

<tasks>

## Wave 1 — End-to-End Tracer Slice (C# Production Path, `UseRustEngine = false`)

Goal: Prove one thin, production-quality, real-time, unbuffered, generation-safe cloud convergence path end-to-end:
`CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION` -> `SoraSyncOrchestrator` (0 ms debounce, guarded against re-entrancy & duplicate `FileSystemWatcher`) -> `UploadQueueManager` -> `GoogleCloudStorageProvider` (`ifGenerationMatch` preserved + streaming `UploadMediaAsync` with no `ReadAllBytesAsync`).

<task type="tracer">
  <name>Task 1.1: Register CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION and wire immediate enqueue in SoraSyncOrchestrator</name>
  <files>
    src/SoraDrive.SyncEngine/NativeMethods.txt
    src/SoraDrive.SyncEngine/CloudFilterSyncProvider.cs
    src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs
    tests/SoraDrive.SyncEngine.Tests/UploadAndOrchestratorTests.cs
  </files>
  <reversibility rating="two-way">Purely additive callback registration and event subscription behind existing sync root connection; reverting removes one entry from the CF_CALLBACK_REGISTRATION table and falls back to FileSystemWatcher.</reversibility>
  <action>
    1. In `src/SoraDrive.SyncEngine/NativeMethods.txt`, verify `CF_CALLBACK_CLOSE_COMPLETION_FLAGS` is emitted by CsWin32 (add it explicitly if not emitted transitively from `CF_CALLBACK_PARAMETERS`). `CF_CALLBACK_TYPE` is already present.
    2. In `src/SoraDrive.SyncEngine/CloudFilterSyncProvider.cs`, add an event `public event Action&lt;string, FileIdentity&gt;? FileCloseCompleted;` (matching existing `FileAccessed` / `ErrorOccurred` style) and a diagnostic counter `_closeCompletionCallbackCount` alongside `_renameCallbackCount` / `_deleteCallbackCount`.
    3. Add `OnNotifyFileCloseCompletion(CF_CALLBACK_INFO* callbackInfo, CF_CALLBACK_PARAMETERS* callbackParameters)` and register `CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION` in `Connect()` (pinning the delegate in `_pinnedDelegates` so GC never collects the native thunk).
    4. Inside `OnNotifyFileCloseCompletion`: increment the diagnostic counter, validate `callbackInfo->FileIdentityLength &gt; 0`, parse `FileIdentity.FromBytes(...)`, resolve `filePath` via `ResolveLocalPath(callbackInfo->VolumeDosName.ToString(), callbackInfo->NormalizedPath.ToString())`, and inspect `callbackParameters->Anonymous.CloseCompletion.Flags` (ignoring deletes via `CF_CALLBACK_CLOSE_COMPLETION_FLAG_DELETED` so `NOTIFY_DELETE` owns deletions). Do NOT call `CfExecute` with a mismatched `OpParamSize`; `NOTIFY_FILE_CLOSE_COMPLETION` is a fire-and-forget notification callback. Dispatch `FileCloseCompleted?.Invoke(filePath, identity)` on `Task.Run` so the kernel callback returns immediately without blocking `cldflt.sys`.
    5. In `src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs`, subscribe to `provider.FileCloseCompleted` where `CloudFilterSyncProvider` events are wired. Route it to a new `QueueImmediatePlaceholderCloseSync(string accountId, string mountPath, string fullPath, FileIdentity identity)` helper that:
       - Filters `IgnoredTempExtensions` identically to `QueueLocalEditSync` (`line 1030`).
       - Checks `File.Exists(fullPath)` and `File.GetAttributes(fullPath)` (skip directories and `FileAttributes.Offline`).
       - Guards re-entrant close loops (e.g., triggered by `UpdatePlaceholderAndDehydrate` after upload completes) by returning immediately if `_placeholderManager.IsPlaceholderInSync(fullPath)` is true.
       - Shares `_pendingDrops.TryAdd(fullPath, 0)` with `QueueLocalEditSync` (`Task.Delay(400)` at `line 1042`) and `QueueLocalCreationSync` (`line 1076`, `Task.Delay(500)` at `line 1099`) so a simultaneous `FileSystemWatcher` event never double-enqueues the same file (remove the key in `finally` after enqueue).
       - Skips the fixed `await Task.Delay(400)` and `WaitForFileReadyAsync` (`line 1129`) `150 ms x 15` polling loop completely because `cldflt.sys` guarantees the writer handle is already closed.
       - Resolves `parentFolderId` via `EnsureRemoteFolderChainAsync` and calls `SoraSyncOrchestrator.EnqueueUpload(fullPath, accountId, parentFolderId, existingRemoteFileId: identity.FileId, expectedGeneration: identity.Generation)` (paired with Task 1.2's parameter forwarding to `UploadQueueManager.Enqueue`).
    6. Keep `FileSystemWatcher` + `QueueLocalCreationSync` active as the fallback path for brand-new non-placeholder files not yet converted to CFAPI placeholders.
    7. Add a note/guard for mid-upload edits: if `UploadQueueManager.Enqueue` (`line 174`) sees an already-`Uploading` entry for the same `(AccountId, TargetParentFolderId, LocalFilePath)` (`lines 186-195`), mark a `NeedsReupload` flag on the in-flight item (or queue a follow-up immediately after completion) so a second close event during an active upload is never silently dropped.
    8. Add unit tests in `tests/SoraDrive.SyncEngine.Tests/UploadAndOrchestratorTests.cs` verifying: (a) a dirty placeholder close event enqueues upload immediately without hitting the 400 ms delay, (b) an in-sync placeholder (`IsPlaceholderInSync == true`) is ignored (re-entrancy guard), (c) a concurrent `FileSystemWatcher` edit for the same path is deduplicated via `_pendingDrops`, and (d) `CF_CALLBACK_CLOSE_COMPLETION_FLAG_DELETED` does not trigger an upload.
  </action>
  <verify>
    <automated>$env:PATH = "$env:LocalAppData\Microsoft\dotnet;" + $env:PATH; dotnet test "tests\SoraDrive.SyncEngine.Tests\SoraDrive.SyncEngine.Tests.csproj" --no-restore</automated>
  </verify>
  <done>
    - `CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION` is registered and pinned in `CloudFilterSyncProvider.Connect()`.
    - Dirty placeholder close events enqueue uploads with 0 ms debounce and no `WaitForFileReadyAsync` polling.
    - Re-entrant close events on in-sync placeholders are ignored and duplicate `FileSystemWatcher` events are suppressed.
    - All tests in `SoraDrive.SyncEngine.Tests` pass.
  </done>
</task>

<task type="auto">
  <name>Task 1.2: Pass expectedGeneration through IResumableCloudProvider and honor ifGenerationMatch on GCS resumable updates</name>
  <files>
    src/SoraDrive.Core/Interfaces/ICloudProvider.cs
    src/SoraDrive.Core/Models/SoraDriveConfig.cs
    src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs
    src/SoraDrive.SyncEngine/UploadQueueManager.cs
    tests/SoraDrive.CloudProviders.Tests/GoogleCloudStorageProviderTests.cs
    tests/SoraDrive.SyncEngine.Tests/UploadAndOrchestratorTests.cs
  </files>
  <reversibility rating="two-way">Using a default interface method (DIM) overload on IResumableCloudProvider keeps GoogleDriveProvider, OneDriveProvider, and all external mocks 100% source- and binary-compatible with zero breaking changes. Reverting removes the overload and restores the original line 564 expression.</reversibility>
  <action>
    1. In `src/SoraDrive.Core/Interfaces/ICloudProvider.cs`, keep the existing 10-parameter `IResumableCloudProvider.UploadResumableAsync(...)` signature completely unchanged so `GoogleDriveProvider`, `OneDriveProvider`, and existing test stubs require zero edits. Add a **default interface method overload** on `IResumableCloudProvider` accepting `string? expectedGeneration` (between `existingRemoteFileId` and `existingSessionUri`, or as a trailing parameter before `ct`), whose default body forwards directly to the existing 10-parameter method (ignoring `expectedGeneration` on providers that do not support generation preconditions).
    2. In `src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs`, override the new `expectedGeneration` overload and refactor the core resumable implementation so line `564` becomes:
       - If `existingRemoteFileId is null`: `ifGenerationMatch = "0"` (create-only precondition, unchanged).
       - If `existingRemoteFileId is not null`: `ifGenerationMatch = expectedGeneration` (sends `ifGenerationMatch=<gen>` when provided, preserving `null` only when caller has no prior generation).
       Ensure `InitiateResumableSessionAsync`, `QueryResumableStatusAsync`, and `EnsureSuccess` propagate `ifGenerationMatch` so HTTP `412 Precondition Failed` throws `CloudPreconditionFailedException` instead of silently overwriting a concurrent update.
    3. In `src/SoraDrive.Core/Models/SoraDriveConfig.cs` (`UploadTaskItem` at `lines 100-121`), add optional `public string? ExpectedGeneration { get; set; }` (default `null` for existing `uploads.json` files). Note: `UploadState` (`lines 123-131`) currently has no `Conflict` member — either add `Conflict` or map HTTP `412` to `UploadState.Failed` with a distinct `Conflict:` prefix in `ErrorMessage` (prefer `UploadState.Failed` + distinct conflict message in Wave 1 to keep UI state machines non-breaking).
    4. In `src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs` (`EnqueueUpload` at `line 2157`) and `src/SoraDrive.SyncEngine/UploadQueueManager.cs` (`Enqueue` at `line 174`), accept `string? expectedGeneration = null` and pass `item.ExpectedGeneration` into both `resumablePlain.UploadResumableAsync(...)` (`line 575`) and `resumableEnc.UploadResumableAsync(...)` (`line 623`). For non-resumable `IGenerationAwareCloudProvider` updates, route to `UpdateWithGenerationAsync` when `item.ExpectedGeneration` is present. On `CloudPreconditionFailedException`, do NOT retry blindly (`UploadWithRetryAsync` at `lines 483-506` only retries `HttpRequestException`) — mark conflict, preserve local dirty file, and surface conflict notification.
    5. Add unit tests in `tests/SoraDrive.CloudProviders.Tests/GoogleCloudStorageProviderTests.cs` verifying: (a) resumable update with `existingRemoteFileId != null` and `expectedGeneration = "42"` sends `ifGenerationMatch=42` on session initiation, (b) HTTP `412` throws `CloudPreconditionFailedException`, and (c) create (`existingRemoteFileId == null`) still sends `ifGenerationMatch=0`. Add a test in `UploadAndOrchestratorTests.cs` confirming `UploadQueueManager` forwards `ExpectedGeneration` and does not delete local dirty data on `412`.
  </action>
  <verify>
    <automated>$env:PATH = "$env:LocalAppData\Microsoft\dotnet;" + $env:PATH; dotnet test "tests\SoraDrive.CloudProviders.Tests\SoraDrive.CloudProviders.Tests.csproj" --no-restore; dotnet test "tests\SoraDrive.SyncEngine.Tests\SoraDrive.SyncEngine.Tests.csproj" --no-restore</automated>
  </verify>
  <done>
    - `IResumableCloudProvider` exposes a backward-compatible `expectedGeneration` DIM overload without breaking `GoogleDriveProvider` or `OneDriveProvider`.
    - `GoogleCloudStorageProvider` sends `ifGenerationMatch=<expectedGeneration>` on resumable updates when supplied and throws `CloudPreconditionFailedException` on HTTP `412`.
    - `UploadQueueManager` forwards `ExpectedGeneration` and preserves local dirty data on conflict.
  </done>
</task>

<task type="auto">
  <name>Task 1.3: Eliminate ReadAllBytesAsync full-file buffering in GoogleCloudStorageProvider.UploadMediaAsync</name>
  <files>
    src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs
    tests/SoraDrive.CloudProviders.Tests/GoogleCloudStorageProviderTests.cs
  </files>
  <reversibility rating="two-way">Internal private method change inside GoogleCloudStorageProvider; public API surface and wire format (uploadType=media with Content-Length/Content-Type and post-upload MD5 verification) remain unchanged.</reversibility>
  <action>
    1. In `src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs`, refactor `UploadMediaAsync` (lines 509-543) to remove the `ReadAllBytesAsync(content, ct)` call (`line 518`) and `new ByteArrayContent(bytes)` full-file memory allocation.
    2. Stream directly from `content` using `StreamContent` (wrapped in an internal hashing pass-through stream that computes MD5 incrementally via `IncrementalHash.CreateHash(HashAlgorithmName.MD5)` as HTTP reads bytes off the stream, never buffering the entire object in RAM).
    3. For seekable streams (`content.CanSeek == true`), reset `content.Position = 0` inside the `SendAuthorizedAsync` request factory before creating the `StreamContent` (so auth refresh retries replay cleanly without allocating a full copy) and set `body.Headers.ContentLength = totalLength`. For non-seekable streams when retry is needed or when `totalLength` is unknown, route directly through `UploadResumableAsync` rather than buffering the entire stream in a `MemoryStream`.
    4. Remove the `Content-MD5` pre-flight request header only if unavailable prior to send, and rely on `VerifyMd5(computedBase64, item.Md5HashBase64, contentMd5Header)` immediately after the server returns `200`/`201` (using the incrementally computed MD5 from the hashing wrapper stream). Report `progress?.Report(bytesSent)` incrementally as chunks flow (or `totalLength` on completion).
    5. Remove the now-unused `ReadAllBytesAsync` helper (lines 1026-1031) if no other caller in `GoogleCloudStorageProvider.cs` references it.
    6. Add unit tests in `tests/SoraDrive.CloudProviders.Tests/GoogleCloudStorageProviderTests.cs` using a custom counting/non-buffer `Stream` verifying: (a) `UploadMediaAsync` streams bytes without materializing the payload into a single `byte[]` via `MemoryStream`, (b) `VerifyMd5` still detects hash mismatch and throws `InvalidDataException`, and (c) `ifGenerationMatch` query parameter and HTTP `412` handling remain intact.
  </action>
  <verify>
    <automated>$env:PATH = "$env:LocalAppData\Microsoft\dotnet;" + $env:PATH; dotnet test "tests\SoraDrive.CloudProviders.Tests\SoraDrive.CloudProviders.Tests.csproj" --no-restore</automated>
  </verify>
  <done>
    - `UploadMediaAsync` no longer calls `ReadAllBytesAsync` or allocates a full-file `ByteArrayContent`.
    - MD5 integrity verification still runs using incremental hashing as bytes stream out.
    - All tests in `SoraDrive.CloudProviders.Tests` pass.
  </done>
</task>

---

## Wave 2 — Eliminate Write-Path Buffering, Pre-Scan & Polling Latency (C#)

Goal: Remove remaining redundant disk pre-scans, managed-heap copies, fixed 256 KiB chunking overhead, and coarse polling loops on the C# stack.

<task type="auto">
  <name>Task 2.1: Inline incremental SHA-256 hashing during upload and replace 50 ms busy-poll in UploadQueueManager</name>
  <files>
    src/SoraDrive.Core/Models/SoraDriveConfig.cs
    src/SoraDrive.SyncEngine/UploadQueueManager.cs
    tests/SoraDrive.SyncEngine.Tests/UploadAndOrchestratorTests.cs
  </files>
  <reversibility rating="two-way">Internal optimization inside UploadQueueManager; resumable session invalidation semantics on retry are preserved via persisted SourceFingerprintSha256 and file metadata (size + SourceLastWriteUtc).</reversibility>
  <action>
    1. In `src/SoraDrive.Core/Models/SoraDriveConfig.cs` (`UploadTaskItem` at `lines 100-121`), add `public DateTimeOffset? SourceLastWriteUtc { get; set; }` (default `null` for backward-compatible `uploads.json` deserialization).
    2. In `src/SoraDrive.SyncEngine/UploadQueueManager.cs`, examine `ExecuteSingleUploadAsync` (`ComputeFileSha256HexAsync` call at `line 524`). On a **fresh upload** (`string.IsNullOrEmpty(item.ResumableSessionUri)`), skip the pre-upload full-file `ComputeFileSha256HexAsync(item.LocalFilePath, ct)` pass so the first byte hits the network immediately without doubling disk I/O.
    3. Wrap the outbound `FileStream` (before encryption or directly on the plaintext read stream) in a lightweight `HashingReadStream` using `IncrementalHash.CreateHash(HashAlgorithmName.SHA256)`. On completion (or when a resumable session URI is saved/updated after full read), persist the finalized `SourceFingerprintSha256` alongside `TotalBytes` and `SourceLastWriteUtc`.
    4. On a **resumed upload** (`!string.IsNullOrEmpty(item.ResumableSessionUri)`), preserve safety: validate `(currentLength == item.TotalBytes && currentLastWriteUtc == item.SourceLastWriteUtc)` as a fast guard first; if timestamps match and no prior hash exists, or if timestamps differ, fall back to `ComputeFileSha256HexAsync` to confirm whether the resumable session must be invalidated. Never resume a stale session against modified local bytes.
    5. Replace the `await Task.Delay(50, serviceCt)` busy-poll loop while paused/offline (`line 299`) with an async `SemaphoreSlim` / `TaskCompletionSource` wake-up signal triggered immediately when pause/offline clears or new work is enqueued (preventing both 50 ms idle wakeups and 0–50 ms resume jitter).
    6. Add unit tests verifying: (a) a fresh upload reads the file once (no separate pre-scan pass) and records the exact SHA-256 fingerprint, (b) a resumed upload with modified local bytes invalidates the old session URI, and (c) resuming from paused state wakes immediately without waiting 50 ms.
  </action>
  <verify>
    <automated>$env:PATH = "$env:LocalAppData\Microsoft\dotnet;" + $env:PATH; dotnet test "tests\SoraDrive.SyncEngine.Tests\SoraDrive.SyncEngine.Tests.csproj" --no-restore</automated>
  </verify>
  <done>
    - Fresh single-shot uploads no longer run `ComputeFileSha256HexAsync` prior to sending byte 0.
    - Resumed uploads remain protected against local file mutation.
    - Offline/pause wait uses an async signal instead of a 50 ms poll loop.
  </done>
</task>

<task type="auto">
  <name>Task 2.2: Add unbuffered WriteThrough stream/memory path in WriteCacheEngine (avoid data.ToArray + MemoryStream)</name>
  <files>
    src/SoraDrive.SyncEngine/WriteCacheEngine.cs
    tests/SoraDrive.SyncEngine.Tests/WriteCacheEngineTests.cs
  </files>
  <reversibility rating="two-way">Preserves WriteSyncState semantics, WriteBack mode behavior, and WAL durability; adds an opt-in/default fast path for CacheWriteMode.WriteThrough that removes redundant heap copies.</reversibility>
  <action>
    1. In `src/SoraDrive.SyncEngine/WriteCacheEngine.cs`, review `WriteAsync` (lines 140-250) and `UploadBlockAsyncCore` (around line 549). Currently `WriteThrough` writes every block into L1 RAM and L2 CAS disk via `_cache.WriteRangeAsync`, then calls `data.ToArray()` (`lines 187, 241`), and wraps it in `new MemoryStream(data)`.
    2. Add an overload `UploadBlockAsyncCore(string accountId, string fileId, string remotePath, ReadOnlyMemory&lt;byte&gt; data, string? expectedGeneration, CancellationToken ct)` backed by a lightweight `ReadOnlyMemoryStream` (or `ReadOnlyMemoryContent` wrapper) so `WriteThrough` uploads directly from the caller's `ReadOnlyMemory&lt;byte&gt;` buffer with zero `data.ToArray()` copy and zero `MemoryStream` wrapper allocation.
    3. Add a `WriteThroughBypassCache` constructor/config option (default `false` when callers expect read-after-write cache warming, or `true` when streaming large unbuffered writes) that skips L1/L2 double-buffering in `WriteThrough` mode while still appending the WAL intent/ack/conflict records durably. Keep `WriteSyncState.CloudAcked` strictly gated on server HTTP 2xx acknowledgement; keep `CloudPreconditionFailedException` mapped to `WriteSyncState.Conflict` with `flushToDisk: true`.
    4. Add/extend jittered exponential backoff in `UploadBlockWithRetryAsync` (avoiding synchronized thundering-herd retries on 2/4/8/16 s intervals).
    5. Verify in `WriteCacheEngineTests.cs`: (a) `WriteThrough` returns `CloudAcked` only after upload completes, (b) `WriteThrough` returns `Conflict` on `CloudPreconditionFailedException` and `Failed` on transient error without setting dirty state, and (c) `WriteThroughBypassCache = true` performs zero `_cache.WriteRangeAsync` calls while still persisting WAL records.
  </action>
  <verify>
    <automated>$env:PATH = "$env:LocalAppData\Microsoft\dotnet;" + $env:PATH; dotnet test "tests\SoraDrive.SyncEngine.Tests\SoraDrive.SyncEngine.Tests.csproj" --no-restore --filter "FullyQualifiedName~WriteCacheEngine"</automated>
  </verify>
  <done>
    - `WriteThrough` no longer copies via `data.ToArray()` + `MemoryStream`.
    - Bypass option avoids L1/L2 double-buffering when streaming directly while preserving `CloudAcked` and WAL durability guarantees.
  </done>
</task>

<task type="auto">
  <name>Task 2.3: Configurable adaptive GCS resumable chunk sizing (256 KiB multiples up to 8 MiB)</name>
  <files>
    src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs
    src/SoraDrive.Core/Models/SoraDriveConfig.cs
    tests/SoraDrive.CloudProviders.Tests/GoogleCloudStorageProviderTests.cs
  </files>
  <reversibility rating="two-way">Purely configurable chunk sizing within GCS protocol rules (every non-final chunk is an exact multiple of 256 KiB); default starts at 256 KiB for TTFB and adapts upward for sustained transfers.</reversibility>
  <action>
    1. In `src/SoraDrive.CloudProviders/Gcs/GoogleCloudStorageProvider.cs`, replace the fixed `ResumableChunkBytes = 256 * 1024` constant (line 30) with an instance/options-driven chunk sizing policy:
       - `GcsChunkQuantumBytes = 256 * 1024` (hard GCS alignment invariant for all non-final chunks).
       - Initial/low-TTFB chunk size (default `256 * 1024` bytes for small files or first chunk).
       - Adaptive ramp: double chunk size after each fast successful chunk (`256 KiB` -> `512 KiB` -> `1 MiB` -> `2 MiB` -> `4 MiB`, capped at configured `MaxChunkBytes`, default `8 * 1024 * 1024` bytes), rounding every non-final chunk strictly down to an exact multiple of `256 * 1024`. Step down one tier on transient network errors to preserve fast recovery.
    2. Reuse a pooled `ArrayPool&lt;byte&gt;.Shared` buffer across loop iterations in `UploadResumableAsync` (returned in `finally`) instead of allocating a fresh `byte[chunkLength]` on every chunk.
    3. Add optional `GcsResumableMaxChunkBytes` (default `8 * 1024 * 1024`, validated as a positive multiple of `256 * 1024`) to `SoraDriveConfig.cs` (or provider options) so workload profiles (`Balanced`, `Gaming`, `Media`) can tune it without breaking existing serialized configs.
    4. Add unit tests verifying: (a) every non-final chunk sent to GCS is an exact multiple of `256 * 1024` bytes, (b) a multi-megabyte upload ramps chunk size upward instead of sending dozens of 256 KiB PUTs, and (c) small files still complete in a single fast request.
  </action>
  <verify>
    <automated>$env:PATH = "$env:LocalAppData\Microsoft\dotnet;" + $env:PATH; dotnet test "tests\SoraDrive.CloudProviders.Tests\SoraDrive.CloudProviders.Tests.csproj" --no-restore</automated>
  </verify>
  <done>
    - GCS resumable uploads adaptively scale chunk sizes in exact `256 KiB` multiples from `256 KiB` up to `8 MiB`.
    - Chunk buffers are rented from `ArrayPool&lt;byte&gt;.Shared` instead of allocated per HTTP PUT.
  </done>
</task>

<task type="auto">
  <name>Task 2.4: Adaptive delta polling interval and push wake-up seam in SoraSyncOrchestrator</name>
  <files>
    src/SoraDrive.Core/Models/SoraDriveConfig.cs
    src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs
    tests/SoraDrive.SyncEngine.Tests/UploadAndOrchestratorTests.cs
  </files>
  <reversibility rating="two-way">Preserves the existing 45 s default delta polling interval; adds a configurable interval and an async wake-up signal so future GCS Pub/Sub or Drive webhook listeners trigger immediate sync without changing loop structure.</reversibility>
  <action>
    1. In `src/SoraDrive.Core/Models/SoraDriveConfig.cs`, add `public int DeltaPollIntervalSeconds { get; init; } = 45;` (default `45`, preserving current behavior for all existing installs) and optional adaptive min/max bounds.
    2. In `src/SoraDrive.SyncEngine/SoraSyncOrchestrator.cs`, replace the bare `await Task.Delay(TimeSpan.FromSeconds(45), ct);` in `DeltaSyncLoopAsync` (line 474) with a wait on a `SemaphoreSlim` (`_deltaWakeSignal.WaitAsync(nextDelay, ct)`) plus a public/internal `RequestImmediateDeltaSync()` method that releases the signal once.
    3. Compute `nextDelay` adaptively: when the previous delta cycle returned remote changes, shorten the delay temporarily (e.g., `5 s` burst window), backing off smoothly up to `DeltaPollIntervalSeconds` (`45 s`) when idle. Always honor pause/offline gating and cancellation cleanly.
    4. Document the seam where Phase 02+ push listeners (GCS Pub/Sub pull subscription, Google Drive push channel, S3 SQS event queue) call `RequestImmediateDeltaSync()`.
    5. Add a unit test verifying `RequestImmediateDeltaSync()` wakes the loop promptly without waiting 45 s, and that idle backoff settles at the configured default.
  </action>
  <verify>
    <automated>$env:PATH = "$env:LocalAppData\Microsoft\dotnet;" + $env:PATH; dotnet test "tests\SoraDrive.SyncEngine.Tests\SoraDrive.SyncEngine.Tests.csproj" --no-restore</automated>
  </verify>
  <done>
    - Default idle delta poll interval remains 45 s.
    - Calling `RequestImmediateDeltaSync()` triggers an immediate delta pull cycle.
    - Burst activity shortens polling interval adaptively without spinning during idle periods.
  </done>
</task>

---

## Wave 3 — Rust Engine Parity & Follow-Up Roadmap (Explicitly Scoped, Not Premature)

`UseRustEngine` defaults to `false` (`SoraDriveConfig.cs:71`) and `rust/sora-engine/src/main.rs:304` currently wires a stub `CloudResolver` returning `None`. **Do NOT mix these into Wave 1/2 delivery**; treat them as **Phase 02 candidate** follow-up tasks once the C# tracer slice is verified and benchmarked:

| Follow-Up Item | Target File(s) | Scope / Action | Reversibility | Verification |
|----------------|----------------|----------------|---------------|--------------|
| **3.1 Wire real `CloudResolver`** | `rust/sora-engine/src/main.rs:304` | Replace `Arc::new(\|_account_id\| None)` with live `GcsStorageClient` resolution backed by authenticated token refresh. | `costly` (enables live network I/O from sidecar; gated by `UseRustEngine = false`) | `cargo test --manifest-path "rust\Cargo.toml"` + integration test against mock GCS endpoint |
| **3.2 Remove whole-object `Vec<u8>` buffering** | `rust/sora-engine/src/cloud_storage/mod.rs:297-318, 397-415` | Refactor `media_upload` and `resumable_upload` to accept a streaming `AsyncRead` / `reqwest::Body::wrap_stream` instead of `data: Vec<u8>` and per-chunk `.to_vec()` clones. | `costly` (changes `CloudStorageClient` trait signature across Rust tests/callers) | `cargo clippy --manifest-path "rust\Cargo.toml" --all-targets` & `cargo test --manifest-path "rust\Cargo.toml"` |
| **3.3 Replace base64 JSON WAL payload blobs** | `rust/sora-engine/src/synchronization/mod.rs:78, 260, 274` | Stop embedding full `data_base64: STANDARD.encode(data)` inside JSON WAL frames for large writes; store content hash + local CAS/file offset reference while preserving `file.sync_all()` durability (`SRWL` magic, never share WAL file with C# `SORA`). | `costly` (WAL frame schema change; requires version bump / backward-compatible replay reader) | `cargo test --manifest-path "rust\Cargo.toml"` + crash-recovery replay test |
| **3.4 Register `NOTIFY_FILE_CLOSE_COMPLETION` in Rust CFAPI** | `rust/sora-engine/src/filesystem/mod.rs:1257-1305` | Mirror Wave 1 Task 1.1: register `CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION`, guard re-entrant closes, and expose IPC `FlushFile` / `SyncNow` control methods if needed in `ipc/mod.rs`. | `two-way` | `cargo clippy --manifest-path "rust\Cargo.toml" --all-targets` & `cargo fmt --manifest-path "rust\Cargo.toml" -- --check` |

</tasks>

---

<threat_model>
## Trust Boundaries

| Boundary | Description |
|----------|-------------|
| Local NTFS / `cldflt.sys` -> `CloudFilterSyncProvider` | Kernel callback delivers `CF_CALLBACK_INFO` (volume path, `FileIdentity` bytes, flags). Re-entrant events and delete races originate here. |
| SyncEngine -> Cloud Storage APIs (GCS HTTPS) | Untrusted network failures, timeouts, auth expiry, and concurrent remote writes crossing external HTTP boundary. |
| `WriteCacheEngine` -> WAL / Local CAS | Local crash/power-loss boundary; durability state (`PendingLocalDirty` vs `CloudAcked` vs `Conflict`) must never lie. |

## STRIDE Threat Register

| Threat ID | Category | Component | Severity | Disposition | Mitigation Plan |
|-----------|----------|-----------|----------|-------------|-----------------|
| T-01-01 | Tampering | `GoogleCloudStorageProvider.UploadResumableAsync` (`ifGenerationMatch`) | high | mitigate | Always send `ifGenerationMatch=<expectedGeneration>` on updates when known and `ifGenerationMatch=0` on creates. Treat HTTP `412` as `CloudPreconditionFailedException` (`Conflict`), never retry-overwrite blindly. |
| T-01-02 | Denial of Service | `CloudFilterSyncProvider.OnNotifyFileCloseCompletion` (re-entrant close loop) | high | mitigate | Ignore `CF_CALLBACK_CLOSE_COMPLETION_FLAG_DELETED`, check `_placeholderManager.IsPlaceholderInSync(fullPath)` before enqueueing, and deduplicate with `_pendingDrops.TryAdd(fullPath, 0)` shared with `FileSystemWatcher`. |
| T-01-03 | Repudiation / Data Loss | `WriteCacheEngine` & `UploadQueueManager` (`CloudAcked` / crash safety) | high | mitigate | Emit `WriteSyncState.CloudAcked` and ack WAL record (`flushToDisk: true`) **only** after server HTTP 2xx durable commit. Never delete local dirty files or clear pending state on failed upload or HTTP `412` conflict. |
| T-01-04 | Tampering | `UploadQueueManager` (resumed upload against mutated local file) | medium | mitigate | On resumed sessions (`ResumableSessionUri != null`), verify `(length, LastWriteTimeUtc)` and SHA-256 fallback before reusing a session URI; reset session state on mismatch. |
| T-01-05 | Information Disclosure | `GoogleCloudStorageProvider` / `UploadQueueManager` (encrypted files) | medium | mitigate | Keep `SeekableAesGcmCrypto` streaming encryption intact; compute plaintext SHA-256 fingerprint separately from ciphertext MD5 verification. |
| T-01-SC | Tampering | NuGet / Cargo installs | high | mitigate | No new external packages are introduced by Phase 01 (pure BCL + existing CsWin32 / HttpClient / `ArrayPool<byte>`). |
</threat_model>

---

<verification>
Run full C# build and relevant test suites after Wave 1 and again after Wave 2 (always prepend `$env:LocalAppData\Microsoft\dotnet` to `$env:PATH`, and stop any stray `SoraDrive.UI.exe` processes afterward):

```powershell
$env:PATH = "$env:LocalAppData\Microsoft\dotnet;" + $env:PATH
dotnet build "SoraDrive.sln" --no-restore
dotnet test "tests\SoraDrive.CloudProviders.Tests\SoraDrive.CloudProviders.Tests.csproj" --no-restore
dotnet test "tests\SoraDrive.SyncEngine.Tests\SoraDrive.SyncEngine.Tests.csproj" --no-restore
dotnet test "tests\SoraDrive.Cache.Tests\SoraDrive.Cache.Tests.csproj" --no-restore
dotnet test "tests\SoraDrive.Core.Tests\SoraDrive.Core.Tests.csproj" --no-restore
```

Wave 3 (only if/when executed in Phase 02):
```powershell
cargo fmt --manifest-path "rust\Cargo.toml" -- --check
cargo clippy --manifest-path "rust\Cargo.toml" --all-targets
cargo test --manifest-path "rust\Cargo.toml"
```
</verification>

<success_criteria>
1. **Wave 1 Tracer Proven**: Modifying and closing a placeholder triggers `CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION` -> immediate upload enqueue (0 ms debounce, no `WaitForFileReadyAsync` polling) -> streaming GCS upload with `ifGenerationMatch=<expectedGeneration>` -> `CloudAcked` + placeholder update. Re-entrant closes and duplicate `FileSystemWatcher` events are ignored; HTTP `412` surfaces conflict without overwriting.
2. **Wave 2 Buffering Eliminated**: Fresh uploads hash SHA-256 inline (single disk read), `WriteThrough` streams directly without `data.ToArray()` + `MemoryStream` copies, GCS resumable chunks adapt from `256 KiB` up to `8 MiB` in exact `256 KiB` multiples using `ArrayPool<byte>.Shared`, and delta polling exposes an immediate wake-up seam while preserving the 45 s idle default.
3. **Zero Regressions**: `dotnet build` and all 4 C# test projects pass cleanly, and every `GEMINI.md` invariant holds.
4. **Honest Boundaries Preserved**: No fake pre-ack `CloudAcked`, no kernel minifilter/WinFsp, and no premature Rust engine rewrite bundled into Phase 01.
</success_criteria>

<output>
Create `.planning/phases/01-realtime-unbuffered-convergence/01-01-SUMMARY.md` when Wave 1–2 execution completes.
</output>
