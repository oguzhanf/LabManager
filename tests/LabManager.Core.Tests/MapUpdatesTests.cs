using LabManager.Core.Graph;

namespace LabManager.Core.Tests;

public class MapUpdatesTests
{
    private readonly TaskCompletionSource<ComposedGraph>[] _builds = [new(), new(), new()];
    private readonly TaskCompletionSource _calm = new();
    private readonly List<string> _shown = [];
    private int _started;

    /// <summary>The test says when it is calm and when a build is finished, also before the build starts. So nothing depends on time.</summary>
    private MapUpdates Updates() => new(
        _ => _builds[_started++].Task,
        map =>
        {
            _shown.Add(map.Graph.Nodes[0].Label);
            return Task.CompletedTask;
        },
        _calm.Task.WaitAsync);

    private void Finish(int build, string label) => _builds[build].SetResult(new ComposedGraph(
        new LabGraph { Nodes = [new GraphNode { Id = label, Kind = GraphNodeKind.Lab, Label = label }] }, []));

    [Fact]
    public async Task ASlowOlderBuild_NeverReplacesTheNewerMap_AlsoNotWithItsError()
    {
        var updates = Updates();
        Task[] all = [updates.NowAsync(default), updates.NowAsync(default), updates.NowAsync(default)];

        Finish(2, "newest");
        Finish(0, "oldest");
        _builds[1].SetException(new InvalidOperationException("too late to matter"));
        await Task.WhenAll(all);

        Assert.Equal(["newest"], _shown);
    }

    [Fact]
    public async Task BuildsThatFinishInOrder_AreAllShown_SoAMapThatChangesOftenStillMoves()
    {
        var updates = Updates();
        Task[] all = [updates.NowAsync(default), updates.NowAsync(default)];

        Finish(0, "first");
        Finish(1, "second");
        await Task.WhenAll(all);

        Assert.Equal(["first", "second"], _shown);
    }

    [Fact]
    public async Task SeveralReportsAtOnce_AreOneBuild_AndALaterOneIsAnother()
    {
        var updates = Updates();

        var first = updates.SoonAsync(default);
        await Task.WhenAll(updates.SoonAsync(default), updates.SoonAsync(default));
        Assert.Equal(0, _started);

        _calm.SetResult();
        Finish(0, "together");
        await first;

        Finish(1, "later");
        await updates.SoonAsync(default);

        Assert.Equal(["together", "later"], _shown);
    }

    [Fact]
    public async Task LeavingThePageWhileItWaits_BuildsNothing_AndTheNextReportIsHeard()
    {
        var updates = Updates();
        using var page = new CancellationTokenSource();

        var waiting = updates.SoonAsync(page.Token);
        await page.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, _started);

        _calm.SetResult();
        Finish(0, "again");
        await updates.SoonAsync(default);

        Assert.Equal(["again"], _shown);
    }
}
