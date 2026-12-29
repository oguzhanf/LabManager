using LabManager.App.Design;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.HyperV;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>Asks for the settings of a network adapter: a new one, or one that exists.</summary>
public sealed partial class AdapterDialog : ContentDialog
{
    private const string NotConnected = "Not connected";
    private const string KeepAsItIs = "Leave as it is";

    private readonly IReadOnlyList<HostVirtualSwitch> _switches;
    private readonly HostNetworkAdapter? _nic;

    /// <param name="nic">The adapter to change. Null to add one.</param>
    internal AdapterDialog(IReadOnlyList<HostVirtualSwitch> switches, MachineOverview machine, HostNetworkAdapter? nic = null)
    {
        InitializeComponent();
        _switches = switches;
        _nic = nic;

        Title = nic is null ? $"Add an adapter to '{machine.Name}'" : $"Change '{nic.Name}'";
        PrimaryButtonText = nic is null ? "Add" : "Save";

        SwitchBox.ItemsSource = switches.Select(s => s.Name).Prepend(NotConnected).ToList();
        SwitchBox.SelectedItem = nic is { SwitchName.Length: > 0 } && switches.Any(s => s.Name == nic.SwitchName) ? nic.SwitchName : NotConnected;

        // Hyper-V sets these on an adapter that exists.
        VlanPanel.Visibility = MacPanel.Visibility = Show.IfAny(nic);
        LegacyBox.Visibility = Show.If(nic is null && machine.Host?.Generation == 1);
        LegacyBox.IsEnabled = machine.State == VmState.Off;

        List<Choice> modes = [new("Untagged", "No VLAN"), new("Access", "One VLAN"), new("Trunk", "Several VLANs (trunk)")];
        if (nic?.VlanMode == VlanMode.Isolated) modes.Insert(0, new("Isolated", "Isolated (leave as it is)"));
        VlanBox.ItemsSource = modes;
        VlanBox.SelectedItem = modes.First(m => m.Value == (nic?.VlanMode ?? VlanMode.Untagged).ToString());
        VlanId.Value = nic is { VlanMode: VlanMode.Access } ? nic.VlanId : 1;
        NativeVlan.Value = nic is { VlanMode: VlanMode.Trunk } ? nic.VlanId : 0;
        AllowedVlans.Text = nic?.TrunkAllowedVlanIds ?? "";

        // Hyper-V does not say whether the address it has was given or chosen, so the first choice changes nothing.
        MacBox.ItemsSource = new[] { KeepAsItIs, "Chosen by Hyper-V", "This one:" };
        MacBox.SelectedIndex = 0;
        MacBox.IsEnabled = machine.State == VmState.Off;
        if (!MacBox.IsEnabled) MacBox.Header = "MAC address (turn the machine off to change it)";
        ShowFields();
    }

    /// <summary>The chosen switch, or null for none.</summary>
    internal string? SwitchId => _switches.FirstOrDefault(s => s.Name == SwitchBox.SelectedItem as string)?.Id;

    internal bool IsLegacy => LegacyBox.IsChecked == true;

    private string Mode => (VlanBox.SelectedItem as Choice)?.Value ?? "";

    private void OnChoiceChanged(object sender, SelectionChangedEventArgs e) => ShowFields();

    private void ShowFields()
    {
        VlanId.Visibility = Show.If(Mode == nameof(VlanMode.Access));
        TrunkPanel.Visibility = Show.If(Mode == nameof(VlanMode.Trunk));
        Mac.Visibility = Show.If(MacBox.SelectedIndex == 2);
    }

    /// <summary>The operations that turn the adapter from what it is into what was chosen. None for what stays the same.</summary>
    internal IReadOnlyList<Func<string, Task<HyperVOperationResult>>> GetChanges(HyperVOperations ops)
    {
        var nic = _nic!;
        var changes = new List<Func<string, Task<HyperVOperationResult>>>();

        if (SwitchId is { } switchId)
        {
            if (!switchId.Equals(nic.SwitchId, StringComparison.OrdinalIgnoreCase)) changes.Add(id => ops.ConnectNicAsync(id, nic.Id, switchId));
        }
        else if (nic.Binding == SwitchBinding.Connected)
        {
            changes.Add(id => ops.DisconnectNicAsync(id, nic.Id));
        }

        var (vlan, native, allowed) = ((int)VlanId.Value, (int)NativeVlan.Value, AllowedVlans.Text.Trim());
        switch (Mode)
        {
            case nameof(VlanMode.Untagged) when nic.VlanMode != VlanMode.Untagged:
                changes.Add(id => ops.SetNicVlanAsync(id, nic.Id, null));
                break;
            case nameof(VlanMode.Access) when nic.VlanMode != VlanMode.Access || nic.VlanId != vlan:
                changes.Add(id => ops.SetNicVlanAsync(id, nic.Id, vlan));
                break;
            case nameof(VlanMode.Trunk) when nic.VlanMode != VlanMode.Trunk || nic.VlanId != native || nic.TrunkAllowedVlanIds != allowed:
                changes.Add(id => ops.SetNicTrunkAsync(id, nic.Id, native, allowed));
                break;
        }

        var mac = Mac.Text.Trim();
        if (MacBox.SelectedIndex == 1) changes.Add(id => ops.SetNicMacAsync(id, nic.Id, null));
        if (MacBox.SelectedIndex == 2) changes.Add(id => ops.SetNicMacAsync(id, nic.Id, mac));
        return changes;
    }
}
