using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LabManager.App.ViewModels;

/// <summary>Whether a capability is wired up, or listed but not yet implemented.</summary>
public enum CapabilityStatus
{
    Available,
    Planned,
}

/// <summary>One thing the application can do.</summary>
public sealed class CapabilityItem(string name, string description, CapabilityStatus status)
{
    public string Name => name;
    public string Description => description;

    public string StatusLabel => status switch
    {
        CapabilityStatus.Available => "Available",
        _ => "Planned",
    };

    public Brush StatusBrush => status switch
    {
        CapabilityStatus.Available => new SolidColorBrush(Color.FromArgb(255, 44, 130, 80)),
        _ => new SolidColorBrush(Color.FromArgb(255, 130, 130, 140)),
    };
}

/// <summary>A group of related capabilities.</summary>
public sealed class CapabilityGroup(string title, string glyph, IReadOnlyList<CapabilityItem> items)
{
    public string Title => title;
    public string Glyph => glyph;
    public IReadOnlyList<CapabilityItem> Items => items;
}

/// <summary>
/// An explicit inventory of what the application exposes, kept in step with the code.
///
/// The point is that nothing is discoverable only by hunting through context menus, and that
/// anything not verified says so. Everything marked Available is built, unit-tested where it can
/// be, and wired into the UI. Unit tests never touch this host's real VMs, switches or labs, so
/// anything that changes a VM, a switch or a guest carries "Not yet verified on a live VM".
/// </summary>
public static class CapabilityCatalog
{
    private const string Unverified = " Not yet verified on a live VM.";

    private static CapabilityItem Ready(string name, string description) =>
        new(name, description, CapabilityStatus.Available);

    /// <summary>Built and tested, but never run against a real VM, switch, lab or guest.</summary>
    private static CapabilityItem ReadyUnverified(string name, string description) =>
        new(name, description + Unverified, CapabilityStatus.Available);

    public static IReadOnlyList<CapabilityGroup> All { get; } =
    [
        new("Visibility", "",
        [
            Ready("Overview graph",
                "Every lab, network boundary, machine and virtual switch drawn together in an interactive graph (morpho in WebView2), with roles, addresses and live power state."),
            Ready("Live updates",
                "A watcher on the lab store plus polling refreshes the Overview, Labs, Machines and Networks pages in place; selection is kept."),
            Ready("Live Hyper-V state",
                "Power state, uptime, processors and memory read from WMI for every VM on the host."),
            Ready("Guest-reported addresses",
                "Addresses the guests report through integration services, per adapter, read without blocking the list."),
            Ready("Per-adapter address drift",
                "Flags a machine when any NIC's live address differs from the address its lab defines for that NIC."),
            Ready("Unmanaged machine discovery",
                "Lists VMs on the host that no lab created, rather than hiding them."),
            Ready("Lab health assessment",
                "Explains labs that are partly deployed, never deployed or abandoned mid-creation; an unreadable host is reported as Unknown, never as NotDeployed."),
            Ready("Shared and duplicate detection",
                "Identifies machines defined by more than one lab, and labs that duplicate another lab."),
        ]),

        new("Labs", "",
        [
            Ready("Labs page",
                "Lab list with health, machines and expandable details; credentials can be revealed on request."),
            ReadyUnverified("Lab lifecycle jobs",
                "Install, start, stop, checkpoint, restore a checkpoint, export and remove a lab, and start or stop one machine, each as its own job."),
            Ready("Remove safety",
                "Removal is blocked for duplicate labs, needs the lab name typed, and \"delete definition only\" is offered separately."),
        ]),

        new("Lab creation", "",
        [
            Ready("Drag-and-drop builder",
                "Replaces the old wizard: drag an operating system onto the canvas, a role onto a machine, a machine into a network, with an inspector for each selection."),
            Ready("Role catalogue",
                "56 assignable AutomatedLab roles (63 in the enum; the 7 composite masks are kept out of the picker), grouped by category."),
            Ready("Validation",
                "CIDR and name checks, existing-switch handling, and capacity checks for processors, memory and disk against what the host reports (Hyper-V host report, with a local fallback)."),
            Ready("Script preview",
                "Shows the AutomatedLab script that will run. The script never contains the password; the job supplies it."),
            ReadyUnverified("Deployment",
                "Defines the lab, then installs it phase by phase as a detached job."),
            Ready("Cached ISO catalogue",
                "The edition list is cached, invalidated when the ISOs change, and refreshed in the background."),
        ]),

        new("Lab sources", "",
        [
            Ready("LabSources inspection",
                "Installation media, tools, custom roles, post-installation activities, software packages and free space per drive."),
            Ready("Operating system enumeration",
                "Lists the operating systems each ISO can install, by mounting and reading its image index."),
        ]),

        new("Machines", "",
        [
            ReadyUnverified("Power control",
                "Start, shut down, turn off (typed confirmation), save, pause, resume and reset."),
            ReadyUnverified("Console",
                "Opens the VM console (vmconnect)."),
            ReadyUnverified("Compute and automatic actions",
                "Processors, static or dynamic memory, automatic start and stop actions."),
            ReadyUnverified("Checkpoints",
                "List, create, apply, rename and remove checkpoints."),
            ReadyUnverified("Disks",
                "List, attach, detach, create, inspect and resize virtual hard disks."),
            ReadyUnverified("Network adapters",
                "Add, remove, connect, disconnect, VLAN, trunk, and static or dynamic MAC, including emulated adapters."),
            ReadyUnverified("Firmware and integration services",
                "Boot order, Secure Boot, and integration service toggles."),
            ReadyUnverified("Rename and delete",
                "Rename a VM, or delete it after a removal plan and a typed confirmation; shared disks are never deleted."),
        ]),

        new("Networking", "",
        [
            Ready("Host switch inventory",
                "External, internal and private switches with backing adapter, connected adapter count and usage."),
            Ready("Lab network definitions",
                "Each lab's network definitions and the switches they map onto."),
            ReadyUnverified("Switch management",
                "Create, modify and remove virtual switches."),
        ]),

        new("Operations", "",
        [
            Ready("Job processes",
                "Each long command runs in its own detached PowerShell process, so a job never blocks the warm worker and outlives the app."),
            Ready("Durable job logs",
                "Every record is written to disk first. After a restart the Jobs page reattaches by following the file; a job whose process vanished is shown as Interrupted."),
            Ready("Jobs page",
                "Live follow, elapsed time, and cancel with confirmation."),
            Ready("Warm worker",
                "AutomatedLab is imported once and kept warm for quick commands; the worker starts when the app does."),
            Ready("Secure state folder",
                "The state folder is owned by Administrators and SYSTEM; planted or linked entries are moved aside and reported in the status bar."),
        ]),

        new("Guest access", "",
        [
            ReadyUnverified("PowerShell Direct",
                "Run a script inside a VM with stored credentials (Windows Credential Manager); the script is shown first."),
            ReadyUnverified("Enable OpenSSH",
                "Turns on OpenSSH in one or many guests and installs the Lab Manager key, with host-key pinning."),
            ReadyUnverified("SSH terminal and file push",
                "Open an ssh terminal to a guest, or push a file to it."),
        ]),

        new("Assistant", "",
        [
            Ready("Chat assistant",
                "Asks the LAN Strata model, which drives the app through tools. Mutating tools need approval; destructive ones need a typed confirmation."),
            Ready("Read-only tools",
                "Host summary, labs, machines, switches, OS editions, roles, jobs, VM details."),
            ReadyUnverified("Action tools",
                "VM actions, lab actions and install, run a PowerShell script, propose a lab (opens the builder, never deploys), run a script in a guest, enable OpenSSH."),
            ReadyUnverified("Cleanup tools",
                "Plan (read-only) and apply chosen findings after the exact dry-run list is shown and a confirmation is typed."),
        ]),

        new("Cleanup", "",
        [
            Ready("Cleanup planner",
                "Finds stale lab folders, orphan VMs and disks, unused switches and stale state files. Scanning changes nothing."),
            ReadyUnverified("Review and run",
                "Dry-run review lists every file, VM and switch an action would touch; irreversible actions need their name typed; each run writes a log in the secured state folder."),
        ]),

        new("Maintenance", "",
        [
            Ready("AutomatedLab auto-update",
                "Checks the PowerShell Gallery at launch and every 12 hours, updates when no lab job is running, restarts the worker, and says so in the status bar (and a toast when possible)."),
            Ready("Settings",
                "Shows versions and paths, and runs the update check on demand."),
        ]),
    ];

    public static int AvailableCount =>
        All.SelectMany(g => g.Items).Count(i => i.StatusLabel == "Available");

    public static int TotalCount => All.Sum(g => g.Items.Count);
}
