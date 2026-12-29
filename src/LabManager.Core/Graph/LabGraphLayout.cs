namespace LabManager.Core.Graph;

/// <summary>The area a lab occupies in a laid-out graph.</summary>
public sealed record LabRegion(string LabId, string Name, double X, double Y, double Width, double Height);

/// <summary>A line between the edges of two cards.</summary>
public sealed record LayoutLine(string GatewayId, double X1, double Y1, double X2, double Y2);

/// <summary>Positions for every node plus the lab rectangles, for the native renderer.</summary>
public sealed record LabGraphLayoutResult(
    IReadOnlyList<NodePosition> Positions,
    IReadOnlyList<LabRegion> Regions,
    IReadOnlyList<LayoutLine> Lines,
    double Width,
    double Height);

/// <summary>
/// Lays out each lab on its own and packs the labs side by side.
///
/// A single force simulation over the whole graph lets labs sprawl into each other,
/// and a switch shared by two labs pulls them together. Laying each lab out in
/// isolation and then shelf-packing the rectangles gives every lab a boundary that
/// no other lab enters. Switches sit in rows below the labs because they are
/// shared and belong to none of them, together with the gateways of no group.
///
/// A line between a gateway and a network joins two neighbouring rows. It never runs
/// behind another card, where it would look like a chain of all three.
/// </summary>
public static class LabGraphLayout
{
    public const double CardWidth = 172;
    public const double CardHeight = 74;

    /// <summary>Networks and gateways are as wide as machines, but lower.</summary>
    public const double PillHeight = 40;
    public const double LabPadding = 36;
    public const double TabHeight = 30;
    public const double Gap = 40;

    private sealed record Group(
        string Id, string Name, string? LabId, List<GraphNode> Machines,
        Dictionary<string, (double X, double Y)> Local, double Width, double Height);

    public static LabGraphLayoutResult Compute(LabGraph graph)
    {
        var labs = graph.Nodes.Where(n => n.Kind == GraphNodeKind.Lab).ToList();
        var labClusters = labs.Select(l => l.Cluster).ToHashSet(StringComparer.Ordinal);

        bool IsMember(GraphNode node) => node.Kind == GraphNodeKind.Machine
            || (node.Kind == GraphNodeKind.Gateway && labClusters.Contains(node.Cluster));

        var members = graph.Nodes.Where(IsMember).ToLookup(n => n.Cluster, StringComparer.Ordinal);
        var groups = labs.Select(lab => LayOutGroup(lab.Id, lab.Label, lab.Id, members[lab.Cluster].ToList())).ToList();

        // Machines of no lab, and those a feature added without a group: kept together, but without a boundary.
        groups.AddRange(members.Where(m => !labClusters.Contains(m.Key))
            .Select(m => LayOutGroup("ungrouped:" + m.Key, m.Key, null, m.ToList())));

        // Largest first so big labs anchor the top; name breaks ties deterministically.
        var ordered = groups
            .OrderByDescending(g => g.Machines.Count)
            .ThenBy(g => g.Name, StringComparer.Ordinal)
            .ToList();

        var items = ordered.Select(g => new PackItem(g.Id, g.Width, g.Height)).ToList();
        var packed = ShelfPacker.Pack(items, ShelfPacker.SuggestWidth(items, Gap), Gap)
            .ToDictionary(p => p.Id, StringComparer.Ordinal);

        var positions = new List<NodePosition>();
        var regions = new List<LabRegion>();
        double totalWidth = 0, totalHeight = 0;

        foreach (var group in ordered)
        {
            var slot = packed[group.Id];
            totalWidth = Math.Max(totalWidth, slot.X + slot.Width);
            totalHeight = Math.Max(totalHeight, slot.Y + slot.Height);

            foreach (var machine in group.Machines)
            {
                var (lx, ly) = group.Local[machine.Id];
                positions.Add(new NodePosition(machine.Id, slot.X + lx, slot.Y + ly));
            }

            if (group.LabId is not null)
            {
                // The lab node itself sits in the boundary's tab.
                positions.Add(new NodePosition(group.LabId, slot.X + CardWidth / 2 + 8, slot.Y + TabHeight / 2));
                regions.Add(new LabRegion(group.LabId, group.Name, slot.X, slot.Y, slot.Width, slot.Height));
            }
        }

        // ---- Networks and gateways, in rows beneath the groups ----

        const double step = CardWidth + Gap / 2;
        var lines = graph.FindGatewayLines();
        var networksOf = lines.ToLookup(l => l.GatewayId, l => l.NetworkId, StringComparer.Ordinal);
        var gatewaysOf = lines.ToLookup(l => l.NetworkId, l => l.GatewayId, StringComparer.Ordinal);
        var networks = graph.Nodes.Where(n => n.Kind == GraphNodeKind.Switch).ToList();
        var gateways = graph.Nodes.Where(n => n.Kind == GraphNodeKind.Gateway && !IsMember(n)).ToList();

        var placed = new Dictionary<string, NodePosition>(StringComparer.Ordinal);
        var top = totalHeight + (totalHeight > 0 ? Gap : 0);

        void Place(GraphNode node, double x)
        {
            var position = new NodePosition(node.Id, x, top + PillHeight / 2);
            placed[node.Id] = position;
            positions.Add(position);
            totalWidth = Math.Max(totalWidth, x + CardWidth / 2);
            totalHeight = Math.Max(totalHeight, top + PillHeight);
        }

        // A row that is never broken. Each card goes where its lines lead, as far as its neighbours leave room.
        void PlaceRow(IEnumerable<GraphNode> row, ILookup<string, string> leadsTo)
        {
            var next = CardWidth / 2;
            var wanted = row
                .Select(n => (Node: n, X: leadsTo[n.Id].Where(placed.ContainsKey).Select(id => (double?)placed[id].X).Average()))
                .OrderBy(w => w.X ?? double.MaxValue)
                .ToList();

            foreach (var (node, x) in wanted)
            {
                var at = Math.Max(next, x ?? next);
                Place(node, at);
                next = at + step;
            }

            if (wanted.Count > 0) top += PillHeight + Gap;
        }

        // Most networks have no line. They fill as many rows as they need.
        var perRow = Math.Max(1, (int)(Math.Max(totalWidth, CardWidth) / step));
        foreach (var row in networks.Where(n => !gatewaysOf.Contains(n.Id)).Chunk(perRow))
        {
            for (var i = 0; i < row.Length; i++) Place(row[i], CardWidth / 2 + i * step);
            top += PillHeight + Gap / 2;
        }

        // Networks with machines above the gateways, those they only lead to below. The names of a switch here and of a
        // virtual network can be the same.
        var inUse = graph.Nodes.Where(n => n.Kind == GraphNodeKind.Machine)
            .SelectMany(m => m.Switches.Select(s => (m.Platform, s.Name.ToUpperInvariant())))
            .ToHashSet();
        var byUse = networks.Where(n => gatewaysOf.Contains(n.Id)).ToLookup(n => inUse.Contains((n.Platform, n.Label.ToUpperInvariant())));

        PlaceRow(byUse[true].OrderBy(n => gateways.FindIndex(g => gatewaysOf[n.Id].Contains(g.Id))), gatewaysOf);
        PlaceRow(gateways, networksOf);
        PlaceRow(byUse[false], gatewaysOf);

        var drawn = lines.Select(line =>
        {
            var (gateway, network) = (placed[line.GatewayId], placed[line.NetworkId]);
            var side = Math.Sign(network.Y - gateway.Y) * PillHeight / 2;
            return new LayoutLine(line.GatewayId, gateway.X, gateway.Y + side, network.X, network.Y - side);
        }).ToList();

        return new LabGraphLayoutResult(positions, regions, drawn, totalWidth, totalHeight);
    }

    private static Group LayOutGroup(string id, string name, string? labId, List<GraphNode> machines)
    {
        var local = new Dictionary<string, (double X, double Y)>(StringComparer.Ordinal);

        if (machines.Count == 0)
            return new Group(id, name, labId, machines, local,
                CardWidth + 2 * LabPadding, TabHeight + 2 * LabPadding);

        // A sub-graph of just this lab's machines, linked through the switches they
        // share, so the force layout clusters machines by network.
        var bySwitch = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var machine in machines)
            foreach (var attached in machine.Switches)
            {
                if (!bySwitch.TryGetValue(attached.Name, out var list)) bySwitch[attached.Name] = list = [];
                list.Add(machine.Id);
            }

        var edges = bySwitch.Values
            .SelectMany(list => list.Skip(1).Select(other => new GraphEdge { FromId = list[0], ToId = other }))
            .ToList();

        var side = Math.Max(600, Math.Sqrt(machines.Count) * 300);
        var raw = ForceDirectedLayout.Compute(
            new LabGraph { Nodes = machines, Edges = edges },
            new LayoutOptions { Width = side, Height = side * 0.7 });

        var points = raw.ToDictionary(p => p.Id, p => (p.X, p.Y), StringComparer.Ordinal);
        Separate(machines.Select(m => m.Id).ToList(), points);

        var maxX = points.Values.Max(p => p.X);
        var maxY = points.Values.Max(p => p.Y);

        foreach (var (pointId, p) in points)
            local[pointId] = (LabPadding + CardWidth / 2 + p.X, LabPadding + TabHeight + CardHeight / 2 + p.Y);

        return new Group(id, name, labId, machines, local,
            maxX + CardWidth + 2 * LabPadding,
            maxY + CardHeight + 2 * LabPadding + TabHeight);
    }

    /// <summary>
    /// Pushes cards apart until none overlap, then shifts the cluster to the origin.
    /// The force layout works on points, not on the card-shaped nodes the renderer draws.
    /// </summary>
    private static void Separate(List<string> order, Dictionary<string, (double X, double Y)> points)
    {
        const double padding = 14;
        const double needX = CardWidth + padding;
        const double needY = CardHeight + padding;

        for (var pass = 0; pass < 400; pass++)
        {
            var worst = 0.0;

            for (var i = 0; i < order.Count; i++)
            {
                for (var j = i + 1; j < order.Count; j++)
                {
                    var a = points[order[i]];
                    var b = points[order[j]];
                    var dx = b.X - a.X;
                    var dy = b.Y - a.Y;

                    var overlapX = needX - Math.Abs(dx);
                    var overlapY = needY - Math.Abs(dy);
                    if (overlapX <= 0 || overlapY <= 0) continue;

                    // Coincident cards have no direction; pick one deterministically.
                    if (dx == 0 && dy == 0) { dx = 1; dy = 0.5; }

                    if (overlapX / needX < overlapY / needY)
                    {
                        var push = (dx >= 0 ? 1 : -1) * overlapX * 0.55 / 2;
                        points[order[i]] = (a.X - push, a.Y);
                        points[order[j]] = (b.X + push, b.Y);
                        worst = Math.Max(worst, overlapX);
                    }
                    else
                    {
                        var push = (dy >= 0 ? 1 : -1) * overlapY * 0.55 / 2;
                        points[order[i]] = (a.X, a.Y - push);
                        points[order[j]] = (b.X, b.Y + push);
                        worst = Math.Max(worst, overlapY);
                    }
                }
            }

            if (worst < 0.5) break;
        }

        var minX = points.Values.Min(p => p.X);
        var minY = points.Values.Min(p => p.Y);

        foreach (var key in order) points[key] = (points[key].X - minX, points[key].Y - minY);
    }
}
