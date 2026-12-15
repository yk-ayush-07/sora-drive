using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace SoraDrive.Core.Services;

public sealed record ReleaseUpdateInfo(
    string VersionTag,
    Version ParsedVersion,
    string DownloadUrl,
    bool IsUpdateAvailable,
    string? Sha256 = null);

/// <summary>
/// Checks a GitHub Releases API endpoint or custom version.json manifest for newer releases
/// and downloads/verifies signed or checksummed Inno Setup installers for silent upgrade.
/// </summary>
public static class UpdateChecker
{
    public static async Task<ReleaseUpdateInfo?> CheckForUpdateAsync(
        string? manifestUrl,
        Version currentVersion,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(manifestUrl))
            return null;

        // Manifest/integrity anchor must be HTTPS; reject plaintext http:// outright.
        if (!Uri.TryCreate(manifestUrl, UriKind.Absolute, out var manifestUri) ||
            !string.Equals(manifestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            using var ownedClient = httpClient is null ? new HttpClient { Timeout = TimeSpan.FromSeconds(5) } : null;
            HttpClient client = httpClient ?? ownedClient!;

            using var req = new HttpRequestMessage(HttpMethod.Get, manifestUrl);
            req.Headers.UserAgent.ParseAdd("SoraDrive-Updater/1.0");

            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            return ParseReleaseInfo(json, currentVersion);
        }
        catch
        {
            return null;
        }
    }

    public static bool IsDirectInstallerUrl(string? downloadUrl)
        => !string.IsNullOrWhiteSpace(downloadUrl)
           && Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri)
           && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
           && uri.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    public static async Task<string> DownloadInstallerAsync(
        string downloadUrl,
        string versionTag,
        string? expectedSha256 = null,
        IProgress<double>? progress = null,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Installer updates must use HTTPS.");
        }

        // Fail closed: a non-empty expected SHA-256 is mandatory before any
        // installer bytes are downloaded, returned, or launched.
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            throw new InvalidDataException("Installer update refused: a non-empty expected SHA-256 checksum is required.");
        }

        string safeTag = new string(versionTag.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
        if (string.IsNullOrEmpty(safeTag)) safeTag = "latest";

        string targetPath = Path.Combine(
            Path.GetTempPath(),
            $"SoraDriveSetup-{safeTag}-{Guid.NewGuid():N}.exe");

        using var ownedClient = httpClient is null ? new HttpClient { Timeout = TimeSpan.FromMinutes(5) } : null;
        HttpClient client = httpClient ?? ownedClient!;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd("SoraDrive-Updater/1.0");
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            long? totalBytes = resp.Content.Headers.ContentLength;
            await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            await using (var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long received = 0;
                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, ct);
                    if (read == 0) break;

                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    hasher.AppendData(buffer, 0, read);
                    received += read;

                    if (totalBytes is > 0)
                        progress?.Report(Math.Clamp(received * 100.0 / totalBytes.Value, 0, 100));
                }
            }

            // SHA-256 verification is unconditional (expectedSha256 was validated
            // non-empty above): never return an unverified installer.
            {
                string actualSha = Convert.ToHexString(hasher.GetHashAndReset());
                if (!string.Equals(actualSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Downloaded installer failed SHA-256 verification.");
                }
            }

            progress?.Report(100);
            return targetPath;
        }
        catch
        {
            if (File.Exists(targetPath))
            {
                try { File.Delete(targetPath); }
                catch { }
            }
            throw;
        }
    }

    public static ReleaseUpdateInfo? ParseReleaseInfo(string json, Version currentVersion)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? tag = null;
            if (root.TryGetProperty("tag_name", out var tagEl))
                tag = tagEl.GetString();
            else if (root.TryGetProperty("version", out var verEl))
                tag = verEl.GetString();

            if (!TryParseSemanticVersion(tag, out var parsed))
                return null;

            string? downloadUrl = null;
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    string? name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                    string? url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(url) &&
                        !string.IsNullOrWhiteSpace(name) &&
                        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = url;
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(downloadUrl))
            {
                if (root.TryGetProperty("downloadUrl", out var dlEl))
                    downloadUrl = dlEl.GetString();
                else if (root.TryGetProperty("html_url", out var htmlEl))
                    downloadUrl = htmlEl.GetString();
            }

            if (string.IsNullOrWhiteSpace(downloadUrl))
                return null;

            // Reject plaintext/non-absolute download URLs from the manifest.
            if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var downloadUri) ||
                !string.Equals(downloadUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string? sha256 = null;
            if (root.TryGetProperty("sha256", out var shaEl))
                sha256 = shaEl.GetString();
            else if (root.TryGetProperty("checksum", out var chkEl))
                sha256 = chkEl.GetString();

            bool newer = NormalizeVersion(parsed) > NormalizeVersion(currentVersion);
            return new ReleaseUpdateInfo(tag!.Trim(), parsed, downloadUrl, newer, string.IsNullOrWhiteSpace(sha256) ? null : sha256.Trim());
        }
        catch
        {
            return null;
        }
    }

    public static bool TryParseSemanticVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string cleaned = raw.Trim().TrimStart('v', 'V');
        int dashIdx = cleaned.IndexOf('-');
        if (dashIdx >= 0)
            cleaned = cleaned[..dashIdx];

        return Version.TryParse(cleaned, out version!);
    }

    private static Version NormalizeVersion(Version v)
        => new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));
}
