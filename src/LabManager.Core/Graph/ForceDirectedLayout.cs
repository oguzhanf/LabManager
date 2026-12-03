namespace LabManager.Core.Graph;

/// <summary>A node's position in the laid-out graph.</summary>
public readonly record struct NodePosition(string Id, double X, double Y);

/// <summary>Tuning for <see cref="ForceDirectedLayout"/>.</summary>
public sealed record LayoutOptions
{
    public double Width { get; init; } = 1600;
    public double Height { get; init; } = 1000;

    /// <summary>More iterations means a more settled layout. 300 is ample at this scale.</summary>
    public int Iterations { get; init; } = 300;

    /// <summary>
    /// How strongly nodes in the same lab are drawn to their cluster centre.
    /// Without this, labs overlap and the graph is unreadable.
    /// </summary>
    public double ClusterGravity { get; init; } = 0.05;

    /// <summary>
    /// Fixed seed so the same graph always lays out the same way. A layout that
    /// jumped on every refresh would be unusable.
    /// </summary>
    public int Seed { get; init; } = 20260806;
}

/// <summary>
/// Fruchterman-Reingold layout with per-lab clustering.
///
/// Pure and deterministic: no UI types, no clock, no unseeded randomness. That
/// keeps it testable and, more importantly, keeps node positions stable between
/// refreshes so the graph does not rearrange itself while being read.
/// </summary>
public static class ForceDirectedLayout
{
    /// <summary>Computes a position for every node.</summary>
    public static IReadOnlyList<NodePosition> Compute(LabGraph graph, LayoutOptions? options = null)
    {
        var settings = options ?? new LayoutOptions();
        var nodes = graph.Nodes;

        if (nodes.Count == 0) return [];
        if (nodes.Count == 1)
            return [new NodePosition(nodes[0].Id, settings.Width / 2, settings.Height / 2)];

        var index = nodes
            .Select((n, i) => (n.Id, i))
            .ToDictionary(e => e.Id, e => e.i, StringComparer.Ordinal);

        var x = new double[nodes.Count];
        var y = new double[nodes.Count];
        var dx = new double[nodes.Count];
        var dy = new double[nodes.Count];

        SeedPositions(nodes, settings, x, y);

        var (clusterX, clusterY) = ComputeClusterCentres(nodes, settings);

        var area = settings.Width * settings.Height;
        var idealDistance = Math.Sqrt(area / nodes.Count);
        var temperature = settings.Width / 10.0;
        var cooling = temperature / (settings.Iterations + 1);

        // Edges are resolved once; the inner loop runs Iterations times.
        var edges = graph.Edges
            .Where(e => index.ContainsKey(e.FromId) && index.ContainsKey(e.ToId))
            .Select(e => (From: index[e.FromId], To: index[e.ToId]))
            .ToList();

        for (var iteration = 0; iteration < settings.Iterations; iteration++)
        {
            Array.Clear(dx);
            Array.Clear(dy);

            ApplyRepulsion(nodes.Count, x, y, dx, dy, idealDistance);
            ApplyAttraction(edges, x, y, dx, dy, idealDistance);
            ApplyClusterGravity(nodes, settings, x, y, dx, dy, clusterX, clusterY);

            ApplyDisplacement(nodes.Count, x, y, dx, dy, temperature, settings);

            temperature = Math.Max(temperature - cooling, 0.01);
        }

        return nodes.Select((n, i) => new NodePosition(n.Id, x[i], y[i])).ToList();
    }

    /// <summary>
    /// Seeds each node near its cluster's centre rather than at random. Starting
    /// from a sensible arrangement converges faster and more predictably.
    /// </summary>
    private static void SeedPositions(
        IReadOnlyList<GraphNode> nodes, LayoutOptions settings, double[] x, double[] y)
    {
        var random = new Random(settings.Seed);
        var (clusterX, clusterY) = ComputeClusterCentres(nodes, settings);

        for (var i = 0; i < nodes.Count; i++)
        {
            var cluster = nodes[i].Cluster;

            if (cluster.Length > 0 && clusterX.TryGetValue(cluster, out var cx))
            {
                x[i] = cx + (random.NextDouble() - 0.5) * settings.Width * 0.15;
                y[i] = clusterY[cluster] + (random.NextDouble() - 0.5) * settings.Height * 0.15;
            }
            else
            {
                x[i] = random.NextDouble() * settings.Width;
                y[i] = random.NextDouble() * settings.Height;
            }
        }
    }

    /// <summary>Spreads cluster centres evenly around a circle so labs start apart.</summary>
    private static (Dictionary<string, double> X, Dictionary<string, double> Y) ComputeClusterCentres(
        IReadOnlyList<GraphNode> nodes, LayoutOptions settings)
    {
        var clusters = nodes
            .Select(n => n.Cluster)
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToList();

        var centreX = new Dictionary<string, double>(StringComparer.Ordinal);
        var centreY = new Dictionary<string, double>(StringComparer.Ordinal);

        if (clusters.Count == 0) return (centreX, centreY);

        var midX = settings.Width / 2;
        var midY = settings.Height / 2;
        var radius = Math.Min(settings.Width, settings.Height) * 0.32;

        for (var i = 0; i < clusters.Count; i++)
        {
            if (clusters.Count == 1)
            {
                centreX[clusters[i]] = midX;
                centreY[clusters[i]] = midY;
                continue;
            }

            var angle = 2 * Math.PI * i / clusters.Count;
            centreX[clusters[i]] = midX + radius * Math.Cos(angle);
            centreY[clusters[i]] = midY + radius * Math.Sin(angle);
        }

        return (centreX, centreY);
    }

    private static void ApplyRepulsion(
        int count, double[] x, double[] y, double[] dx, double[] dy, double idealDistance)
    {
        for (var i = 0; i < count; i++)
        {
            for (var j = i + 1; j < count; j++)
            {
                var deltaX = x[i] - x[j];
                var deltaY = y[i] - y[j];
                var distance = Math.Sqrt(deltaX * deltaX + deltaY * deltaY);

                // Coincident nodes would divide by zero; nudge them apart.
                if (distance < 0.01)
                {
                    deltaX = 0.01 * (i % 2 == 0 ? 1 : -1);
                    deltaY = 0.01;
                    distance = 0.01;
                }

                var force = idealDistance * idealDistance / distance;
                var fx = deltaX / distance * force;
                var fy = deltaY / distance * force;

                dx[i] += fx; dy[i] += fy;
                dx[j] -= fx; dy[j] -= fy;
            }
        }
    }

    private static void ApplyAttraction(
        List<(int From, int To)> edges, double[] x, double[] y,
        double[] dx, double[] dy, double idealDistance)
    {
        foreach (var (from, to) in edges)
        {
            if (from == to) continue;

            var deltaX = x[from] - x[to];
            var deltaY = y[from] - y[to];
            var distance = Math.Sqrt(deltaX * deltaX + deltaY * deltaY);
            if (distance < 0.01) continue;

            var force = distance * distance / idealDistance;
            var fx = deltaX / distance * force;
            var fy = deltaY / distance * force;

            dx[from] -= fx; dy[from] -= fy;
            dx[to] += fx; dy[to] += fy;
        }
    }

    private static void ApplyClusterGravity(
        IReadOnlyList<GraphNode> nodes, LayoutOptions settings,
        double[] x, double[] y, double[] dx, double[] dy,
        Dictionary<string, double> clusterX, Dictionary<string, double> clusterY)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var cluster = nodes[i].Cluster;
            if (cluster.Length == 0 || !clusterX.TryGetValue(cluster, out var cx)) continue;

            dx[i] += (cx - x[i]) * settings.ClusterGravity * 10;
            dy[i] += (clusterY[cluster] - y[i]) * settings.ClusterGravity * 10;
        }
    }

    /// <summary>Moves nodes by their accumulated force, capped by temperature and kept in bounds.</summary>
    private static void ApplyDisplacement(
        int count, double[] x, double[] y, double[] dx, double[] dy,
        double temperature, LayoutOptions settings)
    {
        const double margin = 40;

        for (var i = 0; i < count; i++)
        {
            var distance = Math.Sqrt(dx[i] * dx[i] + dy[i] * dy[i]);
            if (distance < 0.01) continue;

            var limited = Math.Min(distance, temperature);
            x[i] += dx[i] / distance * limited;
            y[i] += dy[i] / distance * limited;

            x[i] = Math.Clamp(x[i], margin, settings.Width - margin);
            y[i] = Math.Clamp(y[i], margin, settings.Height - margin);
        }
    }
}
