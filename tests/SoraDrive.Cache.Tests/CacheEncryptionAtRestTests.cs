using System.Security.Cryptography;
using System.Text;
using SoraDrive.Cache;

namespace SoraDrive.Cache.Tests;

public class CacheEncryptionAtRestTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sora-enc-{Guid.NewGuid():N}");

    [Fact]
    public void EncryptedBlock_OnDisk_DoesNotContainPlaintext()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        string casDir = Path.Combine(_tempDir, "cas");
        using var store = new ContentAddressedBlockStore(casDir, enableCompression: false, encryptionKey: key, encryptAtRest: true);

        byte[] plaintext = Encoding.UTF8.GetBytes("The quick brown fox jumps over the lazy dog - distinctive plaintext marker!");
        string hash = store.WriteBlock("acc1", "file1", 0, plaintext);

        // Read the raw .chk package bytes from disk.
        string chkPath = Path.Combine(casDir, hash.AsSpan(0, 2).ToString(), $"{hash}.chk");
        Assert.True(File.Exists(chkPath));
        byte[] package = File.ReadAllBytes(chkPath);

        // Package must be framed: [SENC][nonce 12][tag 16][ciphertext]
        Assert.True(package.Length >= 4 + 12 + 16);
        Assert.Equal(Encoding.ASCII.GetBytes("SENC"), package.AsSpan(0, 4));

        // Plaintext must NOT appear anywhere in the on-disk package.
        Assert.False(ContainsSequence(package, plaintext));
    }

    [Fact]
    public void EncryptedBlock_ReadRange_ReturnsExactPlaintext()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        string casDir = Path.Combine(_tempDir, "cas");
        using var store = new ContentAddressedBlockStore(casDir, enableCompression: false, encryptionKey: key, encryptAtRest: true);

        byte[] plaintext = RandomNumberGenerator.GetBytes(10_000);
        string hash = store.WriteBlock("acc1", "file1", 0, plaintext);

        // Full-block read.
        byte[] full = new byte[plaintext.Length];
        Assert.True(store.ReadBlockRangeByHash(hash, 0, full));
        Assert.Equal(plaintext, full);

        // Sub-range read.
        byte[] sub = new byte[500];
        Assert.True(store.ReadBlockRangeByHash(hash, 1_234, sub));
        Assert.Equal(plaintext.AsSpan(1_234, 500).ToArray(), sub);

        // Read past end returns false.
        byte[] oob = new byte[10];
        Assert.False(store.ReadBlockRangeByHash(hash, plaintext.Length + 100, oob));
    }

    [Fact]
    public void EncryptedBlock_WrongKey_FailsAuthenticationAndReturnsMiss()
    {
        byte[] keyA = RandomNumberGenerator.GetBytes(32);
        byte[] keyB = RandomNumberGenerator.GetBytes(32);
        string casDir = Path.Combine(_tempDir, "cas");
        using var storeA = new ContentAddressedBlockStore(casDir, enableCompression: false, encryptionKey: keyA, encryptAtRest: true);

        byte[] plaintext = RandomNumberGenerator.GetBytes(4096);
        string hash = storeA.WriteBlock("acc1", "file1", 0, plaintext);

        // Open the same CAS root with a different key: decryption must fail, block purged, miss returned.
        using var storeB = new ContentAddressedBlockStore(casDir, enableCompression: false, encryptionKey: keyB, encryptAtRest: true);

        byte[] buf = new byte[plaintext.Length];
        Assert.False(storeB.ReadBlockRangeByHash(hash, 0, buf));
        Assert.False(storeB.ReadBlockRangeByHash(hash, 0, buf)); // already purged -> still miss
        Assert.False(storeB.VerifyBlockIntegrity(hash));
    }

    [Fact]
    public void EncryptedBlock_OneBitTamper_PurgesAndReturnsMiss_NotCorruptData()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        string casDir = Path.Combine(_tempDir, "cas");
        using var store = new ContentAddressedBlockStore(casDir, enableCompression: false, encryptionKey: key, encryptAtRest: true);

        byte[] plaintext = RandomNumberGenerator.GetBytes(4096);
        string hash = store.WriteBlock("acc1", "file1", 0, plaintext);

        // Flip one bit in the ciphertext portion (offset 32 = start of ciphertext after [SENC][nonce][tag]).
        string chkPath = Path.Combine(casDir, hash.AsSpan(0, 2).ToString(), $"{hash}.chk");
        byte[] package = File.ReadAllBytes(chkPath);
        package[32] ^= 0x01;
        File.WriteAllBytes(chkPath, package);

        byte[] buf = new byte[plaintext.Length];
        Assert.False(store.ReadBlockRangeByHash(hash, 0, buf));
        // Corrupted data must never be returned.
        Assert.NotEqual(plaintext, buf);

        // Block should be purged: integrity check reports failure.
        Assert.False(store.VerifyBlockIntegrity(hash));
        Assert.False(store.ReadBlockRangeByHash(hash, 0, buf));
    }

    [Fact]
    public void VerifyAllBlocks_ReportsVerifiedVsTamperedCounts()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        string casDir = Path.Combine(_tempDir, "cas");
        using var store = new ContentAddressedBlockStore(casDir, enableCompression: false, encryptionKey: key, encryptAtRest: true);

        byte[] good1 = RandomNumberGenerator.GetBytes(1024);
        byte[] good2 = RandomNumberGenerator.GetBytes(1024);
        byte[] good3 = RandomNumberGenerator.GetBytes(1024);
        string h1 = store.WriteBlock("acc1", "f1", 0, good1);
        string h2 = store.WriteBlock("acc1", "f2", 0, good2);
        string h3 = store.WriteBlock("acc1", "f3", 0, good3);

        // Tamper with one block on disk.
        string chkPath = Path.Combine(casDir, h3.AsSpan(0, 2).ToString(), $"{h3}.chk");
        byte[] package = File.ReadAllBytes(chkPath);
        package[32] ^= 0x01;
        File.WriteAllBytes(chkPath, package);

        var report = store.VerifyAllBlocks();
        Assert.Equal(3, report.TotalBlocks);
        Assert.Equal(2, report.Verified);
        Assert.Equal(1, report.CorruptedPurged);
        Assert.Contains(h3, report.PurgedHashes);
        Assert.DoesNotContain(h1, report.PurgedHashes);
        Assert.DoesNotContain(h2, report.PurgedHashes);

        // The tampered block is gone; good blocks remain readable.
        Assert.False(store.ReadBlockRangeByHash(h3, 0, new byte[1024]));
        byte[] buf = new byte[1024];
        Assert.True(store.ReadBlockRangeByHash(h1, 0, buf));
        Assert.Equal(good1, buf);
    }

    [Fact]
    public void SecureDeleteBlock_OverwritesAndRemoves()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        string casDir = Path.Combine(_tempDir, "cas");
        using var store = new ContentAddressedBlockStore(casDir, enableCompression: false, encryptionKey: key, encryptAtRest: true);

        byte[] plaintext = RandomNumberGenerator.GetBytes(1024);
        string hash = store.WriteBlock("acc1", "file1", 0, plaintext);
        string chkPath = Path.Combine(casDir, hash.AsSpan(0, 2).ToString(), $"{hash}.chk");
        Assert.True(File.Exists(chkPath));

        store.SecureDeleteBlock(hash, overwriteWithRandom: true);

        Assert.False(File.Exists(chkPath));
        Assert.False(store.ReadBlockRangeByHash(hash, 0, new byte[1024]));
    }

    [Fact]
    public void UnencryptedStore_StillWorks_BackwardCompatible()
    {
        string casDir = Path.Combine(_tempDir, "cas");
        using var store = new ContentAddressedBlockStore(casDir, enableCompression: false);

        byte[] plaintext = RandomNumberGenerator.GetBytes(1024);
        string hash = store.WriteBlock("acc1", "file1", 0, plaintext);

        byte[] buf = new byte[plaintext.Length];
        Assert.True(store.ReadBlockRangeByHash(hash, 0, buf));
        Assert.Equal(plaintext, buf);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static bool ContainsSequence(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length) return false;
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j]) { match = false; break; }
            }
            if (match) return true;
        }
        return false;
    }
}
