using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Konscious.Security.Cryptography;

namespace SoraDrive.Crypto;

public sealed record KeyStoreRecord
{
    public required string ArgonSaltBase64 { get; init; }
    public required string WrappedMasterKeyBase64 { get; init; }
    public string? DpapiSessionKeyBase64 { get; init; }
    public int ArgonMemoryKb { get; init; } = 65536;
    public int ArgonIterations { get; init; } = 3;
    public int ArgonParallelism { get; init; } = 4;
}

/// <summary>
/// Manages the 256-bit Master Key:
/// - Passphrase wrapping via Argon2id (64 MiB, 3 passes) + AES-256-GCM
/// - OS-level unlocked caching via Windows DPAPI (CurrentUser)
/// </summary>
public sealed class KeyManager
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly ConcurrentDictionary<string, object> FileLocks = new(StringComparer.OrdinalIgnoreCase);

    public string KeyStorePath { get; }

    public KeyManager(string? keyStorePath = null)
    {
        KeyStorePath = keyStorePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoraDrive",
            "keystore.json");
    }

    public bool HasMasterKey => File.Exists(KeyStorePath);

    /// <summary>
    /// Generates a new 256-bit master key, wraps it with Argon2id(passphrase),
    /// caches it with Windows DPAPI if requested, and returns the raw master key.
    /// </summary>
    public byte[] InitializeNewMasterKey(string passphrase, bool rememberWithDpapi = true)
    {
        if (string.IsNullOrWhiteSpace(passphrase))
            throw new ArgumentException("Passphrase cannot be empty.", nameof(passphrase));

        byte[] masterKey = RandomNumberGenerator.GetBytes(32);
        SaveMasterKey(masterKey, passphrase, rememberWithDpapi);
        return masterKey;
    }

    public void SaveMasterKey(byte[] masterKey, string passphrase, bool rememberWithDpapi = true)
    {
        if (masterKey.Length != 32)
            throw new ArgumentException("Master key must be 32 bytes.", nameof(masterKey));

        byte[] argonSalt = RandomNumberGenerator.GetBytes(16);
        const int memKb = 65536; // 64 MiB
        const int iterations = 3;
        const int parallelism = 4;

        byte[] kwk = DeriveArgon2idKey(passphrase, argonSalt, memKb, iterations, parallelism);
        byte[] wrapped = WrapWithAesGcm(masterKey, kwk);
        CryptographicOperations.ZeroMemory(kwk);

        string? dpapiProtected = null;
        if (rememberWithDpapi && OperatingSystem.IsWindows())
        {
            byte[] protectedBytes = ProtectedData.Protect(masterKey, null, DataProtectionScope.CurrentUser);
            dpapiProtected = Convert.ToBase64String(protectedBytes);
        }

        var record = new KeyStoreRecord
        {
            ArgonSaltBase64 = Convert.ToBase64String(argonSalt),
            WrappedMasterKeyBase64 = Convert.ToBase64String(wrapped),
            DpapiSessionKeyBase64 = dpapiProtected,
            ArgonMemoryKb = memKb,
            ArgonIterations = iterations,
            ArgonParallelism = parallelism
        };

        var dir = Path.GetDirectoryName(KeyStorePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string json = JsonSerializer.Serialize(record, JsonOptions);

        lock (GetPathLock())
        {
            string tmp = $"{KeyStorePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tmp, json, Encoding.UTF8);
                File.Move(tmp, KeyStorePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp))
                {
                    try { File.Delete(tmp); }
                    catch { }
                }
            }
        }
    }

    public byte[] UnlockWithPassphrase(string passphrase)
    {
        if (!File.Exists(KeyStorePath))
            throw new FileNotFoundException("Keystore does not exist.", KeyStorePath);

        var record = ReadRecord()
                     ?? throw new InvalidDataException("Corrupt keystore file.");

        byte[] salt = Convert.FromBase64String(record.ArgonSaltBase64);
        byte[] wrapped = Convert.FromBase64String(record.WrappedMasterKeyBase64);

        byte[] kwk = DeriveArgon2idKey(passphrase, salt, record.ArgonMemoryKb, record.ArgonIterations, record.ArgonParallelism);
        try
        {
            return UnwrapWithAesGcm(wrapped, kwk);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kwk);
        }
    }

    public byte[]? TryUnlockWithDpapi()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(KeyStorePath))
            return null;

        var record = ReadRecord();
        if (string.IsNullOrEmpty(record?.DpapiSessionKeyBase64))
            return null;

        byte[] protectedBytes = Convert.FromBase64String(record.DpapiSessionKeyBase64);
        return ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
    }

    private KeyStoreRecord? ReadRecord()
    {
        lock (GetPathLock())
        {
            if (!File.Exists(KeyStorePath))
                return null;

            using var fs = new FileStream(KeyStorePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<KeyStoreRecord>(fs);
        }
    }

    private object GetPathLock()
        => FileLocks.GetOrAdd(Path.GetFullPath(KeyStorePath), _ => new object());

    /// <summary>
    /// Re-wraps the existing 256-bit Master Key under a new passphrase without changing
    /// the master key itself (preserving decryption compatibility for all cloud files).
    /// </summary>
    public byte[] ChangePassphrase(string currentPassphrase, string newPassphrase, bool rememberWithDpapi = true)
    {
        if (string.IsNullOrWhiteSpace(newPassphrase))
            throw new ArgumentException("New passphrase cannot be empty.", nameof(newPassphrase));

        byte[] masterKey = UnlockWithPassphrase(currentPassphrase);
        SaveMasterKey(masterKey, newPassphrase, rememberWithDpapi);
        return masterKey;
    }

    /// <summary>
    /// Rotates the wrapping of the existing master key: re-wraps it under the same
    /// passphrase with a fresh Argon2id salt. The master key itself is preserved
    /// (no data loss), so all previously encrypted cloud files remain decryptable.
    /// </summary>
    public byte[] RotateWrapping(string passphrase, bool rememberWithDpapi = true)
    {
        if (string.IsNullOrWhiteSpace(passphrase))
            throw new ArgumentException("Passphrase cannot be empty.", nameof(passphrase));

        byte[] masterKey = UnlockWithPassphrase(passphrase);
        SaveMasterKey(masterKey, passphrase, rememberWithDpapi);
        return masterKey;
    }

    /// <summary>Async wrapper around <see cref="RotateWrapping"/>.</summary>
    public Task<byte[]> RotateWrappingAsync(string passphrase, bool rememberWithDpapi = true, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(RotateWrapping(passphrase, rememberWithDpapi));
    }

    private static byte[] DeriveArgon2idKey(string passphrase, byte[] salt, int memoryKb, int iterations, int parallelism)
    {
        using var argon2 = new Argon2id(Encoding.UTF8.GetBytes(passphrase))
        {
            Salt = salt,
            MemorySize = memoryKb,
            Iterations = iterations,
            DegreeOfParallelism = parallelism
        };
        return argon2.GetBytes(32);
    }

    private static byte[] WrapWithAesGcm(byte[] masterKey, byte[] kwk)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] cipher = new byte[masterKey.Length];
        byte[] tag = new byte[16];

        using var aes = new AesGcm(kwk, 16);
        aes.Encrypt(nonce, masterKey, cipher, tag);

        byte[] packed = new byte[12 + cipher.Length + 16];
        nonce.CopyTo(packed, 0);
        cipher.CopyTo(packed, 12);
        tag.CopyTo(packed, 12 + cipher.Length);
        return packed;
    }

    private static byte[] UnwrapWithAesGcm(byte[] packed, byte[] kwk)
    {
        if (packed.Length != 12 + 32 + 16)
            throw new InvalidDataException("Invalid wrapped master key length.");

        byte[] masterKey = new byte[32];
        using var aes = new AesGcm(kwk, 16);
        aes.Decrypt(packed.AsSpan(0, 12), packed.AsSpan(12, 32), packed.AsSpan(44, 16), masterKey);
        return masterKey;
    }
}
