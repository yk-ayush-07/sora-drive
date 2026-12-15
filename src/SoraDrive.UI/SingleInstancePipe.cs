using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace SoraDrive.UI;

/// <summary>
/// Named-pipe IPC bridge for single-instance activation and Explorer right-click verb forwarding.
/// Hardened: the pipe is restricted to the current user SID, incoming commands are
/// size-capped (64 KiB) and validated against an allow-list of CLI verbs before dispatch.
/// </summary>
public static class SingleInstancePipe
{
    public const string PipeName = "SoraDrive.CommandPipe.v1";

    /// <summary>Maximum accepted command length (64 KiB).</summary>
    public const int MaxCommandLength = 64 * 1024;

    private static readonly HashSet<string> AllowedVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "ACTIVATE",
        "pin",
        "dehydrate",
        "share",
        "browser",
        "dashboard",
        "search"
    };

    /// <summary>
    /// Validates a pipe/CLI command: non-empty, within the size cap, and either the
    /// bare <c>ACTIVATE</c> verb or <c>&lt;verb&gt;|&lt;path&gt;</c> with an allowed verb.
    /// Path-carrying verbs (pin/dehydrate/share/browser) require a non-empty path.
    /// </summary>
    public static bool IsAllowedCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;
        string trimmed = command.Trim();
        if (trimmed.Length > MaxCommandLength)
            return false;

        int sep = trimmed.IndexOf('|');
        string verb = sep >= 0 ? trimmed[..sep].Trim() : trimmed;
        if (!AllowedVerbs.Contains(verb))
            return false;

        if (sep < 0)
            return string.Equals(verb, "ACTIVATE", StringComparison.OrdinalIgnoreCase);

        if (string.Equals(verb, "pin", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(verb, "dehydrate", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(verb, "share", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(verb, "browser", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(trimmed[(sep + 1)..]);
        }

        return true;
    }

    public static async Task<bool> TrySendCommandAsync(string command, int timeoutMs = 1500)
    {
        if (!IsAllowedCommand(command))
            return false;

        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            await client.ConnectAsync(timeoutMs);
            byte[] payload = Encoding.UTF8.GetBytes(command);
            await client.WriteAsync(payload);
            await client.FlushAsync();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads a single command from <paramref name="stream"/>, enforcing the 64 KiB cap.
    /// Returns null when the incoming payload exceeds the cap or is empty.
    /// </summary>
    public static async Task<string?> ReadCommandAsync(Stream stream, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
                break;
            if (ms.Length + read > MaxCommandLength)
                return null; // Oversized payload: drop the command entirely.
            ms.Write(buffer, 0, read);
            if (ms.Length > MaxCommandLength)
                return null;
        }

        if (ms.Length == 0)
            return null;
        return Encoding.UTF8.GetString(ms.ToArray()).Trim();
    }

    /// <summary>PipeSecurity restricted to the current Windows user SID (FullControl for that SID only).</summary>
    public static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User;
        if (sid is not null)
            security.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    public static async Task ListenLoopAsync(Func<string, Task> onCommand, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = NamedPipeServerStreamAcl.Create(
                    PipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 1024,
                    outBufferSize: 1024,
                    CreatePipeSecurity());

                await server.WaitForConnectionAsync(ct);
                string? command = await ReadCommandAsync(server, ct);
                if (!string.IsNullOrEmpty(command) && IsAllowedCommand(command))
                    await onCommand(command);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(250, ct);
            }
        }
    }
}
