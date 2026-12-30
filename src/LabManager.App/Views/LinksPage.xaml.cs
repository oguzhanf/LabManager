using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Hybrid;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>Every link between this host and Azure with its state from both ends, and the other connections of the same gateways.</summary>
public sealed partial class LinksPage : Page
{
    private readonly ObservableCollection<LinkItem> _ours = [];
    private readonly ObservableCollection<LinkItem> _others = [];
    private readonly LinkWatch _watch;

    public LinksPage()
    {
        InitializeComponent();
        LinkList.ItemsSource = _ours;
        OtherList.ItemsSource = _others;
        _watch = new LinkWatch(this, ReadAsync, Render);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        App.Jobs.Updated += RefreshRows;
        App.Jobs.Finished += OnJobFinished;
        AppServices.Access.Changed += OnLevelChanged;
        _watch.Start();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        App.Jobs.Updated -= RefreshRows;
        App.Jobs.Finished -= OnJobFinished;
        AppServices.Access.Changed -= OnLevelChanged;
        _watch.Stop();
    }

    /// <summary>Azure first, because the gateway machines take several seconds longer.</summary>
    private static async Task ReadAsync(CancellationToken ct)
    {
        await Task.Run(() => HybridFeature.Links.ListAsync(ct), ct);
        await Task.Run(() => HybridFeature.Links.ReadTunnelsAsync(null, ct), ct);
    }

    private void Render()
    {
        Header.IsBusy = _watch.IsBusy;
        var list = HybridFeature.Links.Latest;
        if (list.ReadAt == default && _watch.Error is null) return;

        var ours = list.Links.Where(l => l.IsOurs).ToList();
        var others = list.Links.Where(l => !l.IsOurs).ToList();
        Sync(_ours, ours);
        Sync(_others, others);

        OursPanel.Visibility = Show.If(ours.Count > 0);
        OthersPanel.Visibility = Show.If(others.Count > 0);
        OthersHeader.Description = others.Any(l => l.Doubt is not null)
            ? "Lab Manager only shows them, because they end somewhere else or it is not certain that they end here."
            : "They end somewhere else, for example in an office. Lab Manager only shows them.";
        Lists.Visibility = Show.If(list.Links.Count > 0);
        NoLinks.Visibility = Show.If(list.Links.Count == 0 && list.Problems.Count == 0 && _watch.Error is null);
        Header.Summary = Describe(ours);

        if (_watch.Error is { } error) ProblemBar.Message(InfoBarSeverity.Error, "The links could not be read", error);
        else if (list.Problems.Count > 0) ProblemBar.Message(InfoBarSeverity.Warning, "This list may be incomplete", string.Join(" ", list.Problems));
        else ProblemBar.IsOpen = false;
    }

    private static string Describe(IReadOnlyList<LinkEntry> links)
    {
        if (links.Count == 0) return "";

        var parts = new List<string> { Format.Count(links.Count, "link") };
        void Add(int count, string what)
        {
            if (count > 0) parts.Add($"{count} {what}");
        }

        Add(links.Count(l => l is { IsUp: true, IsLeaving: false }), "connected");
        Add(links.Count(l => l is { IsUp: false, IsUnfinished: false, IsLeaving: false }), "down");
        Add(links.Count(l => l is { IsUnfinished: true, IsUp: not true }), "not finished");
        Add(links.Count(l => l.IsLeaving), "partly removed");
        return string.Join(", ", parts);
    }

    private void Sync(ObservableCollection<LinkItem> items, IReadOnlyList<LinkEntry> links) =>
        items.Sync(links, (item, link) => item.Source.Link.Id == link.Link.Id, link => new LinkItem(link, l => LinkActions.For(l, () => XamlRoot)), (item, link) => item.Update(link));

    /// <summary>A job of a link started, got further or ended.</summary>
    private void RefreshRows()
    {
        foreach (var item in _ours)
            if (item.IsWorking || LinkActions.RunningOn(item.Source.Link.Id) is not null) item.Update(item.Source);
    }

    private void OnJobFinished(JobSnapshot job)
    {
        if (LinkActions.IsAboutALink(job)) _watch.Refresh();
    }

    /// <summary>What can be read depends on the levels of Azure and Guest access too.</summary>
    private void OnLevelChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(_watch.Refresh);

    private void OnLinkClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is LinkItem item) App.NavigateTo(LinkMap.PageTag, item.Source.Link.Id.ToString());
    }

    private void OnNewClick(object sender, RoutedEventArgs e) => App.NavigateTo(LinkActions.FormPage);

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _watch.Refresh();

    private void OnNeedsClick(object sender, RoutedEventArgs e) => App.NavigateTo("Capabilities", "hybrid.azure");
}
