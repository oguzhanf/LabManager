using System.Diagnostics;
using System.Text.Json;
using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace LabManager.App.Views;

/// <summary>An ISO, with what can be installed from it as far as the last scan knows.</summary>
public sealed class IsoRow(IsoEntry iso, IReadOnlyList<OperatingSystemEntry> editions, bool wasScanned)
{
    public string Name { get; } = iso.Name;
    public string Size { get; } = Format.Bytes(iso.SizeBytes);

    public string Systems { get; } = editions.Count > 0
        ? string.Join(Environment.NewLine, editions.Select(e => e.OperatingSystemName).Distinct())
        : "";

    public StatusLook Look { get; } = editions.Count > 0 ? new(StatusKind.Success, Format.Count(editions.Count, "edition"))
        : wasScanned ? new(StatusKind.Neutral, "No operating system")
        : new(StatusKind.Info, "Not scanned yet");
}

public sealed class DriveRow(DriveEntry drive)
{
    public string Name { get; } = drive.Name;
    public string Free { get; } = $"{Format.Bytes(drive.FreeBytes)} free of {Format.Bytes(drive.TotalBytes)}";
    public double Used { get; } = drive.TotalBytes > 0 ? 1 - (double)drive.FreeBytes / drive.TotalBytes : 0;

    public string Holds { get; } = drive.Holds.Count == 0 ? "Nothing of the labs is here"
        : "Has the " + string.Join(" and the ", drive.Holds.Select(h => h switch
        {
            "LabSources" => "lab sources",
            "VM path" => "machines",
            _ => h,
        }));
}

/// <summary>
/// The folder that labs are built from: the ISOs with the operating systems each one installs, tools, custom roles
/// and activities. What an ISO installs is remembered, because finding out mounts it.
/// </summary>
public sealed partial class LabSourcesPage : Page
{
    private static readonly IsoCatalog Catalog = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private string _folder = "";
    private bool _isLoading;

    public LabSourcesPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await LoadAsync(scan: false);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await LoadAsync(scan: false);

    private async void OnScanClick(object sender, RoutedEventArgs e) => await LoadAsync(scan: true);

    private async Task LoadAsync(bool scan)
    {
        if (_isLoading) return;
        _isLoading = Header.IsBusy = true;
        ScanButton.IsEnabled = false;
        ErrorBar.IsOpen = false;

        try
        {
            var raw = await App.Automation.SendAsync<JsonElement>("GetLabSources");
            var sources = raw.Deserialize<LabSourcesInfo>(JsonOptions) ?? new LabSourcesInfo();
            var extras = raw.Deserialize<LabSourcesExtras>(JsonOptions) ?? new LabSourcesExtras();

            _folder = sources.Path;
            Header.Summary = sources.Path;
            OpenButton.IsEnabled = ScanButton.IsEnabled = sources.Exists;
            NoFolder.Visibility = Show.IfNot(sources.Exists);
            NoFolder.Message = "AutomatedLab builds labs from this folder: it holds the ISOs, tools and custom roles." +
                (sources.Path.Length > 0 ? $" It is set to {sources.Path}, which does not exist." : "");
            SourcesView.Visibility = Show.If(sources.Exists);
            if (!sources.Exists) return;

            // What is known already first, because a scan can take minutes.
            Render(sources, extras);
            if (!scan) return;

            ScanButton.IsEnabled = false;
            Header.Summary = $"{sources.Path}. Reading the ISOs, which can take a while.";
            var found = await App.Automation.SendAsync<List<OperatingSystemEntry>>("GetAvailableOperatingSystems") ?? [];
            Catalog.Save(found, sources.Isos.Select(i => i.Path));
            Header.Summary = sources.Path;
            Render(sources, extras);
        }
        catch (Exception ex)
        {
            App.Log($"Reading the lab sources failed: {ex}");
            Header.Summary = _folder;
            ErrorBar.Message = ex.Message;
            ErrorBar.IsOpen = true;
        }
        finally
        {
            _isLoading = Header.IsBusy = false;
            ScanButton.IsEnabled = SourcesView.Visibility == Visibility.Visible;
        }
    }

    private void Render(LabSourcesInfo sources, LabSourcesExtras extras)
    {
        var known = Catalog.LoadSnapshot();
        var byIso = known.Entries.ToLookup(e => e.IsoPath, StringComparer.OrdinalIgnoreCase);

        IsoList.ItemsSource = sources.Isos.OrderByDescending(i => byIso[i.Path].Any()).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Select(i => new IsoRow(i, byIso[i.Path].ToList(), known.ValidIsos.Contains(i.Path, StringComparer.OrdinalIgnoreCase)))
            .ToList();
        IsoHeader.Description = sources.Isos.Count == 0 ? ""
            : $"{Format.Count(known.Entries.Select(e => e.OperatingSystemName).Distinct().Count(), "operating system")} can be installed. " +
              (Catalog.LastScanned() is { } scanned ? $"Last scanned {Format.When(scanned)}." : "Never scanned.");
        NoIsos.Visibility = Show.If(sources.Isos.Count == 0);
        NoIsos.Text = $@"There is no ISO yet. Copy one of Windows or Linux to {sources.Path}\ISOs.";

        DriveList.ItemsSource = extras.Drives.Select(d => new DriveRow(d)).ToList();
        FolderFacts.Facts =
        [
            new Fact("Tools", Describe(extras.Tools)),
            new Fact("Custom roles", Describe(sources.CustomRoles)),
            new Fact("Activities", Describe(sources.PostInstallActivities)),
            new Fact("Software", Describe(sources.SoftwarePackages)),
        ];
    }

    private static string Describe(List<string> items) => items.Count == 0 ? "None" : string.Join(", ", items);

    private void OnSetUpClick(object sender, RoutedEventArgs e) => App.NavigateTo("Capabilities",
        ErrorBar.IsOpen ? LabCapabilities.AutomatedLab : LabCapabilities.Sources);

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Backend.RequireRealMachine();
            Process.Start("explorer.exe", $"\"{_folder}\"");
        }
        catch (Exception ex)
        {
            App.Notify(InfoBarSeverity.Error, "The folder could not be opened", ex.Message);
        }
    }
}
