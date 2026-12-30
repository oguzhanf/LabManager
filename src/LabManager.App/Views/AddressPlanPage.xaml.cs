using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace LabManager.App.Views;

/// <summary>
/// Which addresses are in use by what, in all features that add to the plan: this host, its labs, Azure and VPN
/// links. It says where they collide and finds room for the next network.
/// </summary>
public sealed partial class AddressPlanPage : Page
{
    private static readonly int[] Lengths = [16, 20, 22, 23, 24, 25, 26, 27, 28];

    private readonly NetworkActions _actions;
    private readonly ObservableCollection<RangeItem> _ranges = [];
    private Ipv4Prefix? _free;

    public AddressPlanPage()
    {
        _actions = new NetworkActions(() => XamlRoot);
        InitializeComponent();

        RangeList.ItemsSource = _ranges;
        SizeBox.ItemsSource = Lengths.Select(l => $"/{l}: {RangeItem.SizeOf(l)}").ToList();
        SizeBox.SelectedIndex = Array.IndexOf(Lengths, 24);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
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

        var plan = state.Addresses;
        var ranges = UsedRange.From(plan);
        var conflicts = plan.Overlaps.Where(o => o.IsConflict).ToList();
        var notes = plan.Overlaps.Where(o => !o.IsConflict).ToList();

        Scroller.Visibility = Visibility.Visible;
        Header.IsBusy = false;
        Header.Summary = $"{Format.Count(ranges.Count, "range")} in use, {(conflicts.Count == 0 ? "no conflict" : Format.Count(conflicts.Count, "conflict"))}";
        MissingBar.Message = string.Join(Environment.NewLine, plan.Problems);
        MissingBar.IsOpen = plan.Problems.Count > 0;

        ConflictList.Children.Clear();
        foreach (var conflict in conflicts) ConflictList.Children.Add(BarFor(conflict, state));
        ConflictList.Visibility = Show.If(conflicts.Count > 0);

        _ranges.Sync(ranges, (item, r) => item.Source.Network == r.Network && item.Source.Range == r.Range, r => new RangeItem(r), (item, r) => item.Update(r));

        NoteBox.Visibility = Show.If(notes.Count > 0);
        NoteBox.Header = $"{Format.Count(notes.Count, "pair")} of networks use the same addresses and work, as long as they stay apart";
        NoteText.Text = string.Join(Environment.NewLine + Environment.NewLine, notes.Select(n => n.Text));

        ShowFree(plan);
        Picture.Show(ranges, _free);
        CheckTyped();
    }

    private static InfoBar BarFor(AddressOverlap conflict, NetworkState state)
    {
        var bar = new InfoBar { IsClosable = false, IsOpen = true, Severity = InfoBarSeverity.Error, Title = "Conflict", Message = conflict.Text };

        if (state.Findings.FirstOrDefault(f => f.About.Contains(conflict.First.Network) && f.About.Contains(conflict.Second.Network)) is { } finding)
        {
            var details = new Button { Content = "What to do" };
            details.Click += (_, _) => App.NavigateTo("NetworkHealth", finding.Id);
            bar.ActionButton = details;
        }

        return bar;
    }

    private void ShowFree(AddressPlan plan)
    {
        _free = plan.FindFreeOnHost(Lengths[Math.Max(0, SizeBox.SelectedIndex)]);
        FreeText.Text = _free?.ToString() ?? "No room left";
        FreeNote.Text = _free is not null ? "It overlaps nothing in this plan, so it can also be linked to Azure later."
            : "Every private network of this size overlaps something in this plan. A VPN connection can take them all. Check one here that you know is free.";
        CopyButton.Visibility = Show.IfAny(_free);

        var create = _actions.FindNew("network", NetworkMonitor.Shared.Current!.Overview.Network)!;
        CreateActions.Actions = new ResourceActions(create with { Run = () => _actions.NewNetworkAsync(_free) }, []);
    }

    private void CheckTyped()
    {
        var text = CheckBox.Text.Trim();

        if (text.Length == 0) CheckText.Text = "Type a network to see who uses its addresses, for example one of your office or of a customer.";
        else if (!Ipv4Prefix.TryParse(text, out var range, out var problem)) CheckText.Text = problem;
        else if (NetworkMonitor.Shared.Current is { } state)
        {
            var overlaps = state.Addresses.Check(new AddressClaim { Network = "check", Range = range, Owner = "this network" });
            CheckText.Text = overlaps.Count == 0 ? $"{range} is free: nothing in this plan uses it." : string.Join(Environment.NewLine, overlaps.Select(o => o.Text));
        }
    }

    private void OnSizeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NetworkMonitor.Shared.Current is not { } state || Scroller.Visibility != Visibility.Visible) return;

        ShowFree(state.Addresses);
        Picture.Show(UsedRange.From(state.Addresses), _free);
    }

    private void OnCheckChanged(object sender, TextChangedEventArgs e) => CheckTyped();

    private void OnRangeClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is RangeItem { Source.Claims: var claims } && claims.FirstOrDefault(c => c.PageTag is not null) is { PageTag: { } page } claim)
            App.NavigateTo(page, claim.PageParameter);
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        var data = new DataPackage();
        data.SetText(FreeText.Text);
        Clipboard.SetContent(data);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        Header.IsBusy = true;
        await NetworkMonitor.Shared.RefreshAsync();
        Header.IsBusy = false;
    }
}