using LabManager.Azure.Arm;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Networking;

namespace LabManager.Azure.Inventory;

/// <summary>What the overview map and the address plan show of Azure.</summary>
public static class AzureMap
{
    /// <summary>The page that shows a network, and gets its resource id.</summary>
    public const string NetworksPage = "AzureNetworks";

    /// <summary>The page that shows a machine, and gets its resource id.</summary>
    public const string MachinesPage = "AzureMachines";

    /// <summary>
    /// Networks, NAT gateways, peerings, and the machines no lab defines. The labs and their machines are on the map
    /// already. VPN gateways and their tunnels come from the hybrid links.
    /// </summary>
    /// <param name="overview">What the map is built from.</param>
    public static GraphContribution Build(AzureInventory azure, HostOverview overview)
    {
        var (nodes, edges) = (new List<GraphNode>(), new List<GraphEdge>());
        var onMap = overview.DistinctMachines.Where(m => m.Platform == LabPlatform.Azure).Select(m => m.IdentityKey).ToHashSet(StringComparer.Ordinal);

        foreach (var group in azure.Groups.Where(g => FindLab(azure, g.Name, overview) is null && HasContent(azure, g.Name)))
            nodes.Add(new GraphNode
            {
                Id = ArmId.MapNode(group.Id), Kind = GraphNodeKind.Lab, Label = group.Name, Cluster = ArmId.MapNode(group.Id), Platform = GraphPlatform.Azure,
                Details = [new("Kind", "Resource group in Azure"), new("Region", group.Location)], PageTag = NetworksPage,
            });

        foreach (var network in azure.Networks)
        {
            nodes.Add(new GraphNode
            {
                Id = ArmId.MapNode(network.Id), Kind = GraphNodeKind.Switch, Label = network.Name, Platform = GraphPlatform.Azure, Subnets = network.AddressSpace,
                PageTag = NetworksPage, PageParameter = network.Id,
                Details =
                [
                    new("Kind", "Virtual network in Azure"), new("Place", $"{network.Group}, {network.Location}"),
                    new("Subnets", network.Subnets.Count == 0 ? "None" : string.Join(", ", network.Subnets.Select(s => $"{s.Name} ({string.Join(", ", s.Prefixes)})"))),
                    new("DNS servers", network.DnsServers.Count == 0 ? "Azure's own" : string.Join(", ", network.DnsServers)),
                    .. azure.BastionHosts.Where(b => ArmId.Same(b.NetworkId, network.Id)).Select(b => new GraphDetail("Bastion", $"{b.Name} ({b.Sku})")),
                ],
            });

            foreach (var gateway in network.Subnets.Select(s => s.NatGatewayId).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
                if (azure.NatGateways.Any(n => ArmId.Same(n.Id, gateway))) edges.Add(new GraphEdge { FromId = ArmId.MapNode(network.Id), ToId = ArmId.MapNode(gateway) });
        }

        foreach (var gateway in azure.NatGateways)
        {
            var addresses = azure.PublicAddresses.Where(a => gateway.PublicAddressIds.Contains(a.Id, StringComparer.OrdinalIgnoreCase)).Select(a => a.Address).OfType<string>().ToList();
            nodes.Add(new GraphNode
            {
                Id = ArmId.MapNode(gateway.Id), Kind = GraphNodeKind.Gateway, Label = gateway.Name, Cluster = ClusterOf(azure, gateway.Group, overview) ?? "",
                Platform = GraphPlatform.Azure, IpAddress = addresses.FirstOrDefault(), PageTag = NetworksPage, PageParameter = gateway.Id,
                Details = [new("Kind", "NAT gateway in Azure"), new("Public addresses", addresses.Count == 0 ? "None" : string.Join(", ", addresses))],
            });
        }

        foreach (var machine in azure.Machines)
        {
            var id = ArmId.MapNode(machine.Id);
            if (!onMap.Contains(id))
                nodes.Add(new GraphNode
                {
                    Id = id, Kind = GraphNodeKind.Machine, Label = machine.Name, Cluster = ClusterOf(azure, machine.ResourceGroup, overview) ?? "", Platform = GraphPlatform.Azure,
                    IpAddress = machine.PrivateAddress, State = machine.State, PageTag = MachinesPage, PageParameter = machine.Id,
                    Details =
                    [
                        new("Kind", "Virtual machine in Azure"), new("Place", $"{machine.ResourceGroup}, {machine.Location}"), new("Size", machine.Size),
                        new("Public address", machine.PublicAddress ?? "None"), new("System", machine.IsWindows ? "Windows" : "Linux"),
                    ],
                });

            if (azure.NetworkOfSubnet(machine.SubnetId) is { } network) edges.Add(new GraphEdge { FromId = id, ToId = ArmId.MapNode(network.Id) });
        }

        // A machine that is still missing stands in the network its lab plans for it, as on this host.
        foreach (var machine in overview.DistinctMachines.Where(m => m is { Platform: LabPlatform.Azure, Azure: null }))
            foreach (var network in azure.Networks.Where(n => ArmId.Same(ArmId.Group(azure.SubscriptionId, n.Group), machine.Scope)
                && machine.Definition!.NetworkAdapters.Any(a => ArmId.Same(a.SwitchName, n.Name))))
                edges.Add(new GraphEdge { FromId = machine.IdentityKey, ToId = ArmId.MapNode(network.Id) });

        edges.AddRange(Peerings(azure));
        return new GraphContribution { Nodes = nodes, Edges = edges };
    }

    /// <summary>One line for the two sides of a peering, when both networks are in the subscription.</summary>
    private static IEnumerable<GraphEdge> Peerings(AzureInventory azure)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var network in azure.Networks)
            foreach (var peering in network.Peerings)
            {
                if (azure.Networks.FirstOrDefault(n => ArmId.Same(n.Id, peering.RemoteNetworkId)) is not { } remote) continue;
                string[] ends = [ArmId.MapNode(network.Id), ArmId.MapNode(remote.Id)];
                if (!seen.Add(string.Join('|', ends.Order(StringComparer.Ordinal)))) continue;

                var isUp = peering.PeeringState.Equals("Connected", StringComparison.OrdinalIgnoreCase);
                yield return new GraphEdge { FromId = ends[0], ToId = ends[1], Kind = GraphEdgeKind.Tunnel, Label = peering.Name, State = isUp ? GraphLinkState.Up : GraphLinkState.Down };
            }
    }

    private static bool HasContent(AzureInventory azure, string group) =>
        azure.Machines.Any(m => ArmId.Same(m.ResourceGroup, group)) || azure.Networks.Any(n => ArmId.Same(n.Group, group)) || azure.NatGateways.Any(n => ArmId.Same(n.Group, group));

    private static LabOverview? FindLab(AzureInventory? azure, string group, HostOverview overview, string? subscriptionId = null) =>
        overview.Labs.FirstOrDefault(l => ArmId.Same(l.Definition.Azure?.SubscriptionId, subscriptionId ?? azure?.SubscriptionId) && ArmId.Same(l.Definition.Azure?.ResourceGroup, group));

    private static string? ClusterOf(AzureInventory azure, string group, HostOverview overview) =>
        FindLab(azure, group, overview)?.Name
        ?? (HasContent(azure, group) && azure.Groups.FirstOrDefault(g => ArmId.Same(g.Name, group)) is { } found ? ArmId.MapNode(found.Id) : null);

    /// <summary>
    /// The <see cref="GraphNode.Cluster"/> of a resource group, for a feature that puts something of its own into it. The
    /// group of a lab is on the map with the lab, whether Azure was read or not.
    /// </summary>
    /// <param name="azure">What the map shows of Azure at the moment. Null for nothing.</param>
    /// <returns>Null while the group is not on the map.</returns>
    public static string? FindCluster(AzureInventory? azure, string groupId, HostOverview overview) =>
        FindLab(azure, ArmId.NameOf(groupId), overview, ArmId.SubscriptionOf(groupId))?.Name
        ?? (azure is not null && ArmId.Same(ArmId.SubscriptionOf(groupId), azure.SubscriptionId) ? ClusterOf(azure, ArmId.NameOf(groupId), overview) : null);

    /// <summary>The map node of a virtual network, or null while the map does not show the network.</summary>
    /// <param name="azure">What the map shows of Azure at the moment. Null for nothing.</param>
    public static string? FindNetwork(AzureInventory? azure, string networkId) =>
        azure?.Networks.Any(n => ArmId.Same(n.Id, networkId)) == true ? ArmId.MapNode(networkId) : null;

    /// <summary>
    /// The address ranges in use. Each virtual network is a zone of its own: two of them can use the same addresses
    /// as long as nothing connects them.
    /// </summary>
    /// <exception cref="InvalidOperationException">The networks could not be read. Their addresses must not count as free.</exception>
    public static AddressContribution Addresses(AzureInventory azure) => !azure.NetworksKnown ? throw new InvalidOperationException(string.Join(" ", azure.Problems)) : new()
    {
        Claims =
        [
            .. from network in azure.Networks
               from text in network.AddressSpace
               let range = Ipv4Prefix.TryParse(text, out var prefix) ? prefix : (Ipv4Prefix?)null
               where range is not null
               select new AddressClaim
               {
                   Network = ArmId.MapNode(network.Id), Zone = ArmId.MapNode(network.Id), Range = range.Value, Owner = $"virtual network '{network.Name}'",
                   Description = $"Resource group {network.Group}, {network.Location}", PageTag = NetworksPage, PageParameter = network.Id,
               },
        ],
        Links = [.. azure.Networks.SelectMany(n => n.Peerings.Select(p => new AddressLink(ArmId.MapNode(n.Id), ArmId.MapNode(p.RemoteNetworkId))))],
    };
}
