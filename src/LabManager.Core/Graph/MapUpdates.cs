namespace LabManager.Core.Graph;

/// <summary>
/// Decides when a page builds its map, and which result it shows: one build for everything that is reported within a
/// short time, and never an older map over a newer one. Belongs to one page and is used on the thread of that page.
/// </summary>
/// <param name="build">Builds the map from what is known now.</param>
/// <param name="show">Puts it on the page.</param>
/// <param name="calm">Waits for more reports, for <see cref="SoonAsync"/>. A second when it is not given.</param>
public sealed class MapUpdates(
    Func<CancellationToken, Task<ComposedGraph>> build, Func<ComposedGraph, Task> show, Func<CancellationToken, Task>? calm = null)
{
    private readonly Func<CancellationToken, Task> _calm = calm ?? (cancellationToken => Task.Delay(TimeSpan.FromSeconds(1), cancellationToken));
    private bool _isWaiting;
    private int _started;
    private int _shown;

    /// <summary>Builds the map and shows it, unless a build that started later was faster.</summary>
    public async Task NowAsync(CancellationToken cancellationToken)
    {
        var number = ++_started;
        ComposedGraph map;

        try
        {
            map = await build(cancellationToken);
        }
        catch (Exception) when (number < _shown)
        {
            return;
        }

        if (number < _shown) return;

        _shown = number;
        await show(map);
    }

    /// <summary>Does the same after a moment, once for everybody who asks until then.</summary>
    public async Task SoonAsync(CancellationToken cancellationToken)
    {
        if (_isWaiting) return;

        _isWaiting = true;
        try
        {
            await _calm(cancellationToken);
        }
        finally
        {
            _isWaiting = false;
        }

        await NowAsync(cancellationToken);
    }
}
