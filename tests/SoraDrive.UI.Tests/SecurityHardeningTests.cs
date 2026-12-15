using System.Text;
using SoraDrive.UI;
using Xunit;

namespace SoraDrive.UI.Tests;

/// <summary>
/// Security regression tests for the single-instance pipe guards and app.log
/// rotation/redaction helpers.
/// </summary>
public sealed class SecurityHardeningTests : IDisposable
{
    private readonly string _tempDir;

    public SecurityHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sora-ui-security-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void SingleInstancePipe_IsAllowedCommand_AcceptsAllowListedVerbs()
    {
        Assert.True(SingleInstancePipe.IsAllowedCommand("ACTIVATE"));
        Assert.True(SingleInstancePipe.IsAllowedCommand("pin|C:\\Users\\me\\SoraDrive\\file.txt"));
        Assert.True(SingleInstancePipe.IsAllowedCommand("dehydrate|C:\\folder"));
        Assert.True(SingleInstancePipe.IsAllowedCommand("share|C:\\file.txt"));
        Assert.True(SingleInstancePipe.IsAllowedCommand("browser|C:\\file.txt"));
        Assert.True(SingleInstancePipe.IsAllowedCommand("dashboard|"));
        Assert.True(SingleInstancePipe.IsAllowedCommand("search|"));
    }

    [Fact]
    public void SingleInstancePipe_IsAllowedCommand_RejectsUnknownVerbsAndEmptyPaths()
    {
        Assert.False(SingleInstancePipe.IsAllowedCommand(null));
        Assert.False(SingleInstancePipe.IsAllowedCommand(string.Empty));
        Assert.False(SingleInstancePipe.IsAllowedCommand("   "));
        Assert.False(SingleInstancePipe.IsAllowedCommand("evil|C:\\file.txt"));
        Assert.False(SingleInstancePipe.IsAllowedCommand("run|calc.exe"));
        Assert.False(SingleInstancePipe.IsAllowedCommand("pin|"));
        Assert.False(SingleInstancePipe.IsAllowedCommand("pin"));
        Assert.False(SingleInstancePipe.IsAllowedCommand("C:\\some\\path.txt"));
    }

    [Fact]
    public void SingleInstancePipe_IsAllowedCommand_RejectsOversizedCommands()
    {
        string oversized = "pin|" + new string('a', SingleInstancePipe.MaxCommandLength);
        Assert.False(SingleInstancePipe.IsAllowedCommand(oversized));
        Assert.Equal(64 * 1024, SingleInstancePipe.MaxCommandLength);
    }

    [Fact]
    public async Task SingleInstancePipe_ReadCommand_EnforcesSizeCap()
    {
        await using (var valid = new MemoryStream(Encoding.UTF8.GetBytes("pin|C:\\file.txt")))
        {
            Assert.Equal("pin|C:\\file.txt", await SingleInstancePipe.ReadCommandAsync(valid));
        }

        byte[] oversized = new byte[SingleInstancePipe.MaxCommandLength + 1024];
        Array.Fill(oversized, (byte)'a');
        await using var big = new MemoryStream(oversized);
        Assert.Null(await SingleInstancePipe.ReadCommandAsync(big));
    }

    [Fact]
    public async Task SingleInstancePipe_TrySend_ReusesGuardsBeforeConnecting()
    {
        Assert.False(await SingleInstancePipe.TrySendCommandAsync("evil|C:\\file.txt"));
        Assert.False(await SingleInstancePipe.TrySendCommandAsync("pin|" + new string('a', SingleInstancePipe.MaxCommandLength + 1)));
        Assert.False(await SingleInstancePipe.TrySendCommandAsync(string.Empty));
    }

    [Fact]
    public void LogRedaction_RedactsBearerAndSecretPatterns()
    {
        string redacted = LogRedaction.Redact(
            "Authorization: Bearer abc.def.ghi client_secret=supersecret access_token: tok123 token=plainsecret password=hunter2 done");

        Assert.DoesNotContain("abc.def.ghi", redacted);
        Assert.DoesNotContain("supersecret", redacted);
        Assert.DoesNotContain("tok123", redacted);
        Assert.DoesNotContain("plainsecret", redacted);
        Assert.DoesNotContain("hunter2", redacted);
        Assert.Contains("[REDACTED]", redacted);
        Assert.Contains("done", redacted);
    }

    [Fact]
    public void LogRedaction_RotatesAtSizeCap()
    {
        string logPath = Path.Combine(_tempDir, "app.log");
        File.WriteAllBytes(logPath, new byte[6000]);

        Assert.False(LogRedaction.RotateIfExceeds(logPath, incomingBytes: 10, maxBytes: 10_000));
        Assert.True(File.Exists(logPath));

        Assert.True(LogRedaction.RotateIfExceeds(logPath, incomingBytes: 5000, maxBytes: 10_000));
        Assert.False(File.Exists(logPath));
        Assert.True(File.Exists(logPath + ".1"));
        Assert.Equal(6000, new FileInfo(logPath + ".1").Length);
    }

    [Fact]
    public void LogRedaction_AppendRedactedLine_WritesRedactedContent()
    {
        string logPath = Path.Combine(_tempDir, "app.log");
        LogRedaction.AppendRedactedLine(logPath, "Bearer topsecretvalue happened");

        string content = File.ReadAllText(logPath);
        Assert.DoesNotContain("topsecretvalue", content);
        Assert.Contains("[REDACTED]", content);
        Assert.Contains("happened", content);
    }

    [Fact]
    public void LogRedaction_RedactsOAuthParameters()
    {
        // Test code= parameter (OAuth authorization code)
        string redacted = LogRedaction.Redact(
            "OAuth callback received: code=4/0Adfr3y...&client_id=SoraDriveApp&scope=openid");

        Assert.DoesNotContain("4/0Adfr3y", redacted);
        Assert.DoesNotContain("SoraDriveApp", redacted);
        Assert.Contains("code= [REDACTED]", redacted);
        Assert.Contains("client_id= [REDACTED]", redacted);
        Assert.Contains("scope=openid", redacted);
    }
}
