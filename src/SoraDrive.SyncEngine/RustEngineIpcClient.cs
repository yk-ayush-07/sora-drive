using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using SoraDrive.Core.Models;

namespace SoraDrive.SyncEngine;

/// <summary>
/// Structured failure from the Rust engine's JSON-RPC <c>error</c> field (or a
/// transport/protocol failure before a reply was received).
/// </summary>
public sealed class RustEngineIpcException : Exception
{
    public RustEngineIpcException(string method, string? errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Method = method;
        ErrorCode = errorCode;
    }

    /// <summary>IPC method that failed (e.g. <c>"Ping"</c>), or <c>"&lt;transport&gt;"</c>.</summary>
    public string Method { get; }

    /// <summary>
    /// Error code/message carried by the JSON-RPC <c>error</c> field. The Rust server
    /// emits a plain string error; when a structured <c>{code,message}</c> object is
    /// received the numeric/string code is preserved here.
    /// </summary>
    public string? ErrorCode { get; }

    /// <summary>True when the failure came from the server's <c>error</c> field.</summary>
    public bool IsRemoteError => ErrorCode is not null;
}

/// <summary>Result of a Rust engine <c>Ping</c> request.</summary>
public sealed record RustEnginePingResult(bool Pong, string Version, long UptimeSecs);

/// <summary>Result of a Rust engine <c>GetStatus</c> request.</summary>
public sealed record RustEngineStatus(
    string Status,
    string ActiveProfile,
    string DetectedWorkload,
    bool GamingModeActive,
    string? ActiveGameProcess,
    long PinnedGames,
    bool BackgroundSyncPaused,
    bool OfflineMode,
    string BackgroundSyncStatus,
    long PendingSyncOps,
    RustEngineCacheStats? Cache,
    long UptimeSecs);

/// <summary>Cache block inside a Rust engine <c>GetStatus</c> result (null when no cache).</summary>
public sealed record RustEngineCacheStats(
    long TotalCacheBytes,
    long MaxCacheBytes,
    long CachedChunkCount,
    long TrackedFileCount,
    long CacheHitBytes,
    long CacheMissBytes,
    long FreeDiskSpaceBytes);

/// <summary>Result of a Rust engine <c>SetWorkloadProfile</c> request.</summary>
public sealed record RustEngineSetProfileResult(
    WorkloadProfile ActiveProfile,
    bool PauseBackgroundSync,
    bool OfflineOnly,
    bool BackgroundSyncPaused,
    bool OfflineMode);

/// <summary>Result of a Rust engine <c>PinGame</c>/<c>UnpinGame</c> request.</summary>
public sealed record RustEnginePinGameResult(bool Pinned, string FolderPath, string? GameName, long PinnedGames);

/// <summary>Result of a Rust engine pause/resume/offline-mode gate request.</summary>
public sealed record RustEngineSyncGateResult(bool BackgroundSyncPaused, bool OfflineMode);

/// <summary>Result of a Rust engine <c>VerifyCacheIntegrity</c> request.</summary>
public sealed record RustEngineCacheIntegrityResult(
    bool CacheAvailable,
    long TotalBlocks,
    long Verified,
    long CorruptedPurged,
    IReadOnlyList<string> PurgedHashes);

/// <summary>Result of a Rust engine <c>Shutdown</c> request.</summary>
public sealed record RustEngineShutdownResult(bool ShuttingDown);

/// <summary>
/// Typed C# client for the Rust <c>sora-engine</c> sidecar
/// (<c>\\.\pipe\SoraDrive.Engine.v1</c> by default).
/// </summary>
/// <remarks>
/// Wire protocol matches <c>rust/sora-engine/src/ipc/mod.rs</c> exactly: each frame is a
/// 4-byte little-endian length prefix followed by a UTF-8 JSON payload:
/// <c>{"id":N,"method":"Ping","params":{...}}</c> →
/// <c>{"id":N,"result":{...}}</c> or <c>{"id":N,"error":"..."}</c>.
/// Requests are capped at 64 KiB, responses at 4 MiB. A fresh pipe connection is opened
/// per request (like the Rust <c>call()</c> helper) and requests are serialized because
/// the server serves a single client instance at a time.
/// </remarks>
public sealed class RustEngineIpcClient
{
    /// <summary>Default engine pipe name.</summary>
    public const string DefaultPipeName = @"\\.\pipe\SoraDrive.Engine.v1";

    /// <summary>Maximum request frame payload (64 KiB), matching the Rust server.</summary>
    public const int MaxFrameBytes = 64 * 1024;

    /// <summary>Maximum response frame payload accepted (4 MiB sanity bound, matching Rust).</summary>
    public const int MaxResponseBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private long _nextId;

    public RustEngineIpcClient(string? pipeName = null, TimeSpan? connectTimeout = null)
    {
        FullPipeName = NormalizePipeName(pipeName ?? DefaultPipeName);
        PipeNameOnly = ExtractPipeName(FullPipeName);
        ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(5);
    }

    /// <summary>Full pipe path as passed to the OS (e.g. <c>\\.\pipe\SoraDrive.Engine.v1</c>).</summary>
    public string FullPipeName { get; }

    /// <summary>Bare pipe name without the <c>\\.\pipe\</c> prefix.</summary>
    public string PipeNameOnly { get; }

    /// <summary>Per-attempt connect timeout; requests retry until this budget expires.</summary>
    public TimeSpan ConnectTimeout { get; }

    public static string NormalizePipeName(string pipeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        string trimmed = pipeName.Trim();
        return trimmed.StartsWith(@"\\", StringComparison.Ordinal) ? trimmed : $@"\\.\pipe\{trimmed}";
    }

    internal static string ExtractPipeName(string fullPipeName)
    {
        // \\.\pipe\Name or \\server\pipe\Name -> Name
        string[] parts = fullPipeName.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[^1] : fullPipeName;
    }

    public async Task<RustEnginePingResult> PingAsync(CancellationToken ct = default)
    {
        var result = await CallAsync("Ping", null, ct).ConfigureAwait(false);
        return new RustEnginePingResult(
            GetBool(result, "pong"),
            GetString(result, "version") ?? string.Empty,
            GetInt64(result, "uptime_secs"));
    }

    public async Task<RustEngineStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var result = await CallAsync("GetStatus", null, ct).ConfigureAwait(false);
        RustEngineCacheStats? cache = null;
        if (result.TryGetProperty("cache", out var cacheElement) && cacheElement.ValueKind == JsonValueKind.Object)
        {
            cache = new RustEngineCacheStats(
                GetInt64(cacheElement, "total_cache_bytes"),
                GetInt64(cacheElement, "max_cache_bytes"),
                GetInt64(cacheElement, "cached_chunk_count"),
                GetInt64(cacheElement, "tracked_file_count"),
                GetInt64(cacheElement, "cache_hit_bytes"),
                GetInt64(cacheElement, "cache_miss_bytes"),
                GetInt64(cacheElement, "free_disk_space_bytes"));
        }

        return new RustEngineStatus(
            GetString(result, "status") ?? string.Empty,
            GetString(result, "active_profile") ?? string.Empty,
            GetString(result, "detected_workload") ?? string.Empty,
            GetBool(result, "gaming_mode_active"),
            GetString(result, "active_game_process"),
            GetInt64(result, "pinned_games"),
            GetBool(result, "background_sync_paused"),
            GetBool(result, "offline_mode"),
            GetString(result, "background_sync_status") ?? string.Empty,
            GetInt64(result, "pending_sync_ops"),
            cache,
            GetInt64(result, "uptime_secs"));
    }

    public async Task<PerformanceSnapshot> GetPerformanceSnapshotAsync(CancellationToken ct = default)
    {
        var result = await CallAsync("GetPerformanceSnapshot", null, ct);
        return result.Deserialize<PerformanceSnapshot>(s_jsonOptions)
            ?? throw new RustEngineIpcException("GetPerformanceSnapshot", null, "Rust engine returned an empty performance snapshot.");
    }

    public Task<RustEngineSetProfileResult> SetWorkloadProfileAsync(WorkloadProfile profile, CancellationToken ct = default)
        => SetWorkloadProfileAsync(profile.ToString(), ct);

    public async Task<RustEngineSetProfileResult> SetWorkloadProfileAsync(string profile, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        var result = await CallAsync("SetWorkloadProfile", new Dictionary<string, object?> { ["profile"] = profile }, ct).ConfigureAwait(false);
        string active = GetString(result, "active_profile") ?? profile;
        var parsed = Enum.TryParse<WorkloadProfile>(active, ignoreCase: true, out var value)
            ? value
            : WorkloadProfile.Balanced;
        return new RustEngineSetProfileResult(
            parsed,
            GetBool(result, "pause_background_sync"),
            GetBool(result, "offline_only"),
            GetBool(result, "background_sync_paused"),
            GetBool(result, "offline_mode"));
    }

    public async Task<RustEnginePinGameResult> PinGameAsync(string folderPath, string gameName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameName);
        var result = await CallAsync("PinGame", new Dictionary<string, object?>
        {
            ["folder_path"] = folderPath,
            ["game_name"] = gameName
        }, ct).ConfigureAwait(false);
        return ParsePinResult(result, folderPath, gameName);
    }

    public async Task<RustEnginePinGameResult> UnpinGameAsync(string folderPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        var result = await CallAsync("UnpinGame", new Dictionary<string, object?> { ["folder_path"] = folderPath }, ct).ConfigureAwait(false);
        return ParsePinResult(result, folderPath, null);
    }

    public async Task<GameReadinessReport> VerifyGameReadinessAsync(string folderPath, string gameName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameName);
        var result = await CallAsync("VerifyGameReadiness", new Dictionary<string, object?>
        {
            ["folder_path"] = folderPath,
            ["game_name"] = gameName
        }, ct).ConfigureAwait(false);
        return ParseReadinessReport(result, folderPath, gameName);
    }

    public async Task<GameReadinessReport> HydrateGameAsync(string folderPath, IProgress<GameReadinessReport>? progress = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        var result = await CallAsync("HydrateGame", new Dictionary<string, object?> { ["folder_path"] = folderPath }, ct).ConfigureAwait(false);
        return ParseReadinessReport(result, folderPath, GetString(result, "game_name"));
    }

    public Task<RustEngineSyncGateResult> PauseBackgroundSyncAsync(CancellationToken ct = default)
        => GateAsync("PauseBackgroundSync", ct);

    public Task<RustEngineSyncGateResult> ResumeBackgroundSyncAsync(CancellationToken ct = default)
        => GateAsync("ResumeBackgroundSync", ct);

    public Task<RustEngineSyncGateResult> EnterOfflineModeAsync(CancellationToken ct = default)
        => GateAsync("EnterOfflineMode", ct);

    public Task<RustEngineSyncGateResult> ExitOfflineModeAsync(CancellationToken ct = default)
        => GateAsync("ExitOfflineMode", ct);

    public async Task<RustEngineCacheIntegrityResult> VerifyCacheIntegrityAsync(CancellationToken ct = default)
    {
        var result = await CallAsync("VerifyCacheIntegrity", null, ct).ConfigureAwait(false);
        IReadOnlyList<string> purged = [];
        if (result.TryGetProperty("purged_hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Array)
            purged = hashes.EnumerateArray()
                .Select(h => h.ValueKind == JsonValueKind.String ? h.GetString()! : h.GetRawText())
                .ToList();
        return new RustEngineCacheIntegrityResult(
            GetBool(result, "cache_available"),
            GetInt64(result, "total_blocks"),
            GetInt64(result, "verified"),
            GetInt64(result, "corrupted_purged"),
            purged);
    }

    public async Task<RustEngineShutdownResult> ShutdownAsync(CancellationToken ct = default)
    {
        var result = await CallAsync("Shutdown", null, ct).ConfigureAwait(false);
        return new RustEngineShutdownResult(GetBool(result, "shutting_down"));
    }

    private async Task<RustEngineSyncGateResult> GateAsync(string method, CancellationToken ct)
    {
        var result = await CallAsync(method, null, ct).ConfigureAwait(false);
        return new RustEngineSyncGateResult(
            GetBool(result, "background_sync_paused"),
            GetBool(result, "offline_mode"));
    }

    /// <summary>
    /// Sends one JSON-RPC request and returns the cloned <c>result</c> element.
    /// Throws <see cref="RustEngineIpcException"/> when the server returns an
    /// <c>error</c> field or the transport/protocol fails.
    /// </summary>
    public async Task<JsonElement> CallAsync(string method, object? parameters, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        long id = Interlocked.Increment(ref _nextId);
        var request = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters ?? new Dictionary<string, object?>()
        };
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request, s_jsonOptions);
        if (payload.Length > MaxFrameBytes)
            throw new RustEngineIpcException(method, "request_too_large",
                $"Request frame of {payload.Length} bytes exceeds {MaxFrameBytes} byte cap for method '{method}'.");

        await _requestGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var pipe = await ConnectWithRetryAsync(method, ct).ConfigureAwait(false);

            byte[] header = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
            await pipe.WriteAsync(header, ct).ConfigureAwait(false);
            await pipe.WriteAsync(payload, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);

            byte[] responseHeader = await ReadExactlyAsync(pipe, 4, method, ct).ConfigureAwait(false);
            uint responseLength = BinaryPrimitives.ReadUInt32LittleEndian(responseHeader);
            if (responseLength > MaxResponseBytes)
                throw new RustEngineIpcException(method, "response_too_large",
                    $"Response frame of {responseLength} bytes exceeds {MaxResponseBytes} byte sanity cap for method '{method}'.");

            byte[] body = await ReadExactlyAsync(pipe, (int)responseLength, method, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                throw RemoteError(method, error);
            if (!root.TryGetProperty("result", out var result))
                throw new RustEngineIpcException(method, "missing_result",
                    $"Rust engine response for '{method}' contained neither 'result' nor 'error'.");
            return result.Clone();
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private async Task<NamedPipeClientStream> ConnectWithRetryAsync(string method, CancellationToken ct)
    {
        // Retry briefly on fresh streams: the server may still be creating its
        // first pipe instance or draining a previous one (single-instance server).
        DateTime deadline = DateTime.UtcNow + ConnectTimeout;
        Exception? lastError = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var pipe = new NamedPipeClientStream(".", PipeNameOnly, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                int remaining = Math.Max(1, (int)(deadline - DateTime.UtcNow).TotalMilliseconds);
                await pipe.ConnectAsync(remaining, ct).ConfigureAwait(false);
                return pipe;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                lastError = ex;
                pipe.Dispose();
                if (DateTime.UtcNow >= deadline)
                    throw new RustEngineIpcException(method, "connect_timeout",
                        $"Timed out connecting to Rust engine pipe '{FullPipeName}' for method '{method}'.", ex);
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }
    }

    private static async Task<byte[]> ReadExactlyAsync(Stream stream, int count, string method, CancellationToken ct)
    {
        byte[] buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
            if (read == 0)
                throw new RustEngineIpcException(method, "unexpected_eof",
                    $"Rust engine closed the pipe mid-frame while answering '{method}'.");
            offset += read;
        }
        return buffer;
    }

    private static RustEngineIpcException RemoteError(string method, JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.Object)
        {
            string? code = error.TryGetProperty("code", out var codeElement)
                ? (codeElement.ValueKind == JsonValueKind.String ? codeElement.GetString() : codeElement.GetRawText())
                : null;
            string message = error.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String
                ? messageElement.GetString()!
                : error.GetRawText();
            return new RustEngineIpcException(method, code, message);
        }

        string text = error.ValueKind == JsonValueKind.String ? error.GetString()! : error.GetRawText();
        return new RustEngineIpcException(method, text, text);
    }

    private static RustEnginePinGameResult ParsePinResult(JsonElement result, string folderPath, string? gameName)
        => new(
            GetBool(result, "pinned"),
            GetString(result, "folder_path") ?? folderPath,
            GetString(result, "game_name") ?? gameName,
            GetInt64(result, "pinned_games"));

    private static GameReadinessReport ParseReadinessReport(JsonElement result, string fallbackFolder, string? fallbackName)
    {
        // Rust serializes snake_case (folder_path, total_files, ...); C# GameReadinessReport is PascalCase.
        return new GameReadinessReport
        {
            FolderPath = GetString(result, "folder_path") ?? fallbackFolder,
            GameName = GetString(result, "game_name") ?? fallbackName ?? string.Empty,
            TotalFiles = GetInt64(result, "total_files"),
            TotalBytes = GetInt64(result, "total_bytes"),
            HydratedFiles = GetInt64(result, "hydrated_files"),
            HydratedBytes = GetInt64(result, "hydrated_bytes"),
            MissingFiles = GetInt64(result, "missing_files"),
            CorruptFiles = GetInt64(result, "corrupt_files"),
            LastVerifiedUtc = ParseTimestamp(GetString(result, "last_verified_utc"))
        };
    }

    private static DateTimeOffset ParseTimestamp(string? text)
        => DateTimeOffset.TryParse(text, out var parsed) ? parsed : DateTimeOffset.UtcNow;

    internal static bool GetBool(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    internal static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    internal static long GetInt64(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var v))
            return 0;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt64(out long n) => n,
            JsonValueKind.String when long.TryParse(v.GetString(), out long s) => s,
            _ => 0
        };
    }
}
