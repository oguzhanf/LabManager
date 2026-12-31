using LabManager.Core.Models;
using LabManager.Core.Networking;

namespace LabManager.Core.Builder;

/// <summary>What a lab has to know about a switch of this host that its machines join.</summary>
public sealed record SwitchFacts(string Name)
{
    /// <summary>The network that this host has there. Null when a lab cannot simply take addresses of it.</summary>
    public Ipv4Prefix? Range { get; init; }

    /// <summary>The address of this host, when it has NAT for this network. It is the way of the machines to all others.</summary>
    public Ipv4Address? Gateway { get; init; }

    /// <summary>True when somebody else gives machines their addresses there: a router outside, or Windows on its Default Switch.</summary>
    public bool GivesAddresses { get; init; }

    /// <summary>Addresses that a new machine must not get, because something has them or a lab has planned them.</summary>
    public IReadOnlyCollection<Ipv4Address> InUse { get; init; } = [];

    public static IReadOnlyList<SwitchFacts> From(NetworkOverview host) =>
        [.. host.Network.Switches.DistinctBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Select(s => From(host, s))];

    private static SwitchFacts From(NetworkOverview host, HostSwitch hostSwitch)
    {
        // An external switch is in a network of others. Windows changes the ranges of its own switches after a restart.
        var system = host.Network.SystemNetworks.FirstOrDefault(n => n.Id.Equals(hostSwitch.Id, StringComparison.OrdinalIgnoreCase))
            ?? SystemNetwork.FromWellKnownSwitch(hostSwitch.Id, hostSwitch.Name);
        var own = host.Network.AdaptersOn(hostSwitch).SelectMany(i => i.Addresses).Where(a => a.Origin != AddressOrigin.LinkLocal).Select(a => a.Address).ToList();
        if (hostSwitch.Type != SwitchType.Internal || system is not null || own.Count == 0)
            return new SwitchFacts(hostSwitch.Name) { GivesAddresses = hostSwitch.Type == SwitchType.External || system?.Feature == SystemFeature.DefaultSwitch };

        var nat = host.FindNat(hostSwitch)?.Range;
        var gateways = own.Where(a => nat?.Contains(a.Address) == true).ToList();
        var range = (gateways.Count > 0 ? gateways[0] : own[0]).Network;

        var planned = host.LabNetworksOn(hostSwitch.Name).SelectMany(n => n.Lab.Machines).SelectMany(m => m.Definition?.NetworkAdapters ?? []).Select(a => a.Ipv4Address);
        var reported = host.MachinesOn(hostSwitch).SelectMany(m => m.Host?.GuestIpAddresses ?? []);
        var given = host.Network.DhcpScopes.Where(s => s.Network == range).SelectMany(s => AddressesOf(s));

        return new SwitchFacts(hostSwitch.Name)
        {
            Range = range,
            Gateway = gateways.Count > 0 ? gateways[0].Address : null,
            InUse = [.. own.Select(a => a.Address)
                .Concat(planned.Concat(reported).Select(t => Ipv4Address.TryParse(t, out var address) ? address : (Ipv4Address?)null).OfType<Ipv4Address>())
                .Concat(given).Where(range.Contains).Distinct().Order()],
        };
    }

    private static IEnumerable<Ipv4Address> AddressesOf(DhcpScope scope)
    {
        for (var value = scope.First.Value; value <= scope.Last.Value; value++) yield return new Ipv4Address(value);
    }

    /// <summary>Two readings that say the same are equal, so that nothing is shown again for them.</summary>
    public bool Equals(SwitchFacts? other) => other is not null && (Name, Range, Gateway, GivesAddresses) == (other.Name, other.Range, other.Gateway, other.GivesAddresses) && InUse.SequenceEqual(other.InUse);

    public override int GetHashCode() => HashCode.Combine(Name, Range, Gateway, InUse.Count);
}
