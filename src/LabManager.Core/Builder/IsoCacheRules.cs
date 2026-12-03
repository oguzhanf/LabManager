namespace LabManager.Core.Builder;

/// <summary>What the ISO catalogue cache remembers about an ISO file when it was scanned.</summary>
public sealed record IsoStamp(string Path, long SizeBytes, DateTime LastWriteUtc);

/// <summary>
/// Decides which cached ISO scans are still trustworthy. Scanning mounts the image, so
/// the cache is only discarded for an ISO whose size or timestamp changed, or that is gone.
/// </summary>
public static class IsoCacheRules
{
    /// <summary>
    /// Splits cached ISOs into those still valid and those that are stale. <paramref name="stat"/>
    /// returns the current stamp of a file, or null when it no longer exists.
    /// </summary>
    public static (IReadOnlyList<string> Valid, IReadOnlyList<string> Stale) Partition(
        IEnumerable<IsoStamp?> cached, Func<string, IsoStamp?> stat)
    {
        var valid = new List<string>();
        var stale = new List<string>();

        foreach (var entry in cached.Distinct())
        {
            if (entry is null) continue;

            var now = stat(entry.Path);
            var fresh = now is not null
                && entry.SizeBytes > 0
                && now.SizeBytes == entry.SizeBytes
                && Math.Abs((now.LastWriteUtc - entry.LastWriteUtc).TotalSeconds) < 2;

            (fresh ? valid : stale).Add(entry.Path);
        }

        return (valid, stale);
    }

    /// <summary>True when a rescan is needed: something is stale, or an ISO on disk is not in the cache.</summary>
    public static bool NeedsRefresh(IEnumerable<string> validCached, IEnumerable<string> staleCached, IEnumerable<string> isosOnDisk)
    {
        if (staleCached.Any()) return true;

        var known = new HashSet<string>(validCached, StringComparer.OrdinalIgnoreCase);
        return isosOnDisk.Any(p => !known.Contains(p));
    }
}
