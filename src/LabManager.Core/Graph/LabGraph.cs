using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.Core.Graph;

/// <summary>What a graph node represents. Azure resources use the kind that plays the same part.</summary>
public enum GraphNodeKind
{
    /// <summary>A group drawn as a boundary around its machines: a lab, or an Azure resource group.</summary>
    Lab,

    Machine,

    /// <summary>A network machines attach to: a virtual switch, or an Azure virtual network.</summary>
    Switch,

    /// <summary>Joins networks: a VPN gateway or a NAT gateway.</summary>
    Gateway,
}

/// <summary>Where a graph node lives.</summary>
public enum GraphPlatform
{
    HyperV,
    Azure,
}

/// <summary>A labelled value for the detail pane.</summary>
public sealed record GraphDetail(string Label, string Value);

/// <summary>A node in the overview graph.</summary>
public sealed record GraphNode
{
    /// <summary>Unique on the map. A feature starts its ids with its own prefix, such as "azure:".</summary>
    public required string Id { get; init; }
    public required GraphNodeKind Kind { get; init; }
    public required string Label { get; init; }

    /// <summary>
    /// Groups nodes so a lab's machines stay together: the group's node and its machines have the same value.
    /// Empty for switches.
    /// </summary>
    public string Cluster { get; init; } = "";

    public GraphPlatform Platform { get; init; } = GraphPlatform.HyperV;

    /// <summary>For a node a feature added: what the detail pane shows.</summary>
    public IReadOnlyList<GraphDetail> Details { get; init; } = [];

    /// <summary>For a node a feature added: the page its detail pane opens, and what to pass to it.</summary>
    public string? PageTag { get; init; }
    public object? PageParameter { get; init; }

    public string? IpAddress { get; init; }
    public IReadOnlyList<string> Roles { get; init; } = [];
    public VmState State { get; init; } = VmState.Unknown;

    /// <summary>Set for machines a lab defines but the host does not have.</summary>
    public bool IsMissing { get; init; }

    /// <summary>Set for VMs that belong to no lab.</summary>
    public bool IsUnmanaged { get; init; }

    /// <summary>The underlying machine, for the detail pane. Null for lab and switch nodes.</summary>
    public MachineOverview? Machine { get; init; }

    /// <summary>
    /// For a machine: every lab that defines it, primary lab first. The primary lab
    /// (equal to <see cref="Cluster"/>) owns the node's position; the others are
    /// drawn as tethers. Empty for unmanaged machines and for lab and switch nodes.
    /// </summary>
    public IReadOnlyList<string> Labs { get; init; } = [];

    /// <summary>
    /// For a machine or a gateway: the networks it attaches to, by name. They only count while it has no
    /// <see cref="GraphEdgeKind.Link"/> to a network, see <see cref="LabGraph.FindNetworks"/>.
    /// </summary>
    public IReadOnlyList<GraphSwitchRef> Switches { get; init; } = [];

    /// <summary>For a switch: its subnets (from lab network definitions and machine addresses).</summary>
    public IReadOnlyList<string> Subnets { get; init; } = [];

    /// <summary>For a lab: its health, so the boundary can show a backup copy or unknown state.</summary>
    public LabHealth? Health { get; init; }

    /// <summary>For a machine: the AD domain it is in. Empty for a workgroup machine.</summary>
    public string Domain { get; init; } = "";

    /// <summary>For a machine: true when it is a domain controller (RootDC, FirstChildDC or DC role).</summary>
    public bool IsDomainController { get; init; }
}

/// <summary>A switch a machine attaches to, as the machine node carries it.</summary>
public sealed record GraphSwitchRef(string Name, IReadOnlyList<string> Subnets);

/// <summary>What a graph edge means.</summary>
public enum GraphEdgeKind
{
    /// <summary>Structure: a lab owns a machine, a machine or a gateway attaches to a network.</summary>
    Link,

    /// <summary>A domain controller to a machine in its domain (domain membership).</summary>
    DomainMember,

    /// <summary>A parent domain's root controller to a child domain's first controller.</summary>
    DomainParent,

    /// <summary>A connection between networks: a VPN tunnel or a peering.</summary>
    Tunnel,
}

/// <summary>Whether a connection between networks carries traffic.</summary>
public enum GraphLinkState
{
    Unknown,
    Up,
    Down,
}

/// <summary>A link between two nodes.</summary>
public sealed record GraphEdge
{
    public required string FromId { get; init; }
    public required string ToId { get; init; }
    public GraphEdgeKind Kind { get; init; } = GraphEdgeKind.Link;

    /// <summary>For domain edges: the domain, so the renderer can colour and label by it. For a tunnel: its name.</summary>
    public string Label { get; init; } = "";

    /// <summary>For a tunnel: whether it is connected.</summary>
    public GraphLinkState State { get; init; } = GraphLinkState.Unknown;
}

/// <summary>The overview graph: labs, their machines, and the switches they use.</summary>
public sealed record LabGraph
{
    public IReadOnlyList<GraphNode> Nodes { get; init; } = [];
    public IReadOnlyList<GraphEdge> Edges { get; init; } = [];

    /// <summary>
    /// The links that are drawn: those between a network and a gateway in no group. A gateway in a group stands inside
    /// the boundary of its network instead. All other links only say what belongs together.
    /// </summary>
    public IReadOnlyList<GatewayLine> FindGatewayLines()
    {
        var groups = Nodes.Where(n => n.Kind == GraphNodeKind.Lab).Select(n => n.Cluster).ToHashSet(StringComparer.Ordinal);
        var gateways = FindIds(n => n.Kind == GraphNodeKind.Gateway && !groups.Contains(n.Cluster));

        return FindNetworkLinks().Where(l => gateways.Contains(l.Node)).Select(l => new GatewayLine(l.Node, l.Network)).Distinct().ToList();
    }

    /// <summary>
    /// The networks that each machine and each gateway is in, by node id. Its links say it. Only one without a link to
    /// a network goes by the names in <see cref="GraphNode.Switches"/>, because a name is not unique: two resource
    /// groups can each have a virtual network "vnet1".
    /// </summary>
    public ILookup<string, string> FindNetworks()
    {
        var byLink = FindNetworkLinks().ToLookup(l => l.Node, l => l.Network, StringComparer.Ordinal);
        var byName = Nodes.Where(n => n.Kind == GraphNodeKind.Switch).ToLookup(n => (n.Platform, n.Label.ToUpperInvariant()), n => n.Id);

        IEnumerable<string> NetworksOf(GraphNode node) => byLink.Contains(node.Id)
            ? byLink[node.Id]
            : node.Switches.SelectMany(s => byName[(node.Platform, s.Name.ToUpperInvariant())]);

        return Nodes.Where(n => n.Kind is GraphNodeKind.Machine or GraphNodeKind.Gateway)
            .SelectMany(n => NetworksOf(n).Distinct(StringComparer.Ordinal), (node, network) => (Node: node.Id, Network: network))
            .ToLookup(m => m.Node, m => m.Network, StringComparer.Ordinal);
    }

    /// <summary>The links that have a network at one end, with what is at the other end.</summary>
    private IEnumerable<(string Node, string Network)> FindNetworkLinks()
    {
        var networks = FindIds(n => n.Kind == GraphNodeKind.Switch);

        return Edges.Where(e => e.Kind == GraphEdgeKind.Link)
            .SelectMany(e => new[] { (Node: e.FromId, Network: e.ToId), (Node: e.ToId, Network: e.FromId) })
            .Where(l => networks.Contains(l.Network));
    }

    private HashSet<string> FindIds(Func<GraphNode, bool> which) => Nodes.Where(which).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
}

/// <summary>A line on the map between a gateway in no group and a network it serves or leads to.</summary>
public sealed record GatewayLine(string GatewayId, string NetworkId);

/// <summary>Turns the joined host view into a graph.</summary>
public static class LabGraphBuilder
{
    public const string SwitchIdPrefix = "switch:";
    public const string LabIdPrefix = "lab:";
    public const string MachineIdPrefix = "machine:";
    public const string UnmanagedCluster = "(unmanaged)";

    private static readonly string[] DomainControllerRoles = ["RootDC", "FirstChildDC", "DC"];

    /// <summary>
    /// The id of a machine's node. In Azure it is made from the resource id alone, because other features connect to it,
    /// see <see cref="MachineOverview.IdentityKey"/>.
    /// </summary>
    public static string MachineIdOf(MachineOverview machine) =>
        machine.Platform == LabPlatform.Azure ? machine.IdentityKey : MachineIdPrefix + machine.IdentityKey;

    /// <summary>
    /// The graph of one lab: its machines, the switches they attach to, and the relationships
    /// between machines. The overview graph leaves out the domain edges added here.
    ///
    /// Every machine is drawn in this lab even when another lab also defines it (the
    /// overview picks one primary lab; here the lab being looked at is the primary one).
    /// Unmanaged VMs and switches no machine of this lab uses are left out.
    /// </summary>
    public static LabGraph BuildForLab(HostOverview overview, string labName) =>
        OnlyLab(overview, labName) is { } scoped ? BuildLab(scoped) : new LabGraph();

    /// <param name="scoped">From <see cref="OnlyLab"/>.</param>
    internal static LabGraph BuildLab(HostOverview scoped)
    {
        var graph = Build(scoped);
        return graph with { Edges = [.. graph.Edges, .. DomainEdges(graph.Nodes)] };
    }

    /// <summary>The host with one lab, its machines and the switches they use, and nothing else. Null when there is no such lab.</summary>
    internal static HostOverview? OnlyLab(HostOverview overview, string labName)
    {
        var lab = overview.Labs.FirstOrDefault(l => l.Name.Equals(labName, StringComparison.OrdinalIgnoreCase));
        if (lab is null) return null;

        var machines = lab.Machines
            .Select(m => m with { LabName = lab.Name, SharedWithLabs = [] })
            .ToList();

        var used = machines.SelectMany(m => m.SwitchNames).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return new HostOverview
        {
            Labs = [new LabOverview
            {
                Definition = lab.Definition,
                Machines = machines,
                Health = lab.Health,
                HealthDetail = lab.HealthDetail,
            }],
            Switches = overview.Switches.Where(s => used.Contains(s.Name)).ToList(),
            Host = overview.Host,
            HostStateKnown = overview.HostStateKnown,
        };
    }

    /// <summary>
    /// Domain membership: each domain controller to the other machines in its domain, and a
    /// parent domain's root controller to a child domain's first controller (the child
    /// domain is created under it).
    /// </summary>
    public static IReadOnlyList<GraphEdge> DomainEdges(IReadOnlyList<GraphNode> nodes)
    {
        var edges = new List<GraphEdge>();
        var machines = nodes.Where(n => n.Kind == GraphNodeKind.Machine && n.Domain.Length > 0).ToList();

        // One controller represents a domain: the root, else the first child, else the first DC.
        GraphNode? Representative(string domain) =>
            machines.Where(m => m.IsDomainController && m.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => m.Roles.Contains("RootDC") ? 0 : m.Roles.Contains("FirstChildDC") ? 1 : 2)
                .ThenBy(m => m.Label, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

        foreach (var domain in machines.Select(m => m.Domain).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var controller = Representative(domain);
            if (controller is null) continue;

            foreach (var member in machines.Where(m => m != controller && m.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase)))
                edges.Add(new GraphEdge
                {
                    FromId = controller.Id, ToId = member.Id, Kind = GraphEdgeKind.DomainMember, Label = domain,
                });
        }

        // A child domain's controller (name "child.parent") hangs under its parent domain's controller.
        foreach (var child in machines.Where(m => m.Roles.Contains("FirstChildDC")))
        {
            var dot = child.Domain.IndexOf('.');
            if (dot < 0) continue;

            var parent = Representative(child.Domain[(dot + 1)..]);
            if (parent is not null && parent != child)
                edges.Add(new GraphEdge
                {
                    FromId = parent.Id, ToId = child.Id, Kind = GraphEdgeKind.DomainParent, Label = child.Domain[(dot + 1)..],
                });
        }

        return edges;
    }

    /// <summary>
    /// Builds nodes and edges. A machine claimed by several labs is drawn once and
    /// linked to each lab that claims it, so one VM never appears twice.
    /// </summary>
    public static LabGraph Build(HostOverview overview)
    {
        var nodes = new List<GraphNode>();
        var edges = new List<GraphEdge>();
        var subnets = SubnetsBySwitch(overview);

        // A lab can write the name of a switch in another case than Hyper-V. It is the same switch.
        var switchIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string SwitchNode(string name)
        {
            if (switchIds.TryGetValue(name, out var known)) return known;

            nodes.Add(new GraphNode
            {
                Id = SwitchIdPrefix + name,
                Kind = GraphNodeKind.Switch,
                Label = name,
                Subnets = SubnetsOf(subnets, name),
            });
            return switchIds[name] = SwitchIdPrefix + name;
        }

        foreach (var hostSwitch in overview.Switches) SwitchNode(hostSwitch.Name);

        foreach (var lab in overview.Labs)
        {
            nodes.Add(new GraphNode
            {
                Id = LabIdPrefix + lab.Name,
                Kind = GraphNodeKind.Lab,
                Label = lab.Name,
                Cluster = lab.Name,
                Platform = PlatformOf(lab.Definition.Platform),
                Health = lab.Health,
            });
        }

        foreach (var machine in overview.DistinctMachines)
        {
            var id = MachineIdOf(machine);

            nodes.Add(new GraphNode
            {
                Id = id,
                Kind = GraphNodeKind.Machine,
                Label = machine.Name,
                Cluster = machine.LabName.Length > 0 ? machine.LabName : UnmanagedCluster,
                Platform = PlatformOf(machine.Platform),
                IpAddress = machine.DisplayIpAddress,
                Roles = machine.RoleNames,
                Domain = machine.Definition?.DomainName ?? "",
                IsDomainController = machine.RoleNames.Any(r => DomainControllerRoles.Contains(r)),
                State = machine.State,
                IsMissing = machine.IsMissing,
                IsUnmanaged = machine.IsUnmanaged,
                Machine = machine,
                Labs = machine.LabName.Length == 0
                    ? []
                    : new[] { machine.LabName }.Concat(machine.SharedWithLabs).ToList(),
                Switches = machine.SwitchNames
                    .Select(n => new GraphSwitchRef(n, SubnetsOf(subnets, n)))
                    .ToList(),
            });

            // Link to every lab that claims this machine, not just its own.
            foreach (var labName in new[] { machine.LabName }.Concat(machine.SharedWithLabs))
            {
                if (labName.Length == 0) continue;
                edges.Add(new GraphEdge { FromId = LabIdPrefix + labName, ToId = id });
            }

            // A switch the host no longer has gets a node here.
            foreach (var switchName in machine.SwitchNames)
                edges.Add(new GraphEdge { FromId = id, ToId = SwitchNode(switchName) });
        }

        return new LabGraph { Nodes = nodes, Edges = edges };
    }

    private static GraphPlatform PlatformOf(LabPlatform platform) =>
        platform == LabPlatform.Azure ? GraphPlatform.Azure : GraphPlatform.HyperV;

    private static IReadOnlyList<string> SubnetsOf(
        Dictionary<string, SortedSet<string>> map, string switchName) =>
        map.TryGetValue(switchName, out var set) ? [.. set] : [];

    /// <summary>
    /// Subnets per switch: those a lab's network definition names, plus the networks
    /// implied by its machines' planned addresses (a lab can omit the subnet from
    /// the network definition yet still give every machine an address on it).
    /// </summary>
    private static Dictionary<string, SortedSet<string>> SubnetsBySwitch(HostOverview overview)
    {
        var map = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);

        void Add(string switchName, string subnet)
        {
            if (switchName.Length == 0 || subnet.Length == 0) return;

            if (!map.TryGetValue(switchName, out var set))
                map[switchName] = set = new SortedSet<string>(StringComparer.Ordinal);

            set.Add(subnet);
        }

        foreach (var lab in overview.Labs)
        {
            // An Azure network can have the name of a switch here and is still another network.
            foreach (var network in lab.Definition.Networks.Where(n => n.Platform == LabPlatform.HyperV))
                foreach (var subnet in network.Subnets) Add(network.Name, subnet);

            foreach (var machine in lab.Machines.Where(m => m.Platform == LabPlatform.HyperV))
            {
                foreach (var adapter in machine.Definition?.NetworkAdapters ?? [])
                    Add(adapter.SwitchName, NetworkOf(adapter.Ipv4Address, adapter.Ipv4PrefixLength));
            }
        }

        return map;
    }

    /// <summary>The CIDR network containing <paramref name="address"/>, or empty when it is not usable IPv4.</summary>
    public static string NetworkOf(string address, int prefixLength)
    {
        if (prefixLength is < 1 or > 32) return "";
        if (!System.Net.IPAddress.TryParse(address, out var ip)) return "";
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return "";

        var bytes = ip.GetAddressBytes();
        var value = (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
        var mask = prefixLength == 32 ? uint.MaxValue : ~(uint.MaxValue >> prefixLength);
        var network = value & mask;

        return $"{network >> 24}.{(network >> 16) & 255}.{(network >> 8) & 255}.{network & 255}/{prefixLength}";
    }
}
