using System.Collections.Concurrent;

namespace SoraDrive.SyncEngine;

/// <summary>
/// Per-file sequential / strided access pattern tracker.
///
/// Records recent read offsets for each file and detects:
///   - Sequential access: 2+ consecutive or adjacent chunk accesses (offset increases
///     monotonically, each new access starts where the previous one ended or shortly after).
///   - Strided access: regular fixed-size jumps between accesses.
///
/// On detection, the read-ahead lookahead window scales dynamically
/// (1 -> 2 -> 4 -> 8 chunks) capped by the workload profile and memory budget.
/// When the access pattern shifts randomly or the file is closed/invalidated,
/// the tracker resets so stale prefetches can be cancelled.
/// </summary>
public sealed class SequentialAccessDetector
{
    private const int MaxHistory = 8;
    private const int InitialLookaheadChunks = 1;
    private const int MaxLookaheadChunks = 8;

    // Per-file access history: ordered list of (offset, length) pairs, most recent last.
    private readonly ConcurrentDictionary<string, AccessHistory> _histories = new();

    /// <summary>Record a read access for <paramref name="fileKey"/> at <paramref name="offset"/>.</summary>
    public void RecordAccess(string fileKey, long offset, int length)
    {
        if (string.IsNullOrEmpty(fileKey)) return;
        var history = _histories.GetOrAdd(fileKey, _ => new AccessHistory());
        lock (history)
        {
            history.Entries.Add((offset, length));
            if (history.Entries.Count > MaxHistory)
                history.Entries.RemoveAt(0);
        }
    }

    /// <summary>
    /// Determines whether the access pattern at <paramref name="currentOffset"/> is sequential
    /// or strided relative to recent history, and returns the suggested lookahead window in chunks.
    /// </summary>
    /// <param name="fileKey">Per-file key (e.g. "accountId:fileId").</param>
    /// <param name="currentOffset">The offset just read.</param>
    /// <param name="currentLength">Length of the read just performed.</param>
    /// <param name="suggestedLookaheadChunks">Output: suggested number of chunks to prefetch ahead.</param>
    /// <returns><c>true</c> if the pattern is sequential/strided and prefetching is warranted.</returns>
    public bool TryGetLookahead(string fileKey, long currentOffset, int currentLength,
        out int suggestedLookaheadChunks)
    {
        suggestedLookaheadChunks = InitialLookaheadChunks;

        if (!_histories.TryGetValue(fileKey, out var history)) return false;
        lock (history)
        {
            if (history.Entries.Count < 2) return false;

            var entries = history.Entries;
            // Check for sequential / strided pattern across the last 3 accesses.
            bool sequential = IsSequentialOrStrided(entries);
            if (!sequential)
            {
                history.LookaheadChunks = InitialLookaheadChunks;
                return false;
            }

            // Scale the lookahead window: 1 -> 2 -> 4 -> 8, capped.
            int next = history.LookaheadChunks * 2;
            history.LookaheadChunks = Math.Clamp(next, InitialLookaheadChunks, MaxLookaheadChunks);
            suggestedLookaheadChunks = history.LookaheadChunks;
            return true;
        }
    }

    /// <summary>Reset the tracker for a file (pattern shifted, file closed, or invalidated).</summary>
    public void Reset(string fileKey)
    {
        if (string.IsNullOrEmpty(fileKey)) return;
        _histories.TryRemove(fileKey, out _);
    }

    /// <summary>Reset all trackers (e.g. during shutdown).</summary>
    public void ResetAll()
    {
        _histories.Clear();
    }

    /// <summary>Current lookahead window for a file, or <see cref="InitialLookaheadChunks"/> if none.</summary>
    public int GetLookahead(string fileKey)
    {
        if (string.IsNullOrEmpty(fileKey) || !_histories.TryGetValue(fileKey, out var history)) return InitialLookaheadChunks;
        lock (history) return history.LookaheadChunks;
    }

    private static bool IsSequentialOrStrided(List<(long Offset, int Length)> entries)
    {
        if (entries.Count < 2) return false;

        // Only the most recent transitions matter: after a random jump, older
        // non-sequential deltas should not prevent re-establishing a sequential pattern.
        int start = Math.Max(0, entries.Count - 3); // last 3 entries = up to 2 deltas

        bool contiguous = true;
        bool strided = true;
        long? stride = null;
        int deltaCount = 0;

        for (int i = start + 1; i < entries.Count; i++)
        {
            long delta = entries[i].Offset - entries[i - 1].Offset;
            long prevLength = entries[i - 1].Length;
            // Contiguous: each access starts exactly where the previous one ended.
            if (delta != prevLength)
                contiguous = false;

            if (stride is null) stride = delta;
            else if (delta != stride.Value)
                strided = false;
            deltaCount++;
        }

        // Need at least 2 deltas to establish a stride pattern.
        strided = strided && deltaCount > 1;

        return contiguous || strided;
    }

    private sealed class AccessHistory
    {
        public List<(long Offset, int Length)> Entries { get; } = [];
        public int LookaheadChunks { get; set; } = InitialLookaheadChunks;
    }
}
