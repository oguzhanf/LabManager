using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.HyperV;
using Microsoft.UI.Xaml.Controls;

namespace LabManager.App.Views;

/// <summary>A tab with a heading, its buttons, and a card for each part of the machine.</summary>
public abstract partial class MachineCardsTab : UserControl, IMachineTab
{
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly CardList _cards;

    private protected MachineCardsTab(string title, string empty)
    {
        _cards = new CardList { Empty = empty };
        IsTabStop = false;
        HorizontalContentAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch;
        Content = new StackPanel { Spacing = 12, Children = { new SectionHeader { Title = title, Actions = _buttons }, _cards } };
    }

    private protected void AddButton(ResourceAction action) =>
        _buttons.Children.Add(new ActionButtons { Actions = new ResourceActions(action, []) });

    private protected static HyperVOperations Ops => HyperVHost.Operations;

    private protected MachineOverview Machine { get; private set; } = new();

    /// <summary>What PowerShell read. Empty in a tab that does not ask for it.</summary>
    private protected VmDetails Details { get; private set; } = new();

    void IMachineTab.Show(MachineOverview machine, VmDetails? details)
    {
        Machine = machine;
        Details = details ?? new();
        _cards.Items = GetCards();
    }

    private protected abstract IReadOnlyList<CardItem> GetCards();

    private protected static ResourceAction Change(string text, string glyph, Func<Task> run, string hint = "") =>
        new(text, glyph, run, CapabilityArea.Machines) { Hint = hint };

    private protected Task RunAsync(string doing, string done, string failed, Func<string, Task<HyperVOperationResult>> operation) =>
        MachineActions.RunAsync(Machine, doing, done, failed, operation);
}

/// <summary>Network adapters: their switch, VLAN and addresses, and how those differ from the lab definition.</summary>
public sealed partial class MachineNetworkTab : MachineCardsTab
{
    public MachineNetworkTab() : base("Network adapters", "This machine has no network adapter.") => AddButton(Change("Add adapter…", "\uE710", AddAsync));

    private protected override IReadOnlyList<CardItem> GetCards()
    {
        var planned = AddressDrift.Compare(Machine.Definition, Machine.Host);
        var adapters = Machine.Host?.NetworkAdapters ?? [];

        // An adapter of the definition that the machine does not have.
        var absent = planned.Where(p => p.PlannedIpv4 is not null && adapters.All(a => a.MacAddress != p.MacAddress))
            .Select(p => new CardItem("Planned adapter", "The machine has no adapter with this MAC address.",
                [new Fact("Planned address", p.PlannedIpv4!, IsCode: true), new Fact("MAC address", MacText(p.MacAddress), IsCode: true)],
                Look: new StatusLook(StatusKind.Caution, "Missing")));

        return [.. adapters.Select(a => CardOf(a, planned.FirstOrDefault(p => p.MacAddress == a.MacAddress))), .. absent];
    }

    private CardItem CardOf(HostNetworkAdapter nic, NicAddressComparison? plan)
    {
        var facts = new List<Fact>
        {
            new("Network", nic.Binding switch
            {
                SwitchBinding.Connected => nic.SwitchName,
                SwitchBinding.Unresolved => $"A switch that does not exist ({nic.SwitchId})",
                _ => "Not connected",
            }),
        };

        if (nic.VlanMode != VlanMode.Untagged)
            facts.Add(new Fact("VLAN", nic.VlanMode switch
            {
                VlanMode.Access => nic.VlanId.ToString(),
                VlanMode.Trunk => $"Trunk: {nic.TrunkAllowedVlanIds}, untagged traffic in {nic.VlanId}",
                _ => "Isolated",
            }));

        if (nic.GuestIpAddresses.Count > 0) facts.Add(new Fact("Address", string.Join(Environment.NewLine, nic.GuestIpAddresses), IsCode: true));
        if (plan?.PlannedIpv4 is { } planned && !nic.GuestIpAddresses.Contains(planned)) facts.Add(new Fact("Planned address", planned, IsCode: true));
        facts.Add(new Fact("MAC address", nic.MacAddress.Length > 0 ? MacText(nic.MacAddress) : "Not assigned yet", IsCode: true));

        var look = nic.Binding switch
        {
            SwitchBinding.Unresolved => new StatusLook(StatusKind.Critical, "Unknown switch"),
            SwitchBinding.Disconnected => new StatusLook(StatusKind.Neutral, "Not connected"),
            _ => plan is { HasDrift: true } ? new StatusLook(StatusKind.Caution, "Not as planned") : null,
        };

        return new CardItem(nic.Name, nic.IsLegacy ? "Legacy adapter" : "", facts, new ResourceActions(null,
        [
            Change("Change…", "\uE70F", () => ChangeAsync(nic), "Its switch, VLAN and MAC address"),
            Change("Disconnect", "\uE8CD", () => RunAsync("Disconnecting", $"{nic.Name} was disconnected", $"{nic.Name} was not disconnected",
                id => Ops.DisconnectNicAsync(id, nic.Id))) with { IsEnabled = nic.Binding != SwitchBinding.Disconnected },
            Change("Remove…", "\uE74D", () => RemoveAsync(nic)) with { StartsGroup = true },
        ]), look);
    }

    /// <summary>"00-15-5D-01-02-03".</summary>
    private static string MacText(string mac)
    {
        var digits = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        return digits.Length == 12 ? string.Join('-', digits.Chunk(2).Select(pair => new string(pair))) : mac;
    }

    private async Task AddAsync()
    {
        var dialog = new AdapterDialog(App.Host.Current?.Switches ?? [], Machine) { XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        await RunAsync("Adding an adapter", $"{Machine.Name} has a new adapter", "The adapter was not added",
            id => Ops.AddNicAsync(id, null, dialog.SwitchId, dialog.IsLegacy));
    }

    private async Task ChangeAsync(HostNetworkAdapter nic)
    {
        var dialog = new AdapterDialog(App.Host.Current?.Switches ?? [], Machine, nic) { XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await MachineActions.SaveAsync(Machine, $"adapter {nic.Name}", dialog.GetChanges(Ops));
    }

    private async Task RemoveAsync(HostNetworkAdapter nic)
    {
        if (await Dialogs.ConfirmAsync(XamlRoot, $"Remove '{nic.Name}'?",
                $"{Machine.Name} loses this adapter and the settings the guest has for it.", "Remove"))
            await RunAsync("Removing an adapter", $"{nic.Name} was removed", $"{nic.Name} was not removed", id => Ops.RemoveNicAsync(id, nic.Id));
    }
}

/// <summary>Virtual disks.</summary>
public sealed partial class MachineDisksTab : MachineCardsTab
{
    private const long Gb = 1L << 30;

    public MachineDisksTab() : base("Virtual disks", "This machine has no virtual disk.")
    {
        AddButton(Change("Create…", "\uE710", CreateAsync, "Creates a disk and attaches it"));
        AddButton(Change("Attach…", "\uE723", AttachAsync, "Attaches a disk file that exists"));
    }

    private protected override IReadOnlyList<CardItem> GetCards() => Details.Disks.Select(disk => new CardItem(
        Path.GetFileName(disk.Path), Path.GetDirectoryName(disk.Path) ?? "", FactsOf(disk), new ResourceActions(null,
        [
            Change("Resize…", "\uE740", () => ResizeAsync(disk)),
            new ResourceAction("Inspect…", "\uE721", () => InspectAsync(disk)) { Hint = "Reads the file again" },
            Change("Detach…", "\uE8CD", () => DetachAsync(disk)) with { StartsGroup = true },
            Change("Delete file…", "\uE74D", () => DeleteAsync(disk)),
        ]))).ToList();

    private static List<Fact> FactsOf(DiskInfo disk)
    {
        var facts = new List<Fact>
        {
            new("Size", disk.SizeBytes is { } size
                ? Format.Bytes(size) + (disk.FileSizeBytes is { } used ? $", {Format.Bytes(used)} used on the host" : "")
                : "Not known"),
        };
        var type = string.Join(", ", new[] { disk.VhdType, disk.VhdFormat }.Where(t => !string.IsNullOrEmpty(t)));
        if (type.Length > 0) facts.Add(new Fact("Type", type));
        if (!string.IsNullOrEmpty(disk.ParentPath)) facts.Add(new Fact("Based on", disk.ParentPath, IsCode: true));
        if (disk.ControllerType is not null) facts.Add(new Fact("Attached to", $"{disk.ControllerType} {disk.ControllerNumber}:{disk.ControllerLocation}"));
        return facts;
    }

    private async Task AttachAsync()
    {
        var path = await Dialogs.PromptAsync(XamlRoot, "Attach a disk", "Path of a .vhd or .vhdx file", confirmText: "Attach");
        if (path is not null)
            await RunAsync("Attaching a disk", $"{Path.GetFileName(path)} was attached", "The disk was not attached", id => Ops.AttachVhdAsync(id, path));
    }

    private async Task CreateAsync()
    {
        var folder = Details.Disks.Select(d => Path.GetDirectoryName(d.Path)).FirstOrDefault(d => !string.IsNullOrEmpty(d))
            ?? App.Host.Current?.Host?.VirtualHardDiskPath ?? "";
        var path = new TextBox { Header = "File", Text = Path.Combine(folder, $"{Machine.Name}-data{Details.Disks.Count}.vhdx"), MinWidth = 420 };
        var size = new NumberBox
        {
            Header = "Size (GB)", Value = 60, Minimum = 1, Maximum = 65536, Width = 160,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };

        if (!await Dialogs.ConfirmAsync(XamlRoot, "Create a disk", new StackPanel { Spacing = 12, Children = { path, size } }, "Create")) return;

        var (file, bytes) = (path.Text.Trim(), (long)(size.Value * Gb));
        await RunAsync("Creating a disk", $"{Path.GetFileName(file)} was created and attached", "The disk was not created and attached", async id =>
        {
            var created = await Ops.CreateVhdAsync(file, bytes);
            return created.Success ? await Ops.AttachVhdAsync(id, file) : created;
        });
    }

    private async Task ResizeAsync(DiskInfo disk)
    {
        var name = Path.GetFileName(disk.Path);
        var size = new NumberBox
        {
            Header = "New size (GB)", Value = (disk.SizeBytes ?? 0) / (double)Gb, Minimum = 1, Maximum = 65536, Width = 160,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };
        var text = new TextBlock
        {
            Text = "A disk can grow. The guest then has to extend its volume to use the space.", TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
        };

        if (!await Dialogs.ConfirmAsync(XamlRoot, $"Resize '{name}'", new StackPanel { Spacing = 12, Children = { text, size } }, "Resize")) return;

        var bytes = (long)(size.Value * Gb);
        await RunAsync("Resizing a disk", $"{name} was resized", $"{name} was not resized", _ => Ops.ResizeVhdAsync(disk.Path, bytes));
    }

    private async Task InspectAsync(DiskInfo disk)
    {
        var result = await Ops.InspectVhdAsync(disk.Path);
        if (!result.Success || result.GetData<DiskInfo>() is not { } info)
        {
            MachineActions.Report(result, $"{Path.GetFileName(disk.Path)} could not be read");
            return;
        }

        await Dialogs.ShowAsync(XamlRoot, Path.GetFileName(info.Path), new FactList
        {
            Facts = [new Fact("Path", info.Path, IsCode: true), .. FactsOf(info), .. string.IsNullOrEmpty(info.ParentPath) ? [new Fact("Based on", "No other disk")] : Array.Empty<Fact>()],
        });
    }

    private async Task DetachAsync(DiskInfo disk)
    {
        var name = Path.GetFileName(disk.Path);
        if (await Dialogs.ConfirmAsync(XamlRoot, $"Detach '{name}'?", $"{Machine.Name} no longer sees this disk. The file stays where it is.", "Detach"))
            await RunAsync("Detaching a disk", $"{name} was detached", $"{name} was not detached",
                id => Ops.DetachVhdAsync(id, disk.ControllerType ?? "SCSI", disk.ControllerNumber, disk.ControllerLocation));
    }

    private async Task DeleteAsync(DiskInfo disk)
    {
        var name = Path.GetFileName(disk.Path);
        if (await Dialogs.ConfirmTypedAsync(XamlRoot, $"Delete '{name}'?",
                $"The disk is detached from '{Machine.Name}' and its file {disk.Path} is deleted. " +
                "It is refused if another machine uses it. This cannot be undone.", name, "Delete"))
            await RunAsync("Deleting a disk", $"{name} was deleted", $"{name} was not deleted",
                id => Ops.DetachVhdAsync(id, disk.ControllerType ?? "SCSI", disk.ControllerNumber, disk.ControllerLocation, deletePath: disk.Path));
    }
}

/// <summary>Checkpoints, newest first.</summary>
public sealed partial class MachineCheckpointsTab : MachineCardsTab
{
    public MachineCheckpointsTab() : base("Checkpoints", "No checkpoint. Create one before you try something, and go back to it when it did not work.") =>
        AddButton(Change("Create…", "\uE722", CreateAsync));

    private protected override IReadOnlyList<CardItem> GetCards() => Details.Checkpoints
        .Select(c => (Checkpoint: c, Created: DateTimeOffset.TryParse(c.Created, out var at) ? at : (DateTimeOffset?)null))
        .OrderByDescending(c => c.Created)
        .Select(c => new CardItem(c.Checkpoint.Name, string.Join("  ·  ", new[]
        {
            c.Created is { } created ? $"Created {Format.When(created)}" : c.Checkpoint.Created,
            c.Checkpoint.Type,
            Details.Checkpoints.FirstOrDefault(p => p.Id == c.Checkpoint.ParentId) is { } parent ? $"after '{parent.Name}'" : "",
        }.Where(p => p.Length > 0)), Actions: new ResourceActions(null,
        [
            Change("Apply…", "\uE7A7", () => ApplyAsync(c.Checkpoint), "Takes the machine back to this checkpoint"),
            Change("Rename…", "\uE8AC", () => RenameAsync(c.Checkpoint)),
            Change("Remove…", "\uE74D", () => RemoveAsync(c.Checkpoint)) with { StartsGroup = true },
        ])))
        .ToList();

    private async Task CreateAsync()
    {
        var name = await Dialogs.PromptAsync(XamlRoot, "Create a checkpoint", "Name", $"{Machine.Name} - {DateTime.Now:yyyy-MM-dd HH:mm}", "Create");
        if (name is not null)
            await RunAsync("Creating a checkpoint", $"{Machine.Name} has a new checkpoint", "The checkpoint was not created", id => Ops.CreateCheckpointAsync(id, name));
    }

    private async Task ApplyAsync(CheckpointInfo checkpoint)
    {
        if (await Dialogs.ConfirmAsync(XamlRoot, $"Apply '{checkpoint.Name}'?", $"{Machine.Name} returns to this checkpoint. Changes made since are lost.", "Apply"))
            await RunAsync("Applying a checkpoint", $"{Machine.Name} is back at '{checkpoint.Name}'", "The checkpoint was not applied",
                id => Ops.ApplyCheckpointAsync(id, checkpoint.Id));
    }

    private async Task RenameAsync(CheckpointInfo checkpoint)
    {
        var name = await Dialogs.PromptAsync(XamlRoot, "Rename the checkpoint", "New name", checkpoint.Name, "Rename");
        if (name is not null && name != checkpoint.Name)
            await RunAsync("Renaming a checkpoint", $"The checkpoint is now called '{name}'", "The checkpoint was not renamed",
                id => Ops.RenameCheckpointAsync(id, checkpoint.Id, name));
    }

    private async Task RemoveAsync(CheckpointInfo checkpoint)
    {
        if (await Dialogs.ConfirmAsync(XamlRoot, $"Remove '{checkpoint.Name}'?",
                "The checkpoint is deleted and its changes are merged into the disk it is based on. The machine stays as it is.", "Remove"))
            await RunAsync("Removing a checkpoint", $"'{checkpoint.Name}' was removed", "The checkpoint was not removed",
                id => Ops.RemoveCheckpointAsync(id, checkpoint.Id));
    }
}
