using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Automation;
using LabManager.Core.Capabilities;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// What works on this computer, why not when it does not, and what the app may do in each area.
///
/// The parameter is an area ("Azure") or a capability id ("labs.automatedlab"): the page then scrolls to it.
/// </summary>
public sealed partial class CapabilitiesPage : Page
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);

    private readonly List<AreaItem> _areas;
    private bool _checking;

    public CapabilitiesPage()
    {
        InitializeComponent();

        _areas = AreaCatalog.All.Select(a => new AreaItem(a)).ToList();
        foreach (var status in Service.Current)
            _areas.First(a => a.Area == status.Definition.Area).Capabilities.Add(new CapabilityItem(status));
        AreaList.ItemsSource = _areas;
    }

    private static CapabilityService Service => AppServices.Capabilities;

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        Service.StatusChanged += OnStatusChanged;
        AppServices.Access.Changed += OnLevelChanged;
        foreach (var status in Service.Current) Update(status);
        Render();

        if (e.Parameter is string wanted) Loaded += (_, _) => ScrollTo(wanted);

        var oldest = Service.Current.Min(s => s.CheckedAt ?? DateTimeOffset.MinValue);
        if (DateTimeOffset.UtcNow - oldest > StaleAfter) await CheckAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        Service.StatusChanged -= OnStatusChanged;
        AppServices.Access.Changed -= OnLevelChanged;
    }

    private async void OnCheckClick(object sender, RoutedEventArgs e) => await CheckAsync();

    private async Task CheckAsync()
    {
        if (_checking) return;

        _checking = Header.IsBusy = true;
        try
        {
            await Service.CheckAllAsync();
        }
        catch (Exception ex)
        {
            App.Log($"Checking the capabilities failed: {ex}");
        }
        finally
        {
            _checking = Header.IsBusy = false;
            Render();
        }
    }

    // ---- Changes, from any thread ----

    private void OnStatusChanged(object? sender, CapabilityStatus status) => DispatcherQueue.TryEnqueue(() =>
    {
        Update(status);
        Render();
    });

    private void OnLevelChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(async () =>
    {
        _areas.First(a => a.Area == e.Area).OnLevelChanged();
        Render();

        // It was not looked at while it was off.
        if (e.OldLevel == AccessLevel.Off) await CheckAsync();
    });

    private void Update(CapabilityStatus status)
    {
        foreach (var item in _areas.SelectMany(a => a.Capabilities))
        {
            if (item.Id == status.Definition.Id) item.Update(status);
            else item.OnOtherChanged();
        }
    }

    private void Render()
    {
        var all = Service.Current.Where(s => s.State != ReadinessState.Off).ToList();
        var ready = all.Count(s => s.State == ReadinessState.Ready);

        Header.Summary = $"What works on this computer, and what Lab Manager may do. {ready} of {all.Count} are ready.";
        AttentionItem.Text = $"Not fully working ({_areas.SelectMany(a => a.Capabilities).Count(c => c.NeedsAttention)})";
        ProblemBar.Message = AppServices.Access.Problem ?? "";
        ProblemBar.IsOpen = AppServices.Access.Problem is not null;

        foreach (var area in _areas) area.Filter(FilterBar.SelectedItem == AttentionItem);
    }

    private void OnFilterChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => Render();

    private void ScrollTo(string wanted)
    {
        var index = _areas.FindIndex(a =>
            a.Area.ToString().Equals(wanted, StringComparison.OrdinalIgnoreCase) || a.Capabilities.Any(c => c.Id == wanted));
        if (index < 0) return;

        if (_areas[index].Capabilities.FirstOrDefault(c => c.Id == wanted) is { } capability) capability.IsOpen = true;
        (AreaList.ContainerFromIndex(index) as FrameworkElement)?.StartBringIntoView(
            new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = false });
    }

    private void OnLinkClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is CapabilityItem { Link: { } link }) App.NavigateTo(link.PageTag, link.PageParameter);
    }

    // ---- Fixes ----

    private async void OnFixClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)?.Tag;
        if (((tag as CapabilityItem)?.Fix ?? (tag as FixItem)?.Fix) is not { } fix) return;

        if (await PlanFlow.ReviewAndApplyAsync(XamlRoot, fix.Title, fix.BuildPlanAsync) is not { } jobId) return;
        JobCard.Visibility = Visibility.Visible;
        FixProgress.JobId = jobId;
    }

    /// <summary>The capabilities are checked again by HostReadiness, also when this page is not open.</summary>
    private void OnFixFinished(object? sender, JobSnapshot job)
    {
        if (job.Status == JobStatus.Succeeded) JobCard.Visibility = Visibility.Collapsed;
    }
}
