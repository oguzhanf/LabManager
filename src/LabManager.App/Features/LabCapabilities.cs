using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;
using LabManager.Core.Folders;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.Core.Plans;
using LabManager.HyperV.Folders;
using LabManager.HyperV.Readiness;

namespace LabManager.App.Features;

/// <summary>What building and running labs needs on this computer.</summary>
internal static class LabCapabilities
{
    public const string AutomatedLab = "labs.automatedlab";
    public const string Definitions = TrustedDefinition.Capability;
    public const string Sources = "labs.sources";
    public const string MachineFolder = "labs.machinefolder";
    public const string Images = "labs.images";
    public const string Remoting = "labs.remoting";

    public static IReadOnlyList<ICapabilityProvider> Create() =>
    [
        new CapabilityProvider(new()
        {
            Id = AutomatedLab, Title = "AutomatedLab", Area = CapabilityArea.Labs, Order = 10,
            Description = "The PowerShell module that builds labs from a definition.",
        }, _ => Task.FromResult(ComputerCapabilities.AutomatedLab(HostReadiness.Facts(), App.AutomatedLabUpdate.NewestVersion, HostReadiness.Setup)
            with { Link = new CapabilityLink("Choose where modules come from", "Settings") })),

        new CapabilityProvider(new()
        {
            Id = Definitions, Title = "Lab definitions", Area = CapabilityArea.Labs, Order = 20,
            Description = "The folder where AutomatedLab keeps what each lab consists of. A definition names scripts that run on this computer, so only administrators may change it.",
        }, cancellationToken => Task.FromResult(CheckDefinitions(cancellationToken))),

        new CapabilityProvider(new()
        {
            Id = Sources, Title = "Lab sources", Area = CapabilityArea.Labs, Order = 30, DependsOn = [AutomatedLab],
            Description = "The folder with ISOs, tools and custom roles that new labs are built from.",
        }, CheckSourcesAsync),

        new CapabilityProvider(new()
        {
            Id = MachineFolder, Title = "Machine folder", Area = CapabilityArea.Labs, Order = 35,
            Description = "The folder with the disks of the machines, and with the images that new ones are built on.",
        }, cancellationToken => Task.FromResult(CheckMachineFolders(cancellationToken))),

        new CapabilityProvider(new()
        {
            Id = Images, Title = "Operating systems", Area = CapabilityArea.Labs, Order = 40, DependsOn = [Sources],
            Description = "The operating systems that can be installed on a new machine.",
        }, CheckImagesAsync),

        new CapabilityProvider(new()
        {
            Id = Remoting, Title = "Connecting to lab machines", Area = CapabilityArea.Labs, Order = 50, DependsOn = [AutomatedLab],
            Description = "AutomatedLab works on machines over PowerShell remoting and passes credentials on. Without this setting it does not load a lab.",
        }, _ => Task.FromResult(ComputerCapabilities.LabRemoting(HostReadiness.Facts(), HostReadiness.Setup))),

        new CapabilityProvider(new()
        {
            Id = "labs.deploy", Title = "Build and deploy labs", Area = CapabilityArea.Labs, Order = 60,
            DependsOn = [MachinesFeature.HyperV, AutomatedLab, Definitions, Sources, MachineFolder, Images, Remoting],
            Description = "Create a lab in the builder, install it, and change it later.",
        }, _ => Task.FromResult(CheckDeploy())),
    ];

    /// <summary>
    /// The review of a job that installs something, with what would stop that job. It checks the same when it starts, but by
    /// then the user has waited for it.
    /// </summary>
    /// <param name="machineFolder">Where new machines go. Null for a lab in Azure.</param>
    public static Task<ChangePlan> AddBlockersAsync(ChangePlan review, string? machineFolder, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        List<(string Title, CapabilityReport Report)> checks = [("Lab definitions", CheckDefinitions(cancellationToken)), ("Lab sources", await CheckSourcesAsync(cancellationToken))];
        if (machineFolder is not null)
            checks.Add(("Machine folder", FolderReadiness.Machines([new(FolderBackend.Inspect(machineFolder, LabFolderKind.Machines, cancellationToken), [])], FolderBackend.Plans)));

        var blockers = checks.Where(c => c.Report.State == ReadinessState.NeedsSetup).Select(c => $"{c.Report.Summary} Open Capabilities, '{c.Title}', to see what can be done.");
        return review with { Blockers = [.. review.Blockers, .. blockers] };
    }, cancellationToken);

    private static CapabilityReport CheckDefinitions(CancellationToken cancellationToken)
    {
        var labs = Backend.LabStore.ReadAllLabs();
        return FolderReadiness.Definitions(FolderBackend.Inspect(FolderBackend.LabStore, LabFolderKind.Definitions, cancellationToken),
            [.. labs.Select(l => l.Name)], [.. labs.Where(l => l.ParseError is not null).Select(l => l.Name)], FolderBackend.Plans);
    }

    private static async Task<CapabilityReport> CheckSourcesAsync(CancellationToken cancellationToken)
    {
        var sources = await App.Automation.SendAsync<LabSourcesInfo>("GetLabSources", cancellationToken: cancellationToken);
        var report = sources is { Exists: true }
            ? FolderReadiness.Sources(FolderBackend.Inspect(sources.Path, LabFolderKind.Sources, cancellationToken), sources.Isos.Count, sources.CustomRoles.Count, FolderBackend.Plans)
            : CheckNewSources(sources?.Path, cancellationToken);
        return NameOwn(report, FolderBackend.Folders.Own.Sources, sources?.Path);
    }

    private static CapabilityReport CheckNewSources(string? missing, CancellationToken cancellationToken)
    {
        var wanted = FolderBackend.Folders.Current.NewSources;
        var obstacle = wanted is null ? null : FolderBackend.Inspect(wanted, LabFolderKind.Sources, cancellationToken).Obstacle;
        return CapabilityReport.NeedsSetup("There is no lab sources folder yet.",
                new CapabilityEvidence("Folder", missing is { Length: > 0 } ? $"{missing} does not exist" : "Not found", EvidenceOutcome.Fail))
            with
            {
                ManualAction = obstacle is null ? null : $"{obstacle} You can choose another one in Settings, under Lab folders.",
                Fixes = obstacle is null ? [HostReadiness.Setup.FixFor(HostSetup.CreateLabSources, wanted)] : [],
            };
    }

    /// <summary>Somebody who has set another folder in AutomatedLab itself would wonder why it is not used here.</summary>
    private static CapabilityReport NameOwn(CapabilityReport report, string? own, string? used) =>
        own is null || own.Equals(used, StringComparison.OrdinalIgnoreCase) ? report : report with
        {
            Evidence = [.. report.Evidence, new CapabilityEvidence("Set in AutomatedLab", $"{own}. To use it here, choose it in Settings, under Lab folders", EvidenceOutcome.Warning)],
        };

    private static CapabilityReport CheckMachineFolders(CancellationToken cancellationToken)
    {
        // A lab that somebody else can change could name any folder.
        var labs = Backend.LabStore.ReadAllLabs().Where(l => l is { Platform: LabPlatform.HyperV, TrustProblem: null } && CleanupRoots.Normalize(l.VmPath) is not null)
            .ToLookup(l => CleanupRoots.Normalize(l.VmPath)!, l => l.Name, StringComparer.OrdinalIgnoreCase);

        var forNew = FolderBackend.Folders.Current.Machines;
        var folders = labs.Select(g => g.Key).Prepend(forNew).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(folder => new MachineFolder(FolderBackend.Inspect(folder, LabFolderKind.Machines, cancellationToken), [.. labs[folder]])).ToList();
        return NameOwn(FolderReadiness.Machines(folders, FolderBackend.Plans), FolderBackend.Folders.Own.Machines, forNew);
    }

    private static async Task<CapabilityReport> CheckImagesAsync(CancellationToken cancellationToken)
    {
        var sources = await App.Automation.SendAsync<LabSourcesInfo>("GetLabSources", cancellationToken: cancellationToken);
        var isos = sources?.Isos ?? [];
        var catalog = new IsoCatalog();
        var names = catalog.Load().Select(e => e.OperatingSystemName).Distinct().Order().ToList();

        CapabilityEvidence[] evidence =
        [
            new("ISOs", $"{isos.Count}", isos.Count > 0 ? EvidenceOutcome.Pass : EvidenceOutcome.Fail, sources?.Path),
            new("Can be installed", names.Count > 0 ? string.Join(", ", names) : "Not known yet",
                names.Count > 0 ? EvidenceOutcome.Pass : EvidenceOutcome.Warning),
            new("Last scan", catalog.LastScanned() is { } scanned ? Format.When(scanned) : "Never"),
        ];

        if (isos.Count == 0)
            return CapabilityReport.NeedsSetup("There is no ISO to install an operating system from.", evidence)
                with { ManualAction = $@"Copy an ISO of Windows or Linux to {sources?.Path}\ISOs." };

        return names.Count == 0
            ? CapabilityReport.Limited("The ISOs have not been scanned yet.", evidence)
                with { ManualAction = "Open Lab sources and scan the ISOs. The builder also does it when it opens." }
            : CapabilityReport.Ready($"{Format.Count(names.Count, "operating system")} from {Format.Count(isos.Count, "ISO")}.", evidence);
    }

    private static CapabilityReport CheckDeploy()
    {
        var state = HostReadiness.StateFolder();
        return state.Outcome == EvidenceOutcome.Fail
            ? CapabilityReport.NeedsSetup("Jobs are turned off, because the state folder is not secure.", state)
            : CapabilityReport.Ready("Everything a new lab needs is in place.", state);
    }
}
