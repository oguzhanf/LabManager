using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// Every lab, machine and network as a picture, with what is selected beside it. The parameter selects a node: its
/// id, or its name, where a lab comes before a machine and a network.
/// </summary>
public sealed partial class MapPage : Page
{
    private readonly MapUpdates _updates;
    private LabGraph? _graph;
    private string? _selectedId;
    private CancellationTokenSource? _page;

    public MapPage()
    {
        InitializeComponent();
        _updates = new MapUpdates(cancel => AppServices.Map.ComposeAsync(App.Host.Current!, cancel), ShowAsync);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _page = new CancellationTokenSource();
        _selectedId = e.Parameter as string;
        App.Host.Updated += Redraw;
        App.Host.MinutePassed += Redraw;
        AppServices.Map.Changed += OnFeatureChanged;
        MachineActions.WorkChanged += ShowSelected;
        Redraw();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        App.Host.Updated -= Redraw;
        App.Host.MinutePassed -= Redraw;
        AppServices.Map.Changed -= OnFeatureChanged;
        MachineActions.WorkChanged -= ShowSelected;
        _page?.Cancel();
    }

    private void Redraw() => Update(_updates.NowAsync);

    /// <summary>A feature finished reading, or changed something. It says so on a thread of its own.</summary>
    private void OnFeatureChanged() => DispatcherQueue.TryEnqueue(() => Update(_updates.SoonAsync));

    private async void Update(Func<CancellationToken, Task> update)
    {
        // Before the host was read there is nothing to add to. The first read draws the map with everything.
        if (App.Host.Current is null) return;

        try
        {
            await update(_page!.Token);
        }
        catch (OperationCanceledException)
        {
            // The user left the page.
        }
        catch (Exception ex)
        {
            App.Log($"The map could not be drawn: {ex}");
            Header.IsBusy = false;
            Header.Summary = $"The map could not be drawn: {ex.Message}";
        }
    }

    private async Task ShowAsync(ComposedGraph map)
    {
        foreach (var problem in map.Problems) App.Log($"Map: {problem}");

        // A lab in Azure and its machines are counted as labs and machines.
        var host = App.Host.Current!;
        var inAzure = map.Graph.Nodes.Count(n => n.Platform == GraphPlatform.Azure && IsFromFeature(n));

        _graph = map.Graph;
        Header.IsBusy = false;
        Header.Summary = $"{Format.Count(host.Labs.Count, "lab")}, {Format.Count(host.DistinctMachines.Count, "machine")} and " +
            $"{Format.Count(host.Switches.Count, "virtual switch", "virtual switches")}" +
            (inAzure > 0 ? $", and {Format.Count(inAzure, "resource")} in Azure" : "") + ". Select one to see and manage it.";
        ShowSelected();
        await Map.RenderAsync(map.Graph);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        Header.IsBusy = true;
        await App.Host.RefreshAllAsync();
        Header.IsBusy = false;
    }

    // ---- What is selected ----

    private void OnNodeSelected(object? sender, GraphNode node)
    {
        _selectedId = node.Id;
        ShowSelected();
    }

    private void OnCloseRequested(object? sender, EventArgs e)
    {
        _selectedId = null;
        ShowSelected();
    }

    /// <summary>Shows the selected node as it is now, or closes the pane when it no longer exists.</summary>
    private void ShowSelected()
    {
        var node = _graph?.Nodes.FirstOrDefault(n => n.Id == _selectedId)
            ?? _graph?.Nodes.Where(n => n.Label.Equals(_selectedId, StringComparison.OrdinalIgnoreCase)).MinBy(n => n.Kind);
        Side.IsOpen = node is not null;
        Map.Select(node?.Id);
        if (node is null) return;

        var isMachine = !IsFromFeature(node) && node.Machine is not null;
        MachineView.Visibility = Show.If(isMachine);
        OtherView.Visibility = Show.IfNot(isMachine);

        if (isMachine) MachineView.Show(node.Machine!);
        else if (IsFromFeature(node)) ShowFeature(node);
        else if (node.Kind == GraphNodeKind.Lab) ShowLab(node.Label);
        else ShowSwitch(node);
    }

    /// <summary>A node that a feature added says itself what to show, also when it is a machine in Azure.</summary>
    private static bool IsFromFeature(GraphNode node) => node.Details.Count > 0 || node.PageTag is not null;

    private void ShowOther(string title, string subtitle, StatusLook? look, string note, ResourceActions actions, IReadOnlyList<Fact> facts)
    {
        OtherView.Title = title;
        OtherView.Subtitle = subtitle;
        OtherPill.Look = look;
        OtherPill.Visibility = Show.IfAny(look);
        OtherNote.Message = note;
        OtherNote.IsOpen = note.Length > 0;
        OtherActions.Actions = actions;
        OtherActions.Visibility = Show.If(actions != ResourceActions.None);
        OtherFacts.Facts = facts;
    }

    private void ShowFeature(GraphNode node) => ShowOther(
        node.Label, node.Platform == GraphPlatform.Azure ? "In Azure" : "On this computer", null, "",
        node.PageTag is { } tag
            ? new ResourceActions(ResourceAction.OpenPage("Open", "\uE8A7", tag, node.PageParameter), [])
            : ResourceActions.None,
        node.Details.Select(d => new Fact(d.Label, d.Value)).ToList());

    private void ShowLab(string name)
    {
        if (App.Host.FindLab(name) is not { } lab) return;

        var actions = LabActions.For(lab, () => XamlRoot);
        ShowOther(lab.Name, "Lab", Status.Of(lab.Health), lab.HealthDetail,
            actions with { Main = actions.More[0] }, LabFacts.Of(lab));
    }

    private void ShowSwitch(GraphNode node)
    {
        var host = App.Host.Current;
        var hostSwitch = host?.Switches.FirstOrDefault(s => s.Name.Equals(node.Label, StringComparison.OrdinalIgnoreCase));
        var attached = (host?.DistinctMachines ?? [])
            .Where(m => m.SwitchNames.Contains(node.Label, StringComparer.OrdinalIgnoreCase))
            .Select(m => m.Name).Order(StringComparer.OrdinalIgnoreCase).ToList();

        var facts = new List<Fact>();
        if (node.Subnets.Count > 0) facts.Add(new Fact("Subnets", string.Join(", ", node.Subnets), IsCode: true));
        if (hostSwitch is not null)
        {
            facts.Add(new Fact("Type", hostSwitch.SwitchType.ToString()));
            facts.Add(new Fact("Adapters in use", hostSwitch.ConnectedAdapterCount.ToString()));
            if (hostSwitch.NetAdapterDescription.Length > 0) facts.Add(new Fact("Physical adapter", hostSwitch.NetAdapterDescription));
        }
        if (attached.Count > 0) facts.Add(new Fact("Machines", string.Join(", ", attached)));

        ShowOther(node.Label, "Virtual switch",
            hostSwitch is null ? new StatusLook(StatusKind.Critical, "Not on this host") : null,
            hostSwitch is null ? "A lab uses this switch, but it does not exist on this host." : "",
            new ResourceActions(ResourceAction.OpenPage("Open networks", "\uE968", "Networks"), []), facts);
    }
}
