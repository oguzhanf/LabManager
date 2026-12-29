namespace LabManager.Core.Networking;

/// <summary>Finds room for new networks between those that are in use.</summary>
public static class Ipv4Space
{
    /// <summary>The private ranges of RFC 1918: 10.0.0.0/8, 172.16.0.0/12 and 192.168.0.0/16.</summary>
    public static IReadOnlyList<Ipv4Prefix> Private { get; } =
        [Ipv4Prefix.Parse("10.0.0.0/8"), Ipv4Prefix.Parse("172.16.0.0/12"), Ipv4Prefix.Parse("192.168.0.0/16")];

    /// <summary>
    /// The lowest network of this length that overlaps nothing in use, or null when there is no room. The ranges
    /// are searched in the order given, so put the preferred one first.
    /// </summary>
    public static Ipv4Prefix? FindFree(int length, IEnumerable<Ipv4Prefix> within, IEnumerable<Ipv4Prefix> inUse)
    {
        var used = inUse.ToList();

        foreach (var range in within)
            if (FindFree(length, range, used) is { } free) return free;

        return null;
    }

    /// <inheritdoc cref="FindFree(int, IEnumerable{Ipv4Prefix}, IEnumerable{Ipv4Prefix})"/>
    public static Ipv4Prefix? FindFree(int length, Ipv4Prefix within, IEnumerable<Ipv4Prefix> inUse)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, 32);

        // Also when the range is smaller than what is asked for.
        if (length < within.Length) return null;

        // Jumps over what is in use instead of trying every candidate: 10.0.0.0/8 has 65,536 networks of /24.
        var size = 1L << (32 - length);
        long next = within.Network.Value;

        foreach (var used in inUse.Where(within.Overlaps).Order())
        {
            if (used.Network.Value >= next + size) break;

            // Ranges in use can be nested, so this one may end before the candidate already does.
            next = Math.Max(next, AlignUp(used.Last.Value + 1L, size));
        }

        return next + size - 1 <= within.Last.Value
            ? Ipv4Prefix.Containing(new Ipv4Address((uint)next), length)
            : null;
    }

    /// <summary>What is left of a range, in order and as the fewest networks that describe it.</summary>
    public static IEnumerable<Ipv4Prefix> FreeBlocks(Ipv4Prefix within, IEnumerable<Ipv4Prefix> inUse)
    {
        var used = inUse.Where(within.Overlaps).ToList();

        if (used.Count == 0) return [within];
        if (used.Any(u => u.Contains(within))) return [];

        return within.Split(within.Length + 1).SelectMany(half => FreeBlocks(half, used));
    }

    private static long AlignUp(long value, long size) => (value + size - 1) / size * size;
}
