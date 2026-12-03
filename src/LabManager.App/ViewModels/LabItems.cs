using System.ComponentModel;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace LabManager.App.ViewModels;

/// <summary>Raises change notifications for every binding when its source is replaced.</summary>
public abstract class ObservableItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>An empty name tells x:Bind to re-read every property.</summary>
    protected void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Power-state glyphs (Segoe Fluent Icons) so state does not rest on colour alone.</summary>
public static class StateGlyphs
{
    public static string For(VmState state, bool isMissing = false) =>
        isMissing ? "" : state switch
        {
            VmState.Running => "",
            VmState.Off => "",
            VmState.Paused => "",
            VmState.Saved => "",
            VmState.Unknown => "",
            _ => "",
        };
}

/// <summary>A machine row inside a lab: updated in place when the host changes.</summary>
public sealed class LabMachineItem(MachineOverview machine) : ObservableItem
{
    private MachineOverview _machine = machine;
    private bool _labBusy;

    public MachineOverview Source => _machine;

    public string Name => _machine.Name;

    public string StateLabel =>
        _machine.IsMissing ? "Not on host"
        : _machine.HostStateUnknown ? "Unknown"
        : _machine.State.ToString();

    public string StateGlyph => StateGlyphs.For(_machine.State, _machine.IsMissing);
    public Brush StateBrush => StateColours.ForState(_machine.State, _machine.IsMissing);

    public string Address => _machine.DisplayIpAddress ?? "—";

    /// <summary>Role names, rendered as badges rather than a comma list.</summary>
    public IReadOnlyList<string> RoleBadges => _machine.RoleNames;

    public Visibility NoRolesVisibility =>
        _machine.RoleNames.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SharedVisibility =>
        _machine.IsSharedAcrossLabs ? Visibility.Visible : Visibility.Collapsed;

    public string SharedText =>
        _machine.IsSharedAcrossLabs ? $"also in {string.Join(", ", _machine.SharedWithLabs)}" : "";

    public Visibility CollisionVisibility =>
        _machine.HostNameCollision ? Visibility.Visible : Visibility.Collapsed;

    public bool CanStart => !_labBusy && _machine.IsDeployed
        && _machine.State is VmState.Off or VmState.Saved or VmState.Paused;

    public bool CanStop => !_labBusy && _machine.IsDeployed && _machine.State == VmState.Running;

    /// <summary>Removing a machine is planned and confirmed; it is not offered while a job runs on the lab.</summary>
    public bool CanRemove => !_labBusy;

    public void Update(MachineOverview machine)
    {
        _machine = machine;
        RaiseAll();
    }

    public void SetLabBusy(bool busy)
    {
        _labBusy = busy;
        Raise(nameof(CanStart));
        Raise(nameof(CanStop));
        Raise(nameof(CanRemove));
    }
}
