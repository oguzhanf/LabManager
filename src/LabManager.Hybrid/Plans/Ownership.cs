using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Plans;

/// <summary>Tells what belongs to a link that something else made, so the app can take it over or remove it.</summary>
internal static class Ownership
{
    /// <summary>
    /// The connection and its local network gateway are the link. The gateway only counts when Connect-Lab made it,
    /// because any other can be there for more than this link.
    /// </summary>
    public static IReadOnlyList<OwnedItem> Find(LinkDefinition link, LinkFacts facts)
    {
        var items = new List<OwnedItem>();

        if (facts.Connection.Value is { } connection) items.Add(new(OwnedKind.AzureResource, connection.Id));
        if (facts.LocalGateway.Value is { } localGateway && !facts.OtherLinks.Any(o => ResourceIds.Same(o.LocalGatewayId, localGateway.Id)))
            items.Add(new(OwnedKind.AzureResource, localGateway.Id));

        if (facts.Gateway.Value is { } gateway && AutomatedLabLinks.IsItsName(gateway.Name))
        {
            items.Add(new(OwnedKind.AzureResource, gateway.Id));
            if (gateway.PublicIpId is { } publicIp) items.Add(new(OwnedKind.AzureResource, publicIp));
            if (facts.Network.Value?.GatewaySubnet is { } subnet) items.Add(new(OwnedKind.AzureSubnet, subnet.Id));
        }

        if (link.HyperV.Gateway is { } machine && link.HyperV.InterfaceName.Length > 0)
            items.Add(new(OwnedKind.VpnInterface, link.HyperV.InterfaceName, machine));

        return items;
    }

    /// <summary>
    /// Adds an item, or updates the one about the same thing. A route or an adapter has one next hop or address, and the
    /// newest counts. For the DNS servers of an Azure adapter the oldest counts: those are the ones to go back to.
    /// </summary>
    public static void Add(List<OwnedItem> items, OwnedItem item)
    {
        var hasOneValue = item.Kind is OwnedKind.MachineRoute or OwnedKind.Host or OwnedKind.MachineAdapter or OwnedKind.AzureAdapterDns;
        var at = items.FindIndex(o => o.Kind == item.Kind && o.Machine?.Id == item.Machine?.Id && ResourceIds.Same(o.Id, item.Id)
            && (hasOneValue || o.Value == item.Value));

        if (at < 0) items.Add(item);
        else if (item.Kind != OwnedKind.AzureAdapterDns && items[at].Value != item.Value) items[at] = item;
    }
}
