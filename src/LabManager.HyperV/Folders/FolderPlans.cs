using System.ComponentModel;
using System.Diagnostics;
using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;
using LabManager.Core.Folders;
using LabManager.Core.Plans;
using LabManager.HyperV.Readiness;

namespace LabManager.HyperV.Folders;

/// <summary>What a plan for a folder carries for its executor.</summary>
public sealed record FolderPayload
{
    public required string Path { get; init; }
    public required LabFolderKind Kind { get; init; }

    /// <summary>The folder of one lab, whose content somebody else owns or can change. False: the folder with everything in it.</summary>
    public bool IsOneLab { get; init; }

    /// <summary>Who had something in it in the review. When somebody else has something now, the user reviews it again.</summary>
    public IReadOnlyList<string> Others { get; init; } = [];

    /// <summary>For one lab: what was in it in the review, see <see cref="FolderTree.Fingerprint"/>. The user agreed to that.</summary>
    public string? Content { get; init; }

    /// <summary>The file with the rights of before.</summary>
    public required string Backup { get; init; }
}

/// <summary>Reads the rights of a folder and of everything in it.</summary>
public delegate FolderReport FolderInspector(string path, LabFolderKind kind, CancellationToken cancellationToken);

/// <summary>
/// Plans that let only administrators change a folder of the labs. The rights of before are saved, because a mistake here
/// could keep a machine from its disks. In the lab store, copies take the place of what somebody else could change. In the
/// other folders nothing is moved or deleted.
/// </summary>
/// <param name="stateDirectory">Where the rights of before are saved.</param>
/// <param name="inspector">Another one only for tests and sample data.</param>
/// <param name="own">The account of the user. Another one only in tests.</param>
/// <param name="fingerprint">See <see cref="FolderTree.Fingerprint"/>. Another one only for sample data.</param>
public sealed class FolderPlans(
    IHyperVProcessRunner runner, string stateDirectory, FolderInspector? inspector = null, string? own = null, Func<string, string>? fingerprint = null)
{
    public const string PlanKind = "host.folders";

    private readonly FolderInspector _inspect = inspector ?? FolderTree.Inspect;
    private readonly Func<string, string> _fingerprint = fingerprint ?? FolderTree.Fingerprint;
    private readonly string _own = own ?? Accounts.Own;

    /// <summary>Protects a folder.</summary>
    /// <param name="labs">The labs in it, for the review.</param>
    public CapabilityFix FixFor(string path, LabFolderKind kind, IReadOnlyList<string> labs) => new()
    {
        Id = $"folders.protect.{kind.ToString().ToLowerInvariant()}",
        Title = kind switch
        {
            LabFolderKind.Definitions => "Protect the lab definitions",
            LabFolderKind.Sources => "Protect the lab sources",
            _ => "Protect the machine folder",
        },
        Description = $"Lets only administrators {WhatIsLimited(kind)} '{path}'.",
        BuildPlanAsync = cancellationToken => ProtectAsync(path, kind, labs, cancellationToken),
    };

    /// <summary>Takes over one lab.</summary>
    /// <param name="path">The folder of the lab.</param>
    public CapabilityFix FixForLab(string path) => new()
    {
        Id = "folders.takeover",
        Title = $"Take over '{Path.GetFileName(path)}'",
        Description = "Gives a lab to administrators that somebody else can change.",
        BuildPlanAsync = cancellationToken => Task.Run(() => TakeOver(path, cancellationToken), cancellationToken),
    };

    public async Task<ChangePlan> ProtectAsync(string path, LabFolderKind kind, IReadOnlyList<string> labs, CancellationToken cancellationToken = default)
    {
        var report = await Task.Run(() => _inspect(path, kind, cancellationToken), cancellationToken);
        var blockers = new List<string>();
        if (kind != LabFolderKind.Definitions && LabFolderFinder.FindProblem(path) is { } problem) blockers.Add(problem);
        if (report.Obstacle is not null) blockers.Add(report.Obstacle);
        if (!report.Exists) blockers.Add($"'{path}' does not exist.");

        IReadOnlyList<MachineDisk> disks = [];
        if (kind == LabFolderKind.Machines && blockers.Count == 0)
        {
            try { disks = await MachineDisks.ReadAsync(runner, cancellationToken); }
            catch (InvalidOperationException ex) { blockers.Add($"Hyper-V did not say which machines have disks in this folder, so they could lose them. {ex.Message}"); }
        }

        var machines = FolderTree.DisksIn(path, disks).SelectMany(d => d).Select(d => d.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var left = kind == LabFolderKind.Definitions ? FolderReadiness.LabsOfOthers(report, _own) : [];
        var ofUser = kind == LabFolderKind.Definitions ? FolderReadiness.FindUnusedLabs(report, _own).Where(l => l.Who == _own).Select(l => l.Name).ToList() : [];
        var taken = report.Foreign.Where(f => !left.Any(l => FolderTree.IsBelow(f.Path, l.Path) || f.Path == l.Path)).ToList();
        if (taken.FirstOrDefault(f => f.IsLink) is { } link)
            blockers.Add($"'{link.Path}' in it is a link to another place, and Lab Manager does not change what is behind a link. Remove the link, or choose another folder in Settings.");
        if (taken.FirstOrDefault(f => f.OtherName is not null) is { } shared)
            blockers.Add($"'{shared.Path}' in it is the same file as '{shared.OtherName}' (a hard link), so its rights would change there as well. Delete one of the two, or put a copy in its place.");

        List<PropertyChange> changes = [new("Belongs to", Accounts.NameOf(report.Owner), Accounts.NameOf(AclTrust.Administrators))];
        changes.Add(new("Can change it", Others(report.ChangedBy), "Administrators and Windows"));
        if (kind != LabFolderKind.Sources) changes.Add(new(kind == LabFolderKind.Machines ? "Can read the disks" : "Can read passwords and add labs", Others(report.SeenBy), "Administrators and Windows"));
        changes.AddRange(taken.Where(f => !f.IsElsewhere).GroupBy(f => f.Who).Select(g => new PropertyChange("Not of administrators", $"{Count(g.Count(), "item")} of {Accounts.NameOf(g.Key)}, such as '{g.First().Path}'", "Administrators")));
        if (labs.Count > 0) changes.Add(new("Labs in it", string.Join(", ", labs), string.Join(", ", labs)));
        if (machines.Count > 0) changes.Add(new("Machines with disks in it", string.Join(", ", machines), "Each keeps the right to its own disks, or gets it"));

        List<string> others = [.. OthersIn(report, taken)];
        List<string> warnings = [.. Warnings(kind, others)];
        if (ofUser.Count > 0) warnings.Add($"{Capital(Accounts.Describe([_own], _own))} could change {string.Join(", ", ofUser)} until now. Lab Manager uses what is there now.");
        warnings.AddRange(left.Select(l => $"The lab '{l.Name}' stays as it is, and Lab Manager does not use it, because {Accounts.Describe([l.Who])} can change it. You can take it over afterwards."));

        return ToPlan(path, new FolderPayload { Path = path, Kind = kind, Others = others, Backup = NewBackup(path) },
            $"Protect '{path}'", $"Lets only administrators and Windows {WhatIsLimited(kind)} this folder and what is in it. {(kind == LabFolderKind.Definitions ? Copies : "Nothing in it is moved or deleted.")}", changes, warnings, blockers);
    }

    private const string Copies = "What somebody else could change is replaced by a copy with the same content, because a program that has a file open can go on changing it. No other job can run at the same time.";

    /// <summary>Everybody can still read lab sources. The other folders have passwords and disks in them.</summary>
    private static string WhatIsLimited(LabFolderKind kind) => kind == LabFolderKind.Sources ? "change" : "read and change";

    public ChangePlan TakeOver(string path, CancellationToken cancellationToken = default)
    {
        var lab = Path.GetFileName(path);
        var report = _inspect(path, LabFolderKind.Definitions, cancellationToken);
        var others = OthersIn(report, report.Foreign).ToList();

        var blockers = new List<string>();
        if (report.Obstacle is not null) blockers.Add(report.Obstacle);
        if (report.Foreign.FirstOrDefault(f => f.IsLink) is { } link) blockers.Add($"'{link.Path}' in it is a link to another place. Remove the link first.");
        if (FindProblemAround(path, cancellationToken) is { } problem) blockers.Add(problem);

        string? content = null;
        if (blockers.Count == 0)
        {
            try { content = _fingerprint(path); }
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException) { blockers.Add($"Not everything in it can be read. {ex.Message}"); }
        }

        List<PropertyChange> changes = [new("Belongs to", Accounts.NameOf(report.Owner), Accounts.NameOf(AclTrust.Administrators)), new("Can change it", Others(others), "Administrators and Windows")];
        changes.AddRange(report.Foreign.Take(5).Select(f => new PropertyChange(f.Path, Accounts.NameOf(f.Who), "Administrators")));

        return ToPlan(path, new FolderPayload { Path = path, Kind = LabFolderKind.Definitions, IsOneLab = true, Others = others, Content = content, Backup = NewBackup(path) },
            $"Take over the lab '{lab}'", $"Gives the definition of '{lab}' to administrators, so that Lab Manager uses it. {Copies}", changes,
            [
                $"{Capital(Accounts.Describe(others))} decided what is in this lab. A definition can name scripts that AutomatedLab runs on this computer as administrator, and machines that it deletes. Only take it over when you know who made it and what is in it.",
                "When you do not know it, delete its folder instead.",
            ], blockers);
    }

    /// <summary>Whoever can change the folders that a lab is in could put another one in its place right afterwards.</summary>
    private string? FindProblemAround(string lab, CancellationToken cancellationToken)
    {
        var labs = Path.GetDirectoryName(lab)!;
        var store = _inspect(Path.GetDirectoryName(labs)!, LabFolderKind.Definitions, cancellationToken);
        if (store.Obstacle is not null) return store.Obstacle;

        var others = store.ChangedBy.Concat(store.Foreign.Where(f => f.Path.Equals(Path.GetFileName(labs), StringComparison.OrdinalIgnoreCase)).Select(f => f.Who)).Take(1).ToList();
        return others.Count == 0 ? null : $"{Capital(Accounts.Describe(others, _own))} can change the folder that this lab is in, and so put another one in its place. Protect the lab definitions first.";
    }

    private static ChangePlan ToPlan(
        string path, FolderPayload payload, string title, string summary, IReadOnlyList<PropertyChange> changes, IReadOnlyList<string> warnings, IReadOnlyList<string> blockers) => new()
    {
        Id = Guid.NewGuid(),
        Kind = PlanKind,
        Areas = [CapabilityArea.Labs],
        Scope = HostSetup.Scope,
        RunsAlone = payload.Kind == LabFolderKind.Definitions, // a job reads and writes the files that are replaced
        Title = title,
        Summary = summary,
        Steps =
        [
            new ChangeStep
            {
                Id = $"folder:{path}".ToLowerInvariant(),
                Action = ChangeAction.Update,
                Resource = new PlanResource("Folder", path, Location: "This computer"),
                Title = title,
                Changes = changes,
                IsDestructive = false,
                IsReversible = true,
                ReversalNote = $"The rights of before are saved, and Administrators stay the owner. To set the rights again, run in a terminal as administrator: icacls {Quote(Path.GetDirectoryName(path)!)} /restore {Quote(payload.Backup)}",
                ExpectedDuration = TimeSpan.FromMinutes(1),
            },
        ],
        Warnings = warnings,
        Blockers = blockers,
        CreatedAt = DateTimeOffset.UtcNow,
        Payload = PlanJson.ToElement(payload),
    };

    /// <param name="others">Who could change something until now. What they changed is used afterwards, because nothing is wrong with its rights any more.</param>
    private IEnumerable<string> Warnings(LabFolderKind kind, IReadOnlyCollection<string> others)
    {
        if (FindPeople(others) is { } people)
        {
            yield return kind switch
            {
                LabFolderKind.Definitions => $"AutomatedLab runs the scripts that a lab names on this computer as administrator, and Lab Manager uses these labs from now on. When you do not trust {people}, delete the labs that you do not know, and look at the others before you use them.",
                LabFolderKind.Sources => $"AutomatedLab runs programs and scripts from this folder as administrator. When you do not trust {people}, look at Tools, CustomRoles, SoftwarePackages and PostInstallationActivities before you install a lab.",
                _ => $"New machines are built on the base images in this folder. When you do not trust {people}, delete the files that start with BASE_ after you removed the labs that use them.",
            };
        }

        if (others.Count > 0 && kind != LabFolderKind.Definitions)
            yield return "When a program still has something in this folder open that it could change, that is not protected, and the plan says what it is. Close the program or restart this computer then, and protect the folder again.";

        yield return kind switch
        {
            LabFolderKind.Definitions => "PowerShell without administrator rights can no longer read these labs. AutomatedLab then only works as administrator, also for labs in Azure.",
            LabFolderKind.Sources => "To copy an ISO into the folder, Windows asks for administrator rights from now on.",
            _ => "A machine that is refused a disk after this does not start, and says 'General access denied error'. Then set the rights of before again, as the step says.",
        };
    }

    /// <summary>The names of those who are not the user himself. Null when there is nobody else.</summary>
    private string? FindPeople(IReadOnlyCollection<string> others) =>
        others.Where(o => o != _own).ToList() is { Count: > 0 } people ? Accounts.Describe(people) : null;

    private string NewBackup(string path) => Path.Combine(stateDirectory, "FolderRights", $"{DateTime.Now:yyyyMMdd-HHmmss} {Path.GetFileName(path)}.txt");

    /// <summary>Everybody whom the plan takes something from.</summary>
    internal static IEnumerable<string> OthersIn(FolderReport report, IEnumerable<ForeignItem> items) =>
        report.ChangedBy.Concat(items.Where(i => !i.IsElsewhere).Select(i => i.Who)).Distinct(StringComparer.Ordinal);

    private string Others(IReadOnlyCollection<string> sids) => sids.Count == 0 ? "Administrators and Windows" : $"Also {Accounts.Describe(sids, _own)}";

    private static string Count(int count, string what) => count == 1 ? $"1 {what}" : $"{count} {what}s";

    /// <summary>For a command line, where the "\" of a drive would take the quote away.</summary>
    private static string Quote(string path) => path.EndsWith('\\') ? path : $"\"{path}\"";

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];
}

/// <summary>Asks Hyper-V for the disks of all machines, with those of their checkpoints and those that a disk is based on.</summary>
internal static class MachineDisks
{
    private const string Script = """
        $parents = @{}
        $found = New-Object System.Collections.ArrayList
        foreach ($vm in @(Get-VM)) {
            $drives = @(Get-VMHardDiskDrive -VM $vm) + @(Get-VMSnapshot -VM $vm | ForEach-Object { Get-VMHardDiskDrive -VMSnapshot $_ })
            foreach ($drive in $drives) {
                $path = [string]$drive.Path; $isOwn = $true
                while ($path) {
                    $null = $found.Add([ordered]@{ id = $vm.Id.ToString(); name = $vm.Name; path = $path; isOwn = $isOwn })
                    if (-not $parents.ContainsKey($path)) { $parents[$path] = try { [string](Get-VHD -Path $path).ParentPath } catch { '' } }
                    $path = $parents[$path]; $isOwn = $false
                }
            }
        }
        $global:LmResult = @{ disks = @($found) }
        """;

    private sealed record Answer(List<MachineDisk>? Disks);

    public static async Task<IReadOnlyList<MachineDisk>> ReadAsync(IHyperVProcessRunner runner, CancellationToken cancellationToken)
    {
        const string name = "ListDisksOfMachines";
        var output = await runner.RunAsync(new HyperVInvocation(name, HyperVScripts.Compose(Script), "{}", TimeSpan.FromMinutes(10)), cancellationToken);
        var result = HyperVOperationResult.FromOutput(name, output);
        return result.Success ? result.GetData<Answer>()?.Disks ?? [] : throw new InvalidOperationException(result.Error);
    }
}

/// <summary>Applies the plans, in the process of a plan job.</summary>
/// <param name="administrators">Another account only in tests.</param>
/// <param name="own">The account of the user. Another one only in tests.</param>
public sealed class FolderPlanExecutor(IHyperVProcessRunner runner, string administrators = AclTrust.Administrators, string? own = null) : IPlanExecutor
{
    public Task<StepCheck> CheckAsync(ChangeStep step, PlanContext context, CancellationToken cancellationToken) =>
        Task.Run(() => Check(context.GetPayload<FolderPayload>(), cancellationToken), cancellationToken);

    private StepCheck Check(FolderPayload plan, CancellationToken cancellationToken)
    {
        var report = new FolderTree(plan.Kind, administrators, own).Inspect(plan.Path, cancellationToken);
        if (!report.Exists) throw new PlanOutOfDateException($"'{plan.Path}' does not exist any more.");
        if (report.Obstacle is not null) throw new PlanOutOfDateException(report.Obstacle);

        // Labs of other people stay as they are when the whole store is protected.
        var left = plan.Kind == LabFolderKind.Definitions && !plan.IsOneLab ? FolderReadiness.LabsOfOthers(report, own) : [];
        var open = report.Foreign.Where(f => !left.Any(l => f.Path == l.Path || FolderTree.IsBelow(f.Path, l.Path))).ToList();

        // The lab store gives everybody the right to read until it is protected itself.
        var isDone = report.ChangedBy.Count == 0 && open.Count == 0 && (plan.IsOneLab || report.SeenBy.Count == 0);
        if (isDone) return StepCheck.Applied("Only administrators and Windows can change it.");

        var newcomers = FolderPlans.OthersIn(report, open).Except(plan.Others, StringComparer.Ordinal).ToList();
        if (newcomers.Count > 0)
            throw new PlanOutOfDateException($"Since the review, {Accounts.Describe(newcomers)} can change something in '{plan.Path}'{(open.Count > 0 ? $", such as '{open[0].Path}'" : "")}. Review it again.");

        return StepCheck.NotApplied(open.Count > 0 ? $"'{open[0].Path}' is not protected." : "");
    }

    public async Task ApplyAsync(ChangeStep step, StepCheck check, PlanContext context, CancellationToken cancellationToken)
    {
        var plan = context.GetPayload<FolderPayload>();
        var missing = await SaveRightsAsync(plan, cancellationToken);
        context.Log($"Saved the rights of '{plan.Path}' to '{plan.Backup}'.{(missing.Length > 0 ? $" Not these, because they refuse administrators: {missing}" : "")}");

        var tree = new FolderTree(plan.Kind, administrators, own);
        if (plan.IsOneLab)
        {
            await Task.Run(() => tree.TakeOver(plan.Path, plan.Content, cancellationToken), cancellationToken);
            return;
        }

        IReadOnlyList<MachineDisk> disks = [];
        if (plan.Kind == LabFolderKind.Machines)
        {
            context.ReportProgress("Asking Hyper-V which machines have disks in the folder.");
            disks = await MachineDisks.ReadAsync(runner, cancellationToken);
        }

        context.ReportProgress("Setting the rights.");
        await Task.Run(() => tree.Protect(plan.Path, disks, cancellationToken), cancellationToken);
    }

    /// <summary>With the tool of Windows, because that one also sets them again. The first run of a plan has the real ones.</summary>
    /// <returns>What the tool said about items that it could not read.</returns>
    private static async Task<string> SaveRightsAsync(FolderPayload plan, CancellationToken cancellationToken)
    {
        if (File.Exists(plan.Backup)) return "";
        Directory.CreateDirectory(Path.GetDirectoryName(plan.Backup)!);

        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { plan.Path, "/save", plan.Backup, "/t", "/c", "/l", "/q" },
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("icacls.exe did not start.");
        var texts = await Task.WhenAll(process.StandardOutput.ReadToEndAsync(cancellationToken), process.StandardError.ReadToEndAsync(cancellationToken));
        await process.WaitForExitAsync(cancellationToken);

        if (process.ExitCode == 0 && File.Exists(plan.Backup)) return string.Join("; ", texts[1].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        File.Delete(plan.Backup);
        throw new InvalidOperationException($"The rights of '{plan.Path}' could not be saved, so nothing was changed. {string.Join(" ", texts).Trim()}");
    }
}
