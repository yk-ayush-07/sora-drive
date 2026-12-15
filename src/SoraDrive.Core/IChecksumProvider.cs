namespace SoraDrive.Core.Interfaces;

/// <summary>
/// Abstraction for content checksums. Implementations should avoid extra heap
/// allocations where possible (e.g. incremental hashing over spans).
/// </summary>
public interface IChecksumProvider
{
    /// <summary>Compute a lowercase hex hash of the full span.</summary>
    string ComputeHashHex(ReadOnlySpan<byte> data);

    /// <summary>Compute a lowercase hex hash of the full byte array.</summary>
    string ComputeHashHex(byte[] data);

    /// <summary>Begin an incremental hash session.</summary>
    IChecksumSession BeginSession();
}

/// <summary>
/// A single incremental checksum session. Call Append with successive spans,
/// then GetHashAndReset to obtain the final lowercase hex hash.
/// </summary>
public interface IChecksumSession : IDisposable
{
    void Append(ReadOnlySpan<byte> data);
    string GetHashAndReset();
}
