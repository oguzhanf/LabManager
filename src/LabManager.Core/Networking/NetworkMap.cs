using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.Core.Networking;

/// <summary>What the map shows about the networks of this host: how machines get from their switch to other networks.</summary>
public static class NetworkMap
{
    private const string Prefix = "network:";

    /// <summary>The network this host is in itself, when that is not an external switch.</summary>
    private const string HostNetworkId = Prefix + "host";

    /// <param name="overview">What the map is built from. Switches it does not have get no line.</param>
    public static GraphContribution Build(NetworkOverview view, HostOverview overview)
    {
        var now = view.Network;
        var nodes = new List<GraphNode>();
        var edges = new List<GraphEdge>();
        var onMap = overview.Switches.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        static string IdOf(HostSwitch hostSwitch) => LabGraphBuilder.SwitchIdPrefix + hostSwitch.Name;

        // Where the traffic of this host leaves it.
        var connection = now.FindConnection();
        string? outside = null;

        if (connection is not null)
        {
            var external = now.FindSwitch(connection.SwitchId);
            var isOnMap = external is not null && onMap.Contains(external.Name);
            outside = isOnMap ? IdOf(external!) : HostNetworkId;

            if (!isOnMap)
                nodes.Add(new GraphNode
                {
                    Id = HostNetworkId,
                    Kind = GraphNodeKind.Switch,
                    Label = "Network of this host",
                    Subnets = connection.Addresses.Select(a => a.Address.Network.ToString()).Distinct().ToList(),
                    PageTag = HostAddresses.PageTag,
                    PageParameter = $"adapter:{connection.Id}",
                    Details =
                    [
                        new GraphDetail("Adapter", connection.Name),
                        new GraphDetail("This host", string.Join(", ", connection.Addresses.Select(a => a.Address))),
                        new GraphDetail("Router", now.FindDefaultRoute()?.NextHop?.ToString() ?? "None"),
                        new GraphDetail("DNS servers", string.Join(", ", connection.DnsServers)),
                    ],
                });
        }

        void Gateway(string id, string label, string kind, string? range, GraphDetail more, IEnumerable<HostSwitch> switches, string item)
        {
            var behind = switches.Where(s => onMap.Contains(s.Name)).ToList();
            if (behind.Count == 0) return;

            nodes.Add(new GraphNode
            {
                Id = id, Kind = GraphNodeKind.Gateway, Label = label, IpAddress = range, PageTag = HostAddresses.PageTag, PageParameter = item,
                Details = [new GraphDetail("Kind", kind), new GraphDetail("Range", range ?? "Unknown"), more],
            });
            edges.AddRange(behind.Select(s => new GraphEdge { FromId = IdOf(s), ToId = id }));
            if (outside is not null) edges.Add(new GraphEdge { FromId = id, ToId = outside });
        }

        foreach (var nat in now.NatNetworks)
        {
            var ports = now.PortMappings.Where(m => NatSettings.IsName(m.NatName, nat.Name)).Select(m => $"{PortMappingChange.Describe(m)} to {m.InternalAddress}").ToList();

            Gateway(Prefix + "nat:" + nat.Name, nat.Name, "NAT network of this host", nat.Range?.ToString(),
                new GraphDetail("Port mappings", ports.Count > 0 ? string.Join(", ", ports) : "None"), view.SwitchesBehind(nat), $"nat:{nat.Name}");
        }

        // The Default Switch has a NAT of its own. Without machines it is of no interest here.
        if (now.Switches.FirstOrDefault(s => now.FindOwner(s)?.Feature == SystemFeature.DefaultSwitch && view.MachinesOn(s).Count > 0) is { } defaultSwitch)
            Gateway(Prefix + "default", "NAT of Windows", "Internet Connection Sharing",
                now.FindOwner(defaultSwitch)!.Ranges is { Count: > 0 } ranges ? string.Join(", ", ranges) : null,
                new GraphDetail("Good to know", "Windows chooses the range, and it changes after a restart"), [defaultSwitch], HostAddresses.SwitchKey(defaultSwitch.Name));

        // Nothing leads to the network of the host: then it only takes up room.
        if (outside == HostNetworkId && edges.All(e => e.ToId != HostNetworkId)) nodes.RemoveAll(n => n.Id == HostNetworkId);

        return new GraphContribution { Nodes = nodes, Edges = edges };
    }
}
