using System.Security.Cryptography;
using SoraDrive.Core.Interfaces;
using SoraDrive.Crypto;

namespace SoraDrive.Crypto.Tests;

public class SeekableCryptoTests
{
    [Fact]
    public async Task EncryptAndSeekableRangeDecrypt_ArbitraryOffsets_MatchesOriginalBytes()
    {
        // Use 64 KiB chunks so multi-chunk boundaries are exercised fast
        var crypto = new SeekableAesGcmCrypto(chunkPlaintextSize: 64 * 1024);
        byte[] masterKey = RandomNumberGenerator.GetBytes(32);

        // 200 KiB random file spanning 4 chunks (64K, 64K, 64K, 8K)
        byte[] original = RandomNumberGenerator.GetBytes(200 * 1024);

        using var input = new MemoryStream(original);
        using var encrypted = new MemoryStream();
        var header = await crypto.EncryptStreamAsync(input, encrypted, masterKey, original.Length);

        byte[] encBytes = encrypted.ToArray();
        Assert.Equal(crypto.ComputeEncryptedLength(original.Length), encBytes.Length);

        // Parse header from first 64 bytes
        var parsedHeader = crypto.ParseHeader(encBytes.AsSpan(0, crypto.HeaderSize));
        Assert.Equal(original.Length, parsedHeader.PlaintextLength);
        Assert.Equal(header.FileSalt, parsedHeader.FileSalt);

        // Test cross-chunk seek read in the middle of the file (offset 50,000, len 90,000)
        long reqOffset = 50_000;
        int reqLength = 90_000;
        var plan = crypto.MapPlaintextRangeToEncryptedRange(reqOffset, reqLength, parsedHeader.PlaintextLength);

        byte[] fetchedRemoteSlice = encBytes.AsSpan((int)plan.EncryptedOffset, plan.EncryptedLength).ToArray();
        byte[] decryptedSlice = crypto.DecryptMappedRange(fetchedRemoteSlice, parsedHeader, plan, reqOffset, reqLength, masterKey);

        Assert.Equal(original.AsSpan((int)reqOffset, reqLength).ToArray(), decryptedSlice);
    }

    [Fact]
    public async Task TamperedChunkOrder_ThrowsAuthenticationTagMismatch()
    {
        var crypto = new SeekableAesGcmCrypto(chunkPlaintextSize: 1024);
        byte[] masterKey = RandomNumberGenerator.GetBytes(32);
        byte[] original = RandomNumberGenerator.GetBytes(2500); // 3 chunks

        using var encrypted = new MemoryStream();
        await crypto.EncryptStreamAsync(new MemoryStream(original), encrypted, masterKey, original.Length);
        byte[] encBytes = encrypted.ToArray();

        var header = crypto.ParseHeader(encBytes.AsSpan(0, crypto.HeaderSize));
        // Flip one byte inside chunk 0 ciphertext
        encBytes[crypto.HeaderSize + 20] ^= 0xFF;

        var plan = crypto.MapPlaintextRangeToEncryptedRange(0, 500, header.PlaintextLength);
        byte[] slice = encBytes.AsSpan((int)plan.EncryptedOffset, plan.EncryptedLength).ToArray();

        Assert.ThrowsAny<CryptographicException>(() =>
            crypto.DecryptMappedRange(slice, header, plan, 0, 500, masterKey));
    }

    [Fact]
    public void EncryptDecryptName_RoundTripsAndHidesPlaintext()
    {
        var crypto = new SeekableAesGcmCrypto();
        byte[] masterKey = RandomNumberGenerator.GetBytes(32);

        string encrypted = crypto.EncryptName("kyoto-walk-4k.mov", masterKey);
        Assert.True(crypto.IsEncryptedName(encrypted));
        Assert.DoesNotContain("kyoto", encrypted);

        string decrypted = crypto.DecryptName(encrypted, masterKey);
        Assert.Equal("kyoto-walk-4k.mov", decrypted);
    }

    [Fact]
    public void KeyManager_Argon2idWrapAndDpapi_RoundTripsMasterKey()
    {
        string tempStore = Path.Combine(Path.GetTempPath(), $"sora-ks-{Guid.NewGuid():N}.json");
        try
        {
            var km = new KeyManager(tempStore);
            byte[] master = km.InitializeNewMasterKey("correct horse battery staple", rememberWithDpapi: true);

            byte[] fromPass = km.UnlockWithPassphrase("correct horse battery staple");
            Assert.Equal(master, fromPass);

            byte[]? fromDpapi = km.TryUnlockWithDpapi();
            Assert.Equal(master, fromDpapi);

            Assert.ThrowsAny<CryptographicException>(() => km.UnlockWithPassphrase("wrong password"));
        }
        finally
        {
            if (File.Exists(tempStore)) File.Delete(tempStore);
        }
    }

    [Fact]
    public void Bip39Mnemonic_24Words_RoundTripsAndRejectsBadChecksum()
    {
        byte[] master = RandomNumberGenerator.GetBytes(32);
        string phrase = Bip39Mnemonic.Encode24Words(master);
        string[] words = phrase.Split(' ');

        Assert.Equal(24, words.Length);
        byte[] recovered = Bip39Mnemonic.Decode24Words(phrase);
        Assert.Equal(master, recovered);

        // Corrupt last word
        words[23] = words[23] == "abandon" ? "ability" : "abandon";
        Assert.Throws<InvalidDataException>(() => Bip39Mnemonic.Decode24Words(string.Join(' ', words)));
    }

    [Fact]
    public void KeyManager_ChangePassphrase_PreservesMasterKey()
    {
        string tempStore = Path.Combine(Path.GetTempPath(), $"sora-ks-rot-{Guid.NewGuid():N}.json");
        try
        {
            var km = new KeyManager(tempStore);
            byte[] originalKey = km.InitializeNewMasterKey("pass-one", rememberWithDpapi: false);

            byte[] rotatedKey = km.ChangePassphrase("pass-one", "pass-two", rememberWithDpapi: true);
            Assert.Equal(originalKey, rotatedKey);

            Assert.ThrowsAny<CryptographicException>(() => km.UnlockWithPassphrase("pass-one"));
            Assert.Equal(originalKey, km.UnlockWithPassphrase("pass-two"));
        }
        finally
        {
            if (File.Exists(tempStore)) File.Delete(tempStore);
        }
    }

    [Fact]
    public async Task CreateEncryptingReadStream_SyncAndAsyncChunkedReads_DecryptIdenticallyIncludingEmptyFile()
    {
        var crypto = new SeekableAesGcmCrypto(chunkPlaintextSize: 64 * 1024);
        byte[] masterKey = RandomNumberGenerator.GetBytes(32);

        // 1. Multi-chunk payload read with unaligned buffer sizes (both sync and async)
        byte[] original = RandomNumberGenerator.GetBytes(140 * 1024 + 321);
        using (var srcSync = new MemoryStream(original))
        using (var encStreamSync = crypto.CreateEncryptingReadStream(srcSync, masterKey, original.Length, out var hdrSync))
        {
            Assert.Equal(crypto.ComputeEncryptedLength(original.Length), encStreamSync.Length);
            using var captured = new MemoryStream();
            byte[] smallBuf = new byte[173];
            int n;
            while ((n = encStreamSync.Read(smallBuf, 0, smallBuf.Length)) > 0)
                captured.Write(smallBuf, 0, n);

            byte[] encBytes = captured.ToArray();
            Assert.Equal(encStreamSync.Length, encBytes.Length);
            var parsed = crypto.ParseHeader(encBytes.AsSpan(0, crypto.HeaderSize));
            var plan = crypto.MapPlaintextRangeToEncryptedRange(0, original.Length, parsed.PlaintextLength);
            byte[] decrypted = crypto.DecryptMappedRange(encBytes.AsSpan((int)plan.EncryptedOffset, plan.EncryptedLength), parsed, plan, 0, original.Length, masterKey);
            Assert.Equal(original, decrypted);
            Assert.Equal(hdrSync.FileSalt, parsed.FileSalt);
        }

        using (var srcAsync = new MemoryStream(original))
        using (var encStreamAsync = crypto.CreateEncryptingReadStream(srcAsync, masterKey, original.Length, out _))
        {
            using var captured = new MemoryStream();
            byte[] oddBuf = new byte[4099];
            int n;
            while ((n = await encStreamAsync.ReadAsync(oddBuf)) > 0)
                captured.Write(oddBuf, 0, n);

            byte[] encBytes = captured.ToArray();
            var parsed = crypto.ParseHeader(encBytes.AsSpan(0, crypto.HeaderSize));
            var plan = crypto.MapPlaintextRangeToEncryptedRange(1000, 70_000, parsed.PlaintextLength);
            byte[] slice = crypto.DecryptMappedRange(encBytes.AsSpan((int)plan.EncryptedOffset, plan.EncryptedLength), parsed, plan, 1000, 70_000, masterKey);
            Assert.Equal(original.AsSpan(1000, 70_000).ToArray(), slice);
        }

        // 2. Empty 0-byte payload produces exact 64-byte SORAENC1 header
        using var emptySrc = new MemoryStream([]);
        using var emptyEnc = crypto.CreateEncryptingReadStream(emptySrc, masterKey, 0, out _);
        Assert.Equal(crypto.HeaderSize, emptyEnc.Length);
        byte[] headerOnly = new byte[128];
        int headerRead = await emptyEnc.ReadAsync(headerOnly);
        Assert.Equal(crypto.HeaderSize, headerRead);
        Assert.Equal(0, await emptyEnc.ReadAsync(headerOnly));
        Assert.Equal(0, crypto.ParseHeader(headerOnly.AsSpan(0, crypto.HeaderSize)).PlaintextLength);
    }

    [Fact]
    public async Task DeterministicEncryptingReadStream_ReusesSaltIdenticallyAndSupportsSeek()
    {
        var crypto = new SeekableAesGcmCrypto(chunkPlaintextSize: 16 * 1024);
        byte[] masterKey = RandomNumberGenerator.GetBytes(32);
        byte[] original = RandomNumberGenerator.GetBytes(40 * 1024 + 511); // 3 chunks

        byte[] run1;
        EncryptedContainerHeader hdr1;
        using (var ms1 = new MemoryStream(original))
        using (var s1 = crypto.CreateDeterministicEncryptingReadStream(ms1, masterKey, original.Length, null, out hdr1))
        {
            using var cap = new MemoryStream();
            await s1.CopyToAsync(cap);
            run1 = cap.ToArray();
        }

        byte[] run2;
        using (var ms2 = new MemoryStream(original))
        using (var s2 = crypto.CreateDeterministicEncryptingReadStream(ms2, masterKey, original.Length, hdr1.FileSalt, out _))
        {
            using var cap = new MemoryStream();
            await s2.CopyToAsync(cap);
            run2 = cap.ToArray();
        }

        Assert.Equal(run1, run2);

        // Aligned chunk seek + unaligned mid-chunk seek
        long alignedOffset = crypto.HeaderSize + (12 + 16 * 1024 + 16);
        long unalignedOffset = alignedOffset + 1234;

        using (var msSeek = new MemoryStream(original))
        using (var sSeek = crypto.CreateDeterministicEncryptingReadStream(msSeek, masterKey, original.Length, hdr1.FileSalt, out _))
        {
            Assert.True(sSeek.CanSeek);
            sSeek.Seek(alignedOffset, SeekOrigin.Begin);
            using var tailCap = new MemoryStream();
            await sSeek.CopyToAsync(tailCap);
            Assert.Equal(run1.AsSpan((int)alignedOffset).ToArray(), tailCap.ToArray());

            sSeek.Seek(unalignedOffset, SeekOrigin.Begin);
            using var unalignedCap = new MemoryStream();
            await sSeek.CopyToAsync(unalignedCap);
            Assert.Equal(run1.AsSpan((int)unalignedOffset).ToArray(), unalignedCap.ToArray());
        }

        var parsed = crypto.ParseHeader(run1.AsSpan(0, crypto.HeaderSize));
        var plan = crypto.MapPlaintextRangeToEncryptedRange(0, original.Length, parsed.PlaintextLength);
        byte[] decrypted = crypto.DecryptMappedRange(run1.AsSpan((int)plan.EncryptedOffset, plan.EncryptedLength), parsed, plan, 0, original.Length, masterKey);
        Assert.Equal(original, decrypted);
    }

    [Fact]
    public async Task KeyManager_ConcurrentSaveAndUnlock_IsAtomicAndCorruptionFree()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"sora-km-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string keystorePath = Path.Combine(tempDir, "keystore.json");
            var km = new KeyManager(keystorePath);
            byte[] masterKey = RandomNumberGenerator.GetBytes(32);
            km.SaveMasterKey(masterKey, "initial-pass", rememberWithDpapi: false);

            var tasks = Enumerable.Range(0, 6).Select(i => Task.Run(() =>
            {
                var reader = new KeyManager(keystorePath);
                byte[] unlocked = reader.UnlockWithPassphrase("initial-pass");
                Assert.Equal(masterKey, unlocked);
                if (i % 2 == 0)
                    reader.SaveMasterKey(masterKey, "initial-pass", rememberWithDpapi: false);
            })).ToArray();

            await Task.WhenAll(tasks);

            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
            Assert.Equal(masterKey, km.UnlockWithPassphrase("initial-pass"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
