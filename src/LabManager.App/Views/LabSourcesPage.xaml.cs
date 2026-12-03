using System.Text.Json;
using LabManager.App.Services;
using LabManager.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>
/// The LabSources folder: installation media with the operating systems each ISO
/// can actually install, plus custom roles and post-installation activities.
///
/// The edition list is cached because building it mounts every ISO.
/// </summary>
public sealed partial class LabSourcesPage : Page
{
    private static readonly IsoCatalog Catalog = new();

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public LabSourcesPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await LoadAsync(rescan: false);
    }

    private async void OnScanClick(object sender, RoutedEventArgs e) => await LoadAsync(rescan: true);

    private async Task LoadAsync(bool rescan)
    {
        Busy.IsActive = true;
        ScanButton.IsEnabled = false;
        StatusBar.IsOpen = false;

        try
        {
            var raw = await App.Automation.SendAsync<JsonElement>("GetLabSources");
            var sources = raw.Deserialize<LabSourcesInfo>(JsonOptions);
            var extras = raw.Deserialize<LabSourcesExtras>(JsonOptions) ?? new LabSourcesExtras();

            ShowDrives(extras);

            if (sources is null || !sources.Exists)
            {
                PathText.Text = sources?.Path is { Length: > 0 } path
                    ? $"{path} (not found)"
                    : "LabSources folder not configured";

                StatusBar.Severity = InfoBarSeverity.Warning;
                StatusBar.Title = "No LabSources folder";
                StatusBar.Message = "AutomatedLab needs a LabSources folder before a lab can be created.";
                StatusBar.IsOpen = true;
                return;
            }

            PathText.Text = sources.Path;

            var editions = rescan
                ? await ScanAsync()
                : Catalog.Load();

            ShowIsos(sources, editions);
            ShowFolders(sources, extras);
        }
        catch (Exception ex)
        {
            App.Log($"Lab sources page failed: {ex}");
            StatusBar.Severity = InfoBarSeverity.Error;
            StatusBar.Title = "Could not read lab sources";
            StatusBar.Message = ex.Message;
            StatusBar.IsOpen = true;
        }
        finally
        {
            Busy.IsActive = false;
            ScanButton.IsEnabled = true;
        }
    }

    private static async Task<IReadOnlyList<OperatingSystemEntry>> ScanAsync()
    {
        var scanned = await App.Automation.SendAsync<List<OperatingSystemEntry>>(
            "GetAvailableOperatingSystems") ?? [];

        Catalog.Save(scanned);
        return scanned;
    }

    private void ShowIsos(LabSourcesInfo sources, IReadOnlyList<OperatingSystemEntry> editions)
    {
        var byIso = editions
            .GroupBy(o => o.IsoPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        IsoList.ItemsSource = sources.Isos
            .Select(iso => new IsoListItem(iso, byIso.GetValueOrDefault(iso.Path, [])))
            .ToList();

        var lastScanned = Catalog.LastScanned();
        IsoHint.Text = editions.Count == 0
            ? "Editions have not been scanned yet. Scanning mounts each ISO and can take a while."
            : $"{editions.Count} installable operating systems, last scanned {lastScanned:g}. " +
              "Scanning mounts each ISO and can take a while.";
    }

    private void ShowDrives(LabSourcesExtras extras) =>
        DriveList.ItemsSource = extras.Drives
            .Select(d => new NameValueItem(
                d.Holds.Count == 0 ? d.Name : $"{d.Name}  ({string.Join(", ", d.Holds)})",
                $"{FormatBytes(d.FreeBytes)} free of {FormatBytes(d.TotalBytes)}"))
            .ToList();

    private static string FormatBytes(long bytes) =>
        bytes >= 1L << 40 ? $"{bytes / (double)(1L << 40):F1} TB" : $"{bytes / (double)(1L << 30):F1} GB";

    private void ShowFolders(LabSourcesInfo sources, LabSourcesExtras extras) =>
        FolderList.ItemsSource = new List<NameValueItem>
        {
            new("Tools", Describe(extras.Tools)),
            new("Custom roles", Describe(sources.CustomRoles)),
            new("Post-installation activities", Describe(sources.PostInstallActivities)),
            new("Software packages", Describe(sources.SoftwarePackages)),
        };

    private static string Describe(List<string> items) =>
        items.Count == 0 ? "none" : $"{items.Count}: {string.Join(", ", items)}";
}
