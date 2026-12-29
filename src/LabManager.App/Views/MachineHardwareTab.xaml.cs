using System.Collections.ObjectModel;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.HyperV;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>Processors, memory, start order and Secure Boot.</summary>
public sealed partial class MachineHardwareTab : UserControl, IMachineTab
{
    private const long Mb = 1024 * 1024;

    private static readonly IReadOnlyList<Choice> Templates =
    [
        new("MicrosoftWindows", "Windows"),
        new("MicrosoftUEFICertificateAuthority", "Linux and other systems (Microsoft UEFI authority)"),
        new("OpenSourceShieldedVM", "Shielded Linux machines"),
    ];

    private readonly ObservableCollection<BootEntry> _order = [];
    private MachineOverview _machine = new();
    private VmDetails _details = new();

    // What each form was filled with. A form is filled again only when that changed, so a refresh does not undo
    // what the user is typing.
    private object? _filledSize;
    private string? _filledOrder;
    private object? _filledSecureBoot;

    public MachineHardwareTab()
    {
        InitializeComponent();
        BootList.ItemsSource = _order;
        TemplateBox.ItemsSource = Templates;
    }

    private static HyperVOperations Ops => HyperVHost.Operations;

    void IMachineTab.Show(MachineOverview machine, VmDetails? details)
    {
        _machine = machine;
        _details = details!;

        var isOff = machine.State == VmState.Off;
        RunningBar.Visibility = Show.IfNot(isOff);
        SizeForm.IsEnabled = SecureBootForm.IsEnabled = isOff;

        var size = (_details.ProcessorCount, _details.DynamicMemory, _details.MemoryStartupBytes, _details.MemoryMinimumBytes, _details.MemoryMaximumBytes);
        if (!size.Equals(_filledSize))
        {
            _filledSize = size;
            Processors.Value = _details.ProcessorCount;
            DynamicMemory.IsOn = _details.DynamicMemory;
            Startup.Value = _details.MemoryStartupBytes / Mb;
            Minimum.Value = _details.MemoryMinimumBytes / Mb;
            Maximum.Value = _details.MemoryMaximumBytes / Mb;
            ShowMemoryKind();
        }

        BootHeader.Description = $"{(_details.Generation == 1 ? "BIOS" : "Firmware")} of a generation {_details.Generation} machine";
        var order = string.Join('\n', _details.Firmware.BootOrder.Select(e => e.Key));
        if (order != _filledOrder)
        {
            _filledOrder = order;
            _order.Clear();
            foreach (var entry in _details.Firmware.BootOrder) _order.Add(entry);
        }

        SecureBootPanel.Visibility = Show.If(_details.Generation != 1);
        var secureBoot = (_details.Firmware.SecureBootEnabled, _details.Firmware.SecureBootTemplate);
        if (!secureBoot.Equals(_filledSecureBoot))
        {
            _filledSecureBoot = secureBoot;
            SecureBoot.IsOn = secureBoot.SecureBootEnabled;
            TemplateBox.SelectedItem = Templates.FirstOrDefault(t => t.Value == secureBoot.SecureBootTemplate);
        }
    }

    private void OnDynamicToggled(object sender, RoutedEventArgs e) => ShowMemoryKind();

    private void ShowMemoryKind()
    {
        Minimum.Visibility = Maximum.Visibility = Show.If(DynamicMemory.IsOn);
        Startup.Header = DynamicMemory.IsOn ? "At start (MB)" : "Size (MB)";
    }

    private async void OnSaveSizeClick(object sender, RoutedEventArgs e)
    {
        var steps = new List<Func<string, Task<HyperVOperationResult>>>();

        var processors = (int)Processors.Value;
        if (processors != _details.ProcessorCount) steps.Add(id => Ops.SetProcessorCountAsync(id, processors));

        var dynamic = DynamicMemory.IsOn;
        var (startup, minimum, maximum) = ((long)Startup.Value * Mb, (long)Minimum.Value * Mb, (long)Maximum.Value * Mb);
        if (dynamic != _details.DynamicMemory || startup != _details.MemoryStartupBytes
            || (dynamic && (minimum != _details.MemoryMinimumBytes || maximum != _details.MemoryMaximumBytes)))
            steps.Add(id => Ops.SetMemoryAsync(id, dynamic, startup, dynamic ? minimum : null, dynamic ? maximum : null));

        await SaveAsync("size", steps);
    }

    private async void OnSaveOrderClick(object sender, RoutedEventArgs e)
    {
        var keys = _order.Select(o => o.Key).ToList();
        await SaveAsync("start order", string.Join('\n', keys) == _filledOrder ? [] : [id => Ops.SetBootOrderAsync(id, keys, _details.Generation == 1)]);
    }

    private async void OnSaveSecureBootClick(object sender, RoutedEventArgs e)
    {
        var (isOn, template) = (SecureBoot.IsOn, (TemplateBox.SelectedItem as Choice)?.Value);
        await SaveAsync("Secure Boot setting", (isOn, template).Equals(_filledSecureBoot) ? [] : [id => Ops.SetSecureBootAsync(id, isOn, template)]);
    }

    private Task SaveAsync(string what, IReadOnlyList<Func<string, Task<HyperVOperationResult>>> steps) =>
        MachineActions.SaveAsync(_machine, what, steps);

    private void OnMoveUpClick(object sender, RoutedEventArgs e) => Move(-1);

    private void OnMoveDownClick(object sender, RoutedEventArgs e) => Move(1);

    private void Move(int by)
    {
        var from = BootList.SelectedIndex;
        var to = from + by;
        if (from < 0 || to < 0 || to >= _order.Count) return;

        _order.Move(from, to);
        BootList.SelectedIndex = to;
    }
}

/// <summary>An entry of a choice box: what Hyper-V calls it, and what the user reads.</summary>
public sealed record Choice(string Value, string Text)
{
    public override string ToString() => Text;
}
