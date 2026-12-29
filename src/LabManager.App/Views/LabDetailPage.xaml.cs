using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Core.Capabilities;
using LabManager.Core.Graph;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// One lab: its state and next step, its machines as a list and as a map, and beside them the facts about the lab
/// or everything about the selected machine. The parameter is the name of the lab.
/// </summary>
public sealed partial class LabDetailPage : Page
{
    private string _name = "";
    private LabItem? _lab;
    private MachineItem? _selected;

    public LabDetailPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _name = e.Parameter as string ?? "";
        Header.Title = _name;
        App.Host.Updated += OnHostUpdated;
        App.Jobs.Updated += OnJobsUpdated;
        MachineActions.WorkChanged += Refresh;
        AppServices.Access.Changed += OnLevelChanged;
        OnHostUpdated();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        App.Host.Updated -= OnHostUpdated;
        App.Jobs.Updated -= OnJobsUpdated;
        MachineActions.WorkChanged -= Refresh;
        AppServices.Access.Changed -= OnLevelChanged;
    }

    // ---- What there is ----

    private async void OnHostUpdated()
    {
        if (App.Host.Current is not { } host) return;

        if (App.Host.FindLab(_name) is not { } lab)
        {
            // Removed, or its definition was deleted: there is nothing left to show.
            App.NavigateTo("Labs");
            return;
        }

        if (_lab is null)
        {
            _lab = new LabItem(lab, l => LabActions.For(l, () => XamlRoot, isOpen: true), (l, m) => LabActions.ForMachine(l, m, () => XamlRoot));
            MachineList.ItemsSource = _lab.Machines;
        }
        else
        {
            _lab.Update(lab);
        }

        Render();

        try
        {
            await Map.RenderAsync(LabGraphBuilder.BuildForLab(host, lab.Name));
        }
        catch (Exception ex)
        {
            App.Log($"The map of {lab.Name} could not be drawn: {ex}");
        }
    }

    private void Render()
    {
        var lab = _lab!;

        Header.IsBusy = false;
        Header.Title = lab.Name;
        Header.Summary = $"{lab.Counts}  ·  {lab.Subtitle}";
        HealthPill.Look = lab.Look;
        HealthPill.Visibility = Show.If(true);
        Actions.Actions = lab.Actions;
        ModifyButton.Actions = new ResourceActions(LabActions.ModifyOf(lab.Source), []);

        HealthBar.Severity = lab.Source.Health == LabHealth.Unreadable ? InfoBarSeverity.Error
            : lab.Source.Health == LabHealth.PartiallyDeployed ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
        HealthBar.Message = lab.Problem;
        HealthBar.IsOpen = lab.Problem.Length > 0;

        // Stays after the job ended, so its result can be read here.
        if (lab.JobId is not null) Job.JobId = lab.JobId;
        JobCard.Visibility = Show.IfAny(Job.JobId);

        NoMachines.Visibility = Show.If(lab.Machines.Count == 0);
        Facts.Facts = LabFacts.Of(lab.Source);
        ShowSelected();
    }

    private void Refresh()
    {
        if (_lab is null) return;
        _lab.Refresh();
        Render();
    }

    private void OnJobsUpdated()
    {
        if (_lab is not null && App.Jobs.RunningOnLab(_name)?.JobId != _lab.JobId) Refresh();
    }

    private void OnLevelChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(Refresh);

    // ---- What is selected ----

    private void OnMachineSelected(object sender, SelectionChangedEventArgs e)
    {
        _selected = MachineList.SelectedItem as MachineItem;
        ShowSelected();
    }

    private void OnNodeSelected(object? sender, GraphNode node)
    {
        MachineList.SelectedItem = _lab?.Machines.FirstOrDefault(m => m.Name == node.Machine?.Name);
        ShowSelected();
    }

    private void OnCloseRequested(object? sender, EventArgs e) => MachineList.SelectedItem = null;

    private void OnSideSizeChanged(object sender, SizeChangedEventArgs e) => ShowSelected();

    private void ShowSelected()
    {
        // The facts about the lab fill the place of the machine as long as there is room beside the list.
        Side.IsOpen = _selected is not null || Side.HasRoomForBoth;
        MachineView.Visibility = Show.IfAny(_selected);
        LabView.Visibility = Show.If(_selected is null);
        if (_selected is not null) MachineView.Show(_selected.Source);
        Map.Select(_selected is null ? null : LabGraphBuilder.MachineIdPrefix + _selected.Source.IdentityKey);
    }
}
