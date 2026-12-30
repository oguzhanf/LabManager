using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>What needs attention, what is running, and how much room is left. Shows what is already known, and follows it.</summary>
public sealed partial class HomePage : Page
{
    private const double WideEnoughForTwoColumns = 900;
    private const double WideEnoughForFourCards = 760;
    private const int MostLabs = 8;
    private const int MostJobs = 6;

    /// <summary>A job that failed longer ago no longer says anything about today.</summary>
    private static readonly TimeSpan FailedJobMatters = TimeSpan.FromDays(3);

    private readonly ObservableCollection<AttentionRow> _attention = [];

    /// <summary>
    /// Waits a moment when a feature reports something. Others may report as well, and a feature that reports each
    /// time it is asked must not keep this page busy.
    /// </summary>
    private readonly DispatcherQueueTimer _calm;

    public HomePage()
    {
        InitializeComponent();
        AttentionList.ItemsSource = _attention;

        _calm = DispatcherQueue.CreateTimer();
        _calm.Interval = TimeSpan.FromSeconds(1);
        _calm.IsRepeating = false;
        _calm.Tick += (_, _) => AskFeatures();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        App.Host.Updated += Render;
        App.Host.MinutePassed += AskFeatures;
        AppServices.Map.Changed += OnFeatureChanged;
        App.Jobs.Updated += RenderJobs;
        App.Jobs.Finished += OnJobFinished;
        AppServices.Capabilities.StatusChanged += OnCapabilityChanged;
        AppServices.Access.Changed += OnLevelChanged;
        Render();
        RenderJobs();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        App.Host.Updated -= Render;
        App.Host.MinutePassed -= AskFeatures;
        AppServices.Map.Changed -= OnFeatureChanged;
        _calm.Stop();
        App.Jobs.Updated -= RenderJobs;
        App.Jobs.Finished -= OnJobFinished;
        AppServices.Capabilities.StatusChanged -= OnCapabilityChanged;
        AppServices.Access.Changed -= OnLevelChanged;
    }

    private void OnJobFinished(JobSnapshot job) => Render();

    private void OnCapabilityChanged(object? sender, CapabilityStatus status) => DispatcherQueue.TryEnqueue(Render);

    private void OnLevelChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(Render);

    /// <summary>A feature has something new for the map, and perhaps for the list here. It says so on a thread of its own.</summary>
    private void OnFeatureChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_calm.IsRunning) _calm.Start();
    });

    // ---- What there is ----

    private void Render()
    {
        var access = AppServices.Access;
        var (seesLabs, seesMachines) = (access.CanView(CapabilityArea.Labs), access.CanView(CapabilityArea.Machines));

        NewLabButton.Visibility = Show.If(seesLabs);
        NewLabButton.IsEnabled = access.CanManage(CapabilityArea.Labs);
        MapButton.Visibility = Show.If(seesMachines);
        LabCard.Visibility = LabSection.Visibility = Show.If(seesLabs);
        MachineCard.Visibility = MemoryCard.Visibility = DiskCard.Visibility = Show.If(seesMachines);
        AreaList.ItemsSource = AreaCatalog.All.Select(a => new AreaTile(a)).ToList();

        if (App.Host.Current is not { } host) return;

        Header.IsBusy = false;
        Header.Summary = Summarize(host);
        RenderMetrics(host);

        LabList.ItemsSource = host.Labs.OrderBy(l => l.Health == LabHealth.Healthy ? 0 : 1).Take(MostLabs).Select(l => new LabTile(l)).ToList();
        NoLabs.Visibility = Show.If(host.Labs.Count == 0);
        RenderAttention(host);
    }

    private static string Summarize(HostOverview host)
    {
        var labs = Format.Count(host.Labs.Count, "lab");
        var inAzure = host.DistinctMachines.Count(m => m.Platform == LabPlatform.Azure);
        var here = Format.Count(host.DistinctMachines.Count - inAzure, "machine");
        return inAzure == 0 ? $"{labs} and {here} on this computer." : $"{labs}, {here} on this computer and {inAzure} in Azure.";
    }

    private void RenderMetrics(HostOverview host)
    {
        var healthy = host.Labs.Count(l => l.Health == LabHealth.Healthy);
        LabCard.Value = host.Labs.Count.ToString();
        LabCard.Note = host.Labs.Count == 0 ? "None defined yet" : healthy == host.Labs.Count ? "All healthy" : $"{healthy} healthy";

        var machines = host.DistinctMachines;
        var missing = machines.Count(m => m.IsMissing);
        var inAzure = machines.Count(m => m.Azure is not null);
        MachineCard.Value = host.HostStateKnown ? machines.Count(m => m.State == VmState.Running).ToString() : "–";
        MachineCard.Note = host.HostStateKnown
            ? $"of {machines.Count(m => m.Host is not null)} on this host" + (inAzure > 0 ? $" and {inAzure} in Azure" : "") + (missing > 0 ? $", {missing} only defined" : "")
            : "Hyper-V does not answer";

        if (host.Host is not { } info) return;

        MemoryCard.Value = Format.Bytes(info.AvailableMemoryBytes);
        MemoryCard.Note = $"of {Format.Bytes(info.TotalMemoryBytes)}, {info.LogicalProcessorCount} logical processors";
        MemoryCard.Used = info.TotalMemoryBytes > 0 ? 1 - (double)info.AvailableMemoryBytes / info.TotalMemoryBytes : null;

        // The drive that new machines go to.
        var drive = Path.GetPathRoot(info.VirtualHardDiskPath)?.TrimEnd('\\');
        if ((info.Volumes.FirstOrDefault(v => v.Name.Equals(drive, StringComparison.OrdinalIgnoreCase)) ?? info.Volumes.MaxBy(v => v.FreeBytes)) is not { } volume) return;
        DiskCard.Value = Format.Bytes(volume.FreeBytes);
        DiskCard.Note = $"of {Format.Bytes(volume.TotalBytes)} on {volume.Name}" + (volume.Name.Equals(drive, StringComparison.OrdinalIgnoreCase) ? ", where new disks go" : "");
        DiskCard.Used = volume.TotalBytes > 0 ? 1 - (double)volume.FreeBytes / volume.TotalBytes : null;
    }

    // ---- What needs attention ----

    private void AskFeatures()
    {
        if (App.Host.Current is { } host) RenderAttention(host);
    }

    private void RenderAttention(HostOverview host)
    {
        var found = FindAttention(host)
            .Where(i => AppServices.Catalog.FindPage(i.PageTag) is { } page && AppServices.Access.CanView(page.Area))
            .OrderByDescending(i => i.Level)
            .ToList();

        _attention.Sync(found, AttentionRow.IsSame, i => new AttentionRow(i), (row, i) => row.Update(i));
        AttentionHeader.Title = found.Count > 0 ? $"Needs attention ({found.Count})" : "Needs attention";

        var checking = AppServices.Capabilities.Current.Any(s => s.CheckedAt is null && s.State != ReadinessState.Off);
        NothingPanel.Visibility = Show.If(found.Count == 0);
        NothingPill.Kind = checking ? StatusKind.Progress : StatusKind.Success;
        NothingText.Text = checking ? "Checking what works on this computer" : "Nothing. Everything Lab Manager looks at is in order.";
    }

    private static IEnumerable<AttentionItem> FindAttention(HostOverview host)
    {
        if (AppServices.Access.Problem is { } problem)
            yield return new(AttentionLevel.Problem, "The saved access levels are not in force", problem, "Open", "Capabilities");

        // Something that waits for another item of this list is not listed itself.
        var capabilities = AppServices.Capabilities.NeedAttention.Where(s => s.State != ReadinessState.Blocked).ToList();
        foreach (var status in capabilities)
            yield return new(status.State == ReadinessState.NeedsSetup ? AttentionLevel.Problem : AttentionLevel.Hint,
                $"{status.Definition.Title}: {Status.Of(status.State).Text.ToLowerInvariant()}", status.Report.Summary,
                status.Report.Fixes.Count > 0 ? "Set up" : "Open", "Capabilities", status.Definition.Id);

        if (App.Host.HyperVError is { } hyperV && capabilities.All(s => s.Definition.Id != MachinesFeature.HyperV))
            yield return new(AttentionLevel.Problem, "Hyper-V does not answer", hyperV, "Open", "Capabilities", MachinesFeature.HyperV);
        if (App.Host.LabStoreError is { } store)
            yield return new(AttentionLevel.Problem, "The lab definitions could not be read", store, "Open", "Capabilities", LabCapabilities.Definitions);

        foreach (var job in JobHistory.Unresolved(App.Jobs.Jobs, DateTimeOffset.Now, FailedJobMatters))
            yield return new(AttentionLevel.Warning,
                job.Status == JobStatus.Failed ? $"{job.Title} failed" : $"{job.Title} was interrupted",
                job.ErrorMessage is { Length: > 0 } error ? error : "Look at what it left behind before you start it again.",
                "Open job", "Jobs", job.JobId);

        foreach (var item in HostAttention.Find(host)) yield return item;
        foreach (var item in FeatureModules.All.SelectMany(m => m.GetAttentionItems())) yield return item;
    }

    // ---- Jobs ----

    private void RenderJobs()
    {
        var running = App.Jobs.Running.Select(j => j.JobId).ToList();
        if (RunningList.ItemsSource is not List<string> shown || !shown.SequenceEqual(running)) RunningList.ItemsSource = running;

        var finished = App.Jobs.Jobs.Where(j => j.IsFinished).OrderByDescending(j => j.Ended).Take(MostJobs).ToList();
        if (JobList.ItemsSource is not List<JobTile> tiles || !tiles.Select(t => t.JobId).SequenceEqual(finished.Select(j => j.JobId)))
            JobList.ItemsSource = finished.Select(j => new JobTile(j)).ToList();
        NoJobs.Visibility = Show.If(running.Count == 0 && finished.Count == 0);
    }

    // ---- Layout ----

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var fourCards = e.NewSize.Width >= WideEnoughForFourCards;
        FrameworkElement[] cards = [LabCard, MachineCard, MemoryCard, DiskCard];
        for (var i = 0; i < cards.Length; i++)
        {
            Grid.SetColumn(cards[i], fourCards ? i : i % 2 * 2);
            Grid.SetColumnSpan(cards[i], fourCards ? 1 : 2);
            Grid.SetRow(cards[i], fourCards ? 0 : i / 2);
        }

        var twoColumns = e.NewSize.Width >= WideEnoughForTwoColumns;
        Grid.SetColumnSpan(MainStack, twoColumns ? 1 : 2);
        Grid.SetColumn(SideStack, twoColumns ? 1 : 0);
        Grid.SetColumnSpan(SideStack, twoColumns ? 1 : 2);
        Grid.SetRow(SideStack, twoColumns ? 0 : 1);
    }

    // ---- Clicks ----

    private void OnNewLabClick(object sender, RoutedEventArgs e) => App.NavigateTo("NewLab");

    private void OnMapClick(object sender, RoutedEventArgs e) => App.NavigateTo("Map");

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        Header.IsBusy = true;
        await App.Host.RefreshAllAsync();
        Header.IsBusy = false;
    }

    private void OnLabsClick(object sender, RoutedEventArgs e) => App.NavigateTo("Labs");

    private void OnMachinesClick(object sender, RoutedEventArgs e) => App.NavigateTo("Machines");

    private void OnCapacityClick(object sender, RoutedEventArgs e) => App.NavigateTo("Capabilities", MachinesFeature.Capacity);

    private void OnJobsClick(object sender, RoutedEventArgs e) => App.NavigateTo("Jobs");

    private void OnCapabilitiesClick(object sender, RoutedEventArgs e) => App.NavigateTo("Capabilities");

    private void OnLabClick(object sender, ItemClickEventArgs e) => App.NavigateTo("LabDetail", ((LabTile)e.ClickedItem).Name);

    private void OnJobClick(object sender, ItemClickEventArgs e) => App.NavigateTo("Jobs", ((JobTile)e.ClickedItem).JobId);

    private void OnAreaClick(object sender, ItemClickEventArgs e) => App.NavigateTo("Capabilities", ((AreaTile)e.ClickedItem).Area.ToString());
}
