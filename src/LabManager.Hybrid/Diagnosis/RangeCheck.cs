using LabManager.Core.Networking;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Diagnosis;

/// <summary>Two ranges that share addresses, so traffic for some of them goes the wrong way.</summary>
/// <param name="Where">What the lab's range belongs to: "the lab network 'lab1'".</param>
/// <param name="OtherWhere">"the virtual network 'vnet-hub'".</param>
public sealed record RangeOverlap(Ipv4Prefix Range, string Where, Ipv4Prefix Other, string OtherWhere)
{
    public override string ToString() => $"{Range} ({Where}) overlaps {Other} ({OtherWhere}). One of the two needs another range.";
}

/// <summary>Finds address ranges that get in each other's way.</summary>
public static class RangeCheck
{
    /// <param name="azure">The ranges of the virtual network, with one that a plan adds.</param>
    public static IReadOnlyList<RangeOverlap> FindOverlaps(
        LinkDefinition link, LinkFacts facts, NetworkFacts network, IReadOnlyList<Ipv4Prefix> azure)
    {
        var overlaps = new List<RangeOverlap>();
        var labs = link.HyperV.Networks;

        string LabName(Ipv4Prefix range) => facts.LabNetworks.FirstOrDefault(n => n.Range == range && (link.Labs.Count == 0 || link.Labs.Contains(n.Lab, StringComparer.OrdinalIgnoreCase)))
            is { } lab ? $"the lab network '{lab.Name}'" : "the Hyper-V end";

        void Compare(Ipv4Prefix range, string where, IEnumerable<Ipv4Prefix> others, string otherWhere) =>
            overlaps.AddRange(others.Where(range.Overlaps).Select(o => new RangeOverlap(range, where, o, otherWhere)));

        string PeerName(PeeringFacts peering) => $"the network '{ResourceIds.NameOf(peering.RemoteNetworkId)}', which is peered with '{network.Name}'";

        for (var i = 0; i < labs.Count; i++)
        {
            var name = LabName(labs[i]);
            Compare(labs[i], name, azure, $"the virtual network '{network.Name}'");
            foreach (var peering in network.Peerings)
                Compare(labs[i], name, peering.RemoteAddressSpace, PeerName(peering));
            foreach (var other in facts.OtherLinks)
                Compare(labs[i], name, other.Networks, $"the link '{other.Name}' of the same gateway");
            foreach (var lab in labs.Skip(i + 1))
                Compare(labs[i], name, [lab], LabName(lab));
        }

        // A network the gateway machine is in itself always wins against a route into the tunnel.
        foreach (var adapter in facts.Machine.Value?.Adapters ?? [])
            foreach (var own in adapter.Addresses.Where(a => !labs.Contains(a.Network)))
            {
                Compare(own.Network, $"'{adapter.Name}' of the gateway machine", azure, $"the virtual network '{network.Name}'");
                foreach (var peering in network.SharesGatewayWith)
                    Compare(own.Network, $"'{adapter.Name}' of the gateway machine", peering.RemoteAddressSpace, PeerName(peering));
            }

        return overlaps;
    }

    /// <summary>
    /// Networks of this host that a range in Azure covers. The host keeps working, but machines of the lab then reach
    /// Azure at these addresses.
    /// </summary>
    public static IEnumerable<(string Adapter, Ipv4Prefix Own, Ipv4Prefix Azure)> FindHostOverlaps(HostNetwork host, IReadOnlyList<Ipv4Prefix> azure) =>
        from adapter in host.Interfaces
        from own in adapter.Addresses
        where own.Origin != AddressOrigin.LinkLocal
        from range in azure
        where range.Overlaps(own.Address.Network)
        select (adapter.Name, own.Address.Network, range);

    /// <summary>
    /// The public ranges that the link does not use yet. Only a plan for what the user has chosen puts one to use, and its
    /// review says so. A repair does not, because somebody else can have added the range.
    /// </summary>
    /// <param name="routes">Those of the VPN interface, as far as they are known.</param>
    /// <param name="owned">What the link has made. It tells while the interface is gone or the VPN service does not run.</param>
    public static IReadOnlyList<PublicRange> FindUnusedPublic(NetworkFacts network, IReadOnlyList<Ipv4Prefix> routes, IReadOnlyList<OwnedItem> owned) =>
        [.. network.PublicRanges.Where(p => !routes.Any(r => r.Contains(p.Range)) && !owned.Any(o => HostParts.IsRouteTo(o, p.Range)))];

    /// <summary>Every range that is in use at either end, so a new one does not meet any of them.</summary>
    public static IReadOnlyList<Ipv4Prefix> FindUsedRanges(LinkDefinition link, LinkFacts facts, NetworkFacts network)
    {
        var host = facts.Host.Value?.Network;

        return
        [
            .. network.AddressSpace,
            .. network.Subnets.SelectMany(s => s.Prefixes),
            .. network.Peerings.SelectMany(p => p.RemoteAddressSpace),
            .. link.HyperV.Networks,
            .. facts.LabNetworks.Select(n => n.Range),
            .. facts.OtherLinks.SelectMany(o => o.Networks),
            .. facts.Machine.Value?.Addresses.Select(a => a.Network) ?? [],
            .. host?.Interfaces.SelectMany(i => i.Addresses).Select(a => a.Address.Network) ?? [],
            .. host?.Routes.Where(r => !r.IsDefault).Select(r => r.Destination) ?? [],
            .. host?.SystemNetworks.SelectMany(n => n.Ranges) ?? [],
        ];
    }
}

/// <summary>Tells whether a lab machine sends its traffic for Azure to the gateway machine.</summary>
public static class RouteCheck
{
    /// <summary>The ranges in Azure for which it does not, or only until it restarts.</summary>
    /// <param name="without">Routes that a plan takes away, so nothing can rest on them.</param>
    public static IReadOnlyList<Ipv4Prefix> FindMissing(
        LabMachineFacts machine, IReadOnlyList<Ipv4Prefix> ranges, Ipv4Address gateway, IReadOnlyCollection<(Ipv4Prefix Range, Ipv4Address NextHop)>? without = null) =>
        ranges.Where(range => FindRoute(machine, range, without) is not { SurvivesRestart: true } route || route.NextHop != gateway).ToList();

    /// <summary>
    /// The route that carries a whole range: the most specific one that covers all of it. One for only a part of the range
    /// does not count, because the rest goes elsewhere. Null when nothing covers it.
    /// </summary>
    public static MachineRouteFacts? FindRoute(
        LabMachineFacts machine, Ipv4Prefix range, IReadOnlyCollection<(Ipv4Prefix Range, Ipv4Address NextHop)>? without = null) =>
        machine.Routes
            .Where(r => r.Destination.Contains(range) && without?.Any(w => w.Range == r.Destination && w.NextHop == r.NextHop) != true)
            .OrderByDescending(r => r.Destination.Length).ThenBy(r => r.Metric).FirstOrDefault()
        ?? (machine.DefaultGateway is { } router ? new MachineRouteFacts(Everything, router) : null);

    private static readonly Ipv4Prefix Everything = Ipv4Prefix.Parse("0.0.0.0/0");
}
