namespace LabManager.Core.Networking;

/// <summary>What answers this host from its own network.</summary>
/// <param name="Gateway">The router of its default route answers a ping. Some never do.</param>
/// <param name="Dns">One of its DNS servers answers a query.</param>
public sealed record ConnectionTest(bool Gateway, bool Dns)
{
    /// <summary>False when nothing answers. Then a later test cannot show that the connection was lost.</summary>
    public bool Works => Gateway || Dns;

    /// <summary>True when everything that answered then answers now.</summary>
    public bool IsAsGoodAs(ConnectionTest earlier) => (Gateway || !earlier.Gateway) && (Dns || !earlier.Dns);
}

/// <summary>A computer that this host has a connection with right now.</summary>
public sealed record HostPeer
{
    public required Ipv4Address Address { get; init; }

    /// <summary>The port of the service this host uses there, or null when the other computer made the connection.</summary>
    public int? ServicePort { get; init; }

    /// <summary>It uses this host through Remote Desktop.</summary>
    public bool IsRemoteDesktop { get; init; }

    /// <summary>This host uses a service there, so a test can ask for the same service.</summary>
    public bool IsServer => ServicePort is not null;
}

/// <summary>Something that this host, or the person who uses it remotely, can lose through a change.</summary>
/// <param name="Text">One sentence for the review.</param>
/// <param name="IsNoticed">A test after the change notices the loss, so the change can be undone.</param>
public sealed record CutOffRisk(string Text, bool IsNoticed = true);

/// <summary>What the review said about the connection of this host. The executor keeps to it.</summary>
public enum CutOffNotice
{
    /// <summary>Nothing. A change that turns out to be risky after all then needs a new review.</summary>
    None,

    /// <summary>The change is undone when the connection does not come back. It is not made when that cannot be tested.</summary>
    WillBeUndone,

    /// <summary>
    /// The host can lose a connection, and the review could not promise to undo the change. It is still undone when
    /// a test works after all.
    /// </summary>
    WillNotBeUndone,
}

/// <summary>
/// Finds what new routes take away from this host. A route to a lab also takes the traffic to every other computer
/// in its range: a file server, a DNS server, or the computer someone uses this host from.
/// </summary>
/// <param name="now">The host before the change.</param>
/// <param name="then">Its routes after the change.</param>
internal sealed class RouteRisks(HostNetwork now, IReadOnlyList<HostRoute> then)
{
    private readonly HostNetwork _after = now with { Routes = then };

    /// <summary>
    /// Computers that this host is connected with and will reach in another way. A machine in a lab only counts when
    /// someone uses this host from there: other connections with labs are not those of the host to its own network.
    /// </summary>
    public IReadOnlyList<HostPeer> FindDiverted() => now.Peers.Where(p => IsDiverted(Ipv4Prefix.Containing(p.Address, 32), countLabs: p.IsRemoteDesktop)).ToList();

    /// <param name="item">What takes the traffic, as the start of a sentence.</param>
    /// <param name="ranges">The networks it is about.</param>
    public IEnumerable<CutOffRisk> Find(string item, IEnumerable<Ipv4Prefix> ranges)
    {
        if (List((now.FindConnection()?.DnsServers ?? []).Where(s => IsDiverted(Ipv4Prefix.Containing(s, 32)))) is { } servers)
            yield return new CutOffRisk($"{item} covers {servers}, which this host asks for names. Names can stop resolving.");

        var peers = FindDiverted();

        if (List(peers.Where(p => p.IsRemoteDesktop).Select(p => p.Address)) is { } users)
            yield return new CutOffRisk($"{item} covers {users}, from where this host is used through Remote Desktop. That session can end.");

        if (List(peers.Where(p => p.IsServer).Select(p => p.Address)) is { } others)
            yield return new CutOffRisk($"{item} covers {others}, which this host is connected with now. These connections can end.");

        // Most PCs do not answer a test, so nothing tells whether they still reach this host.
        if (List(peers.Where(p => p is { IsServer: false, IsRemoteDesktop: false }).Select(p => p.Address)) is { } clients)
            yield return new CutOffRisk($"{item} covers {clients}, from where this host is used now. These connections can end without being noticed, and then the change stays.", IsNoticed: false);

        if (now.HidesRemoteUser && ranges.Any(r => IsDiverted(r)))
            yield return new CutOffRisk(
                "You use this host through a remote session, and the address you connect from could not be determined. " +
                $"If {char.ToLowerInvariant(item[0])}{item[1..]} covers it, your session ends.");
    }

    private bool IsDiverted(Ipv4Prefix range, bool countLabs = false)
    {
        var before = now.FindRouteTo(range);
        if (!countLabs && before is not null && now.FindInterface(before.InterfaceId) is { } adapter && now.IsInternal(adapter)) return false;

        var after = _after.FindRouteTo(range);
        return (before?.InterfaceId, before?.NextHop) != (after?.InterfaceId, after?.NextHop);
    }

    private static string? List(IEnumerable<Ipv4Address> addresses)
    {
        var all = addresses.Distinct().ToList();
        return all.Count == 0 ? null : string.Join(", ", all.Take(3)) + (all.Count > 3 ? $" and {all.Count - 3} more" : "");
    }
}
