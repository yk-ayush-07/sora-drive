using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SoraDrive.UI;

/// <summary>
/// Log hygiene helpers: size-based rotation for <c>app.log</c> (5 MiB cap with a
/// single <c>.1</c> backup) and redaction of credential-looking patterns
/// (<c>Bearer …</c>, <c>client_secret</c>/<c>access_token</c>/<c>refresh_token</c>
/// assignments, <c>code=</c>/<c>client_id=</c> OAuth parameters, and bare
/// <c>token=…</c>/<c>secret=…</c> pairs) before anything is written.
/// </summary>
public static partial class LogRedaction
{
    public const long DefaultMaxLogBytes = 5L * 1024 * 1024; // 5 MiB

    [GeneratedRegex(@"Bearer\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"(?i)\b(client_secret|access_token|refresh_token|clientsecret|accesstoken|refreshtoken)\b\s*[:=]\s*\S+")]
    private static partial Regex NamedSecretPattern();

    [GeneratedRegex(@"(?i)\b(code|client_id)\b\s*[:=]\s*[^&\s]+")]
    private static partial Regex OAuthParamPattern();

    [GeneratedRegex(@"(?i)\b(token|secret|password|authorization)\s*[:=]\s*\S+")]
    private static partial Regex GenericSecretPattern();

    /// <summary>Redacts credential patterns from a log message. Null/empty input returns empty.</summary>
    public static string Redact(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return string.Empty;

        string redacted = BearerPattern().Replace(message, "Bearer [REDACTED]");
        redacted = NamedSecretPattern().Replace(redacted, m =>
        {
            int sep = m.Value.IndexOfAny([':', '=']);
            return sep >= 0 ? m.Value[..(sep + 1)] + " [REDACTED]" : "[REDACTED]";
        });
        redacted = OAuthParamPattern().Replace(redacted, m =>
        {
            int sep = m.Value.IndexOfAny([':', '=']);
            return sep >= 0 ? m.Value[..(sep + 1)] + " [REDACTED]" : "[REDACTED]";
        });
        redacted = GenericSecretPattern().Replace(redacted, m =>
        {
            int sep = m.Value.IndexOfAny([':', '=']);
            return sep >= 0 ? m.Value[..(sep + 1)] + " [REDACTED]" : "[REDACTED]";
        });
        return redacted;
    }

    /// <summary>
    /// Rotates <paramref name="logPath"/> to <c>logPath.1</c> (replacing any previous
    /// backup) when its current size plus <paramref name="incomingBytes"/> would exceed
    /// <paramref name="maxBytes"/>. Returns true when a rotation happened.
    /// </summary>
    public static bool RotateIfExceeds(string logPath, long incomingBytes, long maxBytes = DefaultMaxLogBytes)
    {
        try
        {
            if (!File.Exists(logPath))
                return false;
            long length = new FileInfo(logPath).Length;
            if (length + incomingBytes <= maxBytes)
                return false;

            string backup = logPath + ".1";
            if (File.Exists(backup))
                File.Delete(backup);
            File.Move(logPath, backup);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Appends one (redacted) line to the log, rotating first when the size cap would be exceeded.</summary>
    public static void AppendRedactedLine(string logPath, string message, long maxBytes = DefaultMaxLogBytes)
    {
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {Redact(message)}{Environment.NewLine}";
        long incoming = Encoding.UTF8.GetByteCount(line);
        RotateIfExceeds(logPath, incoming, maxBytes);
        File.AppendAllText(logPath, line);
    }
}
