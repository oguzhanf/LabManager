using LabManager.Core.Inventory;
using LabManager.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LabManager.App.ViewModels;

/// <summary>Shared colour coding so state reads the same on every page.</summary>
public static class StateColours
{
    public static Brush ForState(VmState state, bool isMissing = false)
    {
        if (isMissing) return new SolidColorBrush(Colors.OrangeRed);

        return state switch
        {
            VmState.Running => new SolidColorBrush(Color.FromArgb(255, 44, 160, 90)),
            VmState.Off => new SolidColorBrush(Color.FromArgb(255, 130, 130, 130)),
            VmState.Paused or VmState.Saved => new SolidColorBrush(Color.FromArgb(255, 220, 170, 40)),
            VmState.Unknown => new SolidColorBrush(Color.FromArgb(120, 130, 130, 130)),
            _ => new SolidColorBrush(Color.FromArgb(255, 60, 130, 220)),
        };
    }

    public static Brush ForHealth(LabHealth health) => health switch
    {
        LabHealth.Healthy => new SolidColorBrush(Color.FromArgb(255, 44, 130, 80)),
        LabHealth.PartiallyDeployed => new SolidColorBrush(Color.FromArgb(255, 190, 140, 30)),
        LabHealth.Unreadable => new SolidColorBrush(Color.FromArgb(255, 190, 60, 50)),
        LabHealth.DuplicateOfAnotherLab => new SolidColorBrush(Color.FromArgb(255, 125, 125, 133)),
        LabHealth.Unknown => new SolidColorBrush(Color.FromArgb(255, 90, 110, 130)),
        _ => new SolidColorBrush(Color.FromArgb(255, 130, 110, 160)),
    };

    public static string HealthLabel(LabHealth health) => health switch
    {
        LabHealth.Healthy => "Healthy",
        LabHealth.PartiallyDeployed => "Partly deployed",
        LabHealth.NotDeployed => "Not deployed",
        LabHealth.NoMachinesDefined => "No machines",
        LabHealth.Unreadable => "Unreadable",
        LabHealth.DuplicateOfAnotherLab => "Backup copy",
        LabHealth.Unknown => "State unknown",
        _ => "Unknown",
    };
}

/// <summary>A machine row.</summary>
public sealed class MachineListItem(MachineOverview machine)
{
    public MachineOverview Source { get; } = machine;

    public string Name => machine.Name;
    public string LabName => machine.LabName.Length > 0 ? machine.LabName : "—";
    public string StateLabel => machine.IsMissing ? "Not on host" : machine.State.ToString();
    public string Address => machine.DisplayIpAddress ?? "—";
    public string Roles => machine.RoleNames.Count > 0 ? string.Join(", ", machine.RoleNames) : "—";
    public string Switches => machine.SwitchNames.Count > 0 ? string.Join(", ", machine.SwitchNames) : "—";

    public string Management => machine switch
    {
        { IsUnmanaged: true } => "Unmanaged",
        { IsSharedAcrossLabs: true } => "Shared",
        _ => "AutomatedLab",
    };

    public string Hardware => machine.Host is { } host
        ? $"{host.ProcessorCount} vCPU, {host.MemoryStartupBytes / 1024 / 1024} MB"
        : machine.Definition is { } definition
            ? $"{definition.ProcessorCount} vCPU, {definition.MemoryBytes / 1024 / 1024} MB"
            : "—";

    public Brush StateBrush => StateColours.ForState(machine.State, machine.IsMissing);
}

/// <summary>
/// A lab row, with its machines nested underneath. Updated in place on refresh so
/// an expanded lab stays expanded and a running job keeps its progress display.
/// </summary>
public sealed class LabListItem : ObservableItem
{
    private LabOverview _lab;
    private bool _isBusy;
    private string _busyText = "";

    public LabListItem(LabOverview lab)
    {
        _lab = lab;
        foreach (var machine in lab.Machines) Machines.Add(new LabMachineItem(machine));
    }

    public LabOverview Source => _lab;

    public string Name => _lab.Name;

    public string Counts =>
        $"{_lab.DefinedCount} defined  •  {_lab.DeployedCount} deployed  •  {_lab.RunningCount} running";

    public string HealthLabel => StateColours.HealthLabel(_lab.Health);
    public Brush HealthBrush => StateColours.ForHealth(_lab.Health);

    public string HealthDetail => _lab.HealthDetail;
    public Visibility HasHealthDetail =>
        _lab.HealthDetail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public bool IsDuplicate => _lab.IsDuplicateOfAnotherLab;

    /// <summary>
    /// Remove deletes the lab's VMs. For a backup copy those are the original's VMs,
    /// so the button is hidden and the guard in the page refuses as well.
    /// </summary>
    public Visibility RemoveVisibility => IsDuplicate ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// Deleting only the definition folder is safe when the lab owns no live VMs of
    /// its own: a backup copy, a lab that was never deployed, one that defines
    /// nothing, or one whose folder cannot be read.
    /// </summary>
    public Visibility DeleteDefinitionVisibility =>
        _lab.Health is LabHealth.DuplicateOfAnotherLab or LabHealth.NotDeployed
            or LabHealth.NoMachinesDefined or LabHealth.Unreadable
            ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Install only makes sense for machines that are not yet on the host.</summary>
    public bool CanInstall => !_isBusy && !IsDuplicate
        && _lab.Health is LabHealth.NotDeployed or LabHealth.PartiallyDeployed;

    public bool CanOperate => !_isBusy && _lab.Health != LabHealth.Unknown;
    public bool CanRemove => !_isBusy && !IsDuplicate;
    public bool IsIdle => !_isBusy;

    public bool IsBusy => _isBusy;
    public string BusyText => _busyText;
    public Visibility BusyVisibility => _isBusy ? Visibility.Visible : Visibility.Collapsed;

    public string Details
    {
        get
        {
            var parts = new List<string> { $"Definition: {_lab.Definition.DirectoryPath}" };

            if (_lab.Definition.VmPath.Length > 0) parts.Add($"VMs: {_lab.Definition.VmPath}");

            var domains = _lab.Definition.DomainNames.ToList();
            if (domains.Count > 0) parts.Add($"Domains: {string.Join(", ", domains)}");

            var switches = _lab.SwitchNames.ToList();
            if (switches.Count > 0) parts.Add($"Switches: {string.Join(", ", switches)}");

            return string.Join("\n", parts);
        }
    }

    public System.Collections.ObjectModel.ObservableCollection<LabMachineItem> Machines { get; } = [];

    /// <summary>Replaces the data and reconciles the machine rows by name.</summary>
    public void Update(LabOverview lab)
    {
        _lab = lab;

        foreach (var gone in Machines.Where(m => lab.Machines.All(n => !SameMachine(n, m.Source))).ToList())
            Machines.Remove(gone);

        for (var i = 0; i < lab.Machines.Count; i++)
        {
            var incoming = lab.Machines[i];
            var existing = Machines.FirstOrDefault(m => SameMachine(incoming, m.Source));

            if (existing is null)
            {
                Machines.Insert(Math.Min(i, Machines.Count), new LabMachineItem(incoming) );
            }
            else
            {
                existing.Update(incoming);
                existing.SetLabBusy(_isBusy);
            }
        }

        RaiseAll();
    }

    private static bool SameMachine(MachineOverview a, MachineOverview b) =>
        string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Marks a job as running (or finished) so the row shows it and disables its buttons.</summary>
    public void SetBusy(bool busy, string text = "")
    {
        _isBusy = busy;
        _busyText = text;

        foreach (var machine in Machines) machine.SetLabBusy(busy);

        RaiseAll();
    }
}

/// <summary>A simple label/value pair for detail lists.</summary>
public sealed record NameValueItem(string Name, string Value);

/// <summary>A job, summarised from its durable log. Updated in place while it runs.</summary>
public sealed class JobListItem : System.ComponentModel.INotifyPropertyChanged
{
    public JobListItem(Automation.JobSnapshot snapshot)
    {
        JobId = snapshot.JobId;
        Snapshot = snapshot;
        Apply(snapshot);
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public Automation.JobSnapshot Snapshot { get; private set; }
    public string JobId { get; }
    public string Command { get; private set; } = "";

    /// <summary>What to call the job: a plan's title, or the command.</summary>
    public string Title { get; private set; } = "";
    public string Status { get; private set; } = "";
    public string Elapsed { get; private set; } = "";
    public bool IsRunning { get; private set; }
    public DateTimeOffset Started { get; private set; }

    /// <summary>Second line of the list entry.</summary>
    public string Summary => Elapsed.Length == 0 ? Status : $"{Status} · {Elapsed}";

    public void Update(Automation.JobSnapshot snapshot)
    {
        Snapshot = snapshot;
        Apply(snapshot);

        foreach (var name in new[] { nameof(Command), nameof(Title), nameof(Status), nameof(Elapsed), nameof(IsRunning), nameof(Summary) })
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
    }

    private void Apply(Automation.JobSnapshot snapshot)
    {
        Command = snapshot.Command;
        Title = snapshot.Title;
        IsRunning = snapshot.IsRunning;
        Started = snapshot.Started ?? default;

        var progress = snapshot.LatestProgress;
        Status = snapshot.Status switch
        {
            Automation.JobStatus.Running when progress is not null =>
                progress.StageCount > 0
                    ? $"Running — {progress.Message} ({progress.StageIndex}/{progress.StageCount})"
                    : $"Running — {progress.Message}",
            Automation.JobStatus.Running => "Running",
            Automation.JobStatus.Succeeded => "Succeeded",
            Automation.JobStatus.Failed => "Failed",
            Automation.JobStatus.Cancelled => "Cancelled",
            _ => "Interrupted",
        };

        Elapsed = FormatElapsed(snapshot.Elapsed(DateTimeOffset.UtcNow));
    }

    public static string FormatElapsed(TimeSpan? elapsed)
    {
        if (elapsed is not { } span || span < TimeSpan.Zero) return "";
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}h {span.Minutes:D2}m {span.Seconds:D2}s"
            : $"{span.Minutes}m {span.Seconds:D2}s";
    }
}

/// <summary>An ISO with the operating systems installable from it.</summary>
public sealed class IsoListItem(
    Services.IsoEntry iso, IReadOnlyList<Services.OperatingSystemEntry> editions)
{
    public string Name => iso.Name;
    public string Path => iso.Path;
    public string SizeLabel => $"{iso.SizeBytes / 1024.0 / 1024 / 1024:F2} GB";

    public string EditionsLabel => editions.Count == 0
        ? "Editions not scanned yet."
        : $"{editions.Count} installable: " + string.Join(", ",
            editions.Select(e => e.OperatingSystemName).Distinct());
}

/// <summary>A lab's own network definition, which maps onto a host switch.</summary>
public sealed class LabNetworkListItem(string labName, VirtualNetworkDefinition network)
{
    public string Title => $"{labName} — {network.Name}";

    public string Description
    {
        get
        {
            var parts = new List<string> { $"switch type {network.SwitchType}" };

            if (network.AdapterName.Length > 0) parts.Add($"adapter {network.AdapterName}");
            if (network.UseNat) parts.Add("NAT enabled");
            if (network.Subnets.Count > 0) parts.Add($"subnets {string.Join(", ", network.Subnets)}");

            return string.Join("  •  ", parts);
        }
    }
}

/// <summary>A virtual switch row.</summary>
public sealed class SwitchListItem(HostVirtualSwitch hostSwitch, HyperV.SwitchUsageInfo usage)
{
    public HostVirtualSwitch Source { get; } = hostSwitch;

    public string Id => hostSwitch.Id;
    public string Name => hostSwitch.Name;
    public string TypeLabel => hostSwitch.SwitchType.ToString();
    public string Adapter => hostSwitch.NetAdapterDescription.Length > 0
        ? hostSwitch.NetAdapterDescription
        : "—";

    /// <summary>VM adapters of real VMs (checkpoint copies are not counted).</summary>
    public string ConnectedAdapters => hostSwitch.ConnectedAdapterCount.ToString();

    public string ManagementOs => hostSwitch.ManagementOsAdapterCount == 0
        ? "no host adapter"
        : $"{hostSwitch.ManagementOsAdapterCount} host adapter(s)";

    /// <summary>Counts deployed lab machines only; a plan for a machine that is not on the host binds nothing.</summary>
    public string LabUsage => usage.LabMachineCount == 0
        ? (usage.PlannedOnlyMachineCount > 0
            ? $"not used by a deployed lab machine ({usage.PlannedOnlyMachineCount} planned)"
            : "not used by a lab")
        : $"{usage.LabMachineCount} lab machines"
            + (usage.PlannedOnlyMachineCount > 0 ? $" (+{usage.PlannedOnlyMachineCount} planned, not deployed)" : "");

    public string Vlans => usage.VlanIds.Count == 0 && !usage.HasTrunk
        ? "no VLAN tags"
        : "VLAN " + string.Join(", ", usage.VlanIds) + (usage.HasTrunk ? " (trunk in use)" : "");

    public string LabNetworks => usage.LabNetworks.Count == 0
        ? "no lab network of this name"
        : "Lab networks: " + string.Join(", ", usage.LabNetworks);

    public bool IsExternal => hostSwitch.SwitchType == SwitchType.External;
}
