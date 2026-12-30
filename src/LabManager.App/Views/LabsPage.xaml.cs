using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Core.Capabilities;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>Every lab with its state, its next step, and its machines when it is opened.</summary>
public sealed partial class LabsPage : Page
{
    private readonly ObservableCollection<LabItem> _labs = [];

    public LabsPage()
    {
        InitializeComponent();
        LabList.ItemsSource = _labs;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        App.Host.Updated += Render;
        App.Jobs.Updated += OnJobsUpdated;
        MachineActions.WorkChanged += RefreshRows;
        AppServices.Access.Changed += OnLevelChanged;
        Render();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        App.Host.Updated -= Render;
        App.Jobs.Updated -= OnJobsUpdated;
        MachineActions.WorkChanged -= RefreshRows;
        AppServices.Access.Changed -= OnLevelChanged;
    }

    private void Render()
    {
        if (App.Host.Current is not { } host) return;

        _labs.Sync(host.Labs, (item, lab) => item.Name.Equals(lab.Name, StringComparison.OrdinalIgnoreCase),
            lab => new LabItem(lab, l => LabActions.For(l, () => XamlRoot), (l, m) => LabActions.ForMachine(l, m, () => XamlRoot)),
            (item, lab) => item.Update(lab));

        var others = host.Labs.Count(l => l.Health != LabHealth.Healthy);
        Header.IsBusy = false;
        Header.Summary = host.Labs.Count == 0 ? "" : others == 0
            ? $"{Format.Count(host.Labs.Count, "lab")}, all healthy"
            : $"{Format.Count(host.Labs.Count, "lab")}, {host.Labs.Count - others} healthy";
        NoLabs.Visibility = Show.If(host.Labs.Count == 0);
        AzureNotice.IsNeeded = host.Labs.Any(l => !l.Definition.IsHyperVOnly);
    }

    /// <summary>Only when a job of a lab starts or ends. While it runs, its progress shows itself.</summary>
    private void OnJobsUpdated()
    {
        foreach (var lab in _labs)
            if (App.Jobs.RunningOnLab(lab.Source)?.JobId != lab.JobId) lab.Refresh();
    }

    private void RefreshRows()
    {
        foreach (var lab in _labs) lab.Refresh();
    }

    private void OnLevelChanged(object? sender, AccessLevelChangedEventArgs e) => DispatcherQueue.TryEnqueue(RefreshRows);

    private void OnNewLabClick(object sender, RoutedEventArgs e) => App.NavigateTo("NewLab");

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        Header.IsBusy = true;
        await App.Host.RefreshAllAsync();
        Header.IsBusy = false;
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: LabItem lab }) App.NavigateTo("LabDetail", lab.Name);
    }
}
