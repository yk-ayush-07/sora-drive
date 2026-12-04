using System.IO;
using System.IO.Pipes;
using System.Text;

namespace SoraDrive.UI;

/// <summary>
/// Named-pipe IPC bridge for single-instance activation and Explorer right-click verb forwarding.
/// </summary>
internal static class SingleInstancePipe
{
    public const string PipeName = "SoraDrive.CommandPipe.v1";

    public static async Task<bool> TrySendCommandAsync(string command, int timeoutMs = 1500)
    {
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

    public static async Task ListenLoopAsync(Func<string, Task> onCommand, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(server, Encoding.UTF8);
                string command = (await reader.ReadToEndAsync(ct)).Trim();
                if (!string.IsNullOrEmpty(command))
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
