using LabManager.Core.Networking;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Plans;

/// <summary>The route and the name rules with which this host itself uses a link, as items of its record.</summary>
internal static class HostParts
{
    private const string RoutePrefix = "route:";
    private const string NamePrefix = "name:";

    public static OwnedItem Route(Ipv4Prefix range, Ipv4Address router) => new(OwnedKind.Host, $"{RoutePrefix}{range}", Value: router.ToString());

    public static OwnedItem NameRule(string zone) => new(OwnedKind.Host, $"{NamePrefix}{zone.ToLowerInvariant()}");

    /// <summary>True for a route to exactly this range, of a machine or of this host.</summary>
    public static bool IsRouteTo(OwnedItem item, Ipv4Prefix range) =>
        item.Kind switch { OwnedKind.MachineRoute => item.Id == $"{range}", OwnedKind.Host => item.Id == $"{RoutePrefix}{range}", _ => false };

    public static string TitleOf(OwnedItem item) =>
        item.Id.StartsWith(RoutePrefix, StringComparison.Ordinal) ? $"Route to {item.Id[RoutePrefix.Length..]}"
        : item.Id.StartsWith(NamePrefix, StringComparison.Ordinal) ? $"Name rule for {item.Id[NamePrefix.Length..]}" : item.Id;

    /// <summary>True when a link to these ranges, with these zones, still needs the item.</summary>
    public static bool IsNeeded(OwnedItem item, IEnumerable<Ipv4Prefix> ranges, IEnumerable<string> zones) =>
        ranges.Any(r => item.Id == $"{RoutePrefix}{r}") || zones.Any(z => item.Id == $"{NamePrefix}{z.ToLowerInvariant()}");

    /// <summary>The change that takes the item away. Empty when it is gone already or was changed by someone else.</summary>
    public static NetworkPlanPart Remove(HostNetwork network, OwnedItem item)
    {
        if (item.Id.StartsWith(RoutePrefix, StringComparison.Ordinal)
            && Ipv4Prefix.TryParse(item.Id[RoutePrefix.Length..], out var range) && Ipv4Address.TryParse(item.Value, out var router))
            return network.Knows(HostNetworkParts.Routes) && !network.Routes.Any(r => r.Destination == range && r.NextHop == router && r.IsSaved)
                ? NetworkPlanPart.Empty
                : HostNetworkPlanner.DeleteRoute(network, range, router);

        if (item.Id.StartsWith(NamePrefix, StringComparison.Ordinal))
        {
            var zone = item.Id[NamePrefix.Length..];
            return network.Knows(HostNetworkParts.NameRules) && !network.NameRules.Any(r => r.IsOurs && NameRuleChange.IsFor(r, zone))
                ? NetworkPlanPart.Empty
                : HostNetworkPlanner.DeleteNameRule(network, zone);
        }

        return NetworkPlanPart.Empty;
    }
}
