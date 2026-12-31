using LabManager.Core.Capabilities;
using LabManager.Core.Folders;

namespace LabManager.HyperV.Folders;

/// <summary>A lab that somebody besides administrators can change, so nothing uses it.</summary>
/// <param name="Path">From the lab store on: "Labs\lab1".</param>
/// <param name="Who">An account, as a SID. Empty when it could not be read. The user himself only when it is nobody else.</param>
public sealed record LabOfOther(string Name, string Path, string Who);

/// <summary>A folder with machines, and the labs that put theirs in it.</summary>
public sealed record MachineFolder(FolderReport Report, IReadOnlyList<string> Labs);

/// <summary>
/// Says what is wrong with the folders of the labs, what does not work because of it, and what helps. The jobs refuse the
/// same (folders.ps1): what somebody besides administrators can change. The user counts as well, because his other programs
/// run without administrator rights.
/// </summary>
/// <remarks>Pure: every case can be tested without a computer that is in that state.</remarks>
public static class FolderReadiness
{
    private const string Labs = @"Labs\";

    /// <summary>The labs in a lab store with something in their folder that somebody besides administrators can change.</summary>
    /// <param name="own">The account of the user. Only tests name one.</param>
    public static IReadOnlyList<LabOfOther> FindUnusedLabs(FolderReport store, string? own = null)
    {
        own ??= Accounts.Own;
        return [.. store.Foreign.Where(f => f.Path.StartsWith(Labs, StringComparison.OrdinalIgnoreCase))
            .GroupBy(f => f.Path.Split('\\')[1], StringComparer.OrdinalIgnoreCase)
            .Select(g => new LabOfOther(g.Key, Labs + g.Key, g.Select(f => f.Who).MinBy(w => w == own ? 2 : w.Length == 0 ? 1 : 0)!))];
    }

    /// <summary>
    /// The same without those that only the user himself can change. The plan for the lab store takes these along: Explorer
    /// gives him rights on every lab when he looks into the store and chooses Continue.
    /// </summary>
    public static IReadOnlyList<LabOfOther> LabsOfOthers(FolderReport store, string? own = null) =>
        [.. FindUnusedLabs(store, own).Where(l => l.Who != (own ?? Accounts.Own))];

    /// <param name="labs">Every lab in the store.</param>
    /// <param name="damaged">Those with a file that is not valid.</param>
    /// <param name="own">The account of the user. Only tests name one.</param>
    public static CapabilityReport Definitions(
        FolderReport store, IReadOnlyList<string> labs, IReadOnlyList<string> damaged, FolderPlans plans, string? own = null)
    {
        own ??= Accounts.Own;
        var unused = FindUnusedLabs(store, own);
        var ofOthers = LabsOfOthers(store, own);
        var others = FolderPlans.OthersIn(store, store.Foreign.Where(f => !f.Path.StartsWith(Labs, StringComparison.OrdinalIgnoreCase))).ToList();
        var readers = store.SeenBy.Where(s => s != own).ToList();

        List<CapabilityEvidence> evidence =
        [
            new("Labs", $"{labs.Count}", Source: store.Path),
            Who(unused.Count == 0 ? "Can change them" : "Can change the others", others, own),
            new("Can read the passwords in them", readers.Count > 0 ? Capital(Accounts.Describe(readers)) : "Only administrators", readers.Count > 0 ? EvidenceOutcome.Warning : EvidenceOutcome.Pass),
        ];
        if (unused.Count > 0) evidence.Add(new("Not used", string.Join(", ", unused.Select(l => $"{l.Name} ({Accounts.Describe([l.Who], own)} can change it)")), EvidenceOutcome.Warning));
        if (damaged.Count > 0) evidence.Add(new("Cannot be read", string.Join(", ", damaged), EvidenceOutcome.Warning));

        List<CapabilityFix> fixes = [];
        if (store is { Exists: true, Obstacle: null } && (others.Count > 0 || store.SeenBy.Count > 0 || unused.Count > ofOthers.Count))
            fixes.Add(plans.FixFor(store.Path, LabFolderKind.Definitions, labs));
        fixes.AddRange(ofOthers.Select(l => plans.FixForLab(Path.Combine(store.Path, l.Path))));

        CapabilityReport Report(ReadinessState state, string summary, string? manual = null) => new() { State = state, Summary = summary, Evidence = evidence, Fixes = fixes, ManualAction = manual };

        return store.Obstacle is { } obstacle ? Report(ReadinessState.NeedsSetup, "No job works on a lab, because the folder with the labs cannot be protected.", obstacle)
            : others.Count > 0 ? Report(ReadinessState.NeedsSetup, $"No job works on a lab, because {Accounts.Describe(others, own)} can change what the labs do.")
            : unused.Count > 0 ? Report(ReadinessState.Limited, $"{Count(unused.Count, "lab is", "labs are")} not used, because somebody besides administrators can change what it does: {string.Join(", ", unused.Select(l => l.Name))}.")
            : readers.Count > 0 ? Report(ReadinessState.Limited, $"{Capital(Accounts.Describe(readers))} can read the passwords of the labs.")
            : damaged.Count > 0 ? Report(ReadinessState.Limited, $"{Count(damaged.Count, "definition", "definitions")} cannot be read.", "Open the lab to see why, or remove its definition.")
            : Report(ReadinessState.Ready, labs.Count == 0 ? "No labs yet." : $"{Count(labs.Count, "lab", "labs")} found.");
    }

    /// <summary>LabSources, when there is one.</summary>
    public static CapabilityReport Sources(FolderReport folder, int isos, int roles, FolderPlans plans, string? own = null)
    {
        own ??= Accounts.Own;
        var others = FolderPlans.OthersIn(folder, folder.Foreign.Where(f => !f.IsLink)).ToList();
        var link = folder.Foreign.FirstOrDefault(f => f.IsLink);
        List<CapabilityEvidence> evidence =
        [
            new("Folder", folder.Path, folder.Obstacle is null ? EvidenceOutcome.Pass : EvidenceOutcome.Fail), Who("Can change it", others, own),
            new("ISOs", $"{isos}"), new("Custom roles", $"{roles}"),
        ];
        if (link is not null) evidence.Add(new("Link to another place", link.Path, EvidenceOutcome.Fail));

        CapabilityReport Report(ReadinessState state, string summary, bool hasFix = false, string? manual = null) => new()
        {
            State = state, Summary = summary, Evidence = evidence, ManualAction = manual, Fixes = hasFix ? [plans.FixFor(folder.Path, LabFolderKind.Sources, [])] : [],
        };

        return folder.Obstacle is { } obstacle ? Report(ReadinessState.NeedsSetup, "Nothing is installed from this folder, because it cannot be protected.", manual: $"{obstacle} You can choose another one in Settings, under Lab folders.")
            : link is not null ? Report(ReadinessState.NeedsSetup, "Nothing is installed from this folder, because a link in it leads to another place.", manual: $"Remove '{link.Path}', or choose another folder in Settings, under Lab folders.")
            : others.Count > 0 ? Report(ReadinessState.NeedsSetup, $"Nothing is installed from this folder, because {Accounts.Describe(others, own)} can change it. AutomatedLab runs programs from it as administrator.", hasFix: true)
            : Report(ReadinessState.Ready, $"{folder.Path}, with {Count(isos, "ISO", "ISOs")}.");
    }

    /// <param name="folders">The folder for new labs comes first. The others belong to labs that are there.</param>
    public static CapabilityReport Machines(IReadOnlyList<MachineFolder> folders, FolderPlans plans, string? own = null)
    {
        own ??= Accounts.Own;
        var forNew = folders[0].Report;
        var result = CapabilityReport.Ready(forNew.Exists ? $"New labs go to {forNew.Path}." : $"New labs go to {forNew.Path}. It is created with the first one.");
        List<CapabilityEvidence> evidence = [];
        List<CapabilityFix> fixes = [];

        foreach (var folder in folders)
        {
            var (report, labs) = folder;
            evidence.Add(new(labs.Count > 0 ? $"Machines of {string.Join(", ", labs)}" : "Machines of new labs", report.Path));
            if (report is { Exists: false, Obstacle: null }) continue;

            var others = FolderPlans.OthersIn(report, report.Foreign.Where(f => !f.IsLink)).ToList();
            evidence.Add(report.Obstacle is null ? Who("Can change them", others, own) : new("Can be protected", "No", EvidenceOutcome.Fail));
            if (others.Count > 0 && LabFolderFinder.FindProblem(report.Path) is null) fixes.Add(plans.FixFor(report.Path, LabFolderKind.Machines, labs));

            var judged = Judge(folder, others, folder == folders[0], own);
            if (Rank(judged.State) > Rank(result.State)) result = judged;
        }

        return result with { Evidence = evidence, Fixes = fixes };
    }

    /// <summary>One folder with machines, or one that is not there yet and could not be protected.</summary>
    /// <param name="isForNew">New labs go there.</param>
    private static CapabilityReport Judge(MachineFolder folder, IReadOnlyList<string> others, bool isForNew, string own)
    {
        var (report, labs) = folder;
        var stopped = isForNew ? ReadinessState.NeedsSetup : ReadinessState.Limited;
        var stops = isForNew ? "No machine can be created or removed" : $"Machines of {string.Join(", ", labs)} cannot be added or removed";
        var elsewhere = isForNew ? " You can choose another folder in Settings, under Lab folders." : "";

        if (report.Obstacle is { } obstacle)
            return new() { State = stopped, Summary = $"{stops}, because '{report.Path}' cannot be protected.", ManualAction = obstacle + elsewhere };
        if (others.Count == 0) return CapabilityReport.Ready("");

        var problem = LabFolderFinder.FindProblem(report.Path) is { } wrong ? wrong + elsewhere : null;

        // New machines only use what is directly in the folder: the base images.
        var blocks = FolderPlans.OthersIn(report, report.Foreign.Where(f => !f.IsLink && !f.Path.Contains('\\'))).Any();
        return blocks
            ? new() { State = stopped, Summary = $"{stops}, because {Accounts.Describe(others, own)} can change what is in '{report.Path}'.", ManualAction = problem }
            : new() { State = ReadinessState.Limited, Summary = $"{Capital(Accounts.Describe(others, own))} can change some of the machines in '{report.Path}', so no job removes these.", ManualAction = problem };
    }

    private static int Rank(ReadinessState state) => state switch { ReadinessState.NeedsSetup => 2, ReadinessState.Limited => 1, _ => 0 };

    private static CapabilityEvidence Who(string label, IReadOnlyList<string> others, string own) =>
        others.Count > 0 ? new(label, Capital(Accounts.Describe(others, own)), EvidenceOutcome.Fail) : new(label, "Only administrators", EvidenceOutcome.Pass);

    private static string Count(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];
}
