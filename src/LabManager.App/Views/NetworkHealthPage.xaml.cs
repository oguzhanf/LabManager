using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// What is wrong with the networks of this host, how that was found, and the change that fixes it. The parameter is
/// the id of a problem: it is then open.
/// </summary>
public sealed partial class NetworkHealthPage : Page
{
    private readonly NetworkActions _actions;
    private readonly ObservableCollection<FindingItem> _findings = [];
    private string? _wanted;

    public NetworkHealthPage()
    {
        _actions = new NetworkActions(() => XamlRoot);
        InitializeComponent();
        FindingList.ItemsSource = _findings;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _wanted = e.Parameter as string;
        NetworkMonitor.Shared.Updated += Render;
        NetworkMonitor.Shared.Open();
        Render();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        NetworkMonitor.Shared.Updated -= Render;
    }

    private void Render()
    {
        if (NetworkMonitor.Shared.Current is not { } state)
        {
            Header.IsBusy = NetworkMonitor.Shared.Error is null;
            return;
        }

        Header.IsBusy = false;
        Header.Summary = $"{Summarize(state.Findings)} Checked at {state.ReadAt.ToLocalTime():t}.";
        _findings.Sync(state.Findings, (item, f) => item.Finding.Id == f.Id, f => new FindingItem(f, _actions), (item, f) => item.Update(f));
        Healthy.Visibility = Show.If(_findings.Count == 0);

        if (_wanted is null) return;

        var wanted = _findings.FirstOrDefault(f => f.Finding.Id == _wanted);
        _wanted = null;
        if (wanted is null) return;

        wanted.IsOpen = true;
        DispatcherQueue.TryEnqueue(() => (FindingList.ContainerFromItem(wanted) as FrameworkElement)?.StartBringIntoView(
            new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = false }));
    }

    private static string Summarize(IReadOnlyList<NetworkFinding> findings)
    {
        string Count(FindingSeverity severity, string one) =>
            findings.Count(f => f.Severity == severity) is > 0 and var number ? Format.Count(number, one) : "";

        var parts = new[]
        {
            Count(FindingSeverity.Problem, "problem"), Count(FindingSeverity.Warning, "warning"), Count(FindingSeverity.Suggestion, "suggestion"),
            findings.Any(f => f.Severity == FindingSeverity.NotChecked) ? "not everything could be checked" : "",
        }.Where(p => p.Length > 0).ToList();

        return parts.Count == 0 ? "No problem found." : string.Join(", ", parts) + ".";
    }

    private void OnShowClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is FindingItem { Item: { } item }) App.NavigateTo("Networks", item);
    }

    private async void OnCheckClick(object sender, RoutedEventArgs e)
    {
        Header.IsBusy = true;
        await NetworkMonitor.Shared.RefreshAsync();
        Header.IsBusy = false;
    }
}