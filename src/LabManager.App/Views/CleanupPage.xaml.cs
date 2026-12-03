using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Core.Cleanup;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// Scan, review, confirm, run. Scanning is read-only; the review step lists every
/// file, VM and switch an action would touch; irreversible actions stay locked
/// until their name is typed.
/// </summary>
public sealed partial class CleanupPage : Page
{
    private static readonly CleanupService Service = CleanupService.Shared;

    private List<CleanupFindingItem> _items = [];
    private List<CleanupReviewItem> _review = [];

    public CleanupPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ScanAsync();
    }

    private async void OnRescan(object sender, RoutedEventArgs e) => await ScanAsync();

    private async Task ScanAsync()
    {
        ShowPanel(FindingsPanel);
        Busy.Visibility = Visibility.Visible;
        StatusBar.IsOpen = false;
        RescanButton.IsEnabled = false;

        try
        {
            var (findings, hostAvailable) = await Service.ScanAsync();

            _items = findings.Select(f => new CleanupFindingItem(f)).ToList();
            GroupList.ItemsSource = _items.GroupBy(i => i.Source.Kind)
                .Select(g => new CleanupGroup(CleanupGroup.TitleFor(g.Key), CleanupGroup.BlurbFor(g.Key), g.ToList()))
                .ToList();

            var actionable = _items.Count(i => i.CanAct);
            SummaryText.Text = findings.Count == 0
                ? "Nothing to clean up."
                : $"{findings.Count} findings, {actionable} with proposed actions. Nothing changes until you review and confirm.";

            if (!hostAvailable)
            {
                StatusBar.Severity = InfoBarSeverity.Warning;
                StatusBar.Title = "Hyper-V could not be read";
                StatusBar.Message = "VM, disk, switch and adapter checks were skipped so nothing is judged from missing data.";
                StatusBar.IsOpen = true;
            }
        }
        catch (Exception ex)
        {
            App.Log($"Cleanup scan failed: {ex}");
            StatusBar.Severity = InfoBarSeverity.Error;
            StatusBar.Title = "Scan failed";
            StatusBar.Message = ex.Message;
            StatusBar.IsOpen = true;
        }
        finally
        {
            Busy.Visibility = Visibility.Collapsed;
            RescanButton.IsEnabled = true;
            OnSelectionChanged(this, new RoutedEventArgs());
        }
    }

    private void OnSelectionChanged(object sender, RoutedEventArgs e)
    {
        var count = _items.Where(i => i.IsSelected).Sum(i => i.Source.Actions.Count);
        SelectionText.Text = count == 0 ? "" : $"{count} actions selected";
        ReviewButton.IsEnabled = count > 0;
    }

    private void OnReview(object sender, RoutedEventArgs e)
    {
        try
        {
            var actions = _items.Where(i => i.IsSelected).SelectMany(i => i.Source.Actions).ToList();
            _review = Service.CreateExecutor().DryRun(actions).Select(d => new CleanupReviewItem(d)).ToList();
            ReviewList.ItemsSource = _review;
            RootsText.Text = "Cleanup may only change these folders:" + Environment.NewLine + string.Join(Environment.NewLine, Service.RootDescriptions);
            UpdateRunEnabled();
            ShowPanel(ReviewPanel);
        }
        catch (Exception ex)
        {
            App.Log($"Cleanup review failed: {ex}");
            StatusBar.Severity = InfoBarSeverity.Error;
            StatusBar.Title = "Could not prepare the review";
            StatusBar.Message = ex.Message;
            StatusBar.IsOpen = true;
        }
    }

    private void OnBack(object sender, RoutedEventArgs e) => ShowPanel(FindingsPanel);

    private void OnTypedChanged(object sender, TextChangedEventArgs e) => UpdateRunEnabled();

    private void UpdateRunEnabled() =>
        RunButton.IsEnabled = _review.Any(r => !r.IsBlocked) && _review.All(r => r.IsBlocked || r.IsConfirmed);

    private async void OnRun(object sender, RoutedEventArgs e)
    {
        RunButton.IsEnabled = false;
        Busy.Visibility = Visibility.Visible;

        try
        {
            var runnable = _review.Where(r => !r.IsBlocked).ToList();
            var typed = runnable.Where(r => r.NeedsTyping).ToDictionary(r => r.Action.Id, r => r.Typed);

            var report = await Service.CreateExecutor().ExecuteAsync(runnable.Select(r => r.Action), typed);

            var ok = report.Results.Count(r => r.Success);
            ResultTitle.Text = $"{ok} of {report.Results.Count} actions succeeded";
            LogText.Text = report.LogPath is null ? "The log could not be written." : $"Log: {report.LogPath}";
            ResultList.ItemsSource = report.Results.Select(r => new CleanupResultItem(r)).ToList();
            ShowPanel(ResultPanel);
        }
        catch (Exception ex)
        {
            App.Log($"Cleanup run failed: {ex}");
            StatusBar.Severity = InfoBarSeverity.Error;
            StatusBar.Title = "Cleanup failed";
            StatusBar.Message = ex.Message;
            StatusBar.IsOpen = true;
            UpdateRunEnabled();
        }
        finally
        {
            Busy.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowPanel(UIElement panel)
    {
        FindingsPanel.Visibility = panel == FindingsPanel ? Visibility.Visible : Visibility.Collapsed;
        ReviewPanel.Visibility = panel == ReviewPanel ? Visibility.Visible : Visibility.Collapsed;
        ResultPanel.Visibility = panel == ResultPanel ? Visibility.Visible : Visibility.Collapsed;
    }
}
