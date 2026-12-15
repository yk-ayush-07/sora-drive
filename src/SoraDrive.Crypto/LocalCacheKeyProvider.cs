using System.Security.Cryptography;

namespace SoraDrive.Crypto;

/// <summary>
/// Local DPAPI-sealed cache key provider (Windows only).
///
/// Generates a random 32-byte AES-256 cache key and seals it at rest with
/// <see cref="ProtectedData.Protect"/> (<see cref="DataProtectionScope.CurrentUser"/>).
/// On non-Windows platforms, or when DPAPI is unavailable, all operations fall back
/// cleanly (returning <c>null</c>) so callers can decide whether to use an explicit
/// key or disable encryption-at-rest.
/// </summary>
public sealed class LocalCacheKeyProvider
{
    private static readonly string SealedFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SoraDrive",
        "cache-key.sealed");

    private static readonly object FileLock = new();

    /// <summary>True when DPAPI protection is available (Windows).</summary>
    public bool IsAvailable => OperatingSystem.IsWindows();

    /// <summary>
    /// Gets the sealed cache key, generating and sealing a new one if none exists.
    /// Returns null when DPAPI is unavailable (non-Windows).
    /// </summary>
    public byte[]? GetOrCreateCacheKey()
    {
        if (!IsAvailable) return null;

        lock (FileLock)
        {
            byte[]? sealedBytes = TryLoadSealed();
            if (sealedBytes is not null)
            {
                try
                {
                    return ProtectedData.Unprotect(sealedBytes, null, DataProtectionScope.CurrentUser);
                }
                catch (CryptographicException)
                {
                    // Sealed key can no longer be unprotected (e.g. profile changed);
                    // generate a fresh one.
                }
            }

            byte[] key = RandomNumberGenerator.GetBytes(32);
            byte[] protectedBytes = ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser);
            SaveSealed(protectedBytes);
            CryptographicOperations.ZeroMemory(protectedBytes);
            return key;
        }
    }

    /// <summary>Loads an already-sealed cache key. Returns null if none exists or DPAPI unavailable.</summary>
    public byte[]? LoadCacheKey()
    {
        if (!IsAvailable) return null;

        lock (FileLock)
        {
            byte[]? sealedBytes = TryLoadSealed();
            if (sealedBytes is null) return null;
            try
            {
                return ProtectedData.Unprotect(sealedBytes, null, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException)
            {
                return null;
            }
        }
    }

    private static byte[]? TryLoadSealed()
    {
        try
        {
            if (!File.Exists(SealedFilePath)) return null;
            return File.ReadAllBytes(SealedFilePath);
        }
        catch { return null; }
    }

    private static void SaveSealed(byte[] protectedBytes)
    {
        string? dir = Path.GetDirectoryName(SealedFilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{SealedFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tmp, protectedBytes);
            File.Move(tmp, SealedFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { }
            }
        }
    }
}
