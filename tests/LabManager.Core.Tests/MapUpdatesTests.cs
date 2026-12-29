using LabManager.Core.Graph;

namespace LabManager.Core.Tests;

public class MapUpdatesTests
{
    private readonly List<TaskCompletionSource<ComposedGraph>> _builds = [];
    private readonly List<string> _shown = [];

    /// <summary>Every build waits until the test finishes it.</summary>
    private MapUpdates Updates(TimeSpan? calm = null) => new(
        _ =>
        {
            _builds.Add(new TaskCompletionSource<ComposedGraph>());
            return _builds[^1].Task;
        },
        map =>
        {
            _shown.Add(map.Graph.Nodes[0].Label);
            return Task.CompletedTask;
        },
        calm);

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
        var updates = Updates(TimeSpan.FromMilliseconds(50));

        var first = updates.SoonAsync(default);
        await Task.WhenAll(updates.SoonAsync(default), updates.SoonAsync(default));
        Assert.Empty(_builds);

        while (_builds.Count == 0) await Task.Delay(10);
        Finish(0, "together");
        await first;

        var later = updates.SoonAsync(default);
        while (_builds.Count == 1) await Task.Delay(10);
        Finish(1, "later");
        await later;

        Assert.Equal(["together", "later"], _shown);
    }

    [Fact]
    public async Task LeavingThePageWhileItWaits_BuildsNothing_AndTheNextReportIsHeard()
    {
        var updates = Updates(TimeSpan.FromMilliseconds(50));
        using var page = new CancellationTokenSource();

        var waiting = updates.SoonAsync(page.Token);
        await page.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Empty(_builds);

        var next = updates.SoonAsync(default);
        while (_builds.Count == 0) await Task.Delay(10);
        Finish(0, "again");
        await next;

        Assert.Equal(["again"], _shown);
    }
}
