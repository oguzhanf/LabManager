using LabManager.Agent.Tools;
using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.App.Views;
using LabManager.Core.Capabilities;
using LabManager.Core.Features;
using LabManager.HyperV.Guest;
using LabManager.HyperV.Readiness;

namespace LabManager.App.Features;

public sealed class OperationsFeature : FeatureModule
{
    /// <summary>Kept between messages: cleanup_apply works only on findings of the latest cleanup_plan.</summary>
    private AppCleanupAssistant? _cleanup;

    public override IReadOnlyList<FeaturePage> Pages =>
    [
        new()
        {
            Tag = "Jobs", Title = "Jobs", PageType = typeof(JobsPage),
            Section = NavigationSection.Operations, Order = 10, Glyph = "\uE9D5",
            Description = "Long operations, running and finished",
            Keywords = ["log", "progress", "history", "cancel"],
        },
        new()
        {
            Tag = "Guest", Title = "Guest access", PageType = typeof(GuestPage),
            Section = NavigationSection.Operations, Area = CapabilityArea.Guests, Order = 20, Glyph = "\uE756",
            Description = "Run scripts in running VMs, enable OpenSSH",
        },
        new()
        {
            Tag = "LabSources", Title = "Lab sources", PageType = typeof(LabSourcesPage),
            Section = NavigationSection.Operations, Area = CapabilityArea.Labs, Order = 30, Glyph = "\uE8B7",
            Description = "ISOs, tools and custom roles that labs are built from",
        },
        new()
        {
            Tag = "Cleanup", Title = "Cleanup", PageType = typeof(CleanupPage),
            Section = NavigationSection.Operations, Area = CapabilityArea.Cleanup, Order = 40, Glyph = "\uE74D",
            Description = "Find and remove stale labs, orphans and broken settings",
        },
    ];

    public override IReadOnlyList<ICapabilityProvider> CreateCapabilityProviders() =>
    [
        new CapabilityProvider(new()
        {
            Id = "guests.direct", Title = "PowerShell Direct", Area = CapabilityArea.Guests, Order = 10,
            DependsOn = [MachinesFeature.HyperV],
            Description = "Runs scripts and copies files in Windows guests, also while they have no network.",
        }, _ => Task.FromResult(CheckPowerShellDirect())),

        new CapabilityProvider(new()
        {
            Id = "guests.ssh", Title = "SSH", Area = CapabilityArea.Guests, Order = 20, IsOptional = true,
            Description = "Connects to Windows and Linux guests that have OpenSSH.",
        }, _ => Task.FromResult(ComputerCapabilities.Ssh(
            HostReadiness.Facts(), GuestServices.Access.Keys.HasKey, HostReadiness.Setup))),

        new CapabilityProvider(new()
        {
            Id = "hostscripts.run", Title = "Scripts on this host", Area = CapabilityArea.HostScripts, Order = 10,
            Description = "Runs a script that you approved, as a job with its own log.",
        }, _ => Task.FromResult(CheckHostScripts())),

        new CapabilityProvider(new()
        {
            Id = "cleanup.find", Title = "Find leftovers", Area = CapabilityArea.Cleanup, Order = 10,
            Description = "Compares lab definitions with the machines, disks and switches on this host.",
        }, _ => Task.FromResult(CheckCleanup())),
    ];

    private static CapabilityReport CheckPowerShellDirect()
    {
        // Only whether an account is stored. The password is not needed here and is not kept.
        var store = GuestServices.Access.Credentials;
        var hasDefault = store.Read(GuestCredentialScope.Default) is not null;
        var labs = Backend.LabStore.ReadAllLabs().Select(l => l.Name).Where(n => store.Read(GuestCredentialScope.Lab, n) is not null).ToList();
        var running = Backend.HyperVInventory.GetVirtualMachines().Count(m => m.IsRunning);

        CapabilityEvidence[] evidence =
        [
            new("Default account", hasDefault ? "Stored" : "Not stored", hasDefault ? EvidenceOutcome.Pass : EvidenceOutcome.Info, "State folder"),
            new("Labs with their own account", labs.Count > 0 ? string.Join(", ", labs) : "None", Source: "State folder"),
            new("Running machines", $"{running}", Source: "Hyper-V"),
        ];

        return hasDefault || labs.Count > 0
            ? CapabilityReport.Ready($"{Format.Count(running, "running machine")} can be asked.", evidence)
            : CapabilityReport.Limited("No account for a guest is stored yet.", evidence)
                with { ManualAction = "Open Guest access, select a machine and save its account." };
    }

    private static CapabilityReport CheckHostScripts()
    {
        var facts = HostReadiness.Facts();
        var state = HostReadiness.StateFolder();
        CapabilityEvidence[] evidence =
        [
            new("Windows PowerShell", facts.PowerShellVersion ?? "Not reported"),
            new("Runs as administrator", facts.IsElevated ? "Yes" : "No", facts.IsElevated ? EvidenceOutcome.Pass : EvidenceOutcome.Fail),
            state,
        ];

        return state.Outcome == EvidenceOutcome.Fail
            ? CapabilityReport.NeedsSetup("Jobs are turned off, because the state folder is not secure.", evidence)
            : CapabilityReport.Ready("The assistant can propose a script. It runs after you approve its text.", evidence);
    }

    private static CapabilityReport CheckCleanup()
    {
        var reads = HostReadiness.Facts() is { HyperVService: ServiceState.Running, HasHyperVModule: true };
        CapabilityEvidence[] evidence =
        [
            new("Lab definitions", Backend.LabStore.StorePath, Source: "AutomatedLab"),
            new("Machines, disks and switches", reads ? "Can be compared" : "Hyper-V cannot be asked", reads ? EvidenceOutcome.Pass : EvidenceOutcome.Warning),
        ];

        return reads
            ? CapabilityReport.Ready("Everything can be compared. Nothing is removed without a review.", evidence)
            : CapabilityReport.Limited("Without Hyper-V, only lab definitions and old logs are looked at.", evidence);
    }

    public override void AddAssistantTools(ToolRegistry registry, IAgentHost host)
    {
        BuiltInTools.AddCleanup(registry, _cleanup ??= new AppCleanupAssistant(CleanupService.Shared));
        BuiltInTools.AddGuestRun(registry, new AppGuestRunner());
        BuiltInTools.AddGuestEnableSsh(registry, new AppGuestSsh());
        BuiltInTools.AddHostScriptTools(registry, host);
    }
}
