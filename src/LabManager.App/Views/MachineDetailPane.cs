using LabManager.App.Services;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.HyperV;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>
/// The Machines page detail pane: every Hyper-V operation for the selected VM,
/// grouped by area, with current values. It works for lab-managed and unmanaged VMs
/// alike. Built in code so the controls are compile-checked.
///
/// Values that the fast inventory already knows (CPU, memory, adapters) render at
/// once; what needs PowerShell (checkpoints, disks, firmware, start/stop actions,
/// integration services) is filled in when <see cref="HyperVOperations.GetVmDetailsAsync"/>
/// returns. Every operation reports through an InfoBar and then asks the page to
/// refresh, which re-shows this pane for the same VM.
/// </summary>
public sealed class MachineDetailPane : UserControl
{
    private readonly Func<Task> _refresh;
    private readonly Func<IReadOnlyList<HostVirtualSwitch>> _switches;

    private readonly InfoBar _resultBar = new() { IsClosable = true, IsOpen = false };
    private readonly ProgressRing _busy = new() { IsActive = false, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StackPanel _content = new() { Spacing = 10 };
    private readonly ContentControl _contentHost = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };

    private MachineOverview? _machine;
    private string? _shownKey;
    private int _version;
    private bool _working;

    private static HyperVOperations Ops => HyperVHost.Operations;

    public MachineDetailPane(Func<Task> refresh, Func<IReadOnlyList<HostVirtualSwitch>> switches)
    {
        _refresh = refresh;
        _switches = switches;
        _contentHost.Content = _content;

        var root = new StackPanel { Spacing = 10, Padding = new Thickness(16) };
        root.Children.Add(_resultBar);
        root.Children.Add(_busy);
        root.Children.Add(_contentHost);

        Content = new ScrollViewer { Content = root };
    }

    private string VmId => _machine?.Host?.Id ?? "";

    /// <summary>Shows the machine, or the placeholder when null.</summary>
    public async Task ShowAsync(MachineOverview? machine)
    {
        var version = ++_version;
        _machine = machine;

        // Keep the last result visible when the machine disappears (after a delete).
        if (machine is not null && machine.IdentityKey != _shownKey) _resultBar.IsOpen = false;
        _shownKey = machine?.IdentityKey;

        _content.Children.Clear();

        if (machine is null)
        {
            _content.Children.Add(Caption("Select a machine to manage it."));
            return;
        }

        _content.Children.Add(Header(machine));

        if (machine.Host is null)
        {
            _content.Children.Add(Caption(
                "This lab defines the machine, but it does not exist on the host. " +
                "There is nothing to manage in Hyper-V until the lab is deployed."));
            return;
        }

        _content.Children.Add(PowerSection());
        _content.Children.Add(ComputeSection(machine.Host));
        _content.Children.Add(NetworkSection(machine));

        var loading = Caption("Loading checkpoints, disks, firmware and services from Hyper-V...");
        _content.Children.Add(loading);

        var result = await Ops.GetVmDetailsAsync(VmId);
        if (version != _version) return; // the user moved on to another machine

        _content.Children.Remove(loading);

        var details = result.Success ? result.GetData<VmDetails>() : null;
        if (details is null)
        {
            Dialogs.ShowResult(_resultBar, result, "");
            _resultBar.Title = "Could not read the machine's Hyper-V details";
            _content.Children.Add(DangerSection(machine));
            return;
        }

        _content.Children.Add(CheckpointSection(details));
        _content.Children.Add(DiskSection(details));
        _content.Children.Add(FirmwareSection(details));
        _content.Children.Add(StartStopSection(details));
        _content.Children.Add(IntegrationSection(details));
        _content.Children.Add(DangerSection(machine));
    }

    // --- running operations ------------------------------------------------------

    /// <summary>Runs one operation: busy state, result InfoBar, then a page refresh.</summary>
    private async Task ActAsync(
        string success, Func<Task<HyperVOperationResult>> operation, Func<HyperVOperationResult, string?>? note = null)
    {
        if (_working) return;
        _working = true;
        _contentHost.IsEnabled = false;
        _busy.IsActive = true;

        try
        {
            var result = await operation();
            Dialogs.ShowResult(_resultBar, result, success);
            if (note?.Invoke(result) is { } extra) _resultBar.Message = extra;
            await _refresh();
        }
        catch (Exception ex)
        {
            App.Log($"Machine operation failed: {ex}");
            Dialogs.ShowError(_resultBar, "Operation failed", ex.Message);
        }
        finally
        {
            _working = false;
            _contentHost.IsEnabled = true;
            _busy.IsActive = false;
        }
    }

    private Button Btn(string text, Func<Task> click, string? tooltip = null)
    {
        var button = new Button { Content = text };
        if (tooltip is not null) ToolTipService.SetToolTip(button, tooltip);

        button.Click += async (_, _) =>
        {
            try
            {
                await click();
            }
            catch (Exception ex)
            {
                App.Log($"Machine action failed: {ex}");
                Dialogs.ShowError(_resultBar, "Operation failed", ex.Message);
            }
        };

        return button;
    }

    // --- sections ---------------------------------------------------------------

    private static UIElement Header(MachineOverview machine)
    {
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock { Text = machine.Name, Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });

        var kind = machine.IsUnmanaged ? "Unmanaged VM" : $"Lab {machine.LabName}";
        var state = machine.IsMissing ? "Not on host" : machine.State.ToString();
        panel.Children.Add(Caption($"{state}  -  {kind}"));

        if (machine.Host is { } host) panel.Children.Add(Caption($"Id {host.Id}  -  Generation {host.Generation}"));

        return panel;
    }

    private UIElement PowerSection()
    {
        var host = _machine!.Host!;
        var first = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var second = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

        first.Children.Add(Btn("Connect", () =>
        {
            HyperVOperations.OpenConsole(host.Name);
            return Task.CompletedTask;
        }, "Opens the VM console (vmconnect)."));
        first.Children.Add(Btn("Start", () => ActAsync("Started", () => Ops.StartVmAsync(VmId))));
        first.Children.Add(Btn("Shut down", () => ActAsync("Shutdown requested", () => Ops.ShutdownVmAsync(VmId)),
            "Asks the guest OS to shut down."));
        first.Children.Add(Btn("Turn off", async () =>
        {
            if (await Dialogs.ConfirmAsync(XamlRoot, $"Turn off '{host.Name}'?",
                    "This cuts the power without shutting the guest down. Unsaved data in the guest is lost.", "Turn off"))
                await ActAsync("Turned off", () => Ops.StopVmAsync(VmId));
        }));

        second.Children.Add(Btn("Save", () => ActAsync("Saved", () => Ops.SaveVmAsync(VmId)), "Saves state to disk and stops."));
        second.Children.Add(Btn("Pause", () => ActAsync("Paused", () => Ops.SuspendVmAsync(VmId))));
        second.Children.Add(Btn("Resume", () => ActAsync("Resumed", () => Ops.ResumeVmAsync(VmId)), "Resumes a paused VM or starts a saved one."));
        second.Children.Add(Btn("Reset", async () =>
        {
            if (await Dialogs.ConfirmAsync(XamlRoot, $"Reset '{host.Name}'?",
                    "A reset restarts the machine immediately, like pressing the reset button.", "Reset"))
                await ActAsync("Reset", () => Ops.RestartVmAsync(VmId));
        }));

        second.Children.Add(Btn("Guest access...", () =>
        {
            App.NavigateTo("Guest", host.Name);
            return Task.CompletedTask;
        }, "Opens the Guest page for this VM: run scripts, enable OpenSSH, open a terminal."));

        return Section("Power", Stack(first, second), expanded: true);
    }

    private UIElement ComputeSection(HostVirtualMachine host)
    {
        var cpu = Number("Processors", host.ProcessorCount, 1, 512);
        var dynamic = new ToggleSwitch { Header = "Dynamic memory", IsOn = host.DynamicMemoryEnabled };
        var startup = Number("Startup (MB)", host.MemoryStartupBytes / 1048576, 32, 12_000_000);
        var min = Number("Minimum (MB)", host.MemoryMinimumBytes / 1048576, 32, 12_000_000);
        var max = Number("Maximum (MB)", host.MemoryMaximumBytes / 1048576, 32, 12_000_000);

        return Section("Processor and memory", Stack(
            Caption("Both changes need the VM turned off."),
            Row(cpu, Btn("Apply processors", () =>
                ActAsync("Processor count set", () => Ops.SetProcessorCountAsync(VmId, (int)cpu.Value)))),
            dynamic,
            Row(startup, min, max),
            Btn("Apply memory", () => ActAsync("Memory set", () => Ops.SetMemoryAsync(
                VmId, dynamic.IsOn, (long)startup.Value * 1048576,
                dynamic.IsOn ? (long)min.Value * 1048576 : null,
                dynamic.IsOn ? (long)max.Value * 1048576 : null)))));
    }

    private UIElement NetworkSection(MachineOverview machine)
    {
        var host = machine.Host!;
        var nics = host.NetworkAdapters.ToList();
        var switches = _switches();

        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 180 };
        foreach (var nic in nics) list.Items.Add(DescribeNic(nic));

        HostNetworkAdapter? Selected() => list.SelectedIndex >= 0 && list.SelectedIndex < nics.Count ? nics[list.SelectedIndex] : null;

        var switchBox = new ComboBox { Header = "Switch", MinWidth = 200, ItemsSource = switches.Select(s => s.Name).ToList() };
        var vlan = Number("VLAN id", 1, 1, 4094);
        var nativeVlan = Number("Native VLAN", 0, 0, 4094);
        var allowed = new TextBox { Header = "Allowed VLANs", PlaceholderText = "10-20,30", MinWidth = 140 };
        var mac = new TextBox { Header = "Static MAC", PlaceholderText = "00155D010203", MinWidth = 160 };
        var legacy = new CheckBox { Content = "Legacy adapter (Generation 1)", IsEnabled = host.Generation == 1 };

        async Task WithNic(string what, Func<HostNetworkAdapter, Task> run)
        {
            if (Selected() is not { } nic)
            {
                Dialogs.ShowError(_resultBar, "No adapter selected", $"Select a network adapter to {what}.");
                return;
            }

            await run(nic);
        }

        string? SwitchId()
        {
            var name = switchBox.SelectedItem as string;
            return switches.FirstOrDefault(s => s.Name == name)?.Id;
        }

        var panel = Stack(
            list,
            Row(
                Btn("Connect to switch", () => WithNic("connect", async nic =>
                {
                    if (SwitchId() is not { } id)
                    {
                        Dialogs.ShowError(_resultBar, "No switch chosen", "Choose a switch first.");
                        return;
                    }

                    await ActAsync("Adapter connected", () => Ops.ConnectNicAsync(VmId, nic.Id, id));
                })),
                Btn("Disconnect", () => WithNic("disconnect", nic =>
                    ActAsync("Adapter disconnected", () => Ops.DisconnectNicAsync(VmId, nic.Id)))),
                Btn("Remove adapter", () => WithNic("remove", nic =>
                    ActAsync("Adapter removed", () => Ops.RemoveNicAsync(VmId, nic.Id))))),
            switchBox,
            Row(vlan,
                Btn("Set VLAN", () => WithNic("tag", nic =>
                    ActAsync("VLAN set", () => Ops.SetNicVlanAsync(VmId, nic.Id, (int)vlan.Value)))),
                Btn("Clear VLAN", () => WithNic("untag", nic =>
                    ActAsync("VLAN cleared", () => Ops.SetNicVlanAsync(VmId, nic.Id, null))))),
            Row(nativeVlan, allowed,
                Btn("Set trunk", () => WithNic("set as trunk", nic =>
                    ActAsync("Trunk set", () => Ops.SetNicTrunkAsync(VmId, nic.Id, (int)nativeVlan.Value, allowed.Text.Trim()))))),
            Row(mac,
                Btn("Set static MAC", () => WithNic("set a MAC", nic =>
                    ActAsync("MAC set", () => Ops.SetNicMacAsync(VmId, nic.Id, mac.Text.Trim())))),
                Btn("Dynamic MAC", () => WithNic("set a dynamic MAC", nic =>
                    ActAsync("MAC set to dynamic", () => Ops.SetNicMacAsync(VmId, nic.Id, null))))),
            Row(legacy,
                Btn("Add adapter", () => ActAsync("Adapter added",
                    () => Ops.AddNicAsync(VmId, null, SwitchId(), legacy.IsChecked == true)),
                    "Adds an adapter, connected to the chosen switch if one is selected.")));

        var drift = AddressDrift.Compare(machine.Definition, host);
        if (drift.Count > 0)
        {
            var at = 1;
            panel.Children.Insert(at++, Caption("Planned and actual address per adapter:"));
            foreach (var d in drift)
            {
                var text = $"{d.MacAddress}: planned {d.PlannedIpv4 ?? "DHCP/none"}, actual {d.ActualIpv4 ?? "unknown"}"
                    + (d.HasDrift ? "  - DRIFT" : "");
                panel.Children.Insert(at++, Caption(text));
            }
        }

        return Section("Network adapters", panel, expanded: true);
    }

    private static string DescribeNic(HostNetworkAdapter nic)
    {
        var binding = nic.Binding switch
        {
            SwitchBinding.Connected => $"switch {nic.SwitchName}",
            SwitchBinding.Unresolved => $"bound to an unknown switch ({nic.SwitchId})",
            _ => "not connected",
        };

        var vlan = nic.VlanMode switch
        {
            VlanMode.Access => $"VLAN {nic.VlanId}",
            VlanMode.Trunk => $"trunk native {nic.VlanId}, allowed {nic.TrunkAllowedVlanIds}",
            VlanMode.Isolated => "isolated VLAN",
            _ => "no VLAN",
        };

        var ips = nic.GuestIpAddresses.Count > 0 ? $"  [{string.Join(", ", nic.GuestIpAddresses)}]" : "";

        return $"{nic.Name}{(nic.IsLegacy ? " (legacy)" : "")}  {nic.MacAddress}  {binding}  {vlan}{ips}";
    }

    private UIElement CheckpointSection(VmDetails details)
    {
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 160 };
        foreach (var c in details.Checkpoints)
            list.Items.Add($"{c.Name}  -  {FormatDate(c.Created)}  ({c.Type})");

        CheckpointInfo? Selected() => list.SelectedIndex >= 0 ? details.Checkpoints[list.SelectedIndex] : null;

        async Task WithCheckpoint(string what, Func<CheckpointInfo, Task> run)
        {
            if (Selected() is { } c) await run(c);
            else Dialogs.ShowError(_resultBar, "No checkpoint selected", $"Select a checkpoint to {what}.");
        }

        return Section($"Checkpoints ({details.Checkpoints.Count})", Stack(
            list,
            Row(
                Btn("Create", async () =>
                {
                    var name = await Dialogs.PromptAsync(XamlRoot, "Create checkpoint", "Checkpoint name",
                        $"{_machine!.Name} - {DateTime.Now:yyyy-MM-dd HH:mm}", "Create");
                    if (name is not null) await ActAsync("Checkpoint created", () => Ops.CreateCheckpointAsync(VmId, name));
                }),
                Btn("Apply", () => WithCheckpoint("apply", async c =>
                {
                    if (await Dialogs.ConfirmAsync(XamlRoot, $"Apply '{c.Name}'?",
                            "The VM returns to this checkpoint. Changes made since are lost.", "Apply"))
                        await ActAsync("Checkpoint applied", () => Ops.ApplyCheckpointAsync(VmId, c.Id));
                })),
                Btn("Rename", () => WithCheckpoint("rename", async c =>
                {
                    var name = await Dialogs.PromptAsync(XamlRoot, "Rename checkpoint", "New name", c.Name, "Rename");
                    if (name is not null) await ActAsync("Checkpoint renamed", () => Ops.RenameCheckpointAsync(VmId, c.Id, name));
                })),
                Btn("Remove", () => WithCheckpoint("remove", async c =>
                {
                    if (await Dialogs.ConfirmAsync(XamlRoot, $"Remove checkpoint '{c.Name}'?",
                            "The checkpoint is deleted and its changes are merged into the parent disk.", "Remove"))
                        await ActAsync("Checkpoint removed", () => Ops.RemoveCheckpointAsync(VmId, c.Id));
                })))));
    }

    private UIElement DiskSection(VmDetails details)
    {
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 180 };
        foreach (var d in details.Disks)
        {
            var size = d.SizeBytes is { } s ? $"{s / 1073741824.0:F1} GB" : "size unknown";
            var used = d.FileSizeBytes is { } f ? $", {f / 1073741824.0:F1} GB used" : "";
            var parent = string.IsNullOrEmpty(d.ParentPath) ? "" : $"  parent {d.ParentPath}";
            list.Items.Add($"{d.ControllerType} {d.ControllerNumber}:{d.ControllerLocation}  {d.Path}  ({size}{used}, {d.VhdType}){parent}");
        }

        async Task WithDisk(string what, Func<DiskInfo, Task> run)
        {
            if (list.SelectedIndex >= 0) await run(details.Disks[list.SelectedIndex]);
            else Dialogs.ShowError(_resultBar, "No disk selected", $"Select a disk to {what}.");
        }

        return Section($"Virtual disks ({details.Disks.Count})", Stack(
            list,
            Row(
                Btn("Attach existing", async () =>
                {
                    var path = await Dialogs.PromptAsync(XamlRoot, "Attach disk", @"Path of a .vhd or .vhdx file", "", "Attach");
                    if (path is not null) await ActAsync("Disk attached", () => Ops.AttachVhdAsync(VmId, path));
                }),
                Btn("Create and attach", async () =>
                {
                    var path = await Dialogs.PromptAsync(XamlRoot, "Create disk", @"Path of the new .vhdx file", "", "Next");
                    if (path is null) return;

                    var gb = await Dialogs.PromptAsync(XamlRoot, "Create disk", "Size in GB", "60", "Create");
                    if (gb is null || !double.TryParse(gb, out var size) || size <= 0)
                    {
                        Dialogs.ShowError(_resultBar, "Invalid size", "Enter the size in GB as a number.");
                        return;
                    }

                    await ActAsync("Disk created and attached", async () =>
                    {
                        var created = await Ops.CreateVhdAsync(path, (long)(size * 1073741824));
                        return created.Success ? await Ops.AttachVhdAsync(VmId, path) : created;
                    });
                })),
            Row(
                Btn("Detach", () => WithDisk("detach", d =>
                    ActAsync("Disk detached", () => Ops.DetachVhdAsync(VmId, d.ControllerType ?? "SCSI", d.ControllerNumber, d.ControllerLocation)))),
                Btn("Resize", () => WithDisk("resize", async d =>
                {
                    var gb = await Dialogs.PromptAsync(XamlRoot, "Resize disk", "New size in GB (disks can grow)",
                        d.SizeBytes is { } s ? (s / 1073741824).ToString() : "", "Resize");
                    if (gb is null || !double.TryParse(gb, out var size) || size <= 0)
                    {
                        if (gb is not null) Dialogs.ShowError(_resultBar, "Invalid size", "Enter the size in GB as a number.");
                        return;
                    }

                    await ActAsync("Disk resized", () => Ops.ResizeVhdAsync(d.Path, (long)(size * 1073741824)));
                })),
                Btn("Inspect", () => WithDisk("inspect", async d =>
                {
                    var result = await Ops.InspectVhdAsync(d.Path);
                    if (!result.Success) { Dialogs.ShowResult(_resultBar, result, ""); return; }

                    var info = result.GetData<DiskInfo>()!;
                    await Dialogs.ConfirmAsync(XamlRoot, "Disk details",
                        $"{info.Path}\nFormat: {info.VhdFormat}  Type: {info.VhdType}\n" +
                        $"Size: {(info.SizeBytes ?? 0) / 1073741824.0:F1} GB  File: {(info.FileSizeBytes ?? 0) / 1073741824.0:F1} GB\n" +
                        $"Parent: {(string.IsNullOrEmpty(info.ParentPath) ? "none" : info.ParentPath)}", "Close");
                })),
                Btn("Delete disk file", () => WithDisk("delete", async d =>
                {
                    var fileName = Path.GetFileName(d.Path);
                    if (await Dialogs.ConfirmTypedAsync(XamlRoot, $"Delete '{fileName}'?",
                            $"The disk is detached from '{_machine!.Name}' and its file {d.Path} is deleted. " +
                            "It is refused if another VM uses it. This cannot be undone.",
                            fileName, "Delete"))
                        await ActAsync("Disk deleted", () => Ops.DetachVhdAsync(
                            VmId, d.ControllerType ?? "SCSI", d.ControllerNumber, d.ControllerLocation, deleteFile: true));
                })))));
    }

    private UIElement FirmwareSection(VmDetails details)
    {
        var generation1 = details.Generation == 1;
        var order = details.Firmware.BootOrder.ToList();
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 160 };

        void Fill(int select = -1)
        {
            list.Items.Clear();
            foreach (var e in order) list.Items.Add(e.Description);
            if (select >= 0) list.SelectedIndex = select;
        }

        void Move(int delta)
        {
            var i = list.SelectedIndex;
            var j = i + delta;
            if (i < 0 || j < 0 || j >= order.Count) return;

            (order[i], order[j]) = (order[j], order[i]);
            Fill(j);
        }

        Fill();

        var panel = Stack(
            Caption(generation1 ? "BIOS startup order (Generation 1)" : "Firmware boot order (Generation 2)"),
            list,
            Row(
                Btn("Move up", () => { Move(-1); return Task.CompletedTask; }),
                Btn("Move down", () => { Move(1); return Task.CompletedTask; }),
                Btn("Apply boot order", () => ActAsync("Boot order set",
                    () => Ops.SetBootOrderAsync(VmId, order.Select(e => e.Key).ToList(), generation1)))));

        if (!generation1)
        {
            var secure = new ToggleSwitch { Header = "Secure Boot", IsOn = details.Firmware.SecureBootEnabled };
            var template = new ComboBox
            {
                Header = "Template",
                MinWidth = 260,
                ItemsSource = new[] { "MicrosoftWindows", "MicrosoftUEFICertificateAuthority", "OpenSourceShieldedVM" },
                SelectedItem = details.Firmware.SecureBootTemplate,
            };

            panel.Children.Add(secure);
            panel.Children.Add(Row(template, Btn("Apply Secure Boot", () => ActAsync("Secure Boot set",
                () => Ops.SetSecureBootAsync(VmId, secure.IsOn, template.SelectedItem as string)))));
        }

        return Section("Boot order and Secure Boot", panel);
    }

    private UIElement StartStopSection(VmDetails details)
    {
        var start = new ComboBox
        {
            Header = "When the host starts",
            MinWidth = 200,
            ItemsSource = new[] { "Nothing", "StartIfRunning", "Start" },
            SelectedItem = details.AutomaticStartAction,
        };

        var delay = Number("Start delay (seconds)", details.AutomaticStartDelaySeconds, 0, 86400);

        var stop = new ComboBox
        {
            Header = "When the host shuts down",
            MinWidth = 200,
            ItemsSource = new[] { "Save", "TurnOff", "ShutDown" },
            SelectedItem = details.AutomaticStopAction,
        };

        return Section("Automatic start and stop", Stack(
            Row(start, delay),
            stop,
            Btn("Apply", () => ActAsync("Automatic actions set", () => Ops.SetAutomaticActionsAsync(
                VmId, start.SelectedItem as string ?? "Nothing", (int)delay.Value, stop.SelectedItem as string ?? "Save")))));
    }

    private UIElement IntegrationSection(VmDetails details)
    {
        var panel = new StackPanel { Spacing = 2 };

        foreach (var service in details.IntegrationServices)
        {
            var box = new CheckBox { Content = $"{service.Name}  ({service.Status})", IsChecked = service.Enabled };
            var name = service.Name;

            box.Click += async (_, _) =>
            {
                var enable = box.IsChecked == true;

                try
                {
                    await ActAsync($"{name} {(enable ? "enabled" : "disabled")}",
                        () => Ops.SetIntegrationServiceAsync(VmId, name, enable));
                }
                catch (Exception ex)
                {
                    Dialogs.ShowError(_resultBar, "Operation failed", ex.Message);
                }
            };

            panel.Children.Add(box);
        }

        return Section("Integration services", panel);
    }

    private UIElement DangerSection(MachineOverview machine)
    {
        return Section("Rename and delete", Stack(
            Row(
                Btn("Rename VM", async () =>
                {
                    var name = await Dialogs.PromptAsync(XamlRoot, "Rename VM", "New name", machine.Name, "Rename");
                    if (name is not null) await ActAsync("VM renamed", () => Ops.RenameVmAsync(VmId, name));
                }),
                Btn("Delete VM...", () => DeleteVmAsync(machine)))));
    }

    private async Task DeleteVmAsync(MachineOverview machine)
    {
        if (machine.State != VmState.Off)
        {
            Dialogs.ShowError(_resultBar, "Turn the VM off first", "A VM must be off before it can be deleted.");
            return;
        }

        var planResult = await Ops.GetRemovalPlanAsync(VmId);
        var plan = planResult.Success ? planResult.GetData<RemovalPlan>() : null;
        if (plan is null)
        {
            Dialogs.ShowResult(_resultBar, planResult, "");
            return;
        }

        // List what would go before asking, and let the user opt in per disk.
        var boxes = new List<(CheckBox Box, DiskInfo Disk)>();
        var diskPanel = new StackPanel { Spacing = 4 };
        diskPanel.Children.Add(Caption($"{plan.CheckpointCount} checkpoint(s). Disks of this VM (files are kept unless ticked):"));

        foreach (var disk in plan.Disks)
        {
            var size = disk.SizeBytes is { } s ? $" ({s / 1073741824.0:F1} GB)" : "";
            var box = new CheckBox
            {
                Content = $"Also delete {disk.Path}{size}" + (disk.AttachedDirectly ? "" : "  [parent of a differencing disk]"),
                IsEnabled = !disk.SharedWithOtherVm,
            };

            if (disk.SharedWithOtherVm)
                ToolTipService.SetToolTip(box, "Another VM uses this file, so it is kept.");

            boxes.Add((box, disk));
            diskPanel.Children.Add(box);
        }

        var confirmed = await Dialogs.ConfirmTypedAsync(XamlRoot, $"Delete '{machine.Name}'?",
            $"This removes the virtual machine '{machine.Name}' from Hyper-V. It cannot be undone.",
            machine.Name, "Delete", diskPanel);

        if (!confirmed) return;

        var paths = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Disk.Path).ToList();

        await ActAsync("VM deleted", () => Ops.RemoveVmAsync(VmId, paths), result =>
            result.Success && result.GetData<RemoveVmOutcome>() is { SkippedVhds.Count: > 0 } outcome
                ? "Kept: " + string.Join("; ", outcome.SkippedVhds.Select(s => $"{s.Path} ({s.Reason})"))
                : null);
    }

    // --- small builders ----------------------------------------------------------

    private static Expander Section(string header, UIElement content, bool expanded = false) =>
        new()
        {
            Header = header,
            Content = content,
            IsExpanded = expanded,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };

    private static StackPanel Stack(params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = 8 };
        foreach (var c in children) panel.Children.Add(c);
        return panel;
    }

    private static StackPanel Row(params UIElement[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Bottom };
        foreach (var c in children) panel.Children.Add(c);
        return panel;
    }

    private static NumberBox Number(string header, double value, double min, double max) =>
        new()
        {
            Header = header,
            Minimum = min,
            Maximum = max,
            Value = value,
            Width = 150,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };

    private static TextBlock Caption(string text) =>
        new()
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };

    private static string FormatDate(string iso) =>
        DateTimeOffset.TryParse(iso, out var d) ? d.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : iso;
}
