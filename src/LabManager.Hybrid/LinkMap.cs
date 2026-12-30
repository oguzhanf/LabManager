using LabManager.Core.Capabilities;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid;

/// <summary>
/// Shows links on the overview map: the virtual network and its gateway in Azure, and a tunnel to the machine that ends it.
/// It returns what is known, and has the list read again in the background when it gets old.
/// </summary>
public sealed class LinkMap : IGraphContributor
{
    /// <summary>The page a gateway opens, with the id of its link.</summary>
    public const string PageTag = "LinkDetail";

    private const string Prefix = "hybrid:";

    private readonly LinkService _service;
    private readonly Func<string, string?>? _networkNode;
    private readonly Func<string, HostOverview, string?>? _groupCluster;

    /// <param name="networkNode">
    /// The id of the node that another feature has for a virtual network, or null when none has. The network is then
    /// drawn here.
    /// </param>
    /// <param name="groupCluster">
    /// The <see cref="GraphNode.Cluster"/> that another feature has for the id of a resource group, or null when none has.
    /// The gateway then stands outside of the groups.
    /// </param>
    public LinkMap(LinkService service, Func<string, string?>? networkNode = null, Func<string, HostOverview, string?>? groupCluster = null)
    {
        (_service, _networkNode, _groupCluster) = (service, networkNode, groupCluster);
        service.Updated += (_, _) => Changed?.Invoke();
    }

    /// <summary>The node of the gateway that a link uses, to select it on the map.</summary>
    public static string NodeOf(LinkDefinition link) => $"{Prefix}gateway:{link.Azure.GatewayId.ToLowerInvariant()}";

    public CapabilityArea Area => CapabilityArea.Hybrid;

    public event Action? Changed;

    public Task<GraphContribution> ContributeAsync(HostOverview overview, CancellationToken cancellationToken)
    {
        _service.RefreshInBackground();
        return Task.FromResult(Build(overview, _service.Latest.Links.Where(l => l.IsOurs).ToList()));
    }

    internal GraphContribution Build(HostOverview overview, IReadOnlyList<LinkEntry> links)
    {
        var nodes = new Dictionary<string, GraphNode>(StringComparer.Ordinal);
        var edges = new List<GraphEdge>();
        var joined = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in links)
        {
            var azure = entry.Link.Azure;
            if (azure.VirtualNetworkId.Length == 0) continue;

            // Drawn before Azure has created it as well, so a plan that runs can be followed on the map.
            var gatewayId = NodeOf(entry.Link);
            nodes.TryAdd(gatewayId, new GraphNode
            {
                Id = gatewayId, Kind = GraphNodeKind.Gateway, Platform = GraphPlatform.Azure, Label = ResourceIds.NameOf(azure.GatewayId),
                Cluster = _groupCluster?.Invoke(ResourceIds.GroupIdOf(azure.GatewayId), overview) ?? "",
                IpAddress = entry.Gateway?.PublicAddress, PageTag = PageTag, PageParameter = entry.Link.Id.ToString(),
                Details =
                [
                    new("Size", entry.Gateway?.Size ?? azure.GatewaySize),
                    new("Public address", entry.Gateway?.PublicAddress ?? "none yet"),
                    new("Virtual network", ResourceIds.NameOf(azure.VirtualNetworkId)),
                    new("Resource group", ResourceIds.GroupOf(azure.GatewayId)),
                ],
            });

            var networkId = _networkNode?.Invoke(azure.VirtualNetworkId);
            if (networkId is null)
            {
                networkId = $"{Prefix}network:{azure.VirtualNetworkId.ToLowerInvariant()}";
                nodes.TryAdd(networkId, new GraphNode
                {
                    Id = networkId, Kind = GraphNodeKind.Switch, Platform = GraphPlatform.Azure, Label = ResourceIds.NameOf(azure.VirtualNetworkId),
                    Subnets = [.. azure.Networks.Select(n => n.ToString())], PageTag = PageTag, PageParameter = entry.Link.Id.ToString(),
                    Details = [new("Resource group", ResourceIds.GroupOf(azure.VirtualNetworkId)), new("Region", azure.Location)],
                });
            }

            if (joined.Add(gatewayId)) edges.Add(new GraphEdge { FromId = networkId, ToId = gatewayId });

            foreach (var end in EndsOnThisHost(overview, entry.Link))
                edges.Add(new GraphEdge
                {
                    FromId = end, ToId = gatewayId, Kind = GraphEdgeKind.Tunnel, Label = entry.Link.Name,
                    State = entry.IsUp switch { true => GraphLinkState.Up, false => GraphLinkState.Down, null => GraphLinkState.Unknown },
                });
        }

        return new GraphContribution { Nodes = [.. nodes.Values], Edges = edges };
    }

    /// <summary>The gateway machine, or the switches of the labs when the user's own router ends the tunnel.</summary>
    private static IEnumerable<string> EndsOnThisHost(HostOverview overview, LinkDefinition link)
    {
        if (link.HyperV.Gateway is { } gateway)
        {
            var machine = overview.DistinctMachines.FirstOrDefault(m => Guid.TryParse(m.Host?.Id, out var id) && id == gateway.Id);
            return machine is null ? [] : [LabGraphBuilder.MachineIdPrefix + machine.IdentityKey];
        }

        return overview.Labs.Where(l => link.Labs.Contains(l.Name, StringComparer.OrdinalIgnoreCase))
            .SelectMany(l => l.Definition.Networks).Select(n => n.Name).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => overview.Switches.Any(s => s.Name.Equals(n, StringComparison.OrdinalIgnoreCase)))
            .Select(n => LabGraphBuilder.SwitchIdPrefix + overview.Switches.First(s => s.Name.Equals(n, StringComparison.OrdinalIgnoreCase)).Name);
    }
}
