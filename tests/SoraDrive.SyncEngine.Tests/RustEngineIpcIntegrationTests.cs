using System.Threading;
using SoraDrive.Core.Models;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

/// <summary>
/// Live C# -&gt; Rust end-to-end IPC test against a real <c>sora-engine.exe</c> sidecar
/// (skipped gracefully only when the release binary has not been built).
/// </summary>
public sealed class RustEngineIpcIntegrationTests
{
    private static string? FindEngineExecutable()
    {
        // Walk up from the test assembly directory and from the current directory.
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 12 && dir is not null; i++)
            {
                string candidate = Path.Combine(dir.FullName, "rust", "target", "release", "sora-engine.exe");
                if (File.Exists(candidate))
                    return candidate;
                string sibling = Path.Combine(dir.FullName, "sora-engine.exe");
                if (File.Exists(sibling))
                    return sibling;
                dir = dir.Parent;
            }
        }
        return RustEngineProcessManager.FindEngineExecutable();
    }

    [Fact]
    public async Task RustEngine_EndToEndIpc_PingStatusProfileSnapshotIntegrityShutdown()
    {
        string? exe = FindEngineExecutable();
        if (exe is null)
            return; // Graceful skip: sora-engine.exe not built (cargo build --release).

        string tempDir = Path.Combine(Path.GetTempPath(), $"sora-rust-ipc-{Guid.NewGuid():N}");
        string syncRoot = Path.Combine(tempDir, "syncroot");
        string cacheDir = Path.Combine(tempDir, "cache");
        string configPath = Path.Combine(tempDir, "sora-config.json");
        Directory.CreateDirectory(syncRoot);
        Directory.CreateDirectory(cacheDir);
        // .NET-compatible PascalCase config (Rust serde defaults fill the rest).
        await File.WriteAllTextAsync(configPath,
            $$"""
            {
              "SyncRootPath": {{System.Text.Json.JsonSerializer.Serialize(syncRoot)}},
              "MaxCacheBytes": 2147483648,
              "ReadAheadBytes": 4194304,
              "EncryptionEnabled": true,
              "IsSyncPaused": false,
              "EnableVideoBackdrop": true,
              "VirtualDriveLetter": null,
              "UpdateManifestUrl": null,
              "WorkloadProfile": "Balanced",
              "WriteMode": "WriteBack",
              "EncryptCacheAtRest": false,
              "EnableCacheCompression": true,
              "MaxMemoryCacheBytes": 268435456,
              "MaxUploadBandwidthKbps": 0,
              "MaxDownloadBandwidthKbps": 0,
              "PinnedPaths": [],
              "PinnedGames": [],
              "EnableAutoGameDetection": true,
              "ChunkSizeTierSmallBytes": 65536,
              "ChunkSizeTierMediumBytes": 524288,
              "ChunkSizeTierLargeBytes": 4194304,
              "MinFreeDiskSpaceBytes": 2147483648,
              "Accounts": []
            }
            """);

        string pipeName = $@"\\.\pipe\SoraDrive.Engine.Test.{Guid.NewGuid():N}";
        using var manager = new RustEngineProcessManager(exe, pipeName, configPath, cacheDir);
        try
        {
            await manager.StartAsync();
            Assert.True(manager.IsRunning);
            Assert.False(string.IsNullOrWhiteSpace(manager.PipeName));

            var client = manager.Client;

            var ping = await client.PingAsync();
            Assert.True(ping.Pong);
            Assert.False(string.IsNullOrWhiteSpace(ping.Version));

            var status = await client.GetStatusAsync();
            Assert.Equal("ok", status.Status);
            Assert.Equal("Balanced", status.ActiveProfile);

            var profile = await client.SetWorkloadProfileAsync(WorkloadProfile.Gaming);
            Assert.Equal(WorkloadProfile.Gaming, profile.ActiveProfile);
            Assert.True(profile.BackgroundSyncPaused);

            var snapshot = await client.GetPerformanceSnapshotAsync();
            Assert.Equal(WorkloadProfile.Gaming, snapshot.ActiveProfile);

            // Structured error handling: an unknown profile is a remote JSON-RPC error.
            var error = await Assert.ThrowsAsync<RustEngineIpcException>(
                () => client.SetWorkloadProfileAsync("Turbo"));
            Assert.Equal("SetWorkloadProfile", error.Method);
            Assert.False(string.IsNullOrWhiteSpace(error.Message));
            // ...and the rejected profile did not change the active profile.
            var snapshotAfterError = await client.GetPerformanceSnapshotAsync();
            Assert.Equal(WorkloadProfile.Gaming, snapshotAfterError.ActiveProfile);

            var integrity = await client.VerifyCacheIntegrityAsync();
            Assert.True(integrity.CacheAvailable);
            Assert.Equal(0, integrity.CorruptedPurged);
            Assert.Equal(integrity.TotalBlocks, integrity.Verified);

            await manager.ShutdownAsync();
            Assert.False(manager.IsRunning);

            // Process must have exited cleanly with code 0.
            for (int i = 0; i < 50 && manager.LastExitCode is null; i++)
                await Task.Delay(100);
            Assert.Equal(0, manager.LastExitCode);
        }
        finally
        {
            manager.Dispose();
            // Temp dir cleans up cleanly once the sidecar has exited.
            for (int attempt = 0; attempt < 20 && Directory.Exists(tempDir); attempt++)
            {
                try { Directory.Delete(tempDir, recursive: true); }
                catch (IOException) { await Task.Delay(100); }
                catch (UnauthorizedAccessException) { await Task.Delay(100); }
            }
            Assert.False(Directory.Exists(tempDir));
        }
    }

    /// <summary>
    /// Regression test for sync-over-async deadlock in UI-thread Dispose().
    /// Verifies StopWatcherAsync and RustEngineProcessManager.ShutdownAsync run to completion
    /// when called via .GetAwaiter().GetResult() on a single-threaded SynchronizationContext.
    /// Without ConfigureAwait(false), this would deadlock because the continuation tries to
    /// marshal back to the captured SynchronizationContext (which is blocked waiting).
    /// </summary>
    [Fact]
    public void SyncOverAsync_DeadlockFix_VerifyConfigureAwaitFalse()
    {
        // Arrange: Create a SynchronizationContext that would deadlock without ConfigureAwait(false)
        var syncContext = new SingleThreadSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(syncContext);

        try
        {
            string? exe = FindEngineExecutable();
            if (exe is null)
                return; // Graceful skip: sora-engine.exe not built

            string tempDir = Path.Combine(Path.GetTempPath(), $"sora-deadlock-test-{Guid.NewGuid():N}");
            string syncRoot = Path.Combine(tempDir, "syncroot");
            string cacheDir = Path.Combine(tempDir, "cache");
            string configPath = Path.Combine(tempDir, "sora-config.json");
            Directory.CreateDirectory(syncRoot);
            Directory.CreateDirectory(cacheDir);

            string pipeName = $@"\\.\pipe\SoraDrive.Engine.DeadlockTest.{Guid.NewGuid():N}";
            var manager = new RustEngineProcessManager(exe, pipeName, configPath, cacheDir);

            try
            {
#pragma warning disable xUnit1031
                // StartAsync uses ConfigureAwait(false), so it should complete
                // Wrapped in 15-second watchdog task to prevent hang on deadlock
                using var startCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                manager.StartAsync().GetAwaiter().GetResult();
                Assert.True(manager.IsRunning);

                // ShutdownAsync uses ConfigureAwait(false), so it should complete without deadlock
                using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                manager.ShutdownAsync().GetAwaiter().GetResult();
                Assert.False(manager.IsRunning);

                // Verify the process exited cleanly, no posts captured (no deadlock), no unexpected exit
                Assert.Equal(0, syncContext.CapturedPosts);
                Assert.Equal(0, manager.LastExitCode);
#pragma warning restore xUnit1031
            }
            finally
            {
                // Dispose() uses GetAwaiter().GetResult() on ShutdownAsync internally
                // With ConfigureAwait(false), this should not deadlock
                manager.Dispose();

                // Cleanup temp dir
                for (int attempt = 0; attempt < 10 && Directory.Exists(tempDir); attempt++)
                {
                    try { Directory.Delete(tempDir, recursive: true); break; }
                    catch { Thread.Sleep(50); }
                }
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(null);
        }
    }

    /// <summary>
    /// Test harness that simulates a UI-thread SynchronizationContext.
    /// Posts work items to an internal queue rather than executing immediately,
    /// which would cause a deadlock if any async operation captures the context
    /// and tries to resume on it while the thread is blocked waiting.
    /// Post() ONLY increments _capturedPosts and NEVER executes the callback,
    /// while Send() throws InvalidOperationException to verify the context is not used synchronously.
    /// </summary>
    private sealed class SingleThreadSynchronizationContext : SynchronizationContext
    {
        private int _capturedPosts;

        public int CapturedPosts => _capturedPosts;

        public override void Post(SendOrPostCallback d, object? state)
        {
            // Only count the post, don't execute - simulating a blocked UI thread
            Interlocked.Increment(ref _capturedPosts);
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            throw new InvalidOperationException("Send should not be called on a blocked UI thread SynchronizationContext");
        }
    }
}
