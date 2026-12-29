using System.Text.Json;
using System.Text.Json.Serialization;

namespace LabManager.Core.Graph;

/// <summary>
/// The lab graph expressed in morpho's struct-of-arrays form.
///
/// morpho's LayoutEngine is a circuit layout engine, not a general graph one: it
/// reads cells, pins and nets rather than nodes and edges. The mapping is close to
/// literal for a lab topology, which is why it fits:
///
///   cell — a lab, machine or virtual switch
///   net  — a connection; a virtual switch really is a shared medium
///   pin  — the attachment of a machine to that medium, i.e. a vNIC
///   parent — lab membership, which morpho also uses to seed positions, so
///            machines start near their lab and clusters emerge for free
/// </summary>
public sealed record MorphoGraphData
{
    /// <summary>Number of cells the layout engine should allocate for.</summary>
    [JsonPropertyName("cellCapacity")]
    public required int CellCapacity { get; init; }

    [JsonPropertyName("cellCount")]
    public required int CellCount { get; init; }

    /// <summary>Owning cell per cell, or -1 for a root. morpho seeds children near their parent.</summary>
    [JsonPropertyName("cellParent")]
    public required int[] CellParent { get; init; }

    /// <summary>
    /// 1 for cells that take part in the simulation.
    ///
    /// Deliberately int[] rather than byte[]: System.Text.Json serialises a byte[]
    /// as a Base64 string, which the page then turns into a Uint8Array of zeros.
    /// Every cell reads as inactive, morpho's relax() returns immediately, and the
    /// graph silently never moves.
    /// </summary>
    [JsonPropertyName("cellActive")]
    public required int[] CellActive { get; init; }

    /// <summary>The net each pin belongs to.</summary>
    [JsonPropertyName("pinNet")]
    public required int[] PinNet { get; init; }

    /// <summary>The cell each pin hangs off.</summary>
    [JsonPropertyName("pinCell")]
    public required int[] PinCell { get; init; }

    /// <summary>The cell driving each net. morpho links driverCell to every pin's cell.</summary>
    [JsonPropertyName("netDriverCell")]
    public required int[] NetDriverCell { get; init; }

    /// <summary>Presentation data per cell, in the same order as the cell arrays.</summary>
    [JsonPropertyName("nodes")]
    public required IReadOnlyList<MorphoNodeInfo> Nodes { get; init; }

    /// <summary>
    /// Relationships drawn as lines (domains, tunnels, gateways in no group). They are not nets: they
    /// take no part in the simulation, which is decided by lab and switch membership alone.
    /// </summary>
    [JsonPropertyName("relations")]
    public IReadOnlyList<MorphoRelation> Relations { get; init; } = [];
}

/// <summary>A drawn relationship between two cells, by cell index.</summary>
public sealed record MorphoRelation
{
    [JsonPropertyName("from")] public required int From { get; init; }
    [JsonPropertyName("to")] public required int To { get; init; }

    /// <summary>
    /// "domain" for a controller to a member, "parent" for a parent domain to a child domain, "tunnel" for a
    /// connection between networks, "gateway" for a network to a gateway in no group.
    /// </summary>
    [JsonPropertyName("kind")] public required string Kind { get; init; }

    [JsonPropertyName("label")] public string Label { get; init; } = "";

    /// <summary>Tunnels only: "Up", "Down" or "Unknown".</summary>
    [JsonPropertyName("state")] public string? State { get; init; }
}

/// <summary>What the renderer needs to draw a cell. Index matches the cell arrays.</summary>
public sealed record MorphoNodeInfo
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("label")] public required string Label { get; init; }

    /// <summary>"lab", "machine", "switch" or "gateway".</summary>
    [JsonPropertyName("kind")] public required string Kind { get; init; }

    /// <summary>"hyperv" or "azure".</summary>
    [JsonPropertyName("platform")] public string Platform { get; init; } = "hyperv";

    [JsonPropertyName("cluster")] public string Cluster { get; init; } = "";
    [JsonPropertyName("ip")] public string? Ip { get; init; }
    [JsonPropertyName("roles")] public IReadOnlyList<string> Roles { get; init; } = [];
    [JsonPropertyName("state")] public string State { get; init; } = "";
    [JsonPropertyName("missing")] public bool Missing { get; init; }
    [JsonPropertyName("unmanaged")] public bool Unmanaged { get; init; }

    /// <summary>Machines only: the AD domain, empty for a workgroup machine.</summary>
    [JsonPropertyName("domain")] public string Domain { get; init; } = "";

    /// <summary>Machines only: true for a domain controller.</summary>
    [JsonPropertyName("dc")] public bool IsDomainController { get; init; }

    /// <summary>Machines only: all labs defining the machine, primary lab (the parent) first.</summary>
    [JsonPropertyName("labs")] public IReadOnlyList<string> Labs { get; init; } = [];

    /// <summary>Machines only: the switches the machine attaches to, with their subnets.</summary>
    [JsonPropertyName("switches")] public IReadOnlyList<MorphoSwitchInfo> Switches { get; init; } = [];

    /// <summary>Switches only: the switch's subnets, for the network boundary label.</summary>
    [JsonPropertyName("subnets")] public IReadOnlyList<string> Subnets { get; init; } = [];

    /// <summary>Labs only: the lab health, so the boundary can mark a backup copy.</summary>
    [JsonPropertyName("health")] public string? Health { get; init; }
}

/// <summary>A switch attachment on a machine node.</summary>
public sealed record MorphoSwitchInfo
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("subnets")] public IReadOnlyList<string> Subnets { get; init; } = [];
}

/// <summary>
/// Converts the lab graph into the shape morpho's LayoutEngine expects.
///
/// Kept in Core, free of any browser or UI type, so the mapping is tested without
/// starting a WebView.
/// </summary>
public static class MorphoGraphAdapter
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Builds the morpho representation.
    ///
    /// Every edge becomes a net driven by its source cell with a single pin on its
    /// target cell, which is how morpho derives one link per edge:
    /// link = (net.driverCell, pin.cell).
    /// </summary>
    public static MorphoGraphData Build(LabGraph graph)
    {
        var cellIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < graph.Nodes.Count; i++)
            cellIndex[graph.Nodes[i].Id] = i;

        var count = graph.Nodes.Count;
        var parent = new int[count];
        var active = new int[count];

        // A feature's groups (an Azure resource group) carry their own ids, so groups are found by cluster.
        var groupCell = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
            if (graph.Nodes[i] is { Kind: GraphNodeKind.Lab, Cluster.Length: > 0 } group) groupCell.TryAdd(group.Cluster, i);

        for (var i = 0; i < count; i++)
        {
            var node = graph.Nodes[i];
            active[i] = 1;

            // A machine's parent is its primary lab (node.Cluster, chosen once by the
            // inventory), never the first lab that happens to list it. Other labs
            // that define the machine are carried in Labs and drawn as tethers.
            parent[i] = node.Kind == GraphNodeKind.Machine
                        && node.Cluster.Length > 0
                        && groupCell.TryGetValue(node.Cluster, out var labCell)
                ? labCell
                : -1;
        }

        var pinNet = new List<int>(graph.Edges.Count);
        var pinCell = new List<int>(graph.Edges.Count);
        var netDriver = new List<int>(graph.Edges.Count);

        var relations = new List<MorphoRelation>();

        foreach (var edge in graph.Edges)
        {
            if (!cellIndex.TryGetValue(edge.FromId, out var from)) continue;
            if (!cellIndex.TryGetValue(edge.ToId, out var to)) continue;

            if (edge.Kind != GraphEdgeKind.Link)
            {
                relations.Add(new MorphoRelation
                {
                    From = from, To = to, Label = edge.Label,
                    Kind = edge.Kind switch
                    {
                        GraphEdgeKind.DomainParent => "parent",
                        GraphEdgeKind.Tunnel => "tunnel",
                        _ => "domain",
                    },
                    State = edge.Kind == GraphEdgeKind.Tunnel ? edge.State.ToString() : null,
                });
                continue;
            }

            var net = netDriver.Count;
            netDriver.Add(from);
            pinNet.Add(net);
            pinCell.Add(to);
        }

        relations.AddRange(graph.FindGatewayLines().Select(line => new MorphoRelation
        {
            From = cellIndex[line.NetworkId], To = cellIndex[line.GatewayId], Kind = "gateway",
        }));

        return new MorphoGraphData
        {
            // morpho allocates against capacity, so leave headroom for growth.
            CellCapacity = Math.Max(count, 1),
            CellCount = count,
            CellParent = parent,
            CellActive = active,
            PinNet = [.. pinNet],
            PinCell = [.. pinCell],
            NetDriverCell = [.. netDriver],
            Nodes = graph.Nodes.Select(ToNodeInfo).ToList(),
            Relations = relations,
        };
    }

    private static MorphoNodeInfo ToNodeInfo(GraphNode node) => new()
    {
        Id = node.Id,
        Label = node.Label,
        Kind = node.Kind switch
        {
            GraphNodeKind.Lab => "lab",
            GraphNodeKind.Switch => "switch",
            GraphNodeKind.Gateway => "gateway",
            _ => "machine",
        },
        Platform = node.Platform == GraphPlatform.Azure ? "azure" : "hyperv",
        Cluster = node.Cluster,
        Ip = node.IpAddress,
        Roles = node.Roles,
        State = node.State.ToString(),
        Missing = node.IsMissing,
        Unmanaged = node.IsUnmanaged,
        Domain = node.Domain,
        IsDomainController = node.IsDomainController,
        Labs = node.Labs,
        Switches = node.Switches.Select(s => new MorphoSwitchInfo { Name = s.Name, Subnets = s.Subnets }).ToList(),
        Subnets = node.Subnets,
        Health = node.Health?.ToString(),
    };

    /// <summary>Serialises for handing to the page hosting morpho.</summary>
    public static string ToJson(LabGraph graph) =>
        JsonSerializer.Serialize(Build(graph), Options);
}
