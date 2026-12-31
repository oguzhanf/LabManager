using LabManager.App.Design;
using LabManager.App.Features;
using LabManager.App.Services;
using LabManager.Core.Capabilities;
using LabManager.Core.Folders;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace LabManager.App.Views;

/// <summary>One folder for labs.</summary>
/// <param name="IsChosen">The user chose it. Otherwise Lab Manager found it.</param>
public sealed record LabFolderRow(LabFolderKind Kind, string Title, string Folder, string Note, bool IsChosen)
{
    public string ChooseName => $"Choose the folder: {Title}";

    public override string ToString() => $"{Title}: {Folder}";
}

/// <summary>
/// The folders that labs are built from and in, as a block on the Settings page. Who can change a folder, and what helps, is
/// under Capabilities.
/// </summary>
public sealed partial class LabFoldersView : UserControl
{
    private LabFolderSettings _chosen = new();
    private LabFolderSettings _own = new();

    public LabFoldersView()
    {
        InitializeComponent();
        Loaded += async (_, _) => await ShowAsync();
    }

    private async Task ShowAsync()
    {
        LabFolders? folders = null;
        try
        {
            (_chosen, _own, folders) = await Task.Run(() => (FolderBackend.Folders.Chosen, FolderBackend.Folders.Own, FolderBackend.Folders.Current));
        }
        catch (Exception ex)
        {
            // A new choice replaces what cannot be read.
            App.Log($"The folders for labs could not be read: {ex}");
            _chosen = new LabFolderSettings();
            MessageBar.Message(InfoBarSeverity.Error, "The folders that were chosen cannot be read", ex.Message);
        }

        Rows.ItemsSource = new LabFolderRow[]
        {
            new(LabFolderKind.Sources, "Lab sources", folders is null ? "Not known" : folders.Sources ?? "There is none yet",
                "ISOs, tools and custom roles. AutomatedLab runs programs from here as administrator.", _chosen.Sources is not null),
            new(LabFolderKind.Machines, "Machines", folders?.Machines ?? "Not known",
                "The disks of new machines, and the images they are built on. Labs that exist keep their folder.", _chosen.Machines is not null),
        };

        var others = new[] { Other("lab sources", _own.Sources, folders?.Sources), Other("machines", _own.Machines, folders?.Machines) }.Where(o => o is not null);
        OwnBar.Message = $"{string.Join(" and ", others)}. Other programs can change these settings, so Lab Manager only uses the folders below.";
        OwnBar.IsOpen = others.Any();
        UseOwnButton.IsEnabled = AppServices.Access.CanManage(CapabilityArea.Labs);
    }

    /// <summary>"D:\Labs for machines", when that is not what is used now.</summary>
    private static string? Other(string what, string? own, string? used) =>
        own is null || own.Equals(used, StringComparison.OrdinalIgnoreCase) ? null : $"{own} for {what}";

    private async void OnUseOwnClick(object sender, RoutedEventArgs e) =>
        await SaveAsync(_chosen with { Sources = _own.Sources ?? _chosen.Sources, Machines = _own.Machines ?? _chosen.Machines });

    private async void OnResetClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LabFolderRow row) await SaveAsync(With(row.Kind, null));
    }

    private async void OnChooseClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not LabFolderRow row) return;

        try
        {
            var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { SuggestedStartLocation = PickerLocationId.ComputerFolder, CommitButtonText = "Use this folder" };
            if (await picker.PickSingleFolderAsync() is { } picked) await SaveAsync(With(row.Kind, picked.Path));
        }
        catch (Exception ex)
        {
            MessageBar.Message(InfoBarSeverity.Error, "No folder could be chosen", ex.Message);
        }
    }

    private LabFolderSettings With(LabFolderKind kind, string? folder) =>
        kind == LabFolderKind.Sources ? _chosen with { Sources = folder } : _chosen with { Machines = folder };

    private async Task SaveAsync(LabFolderSettings wanted)
    {
        MessageBar.ActionButton = null;
        MessageBar.IsOpen = false;
        try
        {
            await Task.Run(() => FolderBackend.Folders.Save(wanted));
        }
        catch (Exception ex)
        {
            MessageBar.Message(InfoBarSeverity.Error, "The folder was not changed", ex.Message);
            return;
        }

        await ShowAsync();
        foreach (var id in new[] { LabCapabilities.Sources, LabCapabilities.MachineFolder })
        {
            var status = await AppServices.Capabilities.CheckAsync(id);
            if (status.State != ReadinessState.NeedsSetup || MessageBar.IsOpen) continue;

            var open = new Button { Content = "Open Capabilities" };
            open.Click += (_, _) => App.NavigateTo("Capabilities", id);
            MessageBar.ActionButton = open;
            MessageBar.Message(InfoBarSeverity.Warning, "There is one more step", status.Report.Summary);
        }
    }
}
