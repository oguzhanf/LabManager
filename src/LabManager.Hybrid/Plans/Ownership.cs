using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Plans;

/// <summary>Tells what belongs to a link, so a plan changes and removes only that.</summary>
internal static class Ownership
{
    /// <summary>
    /// The value of an Azure resource that was there before Lab Manager knew the link. Only such a resource can be without
    /// the tag of the link.
    /// </summary>
    public const string TakenOver = "taken over";

    /// <summary>
    /// What belongs to a link that is not in Lab Manager's list. The connection and its local network gateway are the link.
    /// The gateway only counts when Connect-Lab made it or when it carries the name of the link, because any other can be
    /// there for more than this link.
    /// </summary>
    public static IReadOnlyList<OwnedItem> Find(LinkDefinition link, LinkFacts facts)
    {
        var items = new List<OwnedItem>();
        void AddResource(string id) => items.Add(new(OwnedKind.AzureResource, id, Value: TakenOver));

        if (facts.Connection.Value is { } connection) AddResource(connection.Id);
        if (facts.LocalGateway.Value is { } localGateway && !facts.OtherLinks.Any(o => ResourceIds.Same(o.LocalGatewayId, localGateway.Id)))
            AddResource(localGateway.Id);

        if (facts.Gateway.Value is { } gateway && (AutomatedLabLinks.IsItsName(gateway.Name) || gateway.Tags.GetValueOrDefault(LinkTags.Name) == link.Name))
        {
            AddResource(gateway.Id);
            if (gateway.PublicIpId is { } publicIp) AddResource(publicIp);
            if (facts.Network.Value?.GatewaySubnet is { } subnet) items.Add(new(OwnedKind.AzureSubnet, subnet.Id));
        }

        if (link.HyperV.Gateway is { } machine && link.HyperV.InterfaceName.Length > 0)
            items.Add(new(OwnedKind.VpnInterface, link.HyperV.InterfaceName, machine));

        return items;
    }

    /// <summary>
    /// Whether an Azure resource is really the one that was written down. The list is saved before anything is made, so
    /// under the same name there can be one that someone else made since then. The tag tells the two apart.
    /// </summary>
    public static bool IsConfirmed(IEnumerable<OwnedItem> owned, string linkName, string? id, IReadOnlyDictionary<string, string>? tags) =>
        id is not null
        && owned.FirstOrDefault(o => o.Kind == OwnedKind.AzureResource && ResourceIds.Same(o.Id, id)) is { } item
        && (tags?.GetValueOrDefault(LinkTags.Name) is { } tag ? tag == linkName : item.Value == TakenOver);

    /// <summary>
    /// Adds an item, or updates the one about the same thing. The newest next hop, address or DNS servers count. How a
    /// resource came to the link, and the DNS servers an adapter had before, stay what they were at first.
    /// </summary>
    public static void Add(List<OwnedItem> items, OwnedItem item)
    {
        var isPartOfName = item.Kind is OwnedKind.AzureForwarder or OwnedKind.AzureAddressRange or OwnedKind.WayOut;
        var at = items.FindIndex(o => o.Kind == item.Kind && o.Machine?.Id == item.Machine?.Id && ResourceIds.Same(o.Id, item.Id)
            && (!isPartOfName || o.Value == item.Value));

        if (at < 0)
        {
            items.Add(item);
            return;
        }

        var old = items[at];
        var keepsValue = item.Kind is OwnedKind.AzureResource or OwnedKind.AzureAdapterDns;
        items[at] = old with { Value = keepsValue ? old.Value : item.Value ?? old.Value, Set = item.Set ?? old.Set };
    }
}