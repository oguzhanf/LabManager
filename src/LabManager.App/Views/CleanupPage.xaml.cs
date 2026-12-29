using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// Finds leftovers, shows exactly what removing them would touch, and removes what was confirmed. Looking only
/// reads. The review lists every file, machine and switch, and what cannot be undone stays locked until its name
/// is typed.
/// </summary>
public sealed partial class CleanupPage : Page
{
    private enum Step { Find, Review, Result }

    private static readonly CleanupService Service = CleanupService.Shared;

    private Step _step;
    private List<CleanupFindingItem> _findings = [];
    private List<CleanupReviewItem> _review = [];
    private bool _isBusy;

    public CleanupPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ScanAsync();
    }

    // ---- Steps ----

    private void Go(Step step)
    {
        _step = step;
        FindingsPanel.Visibility = Show.If(step == Step.Find);
        ReviewPanel.Visibility = Show.If(step == Step.Review);
        ResultPanel.Visibility = Show.If(step == Step.Result);
        RenderButtons();
    }

    private void RenderButtons()
    {
        var selected = _findings.Where(f => f.IsSelected).Sum(f => f.Source.Actions.Count);

        ScanButton.Visibility = Show.If(_step != Step.Review);
        SelectButton.Visibility = Show.If(_step == Step.Find && _findings.Any(f => f.IsSafe));
        BackButton.Visibility = Show.If(_step == Step.Review);
        NextButton.Visibility = Show.If(_step != Step.Result);
        NextButton.Content = _step == Step.Review ? "Run cleanup" : selected == 0 ? "Review" : $"Review ({selected})";
        NextButton.IsEnabled = !_isBusy && (_step == Step.Review
            ? _review.Any(r => !r.IsBlocked) && _review.All(r => r.IsBlocked || r.IsConfirmed)
            : selected > 0);
        ScanButton.IsEnabled = BackButton.IsEnabled = !_isBusy;
    }

    /// <summary>Runs one step. A failure is shown on the page, and the buttons work again.</summary>
    private async Task WorkAsync(string failed, Func<Task> work)
    {
        _isBusy = Header.IsBusy = true;
        NoteBar.IsOpen = false;
        RenderButtons();

        try
        {
            await work();
        }
        catch (Exception ex)
        {
            App.Log($"{failed}: {ex}");
            NoteBar.Message(InfoBarSeverity.Error, failed, ex.Message);
        }
        finally
        {
            _isBusy = Header.IsBusy = false;
            RenderButtons();
        }
    }

    private async void OnScanClick(object sender, RoutedEventArgs e) => await ScanAsync();

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        Header.Summary = FoundSummary;
        Go(Step.Find);
    }

    private async void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_step == Step.Find) await ReviewAsync();
        else await RunAsync();
    }

    // ---- 1. Find ----

    private string FoundSummary => _findings.Count == 0 ? ""
        : $"{Format.Count(_findings.Count, "finding")}, {_findings.Count(f => f.CanAct)} of them can be cleaned up. Nothing changes before you have reviewed it.";

    private Task ScanAsync()
    {
        Go(Step.Find);
        Header.Summary = "Looking for leftover labs, machines, disks, switches and files. This only reads.";
        Nothing.Visibility = Show.If(false);

        return WorkAsync("The search failed", async () =>
        {
            var (findings, isHostKnown) = await Service.ScanAsync();

            _findings = findings.Select(f => new CleanupFindingItem(f)).ToList();
            GroupList.ItemsSource = _findings.GroupBy(f => f.Source.Kind).Select(g => new CleanupGroup(g.Key, g.ToList())).ToList();
            Nothing.Visibility = Show.If(_findings.Count == 0);
            Header.Summary = FoundSummary;

            if (!isHostKnown)
                NoteBar.Message(InfoBarSeverity.Warning, "Hyper-V could not be read",
                    "Machines, disks, switches and adapters were left out, so that nothing is judged from missing data.");
        });
    }

    private void OnSelectionChanged(object sender, RoutedEventArgs e) => RenderButtons();

    private void OnSelectSafeClick(object sender, RoutedEventArgs e)
    {
        foreach (var finding in _findings.Where(f => f.IsSafe)) finding.IsSelected = true;
        RenderButtons();
    }

    // ---- 2. Review ----

    private Task ReviewAsync() => WorkAsync("The review could not be prepared", async () =>
    {
        var actions = _findings.Where(f => f.IsSelected).SelectMany(f => f.Source.Actions).ToList();
        _review = (await Task.Run(() => Service.DryRun(actions))).Select(d => new CleanupReviewItem(d)).ToList();

        ReviewList.ItemsSource = _review;
        RootsText.Text = "Cleanup can only change files in these folders:" + Environment.NewLine +
            string.Join(Environment.NewLine, Service.RootDescriptions);
        Header.Summary = "This is everything that will be touched. Nothing has changed yet." +
            (_review.Any(r => r.NeedsTyping) ? " Type the name below what cannot be undone." : "");
        Go(Step.Review);
    });

    private void OnTypedChanged(object sender, TextChangedEventArgs e)
    {
        // x:Bind writes the text back when the box loses the focus, which is too late for the button.
        if (sender is TextBox { DataContext: CleanupReviewItem item } box) item.Typed = box.Text;
        RenderButtons();
    }

    // ---- 3. Result ----

    private Task RunAsync() => WorkAsync("The cleanup failed", async () =>
    {
        var runnable = _review.Where(r => !r.IsBlocked).ToList();
        var report = await Service.ExecuteAsync(runnable.Select(r => r.Action),
            runnable.Where(r => r.NeedsTyping).ToDictionary(r => r.Action.Id, r => r.Typed));

        Header.Summary = $"{report.Results.Count(r => r.Success)} of {report.Results.Count} done. " +
            (report.LogPath is null ? "The log could not be written." : $"The log is {report.LogPath}.");
        ResultList.ItemsSource = report.Results.Select(r => new CleanupResultItem(r)).ToList();
        Go(Step.Result);
        await App.Host.RefreshAsync();
    });
}
