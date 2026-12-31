using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;

namespace LabManager.Core.Graph;

/// <summary>Nodes and edges a feature adds to the overview map.</summary>
public sealed record GraphContribution
{
    public static GraphContribution Empty { get; } = new();

    public IReadOnlyList<GraphNode> Nodes { get; init; } = [];

    /// <summary>May connect the feature's own nodes to each other or to nodes already on the map.</summary>
    public IReadOnlyList<GraphEdge> Edges { get; init; } = [];
}

/// <summary>
/// Adds to the overview map. It is asked whenever the map is built: when this host changes, which can be every few
/// seconds, and once a minute. So it returns what the feature already knows and never waits for a network call. When
/// that is old, it has it read again in the background and raises <see cref="Changed"/> afterwards.
/// </summary>
public interface IGraphContributor
{
    /// <summary>The contributor is not asked while this area is off.</summary>
    CapabilityArea Area { get; }

    /// <summary>
    /// Raise it, from any thread, when there is something new to show: the feature finished reading, or a plan
    /// changed something. An open map then asks again, and so does Home for what needs attention. Do not raise it when
    /// a read failed: being asked again would start the next one.
    /// </summary>
    event Action? Changed { add { } remove { } }

    /// <param name="overview">The host view the map is built from.</param>
    Task<GraphContribution> ContributeAsync(HostOverview overview, CancellationToken cancellationToken);
}

/// <summary>The map with every contribution in it.</summary>
/// <param name="Problems">What was left out and why. The map is still usable.</param>
public sealed record ComposedGraph(LabGraph Graph, IReadOnlyList<string> Problems);

/// <summary>
/// Builds the overview map from the host view and the features' contributions. A contributor that fails, is
/// slow or returns something that does not fit costs only its own nodes, never the map.
/// </summary>
public sealed class GraphComposer(
    IReadOnlyList<IGraphContributor> contributors, IAccessPolicy access, TimeSpan? contributorTimeout = null)
{
    private readonly TimeSpan _timeout = contributorTimeout ?? TimeSpan.FromSeconds(3);

    /// <summary>One of the contributors has something new. Raised on whatever thread it uses.</summary>
    public event Action? Changed
    {
        add { foreach (var contributor in contributors) contributor.Changed += value; }
        remove { foreach (var contributor in contributors) contributor.Changed -= value; }
    }

    public Task<ComposedGraph> ComposeAsync(HostOverview overview, CancellationToken cancellationToken = default) =>
        AddToAsync(LabGraphBuilder.Build(overview), overview, cancellationToken);

    /// <summary>
    /// The map of one lab, see <see cref="LabGraphBuilder.BuildForLab"/>. Of what the features add, it has only what
    /// belongs to the lab: the networks its machines are in, and what stands in its group.
    /// </summary>
    public async Task<ComposedGraph> ComposeForLabAsync(HostOverview overview, string labName, CancellationToken cancellationToken = default)
    {
        if (LabGraphBuilder.OnlyLab(overview, labName) is not { } scoped) return new ComposedGraph(new LabGraph(), []);

        var map = await AddToAsync(LabGraphBuilder.BuildLab(scoped), scoped, cancellationToken);
        var networks = map.Graph.FindNetworks();
        var inGroup = map.Graph.Nodes.Where(n => n.Cluster == scoped.Labs[0].Name).Select(n => n.Id).ToList();
        var kept = inGroup.Concat(inGroup.SelectMany(id => networks[id])).ToHashSet(StringComparer.Ordinal);

        return map with
        {
            Graph = new LabGraph
            {
                Nodes = map.Graph.Nodes.Where(n => kept.Contains(n.Id)).ToList(),
                Edges = map.Graph.Edges.Where(e => kept.Contains(e.FromId) && kept.Contains(e.ToId)).ToList(),
            },
        };
    }

    private async Task<ComposedGraph> AddToAsync(LabGraph graph, HostOverview overview, CancellationToken cancellationToken)
    {
        var problems = new List<string>();

        var asked = contributors.Where(c => access.CanView(c.Area)).ToList();
        var answers = await Task.WhenAll(asked.Select(c => AskAsync(c, overview, cancellationToken)));

        for (var i = 0; i < asked.Count; i++)
        {
            var title = AreaCatalog.Get(asked[i].Area).Title;
            var (contribution, error) = answers[i];

            if (error is not null) problems.Add($"{title} is missing from the map: {error}");
            else graph = Merge(graph, contribution!, title, problems);
        }

        return new ComposedGraph(graph, problems);
    }

    private async Task<(GraphContribution? Contribution, string? Error)> AskAsync(
        IGraphContributor contributor, HostOverview overview, CancellationToken cancellationToken)
    {
        try
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var work = Task.Run(() =>
            {
                started.SetResult();
                return contributor.ContributeAsync(overview, cancellationToken);
            }, cancellationToken);

            // On a busy computer it can take seconds until a thread is free. That time is not the contributor's.
            await started.Task.WaitAsync(cancellationToken);
            return (await work.WaitAsync(_timeout, cancellationToken), null);
        }
        catch (TimeoutException)
        {
            return (null, "it took too long to answer.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>
    /// Adds a contribution. A node whose id is taken is left out, and so is an edge with an end that is not on
    /// the map: the renderers index nodes by id and would read past their data.
    /// </summary>
    private static LabGraph Merge(LabGraph graph, GraphContribution contribution, string title, List<string> problems)
    {
        var ids = graph.Nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var nodes = graph.Nodes.ToList();

        foreach (var node in contribution.Nodes)
        {
            if (ids.Add(node.Id)) nodes.Add(node);
            else problems.Add($"{title} added '{node.Label}' with an id that is already on the map ({node.Id}).");
        }

        var edges = graph.Edges.ToList();

        foreach (var edge in contribution.Edges)
        {
            if (ids.Contains(edge.FromId) && ids.Contains(edge.ToId)) edges.Add(edge);
            else problems.Add($"{title} added a connection to something that is not on the map ({edge.FromId} to {edge.ToId}).");
        }

        return new LabGraph { Nodes = nodes, Edges = edges };
    }
}
