using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.ViewModels;
using LabManager.App.Services;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Core.Networking;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// The networks in Azure: what there is, who uses it, and every change to it. The parameter is the id of a resource to
/// select, or "new:network" and the other words of <see cref="AzureNetworkActions.FindNew"/> for a form.
/// </summary>
public sealed partial class AzureNetworksPage : AzureContentPage
{
    private const string New = "new:";

    private readonly AzureNetworkActions _actions;

    /// <summary>The records of the zones that were opened. They are read when somebody wants to see them.</summary>
    private readonly Dictionary<string, IReadOnlyList<AzureDnsRecord>> _records = new(StringComparer.OrdinalIgnoreCase);

    private AzureInventory? _recordsOf;

    public AzureNetworksPage()
    {
        _actions = new AzureNetworkActions(() => XamlRoot);
        InitializeComponent();
        Loaded += (_, _) => StartNew();
    }

    protected override void Render()
    {
        var azure = AzureFeature.Inventory.Current;

        RefreshButton.IsEnabled = AzureFeature.Session.Current.IsSignedIn;
        Header.IsBusy = azure is null && RefreshButton.IsEnabled && AzureFeature.Inventory.Error is null;
        Header.Summary = azure is null ? "" : $"{Format.Count(azure.Networks.Count, "virtual network")} in {AzureFeature.Session.Current.Subscription?.DisplayName}, read {Format.When(azure.ReadAt)}";
        NewActions.Actions = azure is null ? null : _actions.New();
        ShowHealth();

        if (azure is null)
        {
            Entries.Show([new AzureTab("Networks", [], ("Nothing to show yet", "Networks appear here when somebody is signed in to Azure."))]);
            return;
        }

        if (Wanted?.StartsWith(New, StringComparison.Ordinal) == false)
        {
            Entries.Select(Wanted);
            Wanted = null;
        }

        Entries.Show(AzureNetworkEntries.Create(azure, _actions, _records));
        StartNew();
        _ = ReadRecordsAsync();
    }

    private void ShowHealth()
    {
        var problems = AzureMonitor.Findings.Count(f => f.Severity == FindingSeverity.Problem);
        var warnings = AzureMonitor.Findings.Count(f => f.Severity == FindingSeverity.Warning);

        HealthPill.Visibility = Show.If(problems + warnings > 0);
        HealthPill.Look = problems > 0 ? new StatusLook(StatusKind.Critical, Format.Count(problems, "problem")) : new StatusLook(StatusKind.Caution, Format.Count(warnings, "warning"));
    }

    /// <summary>Opens the form the search box asked for, once there is a page to show it on.</summary>
    private void StartNew()
    {
        if (!IsLoaded || AzureFeature.Inventory.Current is null || Wanted?.StartsWith(New, StringComparison.Ordinal) != true) return;

        var action = _actions.FindNew(Wanted[New.Length..]);
        Wanted = null;
        if (action is { CanRun: true }) action.Start();
        else if (action is not null) App.Notify(InfoBarSeverity.Warning, $"{action.Text.TrimEnd('…')}: not possible now", action.Hint);
    }

    private void OnSelectionChanged() => _ = ReadRecordsAsync();

    /// <summary>Reads the records of the zone that is open, once for each reading of Azure.</summary>
    private async Task ReadRecordsAsync()
    {
        if (AzureFeature.Inventory.Current is not { } azure || !AzureFeature.Session.Current.IsSignedIn) return;
        if (azure.PrivateZones.FirstOrDefault(z => ArmId.Same(z.Id, Entries.SelectedId)) is not { } zone) return;

        if (!ReferenceEquals(azure, _recordsOf)) _records.Clear();
        _recordsOf = azure;
        if (_records.ContainsKey(zone.Id)) return;

        try
        {
            var read = await AzureReader.ReadRecordsAsync(new ArmApi(AzureFeature.Session.GetArmClient()), zone.Id);
            if (!ReferenceEquals(azure, _recordsOf) || !_records.TryAdd(zone.Id, read)) return;
            Entries.Show(AzureNetworkEntries.Create(azure, _actions, _records));
        }
        catch (Exception ex)
        {
            App.Log($"The records of '{zone.Name}' could not be read: {ex}");
            App.Notify(InfoBarSeverity.Error, $"The records of '{zone.Name}' could not be read", ex.Message);
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        Header.IsBusy = true;
        await AzureFeature.Inventory.RefreshAsync();
        Header.IsBusy = false;
    }
}
