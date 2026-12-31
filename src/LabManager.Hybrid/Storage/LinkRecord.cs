using LabManager.Core.Plans;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;

namespace LabManager.Hybrid.Storage;

public enum OwnedKind
{
    /// <summary>
    /// A gateway, public IP, local network gateway or connection. <see cref="OwnedItem.Value"/> says so when it was there
    /// before Lab Manager knew the link.
    /// </summary>
    AzureResource,

    /// <summary>A range that was added to a virtual network. <see cref="OwnedItem.Id"/> is the network.</summary>
    AzureAddressRange,

    /// <summary>The GatewaySubnet. <see cref="OwnedItem.Value"/> is the range it was made with.</summary>
    AzureSubnet,

    /// <summary>A route to a lab network, which is in <see cref="OwnedItem.Value"/>.</summary>
    AzureRoute,
    AzureSecurityRule,

    /// <summary>A conditional forwarder in an Azure machine. <see cref="OwnedItem.Value"/> is the zone.</summary>
    AzureForwarder,

    /// <summary>The DNS servers of an adapter in Azure. <see cref="OwnedItem.Value"/> has the ones it had before.</summary>
    AzureAdapterDns,

    /// <summary>The VPN interface in the gateway machine.</summary>
    VpnInterface,

    /// <summary>A route in a lab machine to the range in <see cref="OwnedItem.Id"/>, by way of <see cref="OwnedItem.Value"/>.</summary>
    MachineRoute,

    /// <summary>A conditional forwarder on a DNS server in the lab.</summary>
    LabForwarder,

    /// <summary>A network adapter that was added to the gateway machine.</summary>
    MachineAdapter,

    /// <summary>A route or name rule on this host.</summary>
    Host,

    /// <summary>
    /// A part of the way to the internet that the link has set up: the NAT or the address of this host, which are in no
    /// <see cref="OwnedItem.Machine"/>, or the default gateway of the gateway machine. Others can use it by now, so it stays
    /// when the link is removed, and the review says so.
    /// </summary>
    WayOut,
}

/// <summary>Something the app made for a link, so removing the link can take it away again and nothing else.</summary>
/// <param name="Id">What it is: a resource id, a range, a zone or a name.</param>
/// <param name="Machine">The machine it is in, or null when it is in Azure or on this host.</param>
/// <param name="Value">What else is needed to take it away. It depends on the kind.</param>
/// <param name="Set">The DNS servers that the app set. When there are others now, someone changed them, and they stay.</param>
public sealed record OwnedItem(OwnedKind Kind, string Id, MachineRef? Machine = null, string? Value = null, string? Set = null)
{
    /// <summary>For a list of what belongs to a link: "VPN interface Azure-vnet-hub". It does not say where the item is.</summary>
    public string Title => Kind switch
    {
        OwnedKind.AzureAddressRange => $"Range {Value} of {ResourceIds.NameOf(Id)}",
        OwnedKind.AzureRoute => $"Route {ResourceIds.NameOf(Id)}",
        OwnedKind.AzureSecurityRule => $"Rule {ResourceIds.NameOf(Id)}",
        OwnedKind.AzureForwarder => $"Forwarder for {Value} on {ResourceIds.NameOf(Id)}",
        OwnedKind.AzureAdapterDns => $"DNS servers of {ResourceIds.NameOf(Id)}",
        OwnedKind.VpnInterface => $"VPN interface {Id}",
        OwnedKind.MachineRoute => $"Route to {Id}",
        OwnedKind.LabForwarder => $"Forwarder for {Id}",
        OwnedKind.MachineAdapter => $"Network adapter with {Value}",
        OwnedKind.Host => HostParts.TitleOf(this),
        OwnedKind.WayOut => WayOutParts.TitleOf(this),
        _ => ResourceIds.NameOf(Id),
    };
}

/// <summary>What Lab Manager remembers about a link. It never holds the shared key.</summary>
public sealed record LinkRecord
{
    public required LinkDefinition Link { get; init; }

    /// <summary>
    /// Everything the app made or took over for this link. It is written down before anything is made, so an entry
    /// can be about something that does not exist (yet).
    /// </summary>
    public IReadOnlyList<OwnedItem> Owned { get; init; } = [];

    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ChangedAt { get; init; }

    /// <summary>
    /// True while a plan changes the link, and still when the plan stopped before its end. Not everything that is written
    /// down was done then. Only a plan for the whole link completes it.
    /// </summary>
    public bool IsUnfinished { get; init; }

    /// <summary>True once a plan has begun to remove the link. What is left of it is then not to be completed again.</summary>
    public bool IsLeaving { get; init; }

    public bool Owns(OwnedKind kind, string id) =>
        Owned.Any(o => o.Kind == kind && string.Equals(o.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Compares what is in the two records. The equality of records would compare their lists by reference.</summary>
    public bool HasSameContentAs(LinkRecord other) => PlanJson.ToElement(this).GetRawText() == PlanJson.ToElement(other).GetRawText();
}
