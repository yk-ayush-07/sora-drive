using SoraDrive.Core.Models;

namespace SoraDrive.Core;

/// <summary>
/// Selects the optimal chunk tier (64 KiB / 512 KiB / 4 MiB) for a file based on its
/// size, the detected <see cref="WorkloadType"/>, and the configured <see cref="WorkloadProfile"/>.
/// </summary>
public sealed class AdaptiveChunkEngine
{
    private readonly AdaptiveChunkPolicy _policy;

    public AdaptiveChunkEngine(AdaptiveChunkPolicy? policy = null)
    {
        _policy = policy ?? new AdaptiveChunkPolicy();
    }

    /// <summary>Configured small chunk tier (default 64 KiB).</summary>
    public long TierSmallBytes => _policy.TierSmallBytes;

    /// <summary>Configured medium chunk tier (default 512 KiB).</summary>
    public long TierMediumBytes => _policy.TierMediumBytes;

    /// <summary>Configured large chunk tier (default 4 MiB).</summary>
    public long TierLargeBytes => _policy.TierLargeBytes;

    /// <summary>
    /// Selects the optimal chunk size for a file.
    /// </summary>
    /// <param name="fileSize">Plaintext size of the file in bytes.</param>
    /// <param name="workloadType">Detected workload type.</param>
    /// <param name="profile">Configured workload profile.</param>
    /// <returns>Chunk size in bytes to use for this file.</returns>
    public long SelectTierSize(long fileSize, WorkloadType workloadType, WorkloadProfile profile)
    {
        if (fileSize < 0) throw new ArgumentOutOfRangeException(nameof(fileSize));
        if (fileSize == 0) return TierSmallBytes;

        // Empty / tiny files always use the small tier.
        if (fileSize <= TierSmallBytes) return TierSmallBytes;

        switch (workloadType)
        {
            case WorkloadType.RandomAccess:
            case WorkloadType.SoftwareDevelopment:
                // Metadata-heavy / random access workloads benefit from small chunks.
                return TierSmallBytes;

            case WorkloadType.Sequential:
            case WorkloadType.LargeTransfer:
            case WorkloadType.VideoEditing:
                // Large sequential streaming workloads benefit from large chunks.
                return TierLargeBytes;

            case WorkloadType.Gaming:
                // Gaming: large assets (textures, paks) -> large tier; smaller assets -> medium.
                return fileSize > TierMediumBytes ? TierLargeBytes : TierMediumBytes;

            case WorkloadType.DataProcessing:
                return fileSize > TierLargeBytes ? TierLargeBytes : TierMediumBytes;

            case WorkloadType.General:
            default:
                // General / Balanced: size-based tiering, nudged by profile.
                return SelectBySizeAndProfile(fileSize, profile);
        }
    }

    private long SelectBySizeAndProfile(long fileSize, WorkloadProfile profile)
    {
        long small = TierSmallBytes;
        long medium = TierMediumBytes;
        long large = TierLargeBytes;

        // Profile nudges the size boundaries.
        if (profile == WorkloadProfile.Gaming || profile == WorkloadProfile.Creator)
        {
            // Prefer larger chunks for media/gaming workloads.
            if (fileSize > medium) return large;
            if (fileSize > small) return medium;
            return small;
        }
        if (profile == WorkloadProfile.Developer || profile == WorkloadProfile.Offline)
        {
            // Prefer smaller chunks for dev/offline (lots of small files, random access).
            if (fileSize > large * 2) return large;
            if (fileSize > medium * 2) return medium;
            return small;
        }

        // Balanced / Performance: <= small -> small, <= large -> medium, > large -> large.
        if (fileSize > large) return large;
        if (fileSize > small) return medium;
        return small;
    }

    /// <summary>
    /// Plans chunk boundaries for a plaintext of the given length using the selected tier size.
    /// </summary>
    /// <returns>(chunkCount, offsets, lengths) where offsets[i] and lengths[i] describe chunk i.</returns>
    public (int ChunkCount, long[] Offsets, long[] Lengths) PlanChunks(long plaintextLength, long tierSizeBytes)
    {
        if (plaintextLength < 0) throw new ArgumentOutOfRangeException(nameof(plaintextLength));
        if (tierSizeBytes <= 0) throw new ArgumentOutOfRangeException(nameof(tierSizeBytes));
        if (plaintextLength == 0) return (0, [], []);

        int chunkCount = (int)Math.Min(int.MaxValue, (plaintextLength + tierSizeBytes - 1) / tierSizeBytes);
        long[] offsets = new long[chunkCount];
        long[] lengths = new long[chunkCount];

        long remaining = plaintextLength;
        long offset = 0;
        for (int i = 0; i < chunkCount; i++)
        {
            long len = Math.Min(tierSizeBytes, remaining);
            offsets[i] = offset;
            lengths[i] = len;
            offset += len;
            remaining -= len;
        }

        return (chunkCount, offsets, lengths);
    }
}
