using LabManager.App.Design;
using LabManager.App.Services;
using LabManager.Core.Capabilities;
using LabManager.Core.Models;
using LabManager.HyperV.Readiness;

namespace LabManager.App.Features;

/// <summary>What building and running labs needs on this computer.</summary>
internal static class LabCapabilities
{
    public const string AutomatedLab = "labs.automatedlab";
    public const string Definitions = "labs.definitions";
    public const string Sources = "labs.sources";
    public const string Images = "labs.images";
    public const string Remoting = "labs.remoting";

    public static IReadOnlyList<ICapabilityProvider> Create() =>
    [
        new CapabilityProvider(new()
        {
            Id = AutomatedLab, Title = "AutomatedLab", Area = CapabilityArea.Labs, Order = 10,
            Description = "The PowerShell module that builds labs from a definition.",
        }, _ => Task.FromResult(ComputerCapabilities.AutomatedLab(HostReadiness.Facts(), App.AutoUpdate.NewestVersion, HostReadiness.Setup)
            with { Link = new CapabilityLink("Choose where modules come from", "Settings") })),

        new CapabilityProvider(new()
        {
            Id = Definitions, Title = "Lab definitions", Area = CapabilityArea.Labs, Order = 20,
            Description = "The folder where AutomatedLab keeps what each lab consists of.",
        }, _ => Task.FromResult(CheckDefinitions())),

        new CapabilityProvider(new()
        {
            Id = Sources, Title = "Lab sources", Area = CapabilityArea.Labs, Order = 30, DependsOn = [AutomatedLab],
            Description = "The folder with ISOs, tools and custom roles that new labs are built from.",
        }, CheckSourcesAsync),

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
            DependsOn = [MachinesFeature.HyperV, AutomatedLab, Sources, Images, Remoting],
            Description = "Create a lab in the builder, install it, and change it later.",
        }, _ => Task.FromResult(CheckDeploy())),
    ];

    private static CapabilityReport CheckDefinitions()
    {
        var folder = Backend.LabStore.StorePath;
        var labs = Backend.LabStore.ReadAllLabs();
        var unreadable = labs.Where(l => l.ParseError is not null).Select(l => l.Name).ToList();

        var evidence = new List<CapabilityEvidence> { new("Labs", $"{labs.Count}", Source: folder) };
        if (unreadable.Count > 0)
            evidence.Add(new("Cannot be read", string.Join(", ", unreadable), EvidenceOutcome.Warning, folder));

        return unreadable.Count > 0
            ? CapabilityReport.Limited($"{Format.Count(unreadable.Count, "definition")} cannot be read.", [.. evidence])
                with { ManualAction = "Open the lab to see why, or remove its definition." }
            : CapabilityReport.Ready(labs.Count == 0 ? "No labs yet." : $"{Format.Count(labs.Count, "lab")} found.", [.. evidence]);
    }

    private static async Task<CapabilityReport> CheckSourcesAsync(CancellationToken cancellationToken)
    {
        var sources = await App.Automation.SendAsync<LabSourcesInfo>("GetLabSources", cancellationToken: cancellationToken);

        if (sources is not { Exists: true })
        {
            var drive = ComputerCapabilities.DriveForLabSources(Volumes());
            return CapabilityReport.NeedsSetup("There is no lab sources folder yet.",
                    new CapabilityEvidence("Folder", sources?.Path is { Length: > 0 } path ? $"{path} does not exist" : "Not found", EvidenceOutcome.Fail, "AutomatedLab"))
                with { Fixes = [HostReadiness.Setup.FixFor(HostSetup.CreateLabSources, drive)] };
        }

        return CapabilityReport.Ready($"{sources.Path}, with {Format.Count(sources.Isos.Count, "ISO")}.",
            new CapabilityEvidence("Folder", sources.Path, EvidenceOutcome.Pass, "AutomatedLab"),
            new CapabilityEvidence("ISOs", $"{sources.Isos.Count}"),
            new CapabilityEvidence("Custom roles", $"{sources.CustomRoles.Count}"));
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

    private static IReadOnlyList<HostVolume> Volumes()
    {
        try { return Backend.HyperVInventory.GetHostInfo().Volumes; }
        catch (Exception) { return []; } // the plan then says that no drive was found
    }
}
