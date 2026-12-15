using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoraDrive.CloudProviders.GoogleDrive;

namespace SoraDrive.CloudProviders.Tests;

public class FileTokenStoreDapapiTests : IDisposable
{
    private readonly string _rootDir = Path.Combine(Path.GetTempPath(), $"sora-tokens-{Guid.NewGuid():N}");
    private readonly FileTokenStore _store;

    public FileTokenStoreDapapiTests()
    {
        _store = new FileTokenStore(_rootDir);
    }

    private static string GetPath(string rootDir, string accountId)
    {
        string safe = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accountId)))[..16];
        return Path.Combine(rootDir, $"{safe}.json");
    }

    private static OAuthTokenSet MakeToken(string accessToken = "access-token-abc")
        => new()
        {
            AccessToken = accessToken,
            RefreshToken = "refresh-token-xyz",
            ExpiresInSeconds = 3600,
            TokenType = "Bearer",
        };

    [Fact]
    public async Task SaveAsync_ThenLoadAsync_RoundTripsToken()
    {
        string accountId = "acct-roundtrip";
        var token = MakeToken();

        await _store.SaveAsync(accountId, token);
        var loaded = await _store.LoadAsync(accountId);

        Assert.NotNull(loaded);
        Assert.Equal(token.AccessToken, loaded.AccessToken);
        Assert.Equal(token.RefreshToken, loaded.RefreshToken);
        Assert.Equal(token.ExpiresInSeconds, loaded.ExpiresInSeconds);
        Assert.Equal(token.TokenType, loaded.TokenType);
    }

    [Fact]
    public async Task SaveAsync_ProtectsAtRest_PlaintextNotOnDisk()
    {
        string accountId = "acct-atrest";
        var token = MakeToken("super-secret-access-token-value");

        await _store.SaveAsync(accountId, token);

        string path = GetPath(_rootDir, accountId);
        Assert.True(File.Exists(path));

        byte[] raw = File.ReadAllBytes(path);
        // The access token must not appear in plaintext on disk (DPAPI-protected).
        string rawUtf8 = Encoding.UTF8.GetString(raw);
        Assert.DoesNotContain("super-secret-access-token-value", rawUtf8);

        // On Windows the file is a valid DPAPI blob that unprotects to JSON.
        if (OperatingSystem.IsWindows())
        {
            byte[] unprotected = ProtectedData.Unprotect(raw, null, DataProtectionScope.CurrentUser);
            string json = Encoding.UTF8.GetString(unprotected);
            Assert.Contains("super-secret-access-token-value", json);
        }

        // No temp file should be left behind (atomic save).
        Assert.Empty(Directory.GetFiles(_rootDir, "*.tmp"));
    }

    [Fact]
    public async Task LoadAsync_MigratesLegacyPlaintextToken_TransparentBackwardCompat()
    {
        string accountId = "acct-legacy";
        var token = MakeToken("legacy-plaintext-token");

        // Write a legacy plaintext JSON token file (as older versions did).
        string path = GetPath(_rootDir, accountId);
        Directory.CreateDirectory(_rootDir);
        string json = JsonSerializer.Serialize(token);
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes(json));

        // Loading should transparently read the plaintext (no DPAPI blob).
        var loaded = await _store.LoadAsync(accountId);
        Assert.NotNull(loaded);
        Assert.Equal("legacy-plaintext-token", loaded.AccessToken);
    }

    [Fact]
    public async Task DeleteAsync_RemovesFile()
    {
        string accountId = "acct-delete";
        await _store.SaveAsync(accountId, MakeToken());
        string path = GetPath(_rootDir, accountId);
        Assert.True(File.Exists(path));

        await _store.DeleteAsync(accountId);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task LoadAsync_MissingAccount_ReturnsNull()
    {
        var loaded = await _store.LoadAsync("does-not-exist");
        Assert.Null(loaded);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
                Directory.Delete(_rootDir, recursive: true);
        }
        catch { /* best-effort */ }
    }
}
