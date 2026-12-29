using LabManager.App.Features;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace LabManager.App.Views;

/// <summary>
/// Keeps links fresh while a page shows them: reads when the page opens, every minute while the window can be seen, and
/// when the page asks for it. Everything here is used on the UI thread.
/// </summary>
/// <param name="read">Reads what the page shows. It is never called again before it has ended.</param>
/// <param name="changed">Draws the page.</param>
internal sealed class LinkWatch(FrameworkElement page, Func<CancellationToken, Task> read, Action changed)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private DispatcherQueueTimer? _timer;
    private CancellationTokenSource? _open;
    private bool _readAgain;

    public bool IsBusy { get; private set; }

    /// <summary>Why the last read failed, or null.</summary>
    public string? Error { get; private set; }

    public void Start()
    {
        _open = new CancellationTokenSource();
        HybridFeature.Links.Updated += OnUpdated;

        _timer = page.DispatcherQueue.CreateTimer();
        _timer.Interval = Interval;
        _timer.Tick += (_, _) =>
        {
            if (page.XamlRoot is { IsHostVisible: true }) Refresh();
        };
        _timer.Start();
        Refresh();
    }

    public void Stop()
    {
        HybridFeature.Links.Updated -= OnUpdated;
        _timer?.Stop();
        _open?.Cancel();
        _open = null;
    }

    public async void Refresh()
    {
        if (_open is not { } open) return;
        if (IsBusy)
        {
            // The read that is under way may have missed the change this call is about.
            _readAgain = true;
            return;
        }

        IsBusy = true;
        changed();
        try
        {
            do
            {
                _readAgain = false;
                await read(open.Token);
                Error = null;
            }
            while (_readAgain && !open.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (open.IsCancellationRequested)
        {
            // The user left the page.
        }
        catch (Exception ex)
        {
            App.Log($"Reading links failed: {ex}");
            Error = ex.Message;
        }

        IsBusy = false;
        if (_open == open) changed();
    }

    private void OnUpdated(object? sender, EventArgs e) => page.DispatcherQueue.TryEnqueue(() =>
    {
        if (_open is not null) changed();
    });
}
