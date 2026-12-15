namespace SoraDrive.Cache;

/// <summary>
/// Cache priority used for eviction scoring. <see cref="Pinned"/> entries are never evicted.
/// </summary>
public enum CacheEntryPriority
{
    Low,
    Normal,
    High,
    Pinned
}

/// <summary>
/// Per-entry metadata tracked by the hybrid cache. Used for adaptive LRU/LFU scoring,
/// pinning, dirty tracking, and reference-counted leases.
/// </summary>
public sealed class CacheEntryMetadata
{
    public string Key { get; init; } = string.Empty;
    public string ContentHash { get; init; } = string.Empty;   // SHA-256 of plaintext block content (lowercase hex)
    public long SizeBytes { get; init; }                       // plaintext size in bytes
    public long AccessCount { get; set; }                      // LFU frequency
    public DateTime LastAccessUtc { get; set; } = DateTime.UtcNow; // LRU recency
    public DateTime FirstInsertedUtc { get; init; } = DateTime.UtcNow;
    public CacheEntryPriority Priority { get; set; } = CacheEntryPriority.Normal;
    public bool IsPinned { get; set; }
    public bool IsDirty { get; set; }
    public int ActiveLeaseCount { get; set; }                  // reference-counted active leases
    public bool IsCompressed { get; set; }
    public long CompressedSizeBytes { get; set; }
    public DateTime LastEvictionScoreUtc { get; set; } = DateTime.UtcNow;
    public double DecayedFrequency { get; set; }               // aged frequency for scoring

    // --- Encryption-at-rest fields (Story 7) ---
    public bool IsEncrypted { get; set; }                      // true when stored AES-256-GCM encrypted
    public string? NonceBase64 { get; set; }                   // GCM nonce (12 bytes) base64
    public string? TagBase64 { get; set; }                     // GCM authentication tag (16 bytes) base64
    public string? PlaintextHashBase64 { get; set; }           // SHA-256 of plaintext, base64 (for integrity verification without leaking plaintext)
}
