using LabManager.Core.Networking;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Plans;

/// <summary>The way to the internet that a link has set up for its gateway machine, as items of its record.</summary>
internal static class WayOutParts
{
    private const string NatId = "nat";
    private const string AddressId = "address";
    private const string RouterId = "default-gateway";

    /// <param name="network">The network of the lab that has NAT because of the link.</param>
    public static OwnedItem Nat(Ipv4Prefix network) => new(OwnedKind.WayOut, NatId, Value: network.ToString());

    public static OwnedItem HostAddress(Ipv4HostAddress address) => new(OwnedKind.WayOut, AddressId, Value: address.ToString());

    public static OwnedItem DefaultGateway(MachineRef machine, Ipv4Address router) => new(OwnedKind.WayOut, RouterId, machine, router.ToString());

    public static string TitleOf(OwnedItem item) => item.Id switch
    {
        NatId => $"NAT for {item.Value}",
        AddressId => $"Address {item.Value}",
        _ => $"Default gateway {item.Value}",
    };

    /// <summary>True when it is in the gateway machine of this link, or for a network in which that machine is.</summary>
    /// <param name="seen">That machine as it is, or null when it is not known. It is in every network of the link.</param>
    public static bool IsNeededBy(OwnedItem item, LinkDefinition link, GatewayMachineFacts? seen)
    {
        if (link.HyperV.Gateway is not { } gateway) return false;
        if (item.Machine is { } machine) return machine.Id == gateway.Id;
        return NetworkOf(item) is { } network && (link.HyperV.Networks.Contains(network) || seen?.AddressIn(network) is not null);
    }

    /// <summary>
    /// What to delete on this host for a part that is there, as the Networks page calls it. Null when it is gone. What could
    /// not be read counts as there.
    /// </summary>
    public static string? FindOnHost(OwnedItem item, HostNetwork? host)
    {
        if (NetworkOf(item) is not { } network) return null;

        if (item.Id == AddressId)
        {
            var isGone = host?.Knows(HostNetworkParts.Adapters) == true && !host.Interfaces.Any(i => i.Addresses.Any(a => a.Address.ToString() == item.Value));
            return isGone ? null : $"the address {item.Value} of this host";
        }

        if (host?.Knows(HostNetworkParts.Nat) != true) return $"the NAT for {network}";

        // A wider range has networks of others in it.
        return host.NatNetworks.FirstOrDefault(n => n.Range?.Contains(network) == true) is not { } nat ? null
            : nat.Range == network ? $"the NAT network '{nat.Name}'" : $"{network} from the range of the NAT network '{nat.Name}'";
    }

    private static Ipv4Prefix? NetworkOf(OwnedItem item) =>
        item.Id == NatId && Ipv4Prefix.TryParse(item.Value, out var network) ? network
        : item.Id == AddressId && Ipv4HostAddress.TryParse(item.Value, out var address) ? address.Network : null;
}
