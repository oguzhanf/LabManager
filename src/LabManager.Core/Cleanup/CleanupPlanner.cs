using LabManager.Core.Models;

namespace LabManager.Core.Cleanup;

/// <summary>
/// Turns an inventory snapshot into cleanup findings. Pure: no I/O, no clock, no
/// randomness, so the same inventory always yields the same findings in the same
/// order.
///
/// Invariants (each covered by tests):
///  - a VM that any readable lab definition claims is never offered for removal;
///  - no action targets a path outside <see cref="CleanupRoots"/>;
///  - lab definitions are never deleted on the strength of VMs alone: backups are
///    only removed when a single other lab defines every one of their machines;
///  - the definition of a lab that is not wholly on Hyper-V is never offered for deletion;
///  - a folder with files that are not of a lab is never offered for deletion.
/// </summary>
public static class CleanupPlanner
{
    public static IReadOnlyList<CleanupFinding> Plan(CleanupInventory inv)
    {
        var findings = new List<CleanupFinding>();
        // A lab we cannot read, or whose files other users could have written, tells us
        // nothing reliable about who owns what. Ownership data is then incomplete.
        bool Usable(Lab l) => l.ParseError is null && l.TrustProblem is null && !inv.LabTrustProblems.ContainsKey(l.Name);
        var labs = inv.Labs.Where(Usable).ToList();
        var incomplete = labs.Count != inv.Labs.Count;

        foreach (var bad in inv.Labs.Where(l => !Usable(l)))
        {
            var why = bad.ParseError ?? bad.TrustProblem ?? inv.LabTrustProblems[bad.Name];
            findings.Add(new CleanupFinding
            {
                Kind = FindingKind.UnreadableLab,
                Target = bad.Name,
                Severity = FindingSeverity.Warning,
                Reason = bad.ParseError is not null
                    ? $"The lab definition '{bad.Name}' could not be read, so VMs, disks and switches are report-only while it is unreadable."
                    : $"The lab definition '{bad.Name}' is not protected from edits by other users, so it is not trusted. VMs, disks and switches are report-only until its permissions are fixed.",
                Evidence = [why],
            });
        }

        var hostNames = inv.HostVms.Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var claims = ClaimsByMachine(labs);

        // What Hyper-V has says nothing about a lab with machines elsewhere, so its folder is never offered:
        // it can be the only record of machines that run, and cost money, in Azure.
        var hyperVLabs = labs.Where(l => l.IsHyperVOnly).ToList();
        var deleted = PlanLabFolders(inv, hyperVLabs, hostNames, findings);
        PlanPartiallyMissing(inv, labs, hostNames, deleted, findings);

        if (inv.HostDataAvailable)
        {
            if (!incomplete) PlanOrphanVms(inv, labs, claims, findings);
            PlanOrphanDisks(inv, labs, claims, findings);
            PlanUnusedSwitches(inv, labs, deleted, findings);
            PlanBrokenBindings(inv, claims, findings);
        }

        PlanStaleState(inv, findings);

        if (incomplete)
        {
            findings = findings.Select(f => f.Kind is FindingKind.OrphanVm or FindingKind.OrphanDisk or FindingKind.UnusedSwitch
                && f.Actions.Count > 0
                ? f with
                {
                    Actions = [],
                    Reason = f.Reason + " Report-only because at least one lab definition is unreadable or untrusted.",
                }
                : f).ToList();
        }

        return findings
            .OrderBy(f => f.Kind)
            .ThenBy(f => f.Target, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // --- lab definitions ---------------------------------------------------

    /// <returns>Names of labs whose definition folder is proposed for deletion.</returns>
    private static HashSet<string> PlanLabFolders(
        CleanupInventory inv, List<Lab> labs, HashSet<string> hostNames, List<CleanupFinding> findings)
    {
        var deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Nothing defined: network-only or abandoned.
        foreach (var lab in labs.Where(l => l.Machines.Count == 0 && !l.IsOtherFolder))
        {
            if (!inv.Roots.IsLabFolder(lab.DirectoryPath)) continue;
            deleted.Add(lab.Name);

            var evidence = new List<string> { "Machines defined: 0" };
            evidence.AddRange(lab.CreatedSwitches.Select(s => $"Recorded switch: {s.SwitchName}"));
            evidence.AddRange(lab.Networks.Select(n => $"Network definition: {n.Name}"));

            findings.Add(new CleanupFinding
            {
                Kind = FindingKind.StaleLabDefinition,
                Target = lab.Name,
                Severity = FindingSeverity.Info,
                Reason = $"Lab '{lab.Name}' has no machines. It is a leftover of a lab that was never finished.",
                Evidence = evidence,
                Actions = [DeleteLabFolder(lab, destructive: false)],
            });
        }

        // 2. Backup or duplicate: one other lab defines every machine.
        var withMachines = labs.Where(l => l.Machines.Count > 0).ToList();
        var sets = withMachines.ToDictionary(
            l => l.Name, MachineNames, StringComparer.OrdinalIgnoreCase);

        foreach (var lab in withMachines)
        {
            if (!inv.Roots.IsLabFolder(lab.DirectoryPath)) continue;

            var cover = withMachines
                .Where(m => !ReferenceEquals(m, lab) && sets[lab.Name].IsSubsetOf(sets[m.Name]))
                .Where(m => sets[m.Name].Count > sets[lab.Name].Count || string.CompareOrdinal(Rank(m), Rank(lab)) < 0)
                .OrderByDescending(m => sets[m.Name].Count)
                .ThenBy(Rank, StringComparer.Ordinal)
                .FirstOrDefault();
            if (cover is null) continue;

            deleted.Add(lab.Name);
            findings.Add(new CleanupFinding
            {
                Kind = FindingKind.BackupLabDefinition,
                Target = lab.Name,
                Severity = FindingSeverity.Warning,
                Reason = $"Every machine in '{lab.Name}' is also defined by lab '{cover.Name}'. " +
                         "Deleting this definition folder does not touch any virtual machine.",
                Evidence =
                [
                    $"Machines in '{lab.Name}': {lab.Machines.Count}",
                    $"Machines in '{cover.Name}': {cover.Machines.Count}",
                    $"Folder: {lab.DirectoryPath}",
                ],
                Actions = [DeleteLabFolder(lab, destructive: true)],
            });
        }

        // 3. Everything defined is missing from the host.
        if (inv.HostDataAvailable)
        {
            foreach (var lab in withMachines.Where(l => !deleted.Contains(l.Name)))
            {
                if (!inv.Roots.IsLabFolder(lab.DirectoryPath)) continue;
                if (!lab.Machines.All(m => !hostNames.Contains(m.ResourceName))) continue;

                deleted.Add(lab.Name);
                findings.Add(new CleanupFinding
                {
                    Kind = FindingKind.LabMachinesMissing,
                    Target = lab.Name,
                    Severity = FindingSeverity.Warning,
                    Reason = $"None of the {lab.Machines.Count} machines defined by '{lab.Name}' exist in Hyper-V. " +
                             "The lab was never deployed or its VMs were removed.",
                    Evidence = lab.Machines.Select(m => $"Missing: {m.Name}").ToList(),
                    Actions = [DeleteLabFolder(lab, destructive: true)],
                });
            }
        }

        return deleted;
    }

    private static void PlanPartiallyMissing(
        CleanupInventory inv, List<Lab> labs, HashSet<string> hostNames,
        HashSet<string> deleted, List<CleanupFinding> findings)
    {
        if (!inv.HostDataAvailable) return;

        foreach (var lab in labs.Where(l => !deleted.Contains(l.Name)))
        {
            var missing = OnHyperV(lab).Where(m => !hostNames.Contains(m.ResourceName))
                .Select(m => m.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            if (missing.Count == 0) continue;

            findings.Add(new CleanupFinding
            {
                Kind = FindingKind.LabMachinesMissing,
                Target = lab.Name,
                Severity = FindingSeverity.Warning,
                Reason = $"{missing.Count} of {lab.Machines.Count} machines defined by '{lab.Name}' are " +
                         "missing from Hyper-V. AutomatedLab cannot safely remove a single machine from a " +
                         "definition, so this is report-only. Redeploy the lab to recreate them.",
                Evidence = missing.Select(n => $"Missing: {n}").ToList(),
            });
        }
    }

    private static CleanupAction DeleteLabFolder(Lab lab, bool destructive) => new()
    {
        Kind = CleanupActionKind.DeleteLabFolder,
        Target = lab.DirectoryPath,
        Description = $"Delete lab definition folder '{lab.Name}' (definition files only; no VM is touched)",
        Destructive = destructive,
    };

    private static HashSet<string> MachineNames(Lab lab) =>
        lab.Machines.Select(m => m.ResourceName).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The machines that are VMs on this host. Only these can claim, or miss, something in Hyper-V.</summary>
    private static IEnumerable<LabMachine> OnHyperV(Lab lab) =>
        lab.Machines.Where(m => m.Platform == LabPlatform.HyperV);

    /// <summary>Which lab to keep when two cover each other: not a backup, then shorter, then alphabetical.</summary>
    private static string Rank(Lab lab) =>
        $"{(lab.Name.Contains("backup", StringComparison.OrdinalIgnoreCase) ? 1 : 0)}" +
        $"{lab.Name.Length:D4}{lab.Name.ToUpperInvariant()}";

    /// <summary>
    /// Hyper-V machines by every name a lab knows them by. The VM carries the resource name; the machine name is
    /// claimed too, so that a VM or disk with either name is never taken for an orphan.
    /// </summary>
    private static Dictionary<string, List<(Lab Lab, LabMachine Machine)>> ClaimsByMachine(List<Lab> labs) =>
        labs.SelectMany(l => OnHyperV(l).Select(m => (Lab: l, Machine: m)))
            .SelectMany(x => new[] { x.Machine.ResourceName, x.Machine.Name }
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(name => (Name: name, Claim: x)))
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Claim).ToList(), StringComparer.OrdinalIgnoreCase);

    // --- orphan VMs --------------------------------------------------------

    private static void PlanOrphanVms(
        CleanupInventory inv, List<Lab> labs,
        Dictionary<string, List<(Lab Lab, LabMachine Machine)>> claims, List<CleanupFinding> findings)
    {
        var nameCounts = inv.HostVms.GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        foreach (var vm in inv.HostVms)
        {
            if (claims.ContainsKey(vm.Name)) continue; // a lab defines it: never an orphan

            var why = new List<string>();
            if (inv.Roots.IsUnderVmFolder(vm.Path)) why.Add($"its folder {vm.Path} is in the AutomatedLab VM folder");
            foreach (var d in vm.DiskPaths.Where(inv.Roots.IsUnderVmFolder))
                why.Add($"disk {d} is in the AutomatedLab VM folder");
            // A VM here cannot come from a lab that deploys elsewhere, whatever it is called.
            var prefixLab = labs.FirstOrDefault(l => l.Platform == LabPlatform.HyperV
                && vm.Name.StartsWith(l.Name + "-", StringComparison.OrdinalIgnoreCase));
            if (prefixLab is not null) why.Add($"its name starts with lab name '{prefixLab.Name}-'");
            if (why.Count == 0) continue;

            var evidence = new List<string> { $"State: {vm.State}", $"Folder: {vm.Path}" };
            evidence.AddRange(vm.DiskPaths.Select(d => $"Disk: {d}"));
            evidence.AddRange(why.Select(w => $"Looks lab-created because {w}"));

            var sharedDisk = vm.DiskPaths.FirstOrDefault(d => inv.HostVms.Any(
                o => o.Id != vm.Id && o.DiskPaths.Contains(d, StringComparer.OrdinalIgnoreCase)));

            // A VM renamed after deployment keeps the folder and disk names of the
            // lab machine it was; it is that machine, not an orphan.
            var renamedFrom = claims.Keys.FirstOrDefault(n => PathNames(vm).Contains(n));

            IReadOnlyList<CleanupAction> actions = [];
            var reason = $"VM '{vm.Name}' looks like it was created by AutomatedLab, but no lab defines it.";
            if (renamedFrom is not null)
                reason += $" Its folder or disk is named after lab machine '{renamedFrom}', so it is probably that machine renamed. Report-only.";
            else if (vm.State != VmState.Off)
                reason += $" It is {vm.State}; turn it off first if you want to remove it.";
            else if (nameCounts[vm.Name] > 1)
                reason += " Several VMs share this name, so it cannot be removed safely by name.";
            else if (sharedDisk is not null)
                reason += $" It shares the disk {sharedDisk} with another VM, so it is report-only.";
            else
                actions =
                [
                    new CleanupAction
                    {
                        Kind = CleanupActionKind.RemoveVm,
                        Target = vm.Name,
                        Description = vm.State == VmState.Off
                            ? $"Remove VM '{vm.Name}' and delete its disks"
                            : $"Turn off, remove VM '{vm.Name}' (currently {vm.State}) and delete its disks",
                        Destructive = true,
                        DeleteDisks = true,
                    },
                ];

            findings.Add(new CleanupFinding
            {
                Kind = FindingKind.OrphanVm,
                Target = vm.Name,
                Severity = FindingSeverity.Destructive,
                Reason = reason,
                Evidence = evidence,
                Actions = actions,
            });
        }
    }

    private static HashSet<string> PathNames(CleanupHostVm vm)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in vm.DiskPaths.Append(vm.Path).Where(p => p.Length > 0))
        {
            foreach (var part in path.Split('\\', '/'))
                if (part.Length > 0) names.Add(part);
            names.Add(Path.GetFileNameWithoutExtension(path));
        }
        return names;
    }

    // --- orphan disks ------------------------------------------------------

    private static void PlanOrphanDisks(
        CleanupInventory inv, List<Lab> labs,
        Dictionary<string, List<(Lab Lab, LabMachine Machine)>> claims, List<CleanupFinding> findings)
    {
        if (!inv.AttachedDisksComplete) return;

        var baseDisks = labs.SelectMany(l => l.Machines)
            .Select(m => CleanupRoots.Normalize(m.OperatingSystem?.BaseDiskPath))
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var attached = inv.AttachedDiskPaths
            .Select(CleanupRoots.Normalize).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var file in inv.DiskFiles)
        {
            var path = CleanupRoots.Normalize(file.Path);
            if (path is null || !inv.Roots.IsDiskFile(path)) continue;
            if (attached.Contains(path) || baseDisks.Contains(path)) continue;
            var fileName = Path.GetFileName(path);
            if (fileName.StartsWith("BASE_", StringComparison.OrdinalIgnoreCase)) continue; // AutomatedLab base image cache

            var folder = Path.GetFileName(Path.GetDirectoryName(path) ?? "");
            var owner = claims.Keys.FirstOrDefault(n =>
                string.Equals(n, folder, StringComparison.OrdinalIgnoreCase)
                || fileName.StartsWith(n + ".", StringComparison.OrdinalIgnoreCase)
                || fileName.StartsWith(n + "_", StringComparison.OrdinalIgnoreCase)
                || fileName.StartsWith(n + "-", StringComparison.OrdinalIgnoreCase));

            var evidence = new List<string>
            {
                $"Size: {file.Length / (1024.0 * 1024 * 1024):0.0} GiB",
                $"Last written: {file.LastWriteUtc:u}",
                "Attached to no virtual machine and not a parent of any attached disk",
            };

            if (owner is not null)
            {
                var labNames = string.Join(", ", claims[owner].Select(c => c.Lab.Name).Distinct());
                findings.Add(new CleanupFinding
                {
                    Kind = FindingKind.OrphanDisk,
                    Target = path,
                    Severity = FindingSeverity.Warning,
                    Reason = $"Disk '{fileName}' belongs to machine '{owner}' defined by lab {labNames}, " +
                             "which is missing from Hyper-V. It may be the only copy of that machine, " +
                             "so it is report-only.",
                    Evidence = evidence,
                });
                continue;
            }

            findings.Add(new CleanupFinding
            {
                Kind = FindingKind.OrphanDisk,
                Target = path,
                Severity = FindingSeverity.Destructive,
                Reason = $"Disk '{fileName}' is in the AutomatedLab VM folder but no VM uses it and no lab defines its machine.",
                Evidence = evidence,
                Actions =
                [
                    new CleanupAction
                    {
                        Kind = CleanupActionKind.DeleteDiskFile,
                        Target = path,
                        Description = $"Delete disk file {path}",
                        Destructive = true,
                    },
                ],
            });
        }
    }

    // --- switches ----------------------------------------------------------

    private static void PlanUnusedSwitches(
        CleanupInventory inv, List<Lab> labs, HashSet<string> deleted, List<CleanupFinding> findings)
    {
        var remaining = labs.Where(l => !deleted.Contains(l.Name)).ToList();
        var inUseByLabs = remaining
            .SelectMany(l => l.Networks.Where(n => n.Platform == LabPlatform.HyperV).Select(n => n.Name)
                .Concat(l.CreatedSwitches.Select(s => s.SwitchName))
                .Concat(OnHyperV(l).SelectMany(m => m.NetworkAdapters.Select(a => a.SwitchName))))
            .Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var boundNames = inv.HostVms.SelectMany(v => v.NetworkAdapters)
            .Select(a => a.SwitchName).Where(n => n.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lab in labs.Where(l => deleted.Contains(l.Name)))
        {
            foreach (var record in lab.CreatedSwitches)
            {
                var sw = inv.Switches.FirstOrDefault(s =>
                    string.Equals(s.Name, record.SwitchName, StringComparison.OrdinalIgnoreCase));
                if (sw is null || !seen.Add(sw.Name)) continue;
                if (inUseByLabs.Contains(sw.Name) || boundNames.Contains(sw.Name) || sw.ConnectedAdapterCount > 0) continue;

                var removable = sw.SwitchType is SwitchType.Private or SwitchType.Internal;
                findings.Add(new CleanupFinding
                {
                    Kind = FindingKind.UnusedSwitch,
                    Target = sw.Name,
                    Severity = FindingSeverity.Warning,
                    Reason = removable
                        ? $"Switch '{sw.Name}' was created for lab '{lab.Name}', which is being cleaned up, and nothing uses it."
                        : $"Switch '{sw.Name}' was created for lab '{lab.Name}' but is an external switch bound to a host adapter, so it is report-only.",
                    Evidence =
                    [
                        $"Type: {sw.SwitchType}",
                        "Connected VM adapters: 0",
                        $"Recorded by: {record.CreatedBy}",
                    ],
                    Actions = removable
                        ? [new CleanupAction
                        {
                            Kind = CleanupActionKind.RemoveSwitch,
                            Target = sw.Name,
                            Description = $"Remove virtual switch '{sw.Name}'",
                        }]
                        : [],
                });
            }
        }
    }

    // --- broken NIC bindings ----------------------------------------------

    private static void PlanBrokenBindings(
        CleanupInventory inv, Dictionary<string, List<(Lab Lab, LabMachine Machine)>> claims,
        List<CleanupFinding> findings)
    {
        var switchNames = inv.Switches.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var vm in inv.HostVms)
        {
            if (!claims.TryGetValue(vm.Name, out var claimed)) continue;
            var owners = claimed.Where(o => o.Machine.ResourceName.Equals(vm.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (owners.Count == 0) continue;

            var actions = new List<CleanupAction>();
            var evidence = new List<string>();

            for (var i = 0; i < vm.NetworkAdapters.Count; i++)
            {
                var nic = vm.NetworkAdapters[i];
                var broken = nic.SwitchName.Length == 0 || !switchNames.Contains(nic.SwitchName);
                if (!broken) continue;

                var planned = owners
                    .Select(o => PlannedSwitch(o.Machine, nic, i))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var state = nic.SwitchName.Length == 0 ? "is not connected" : $"is bound to missing switch '{nic.SwitchName}'";

                if (planned.Count == 1 && planned[0].Length > 0 && switchNames.Contains(planned[0]))
                {
                    evidence.Add($"Adapter '{nic.Name}' {state}; the lab plans '{planned[0]}', which exists");
                    actions.Add(new CleanupAction
                    {
                        Kind = CleanupActionKind.ConnectNic,
                        Target = vm.Name,
                        AdapterName = nic.Name,
                        SwitchName = planned[0],
                        Description = $"Connect adapter '{nic.Name}' of '{vm.Name}' to switch '{planned[0]}'",
                    });
                }
                else
                {
                    evidence.Add($"Adapter '{nic.Name}' {state}; no single existing switch is planned for it");
                }
            }

            if (evidence.Count == 0) continue;
            findings.Add(new CleanupFinding
            {
                Kind = FindingKind.BrokenBinding,
                Target = vm.Name,
                Severity = FindingSeverity.Warning,
                Reason = $"Lab VM '{vm.Name}' has a network adapter that is not connected to a working switch.",
                Evidence = evidence,
                Actions = actions,
            });
        }
    }

    private static string PlannedSwitch(LabMachine machine, HostNetworkAdapter nic, int index)
    {
        var mac = NormalizeMac(nic.MacAddress);
        if (mac.Length > 0)
        {
            var byMac = machine.NetworkAdapters.FirstOrDefault(a => NormalizeMac(a.MacAddress) == mac);
            if (byMac is not null) return byMac.SwitchName;
        }
        return index < machine.NetworkAdapters.Count ? machine.NetworkAdapters[index].SwitchName : "";
    }

    private static string NormalizeMac(string mac) =>
        new string(mac.Where(char.IsAsciiHexDigit).ToArray()).ToUpperInvariant();

    // --- LabManager's own state -------------------------------------------

    private static void PlanStaleState(CleanupInventory inv, List<CleanupFinding> findings)
    {
        foreach (var group in inv.StateFiles.GroupBy(f => f.Kind))
        {
            var stale = group.Where(f => IsStale(inv, f) && inv.Roots.IsStateFile(f.Path))
                .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
            if (stale.Count == 0) continue;

            var (label, reason) = group.Key switch
            {
                StateFileKind.JobLog => ($"Old job logs",
                    $"{stale.Count} job log(s) are older than {inv.LogMaxAge.TotalDays:0} days and no process owns them."),
                StateFileKind.Request => ($"Old request files",
                    $"{stale.Count} request file(s) were left behind. They can hold secrets and are no longer needed."),
                _ => ($"Dead worker lock",
                    "The worker lock names a process that is no longer running."),
            };

            findings.Add(new CleanupFinding
            {
                Kind = FindingKind.StaleState,
                Target = label,
                Severity = FindingSeverity.Info,
                Reason = reason,
                Evidence = stale.Take(5).Select(f => $"{f.Path} ({f.LastWriteUtc:u})")
                    .Concat(stale.Count > 5 ? [$"... and {stale.Count - 5} more"] : []).ToList(),
                Actions = stale.Select(f => new CleanupAction
                {
                    Kind = CleanupActionKind.DeleteStateFile,
                    Target = f.Path,
                    Description = $"Delete {f.Path}",
                }).ToList(),
            });
        }
    }

    private static bool IsStale(CleanupInventory inv, StateFile f)
    {
        var age = inv.NowUtc - f.LastWriteUtc;
        return f.Kind switch
        {
            StateFileKind.WorkerLock => f.OwnerAlive == false,
            StateFileKind.JobLog => f.OwnerAlive != true && age > inv.LogMaxAge,
            StateFileKind.Request => f.OwnerAlive != true && age > inv.RequestMaxAge,
            _ => false,
        };
    }
}
