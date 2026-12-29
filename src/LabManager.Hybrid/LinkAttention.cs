using LabManager.Core.Inventory;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid;

/// <summary>Finds the links that the user should look at, for the list on Home. It uses only what is already known.</summary>
public static class LinkAttention
{
    /// <param name="isBusy">True for a link that a plan is working on. It is in order that it is not complete.</param>
    public static IReadOnlyList<AttentionItem> Find(LinkList list, Func<LinkEntry, bool> isBusy)
    {
        var found = new List<AttentionItem>();

        foreach (var entry in list.Links.Where(l => l.IsOurs && !isBusy(l)))
        {
            var link = entry.Link;
            void Add(AttentionLevel level, string title, string message) => found.Add(new AttentionItem(level, title, message, "Open link", LinkMap.PageTag, link.Id.ToString()));

            if (entry.IsUnfinished)
                Add(AttentionLevel.Warning, $"The link '{link.Name}' is not finished",
                    entry.Gateway is null ? "Its plan stopped before the end." : "Its plan stopped before the end, and its gateway in Azure already costs money.");
            else if (entry.IsUp == false)
                Add(AttentionLevel.Problem, $"The link '{link.Name}' is down",
                    entry.Tunnel?.Value is { LastError: > 0 and var error } ? VpnErrors.Explain(error) : $"{string.Join(", ", link.Labs)} and {ResourceIds.NameOf(link.Azure.VirtualNetworkId)} cannot reach each other.");

            if (entry.Gateway is { IsRetired: true } gateway)
                Add(AttentionLevel.Warning, $"The gateway of '{link.Name}' has a retired size", $"Azure refuses changes to {gateway.Name} until it has moved from {gateway.Size} to {GatewaySizes.Find(gateway.Size)!.ReplacedBy}.");
        }

        return found;
    }
}
