namespace LabManager.Core.Graph;

/// <summary>The area a lab occupies in a laid-out graph.</summary>
public sealed record LabRegion(string LabId, string Name, double X, double Y, double Width, double Height);

/// <summary>Positions for every node plus the lab rectangles, for the native renderer.</summary>
public sealed record LabGraphLayoutResult(
    IReadOnlyList<NodePosition> Positions,
    IReadOnlyList<LabRegion> Regions,
    double Width,
    double Height);

/// <summary>
/// Lays out each lab on its own and packs the labs side by side.
///
/// A single force simulation over the whole graph lets labs sprawl into each other,
/// and a switch shared by two labs pulls them together. Laying each lab out in
/// isolation and then shelf-packing the rectangles gives every lab a boundary that
/// no other lab enters. Switches sit in a row below the labs because they are
/// shared and belong to none of them, together with the gateways of no group.
/// </summary>
public static class LabGraphLayout
{
    public const double CardWidth = 172;
    public const double CardHeight = 74;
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

        // Switches in a row beneath everything.
        var switchNodes = graph.Nodes.Where(n => n.Kind is GraphNodeKind.Switch or GraphNodeKind.Gateway && !IsMember(n)).ToList();
        var rowY = totalHeight + (totalHeight > 0 ? Gap : 0) + CardHeight / 2;
        var perRow = Math.Max(1, (int)(Math.Max(totalWidth, CardWidth) / (CardWidth + Gap / 2)));

        for (var i = 0; i < switchNodes.Count; i++)
        {
            var x = CardWidth / 2 + (i % perRow) * (CardWidth + Gap / 2);
            var y = rowY + (i / perRow) * (CardHeight / 2 + Gap / 2);
            positions.Add(new NodePosition(switchNodes[i].Id, x, y));
            totalWidth = Math.Max(totalWidth, x + CardWidth / 2);
            totalHeight = Math.Max(totalHeight, y + CardHeight / 2);
        }

        return new LabGraphLayoutResult(positions, regions, totalWidth, totalHeight);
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
