using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Hybrid;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// One link: both ends with the tunnel between them, the plan that is working on it, what is wrong with it and what can be done,
/// its settings, and what belongs to it. The parameter is the id of the link.
/// </summary>
public sealed partial class LinkDetailPage : Page
{
    private const double WideEnoughForBothEnds = 860;

    /// <summary>What was found out about each link, so coming back to the page does not start over.</summary>
    private static readonly Dictionary<Guid, LinkReport> Reports = [];

    private static readonly TimeSpan ReportLasts = TimeSpan.FromMinutes(5);

    private readonly LinkWatch _watch;
    private readonly DateTimeOffset _openedAt = DateTimeOffset.UtcNow;
    private Guid _id;
    private LinkPrices? _prices;

    /// <summary>True until the checks have run: when the page opens, after a plan, and when the user asks.</summary>
    private bool _mustCheck;

    /// <summary>What the checks are looking at now, or null.</summary>
    private string? _checking;

    private LinkReport? _shown;

    public LinkDetailPage()
    {
        InitializeComponent();
        _watch = new LinkWatch(this, ReadAsync, Render);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        Guid.TryParse(e.Parameter as string, out _id);
        _mustCheck = Report is not { } known || DateTimeOffset.Now - known.Diagnosis.At > ReportLasts;
        App.Jobs.Updated += OnJobsUpdated;
        AppServices.Access.Changed += OnLevelChanged;
        OnJobsUpdated();
        _watch.Start();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        App.Jobs.Updated -= OnJobsUpdated;
        AppServices.Access.Changed -= OnLevelChanged;
        _watch.Stop();
    }

    private LinkEntry? Entry => HybridFeature.Links.Latest.Find(_id);

    private LinkReport? Report => Reports.GetValueOrDefault(_id);

    // ---- Reading ----

    private async Task ReadAsync(CancellationToken ct)
    {
        var list = await Task.Run(() => HybridFeature.Links.ListAsync(ct), ct);
        if (list.Find(_id) is not { } entry)
        {
            // It was removed, unless its first plan has only just started: the first step puts it into the list.
            if (LinkActions.RunningOn(_id) is null && !LinkActions.IsStarting(_id)) App.NavigateTo("Links");
            return;
        }

        _prices ??= await HybridFeature.Links.GetPricesAsync(entry.Link.Azure.Location, ct);
        if (!entry.IsOurs || LinkActions.RunningOn(_id) is not null) return;

        if (!_mustCheck && Report is { } known)
        {
            list = await Task.Run(() => HybridFeature.Links.ReadTunnelsAsync(_id, ct), ct);

            // When the tunnel came up or went down since, what was found then no longer holds.
            if (list.Find(_id)?.IsUp is not { } isUp || isUp == known.Diagnosis.IsConnected) return;
        }

        try
        {
            _checking = "Looking at both ends";
            Render();
            Reports[_id] = await Task.Run(() => HybridFeature.Links.DiagnoseAsync(entry, text => DispatcherQueue.TryEnqueue(() =>
            {
                if (_checking is null) return;
                _checking = text;
                RenderChecks(entry);
            }), ct), ct);
            _mustCheck = false;
        }
        finally
        {
            _checking = null;
        }
    }

    // ---- Drawing ----

    private void Render()
    {
        Header.IsBusy = _watch.IsBusy;
        if (_watch.Error is { } error) ProblemBar.Message(InfoBarSeverity.Error, "The link could not be read", error);
        else ProblemBar.IsOpen = false;

        if (Entry is not { } entry) return;

        Header.Title = entry.Link.Name;
        Header.Summary = Describe(entry);
        StatePill.Look = LinkActions.LookOf(entry);
        StatePill.Visibility = Show.If(true);
        LinkButtons.Actions = LinkActions.For(entry, () => XamlRoot);

        RenderEnds(entry);
        RenderChecks(entry);

        SettingFacts.Facts = LinkFactLists.OfSettings(entry, Report?.Facts, _prices);
        OwnedFacts.Facts = entry.Record is { } record ? LinkFactLists.OfOwned(record) : null;
        OwnedPanel.Visibility = Show.IfAny(entry.Record);
        OwnedColumn.Width = new GridLength(entry.Record is null ? 0 : 1, GridUnitType.Star);
        SettingsPanel.Visibility = Show.If(true);
    }

    private static string Describe(LinkEntry entry)
    {
        var network = ResourceIds.NameOf(entry.Link.Azure.VirtualNetworkId);
        return entry.Doubt is { } doubt ? $"A connection of {network}. {doubt} Lab Manager only shows it."
            : !entry.IsOurs ? $"A connection of {network} that ends somewhere else. Lab Manager only shows it."
            : entry.Link.Labs.Count > 0 ? $"{string.Join(", ", entry.Link.Labs)} on this host and {network} in Azure"
            : $"This host and {network} in Azure";
    }

    private void RenderEnds(LinkEntry entry)
    {
        var gateway = entry.Link.HyperV.Gateway;
        HyperVEnd.Title = gateway?.Name ?? (entry.IsOurs ? "Your router" : "Other end");
        HyperVEnd.Subtitle = entry.IsOurs ? "On this side" : "Not on this host";
        HyperVPill.Look = LinkActions.HyperVLookOf(entry);
        HyperVFacts.Facts = LinkFactLists.OfHyperV(entry);

        AzureEnd.Title = ResourceIds.NameOf(entry.Link.Azure.GatewayId);
        AzureEnd.Subtitle = "VPN gateway in Azure";
        AzurePill.Look = LinkActions.AzureLookOf(entry);
        AzureFacts.Facts = LinkFactLists.OfAzure(entry, Report?.Facts.Network.Value);

        VisualStateManager.GoToState(this, entry.IsUp switch { true => "Up", false when !entry.IsUnfinished => "Down", _ => "Unknown" }, useTransitions: false);
        var traffic = LinkFactLists.Traffic(entry);
        FromAzureText.Text = traffic is { } from ? $"{Format.Bytes(from.FromAzure)} from Azure" : "";
        ToAzureText.Text = traffic is { } to ? $"{Format.Bytes(to.ToAzure)} to Azure" : "";
        AutomationProperties.SetName(TunnelSign, $"Tunnel: {entry.StatusText}");
        EndsPanel.Visibility = Show.If(true);
    }

    private void RenderChecks(LinkEntry entry)
    {
        var job = LinkActions.RunningOn(_id);
        var report = job is null ? Report : null;

        ChecksPanel.Visibility = Show.If(entry.IsOurs);
        CheckButton.Visibility = Show.If(entry.IsOurs && job is null);
        CheckButton.IsEnabled = _checking is null;

        WaitingText.Text = job is not null ? "A plan is working on this link. The checks start again when it is done."
            : _checking is not null ? $"{_checking}…"
            : report is null ? "The link was not checked yet." : "";
        WaitingRing.IsActive = _checking is not null;
        WaitingRing.Visibility = Show.If(_checking is not null);
        WaitingPanel.Visibility = Show.If(WaitingText.Text.Length > 0);

        // The likeliest cause is the first line below, so it is not said twice.
        ChecksHeader.Description = report is null ? ""
            : $"{(report.Diagnosis.Cause is null ? report.Diagnosis.Summary : "What is most likely wrong comes first.")} Checked {Format.When(report.Diagnosis.At)}.";
        if (ReferenceEquals(report, _shown)) return;

        _shown = report;
        CheckList.ItemsSource = report is null ? null : ItemsOf(report);
    }

    /// <summary>What needs a look comes first. Within that, the order tells what depends on what.</summary>
    private List<LinkCheckItem> ItemsOf(LinkReport report)
    {
        var diagnosis = report.Diagnosis;

        // The button at the top repairs every problem. For the only one, a second button would do the same. And when
        // something explains why the tunnel is down, it comes up with the repair of that.
        bool CanRepair(LinkCheck check) => check.Repair != LinkAspects.None && (check.Id != LinkDiagnosis.TunnelId || check == diagnosis.Cause);
        var hasSeveral = diagnosis.Problems.Count(CanRepair) > 1;

        Func<Task>? RepairOf(LinkCheck check) =>
            CanRepair(check) && (check.Result == CheckResult.Warning || (check.Result == CheckResult.Problem && hasSeveral))
                ? () => LinkActions.RepairAsync(report.Entry, () => XamlRoot, check.Repair) : null;

        return [.. diagnosis.Checks.Where(c => c.Result != CheckResult.NotUsed)
            .OrderBy(c => c.Result switch { CheckResult.Problem => 0, CheckResult.Warning => 1, CheckResult.NotChecked => 2, _ => 3 })
            .Select(c => new LinkCheckItem(c, c == diagnosis.Cause, RepairOf(c)))];
    }

    // ---- The plan that works on the link ----

    /// <summary>Every second while a job runs, so only what changes is drawn.</summary>
    private void OnJobsUpdated()
    {
        // One that ended while the page is open stays, so its result can be read here.
        var job = App.Jobs.Jobs.FirstOrDefault(j => (j.IsRunning || j.Ended >= _openedAt) && LinkActions.IsAbout(j, _id));

        if (job is not null && Entry is null)
        {
            Header.Title = job.Title;
            _watch.Refresh();
        }

        if (job?.JobId != Job.JobId)
        {
            Job.JobId = job?.JobId;
            JobCard.Visibility = Show.IfAny(job);
            Render();
        }
        else if (job is { IsRunning: true } && Entry is { } entry)
        {
            StatePill.Look = LinkActions.LookOf(entry);
        }
    }

    private void OnJobFinished(object? sender, JobSnapshot job)
    {
        Reports.Remove(_id);
        CheckAgain();
    }

    // ---- Events ----

    private void OnCheckClick(object sender, RoutedEventArgs e) => CheckAgain();

    /// <summary>What could not be looked at before may be possible now.</summary>
    private void OnLevelChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(CheckAgain);

    private void CheckAgain()
    {
        _mustCheck = true;
        _watch.Refresh();
    }

    private void OnEndsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var isWide = e.NewSize.Width >= WideEnoughForBothEnds;

        TunnelColumn.Width = new GridLength(isWide ? 180 : 0);
        AzureColumn.Width = isWide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(Tunnel, isWide ? 1 : 0);
        Grid.SetRow(Tunnel, isWide ? 0 : 1);
        Grid.SetColumn(AzureEnd, isWide ? 2 : 0);
        Grid.SetRow(AzureEnd, isWide ? 0 : 2);
    }
}
