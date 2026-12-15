using System.Security.Cryptography;
using SoraDrive.Crypto;

namespace SoraDrive.Crypto.Tests;

public class LocalCacheKeyProviderTests
{
    [Fact]
    public void GetOrCreateCacheKey_Returns32Bytes_AndIsStableAcrossCalls()
    {
        var provider = new LocalCacheKeyProvider();
        Assert.True(provider.IsAvailable, "DPAPI should be available on Windows.");

        byte[]? key1 = provider.GetOrCreateCacheKey();
        byte[]? key2 = provider.LoadCacheKey();

        Assert.NotNull(key1);
        Assert.Equal(32, key1.Length);
        Assert.NotNull(key2);
        Assert.Equal(key1, key2);

        // A second GetOrCreate returns the same sealed key (not a new one).
        byte[]? key3 = provider.GetOrCreateCacheKey();
        Assert.Equal(key1, key3);
    }

    [Fact]
    public void LoadCacheKey_ReturnsValidKey_WhenSealedKeyExists()
    {
        var provider = new LocalCacheKeyProvider();
        // Ensure a key exists.
        _ = provider.GetOrCreateCacheKey();

        byte[]? key = provider.LoadCacheKey();
        Assert.NotNull(key);
        Assert.Equal(32, key.Length);
    }
}

public class KeyManagerRotationTests : IDisposable
{
    private readonly string _keyStorePath = Path.Combine(Path.GetTempPath(), $"sora-km-rotate-{Guid.NewGuid():N}.json");

    [Fact]
    public void RotateWrapping_PreservesMasterKey_NoDataLoss()
    {
        var km = new KeyManager(_keyStorePath);
        byte[] original = km.InitializeNewMasterKey("passphrase-123", rememberWithDpapi: false);

        // Rotate wrapping under the same passphrase.
        byte[] after = km.RotateWrapping("passphrase-123", rememberWithDpapi: false);

        // The master key itself is preserved.
        Assert.Equal(original, after);

        // Unlocking still yields the same master key.
        byte[] unlocked = km.UnlockWithPassphrase("passphrase-123");
        Assert.Equal(original, unlocked);
    }

    [Fact]
    public async Task RotateWrappingAsync_PreservesMasterKey()
    {
        var km = new KeyManager(_keyStorePath);
        byte[] original = km.InitializeNewMasterKey("passphrase-abc", rememberWithDpapi: false);

        byte[] after = await km.RotateWrappingAsync("passphrase-abc", rememberWithDpapi: false);

        Assert.Equal(original, after);
        Assert.Equal(original, km.UnlockWithPassphrase("passphrase-abc"));
    }

    [Fact]
    public void ChangePassphrase_PreservesMasterKey()
    {
        var km = new KeyManager(_keyStorePath);
        byte[] original = km.InitializeNewMasterKey("old-pass", rememberWithDpapi: false);

        byte[] after = km.ChangePassphrase("old-pass", "new-pass", rememberWithDpapi: false);

        Assert.Equal(original, after);
        Assert.Equal(original, km.UnlockWithPassphrase("new-pass"));
    }

    public void Dispose()
    {
        try
        {
            if (File.Exists(_keyStorePath)) File.Delete(_keyStorePath);
        }
        catch { }
    }
}
