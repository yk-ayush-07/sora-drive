using System.Diagnostics;

namespace SoraDrive.SyncEngine;

/// <summary>Options for <see cref="RustEngineProcessManager"/>.</summary>
public sealed record RustEngineProcessManagerOptions
{
    /// <summary>Explicit <c>sora-engine.exe</c> path; null auto-discovers.</summary>
    public string? ExecutablePath { get; init; }

    /// <summary>Pipe name (full path or bare); defaults to <c>\\.\pipe\SoraDrive.Engine.v1</c>.</summary>
    public string? PipeName { get; init; }

    /// <summary>Optional <c>--config</c> JSON path forwarded to the engine.</summary>
    public string? ConfigPath { get; init; }

    /// <summary>Optional <c>--cache-dir</c> forwarded to the engine.</summary>
    public string? CacheDir { get; init; }

    /// <summary>Bounded number of automatic restarts after an unexpected exit.</summary>
    public int MaxAutoRestarts { get; init; } = 3;

    /// <summary>Whether an unexpected exit triggers a bounded automatic restart.</summary>
    public bool AutoRestart { get; init; } = true;

    /// <summary>How long <see cref="RustEngineProcessManager.StartAsync"/> waits for a healthy Ping.</summary>
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long graceful shutdown waits before force-terminating the child.</summary>
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Safe lifecycle manager for the Rust <c>sora-engine.exe</c> sidecar: starts the
/// process, health-checks it via IPC <c>Ping</c>, performs bounded auto-restart on
/// unexpected exit, and shuts it down cleanly (IPC <c>Shutdown</c>, then termination
/// as a fallback in <see cref="Dispose"/>).
/// </summary>
public sealed class RustEngineProcessManager : IDisposable, IAsyncDisposable
{
    private readonly RustEngineProcessManagerOptions _options;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private Process? _process;
    private bool _shuttingDown;
    private bool _disposed;
    private int _restartCount;
    private int _unexpectedExitCount;
    private string? _lastError;

    public RustEngineProcessManager()
        : this(new RustEngineProcessManagerOptions())
    {
    }

    public RustEngineProcessManager(string? executablePath, string? pipeName = null, string? configPath = null, string? cacheDir = null)
        : this(new RustEngineProcessManagerOptions
        {
            ExecutablePath = executablePath,
            PipeName = pipeName,
            ConfigPath = configPath,
            CacheDir = cacheDir
        })
    {
    }

    public RustEngineProcessManager(RustEngineProcessManagerOptions options)
    {
        _options = options ?? new RustEngineProcessManagerOptions();
        string pipe = RustEngineIpcClient.NormalizePipeName(_options.PipeName ?? RustEngineIpcClient.DefaultPipeName);
        Client = new RustEngineIpcClient(pipe, TimeSpan.FromSeconds(2));
        PipeName = pipe;
    }

    /// <summary>Typed IPC client for the sidecar (safe to use only while running).</summary>
    public RustEngineIpcClient Client { get; }

    /// <summary>Full pipe name the sidecar serves.</summary>
    public string PipeName { get; }

    /// <summary>Resolved executable path (after a successful start, or the configured path).</summary>
    public string? ExecutablePath { get; private set; } = null;

    /// <summary>Number of bounded auto-restarts performed so far.</summary>
    public int RestartCount => Volatile.Read(ref _restartCount);

    /// <summary>Number of unexpected exits observed.</summary>
    public int UnexpectedExitCount => Volatile.Read(ref _unexpectedExitCount);

    /// <summary>Last lifecycle error message, if any.</summary>
    public string? LastError => _lastError;

    /// <summary>True while the child process object exists and has not exited.</summary>
    public bool IsRunning => _process is { HasExited: false };

    /// <summary>Child PID, if a process was started.</summary>
    public int? ProcessId => _process is { HasExited: false } ? _process.Id : null;

    /// <summary>Exit code of the most recently exited child (0 for a clean shutdown).</summary>
    public int? LastExitCode { get; private set; }

    /// <summary>Raised when the sidecar exits unexpectedly and a restart is scheduled/performed.</summary>
    public event Action<int>? UnexpectedExit;

    /// <summary>
    /// Locates <c>sora-engine.exe</c>: explicit env override
    /// (<c>SORA_ENGINE_PATH</c>), then next to the running app, then by walking up
    /// from the app directory looking for <c>rust/target/release/sora-engine.exe</c>
    /// (dev-tree layout used by tests), then the current directory.
    /// </summary>
    public static string? FindEngineExecutable()
    {
        var candidates = new List<string>();

        string? envPath = Environment.GetEnvironmentVariable("SORA_ENGINE_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
            candidates.Add(envPath);

        string baseDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(baseDir, "sora-engine.exe"));

        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 10 && dir is not null; i++)
        {
            candidates.Add(Path.Combine(dir.FullName, "rust", "target", "release", "sora-engine.exe"));
            candidates.Add(Path.Combine(dir.FullName, "sora-engine.exe"));
            dir = dir.Parent;
        }

        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "rust", "target", "release", "sora-engine.exe"));
        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "sora-engine.exe"));

        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }
        return null;
    }

    /// <summary>Starts the sidecar (if not already healthy) and health-checks it via Ping.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StartLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Ensures a healthy sidecar: pings it, and on failure performs a bounded restart
    /// (at most <see cref="RustEngineProcessManagerOptions.MaxAutoRestarts"/> total).
    /// Returns false when the bounded restart budget is exhausted instead of throwing.
    /// </summary>
    public async Task<bool> EnsureHealthyAsync(CancellationToken ct = default)
    {
        if (IsRunning)
        {
            try
            {
                var ping = await Client.PingAsync(ct).ConfigureAwait(false);
                if (ping.Pong)
                    return true;
            }
            catch
            {
                // Fall through to bounded restart.
            }
        }

        if (RestartCount >= _options.MaxAutoRestarts)
            return false;

        Interlocked.Increment(ref _restartCount);
        await ShutdownProcessLockedAsync(ct, graceful: false).ConfigureAwait(false);
        try
        {
            await StartAsync(ct).ConfigureAwait(false);
            return IsRunning;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            return false;
        }
    }

    /// <summary>Clean shutdown via IPC <c>Shutdown</c>; falls back to process termination.</summary>
    public async Task ShutdownAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _shuttingDown = true;
            await ShutdownProcessLockedAsync(ct, graceful: true).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StartLockedAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _shuttingDown = false;

        if (IsRunning)
        {
            try
            {
                var ping = await Client.PingAsync(ct).ConfigureAwait(false);
                if (ping.Pong)
                    return;
            }
            catch
            {
                // Existing child is unhealthy: shut it down before relaunching.
                await ShutdownProcessLockedAsync(ct, graceful: false).ConfigureAwait(false);
            }
        }

        if (_process is not null)
        {
            try { _process.Exited -= OnProcessExited; } catch { /* ignore */ }
            try { if (_process.HasExited) _process.Dispose(); } catch { /* ignore */ }
            _process = null;
        }

        string? exe = !string.IsNullOrWhiteSpace(_options.ExecutablePath)
            ? (File.Exists(_options.ExecutablePath) ? Path.GetFullPath(_options.ExecutablePath) : _options.ExecutablePath)
            : FindEngineExecutable();
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            throw new FileNotFoundException(
                "sora-engine.exe was not found. Build it with `cargo build --release` or place it next to SoraDrive.UI.exe.",
                exe);
        ExecutablePath = exe;

        var startInfo = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory
        };
        startInfo.ArgumentList.Add("--pipe-name");
        startInfo.ArgumentList.Add(PipeName);
        if (!string.IsNullOrWhiteSpace(_options.ConfigPath))
        {
            startInfo.ArgumentList.Add("--config");
            startInfo.ArgumentList.Add(_options.ConfigPath);
        }
        if (!string.IsNullOrWhiteSpace(_options.CacheDir))
        {
            startInfo.ArgumentList.Add("--cache-dir");
            startInfo.ArgumentList.Add(_options.CacheDir);
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Exited += OnProcessExited;
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start Rust engine '{exe}'.");

        _process = process;
        ExecutablePath = exe;

        // Drain redirected output so the child never blocks on a full pipe buffer.
        _ = DrainAsync(process.StandardOutput);
        _ = DrainAsync(process.StandardError);

        await WaitForHealthyAsync(process, ct).ConfigureAwait(false);
    }

    private async Task WaitForHealthyAsync(Process process, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + _options.StartupTimeout;
        Exception? lastError = null;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited)
                throw new InvalidOperationException(
                    $"Rust engine exited during startup with code {process.ExitCode}.");
            try
            {
                var ping = await Client.PingAsync(ct).ConfigureAwait(false);
                if (ping.Pong)
                {
                    _lastError = null;
                    return;
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"Rust engine did not answer Ping within {_options.StartupTimeout.TotalSeconds:0}s on '{PipeName}'.",
            lastError);
    }

    private async Task ShutdownProcessLockedAsync(CancellationToken ct, bool graceful)
    {
        var process = _process;
        if (process is null)
            return;
        _process = null;
        process.Exited -= OnProcessExited;

        try
        {
            if (!process.HasExited && graceful)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(_options.ShutdownTimeout);
                    await Client.ShutdownAsync(timeout.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Fall through to termination below.
                }
            }

            if (!process.HasExited)
            {
                try
                {
                    await process.WaitForExitAsync(CancellationToken.None)
                        .WaitAsync(_options.ShutdownTimeout, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                }
            }
            try { await process.WaitForExitAsync(ct).ConfigureAwait(false); } catch { /* best effort */ }
            try { if (process.HasExited) LastExitCode = process.ExitCode; } catch { /* ignore */ }
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
        }
        finally
        {
            process.Dispose();
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (_disposed || _shuttingDown)
            return;
        int exitCode = -1;
        try { exitCode = ((Process)sender!).ExitCode; LastExitCode = exitCode; } catch { /* ignore */ }
        Interlocked.Increment(ref _unexpectedExitCount);
        UnexpectedExit?.Invoke(exitCode);

        if (!_options.AutoRestart || RestartCount >= _options.MaxAutoRestarts)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                // Small settle delay so a racing explicit ShutdownAsync can set its flag.
                await Task.Delay(200);
                if (_disposed || _shuttingDown)
                    return;
                if (RestartCount >= _options.MaxAutoRestarts)
                    return;
                Interlocked.Increment(ref _restartCount);
                await StartAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
            }
        });
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is not null)
            {
                // Engine logs are intentionally discarded by the sidecar manager.
            }
        }
        catch
        {
            // Stream closed during shutdown.
        }
    }

    /// <summary>
    /// Best-effort clean shutdown, then fallback process termination. Never throws.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _shuttingDown = true;
        try
        {
            ShutdownAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
            try
            {
                if (_process is { HasExited: false } process)
                    process.Kill(entireProcessTree: true);
            }
            catch { /* best effort */ }
        }
        finally
        {
            try { _process?.Dispose(); } catch { /* ignore */ }
            _process = null;
            _lifecycleGate.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            await ShutdownAsync(CancellationToken.None);
        }
        catch
        {
            try
            {
                if (_process is { HasExited: false } process)
                    process.Kill(entireProcessTree: true);
            }
            catch { /* best effort */ }
        }
        finally
        {
            try { _process?.Dispose(); } catch { /* ignore */ }
            _process = null;
            _lifecycleGate.Dispose();
        }
    }
}
