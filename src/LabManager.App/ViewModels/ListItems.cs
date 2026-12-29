using LabManager.Core.Inventory;
using LabManager.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LabManager.App.ViewModels;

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
