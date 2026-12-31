using LabManager.Core.Cleanup;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Tests;

public class CleanupPlannerTests
{
    private static string Fixtures => Path.Combine(AppContext.BaseDirectory, "Fixtures");
    private const string VmRoot = @"D:\AutomatedLab-VMs";
    private const string StateDir = @"C:\ProgramData\LabManager";

    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    private static CleanupRoots Roots() => new(Fixtures, [VmRoot], StateDir);

    private static List<Lab> RealLabs() => new LabStoreReader(Fixtures).ReadAllLabs().ToList();

    /// <summary>A copy of a lab under another name, as AutomatedLab backups are.</summary>
    private static Lab Backup(Lab source, string name, Func<LabMachine, bool>? keep = null) => new()
    {
        Name = name,
        DirectoryPath = Path.Combine(Fixtures, name),
        Machines = source.Machines.Where(keep ?? (_ => true)).ToList(),
        Networks = source.Networks,
        VmPath = source.VmPath,
    };

    private static CleanupHostVm Vm(string name, string folder = VmRoot, VmState state = VmState.Off,
        string? switchName = "externalswitch") => new()
    {
        Id = Guid.NewGuid().ToString(),
        Name = name,
        State = state,
        Path = Path.Combine(folder, name),
        DiskPaths = [Path.Combine(folder, name, name + ".vhdx")],
        NetworkAdapters = [new HostNetworkAdapter { Name = "Network Adapter", SwitchName = switchName ?? "" }],
    };

    private static HostVirtualSwitch Switch(string name, SwitchType type = SwitchType.Internal, int adapters = 0) =>
        new() { Id = name, Name = name, SwitchType = type, ConnectedAdapterCount = adapters };

    /// <summary>
    /// Shaped like the real host: lab1 (34 machines) plus two backups and lab1ext
    /// covering the same machines, a network-only lab, lab1-clvn109 missing from
    /// Hyper-V, and unrelated VMs elsewhere.
    /// </summary>
    private static CleanupInventory RealisticHost(Action<List<CleanupHostVm>>? vms = null)
    {
        var labs = RealLabs();
        var lab1 = labs.Single(l => l.Name == "lab1");
        labs.Add(Backup(lab1, "lab1-backup-20260725-180323", m => !m.Name.Contains("rodc") && !m.Name.EndsWith("srv58")));
        labs.Add(Backup(lab1, "lab1-backup-rodc-20260726-125536", m => !m.Name.Contains("CDC01")));

        var host = labs.SelectMany(l => l.Machines).Select(m => m.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => n != "lab1-clvn109")
            .Select(n => Vm(n)).ToList();
        host.Add(Vm("labClient01", @"C:\ProgramData\Microsoft\Windows\Hyper-V"));
        host.Add(Vm("fc-core", @"D:\FuseCore\VMs"));
        vms?.Invoke(host);

        return new CleanupInventory
        {
            Labs = labs,
            HostVms = host,
            Switches = [Switch("externalswitch", SwitchType.External, 42), Switch("Default Switch")],
            AttachedDiskPaths = host.SelectMany(v => v.DiskPaths).ToHashSet(StringComparer.OrdinalIgnoreCase),
            Roots = Roots(),
            NowUtc = Now,
        };
    }

    private static IEnumerable<CleanupFinding> Of(IEnumerable<CleanupFinding> f, FindingKind k) => f.Where(x => x.Kind == k);

    // --- the realistic host --------------------------------------------------

    [Fact]
    public void RealisticHost_FlagsStaleBackupAndMissingExactlyAsExpected()
    {
        var findings = CleanupPlanner.Plan(RealisticHost());

        var stale = Assert.Single(Of(findings, FindingKind.StaleLabDefinition));
        Assert.Equal("lab3", stale.Target);
        Assert.False(stale.Actions.Single().Destructive);

        var backups = Of(findings, FindingKind.BackupLabDefinition).Select(f => f.Target).ToList();
        Assert.Contains("lab1-backup-20260725-180323", backups);
        Assert.Contains("lab1-backup-rodc-20260726-125536", backups);
        Assert.DoesNotContain("lab1", backups);
        Assert.DoesNotContain("lab2", backups);

        var missing = Assert.Single(Of(findings, FindingKind.LabMachinesMissing));
        Assert.Equal("lab1", missing.Target);
        Assert.Empty(missing.Actions); // some present: report only
        Assert.Contains("Missing: lab1-clvn109", missing.Evidence);
    }

    [Fact]
    public void RealisticHost_NeverTouchesTheMainLabOrAnyVm()
    {
        var findings = CleanupPlanner.Plan(RealisticHost());

        Assert.DoesNotContain(findings.SelectMany(f => f.Actions),
            a => a.Kind == CleanupActionKind.RemoveVm);
        Assert.DoesNotContain(findings.SelectMany(f => f.Actions),
            a => a.Target.EndsWith(@"\lab1", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Of(findings, FindingKind.OrphanVm)); // labClient01 / fc-core are not AutomatedLab VMs
    }

    [Fact]
    public void BackupFolderDeletion_IsDestructiveAndRemovesDefinitionOnly()
    {
        var findings = CleanupPlanner.Plan(RealisticHost());
        var backup = Of(findings, FindingKind.BackupLabDefinition).First();

        var action = Assert.Single(backup.Actions);
        Assert.Equal(CleanupActionKind.DeleteLabFolder, action.Kind);
        Assert.True(action.Destructive);
        Assert.Equal(backup.Target, action.ConfirmationName);
    }

    // --- orphans -------------------------------------------------------------

    [Fact]
    public void OrphanVm_UnclaimedVmInAutomatedLabFolder_OffersDestructiveRemoval()
    {
        var inv = RealisticHost(v => v.Add(Vm("scratch-box")));
        var finding = Assert.Single(Of(CleanupPlanner.Plan(inv), FindingKind.OrphanVm));

        var action = Assert.Single(finding.Actions);
        Assert.Equal(CleanupActionKind.RemoveVm, action.Kind);
        Assert.True(action.Destructive);
        Assert.True(action.DeleteDisks);
        Assert.Equal("scratch-box", action.ConfirmationName);
    }

    [Fact]
    public void OrphanVm_RenamedLabMachine_IsReportOnly()
    {
        // Real host: lab1-clvn109 was renamed lab1-clvn109-workstation and is running from the old folder.
        var renamed = Vm("lab1-clvn109-workstation", state: VmState.Running) with
        {
            Path = @"D:\AutomatedLab-VMs\lab1-clvn109\lab1-clvn109",
            DiskPaths = [@"D:\AutomatedLab-VMs\lab1-clvn109\lab1-clvn109.vhdx"],
        };
        var inv = RealisticHost(v => v.Add(renamed));

        var finding = Assert.Single(Of(CleanupPlanner.Plan(inv), FindingKind.OrphanVm));
        Assert.Empty(finding.Actions);
        Assert.Contains("renamed", finding.Reason);
    }

    [Fact]
    public void OrphanVm_RunningVm_IsReportOnly()
    {
        var inv = RealisticHost(v => v.Add(Vm("scratch-run", state: VmState.Running)));
        Assert.Empty(Assert.Single(Of(CleanupPlanner.Plan(inv), FindingKind.OrphanVm)).Actions);
    }

    [Fact]
    public void OrphanVm_NamedAfterALabButOutsideItsFolder_IsStillFound()
    {
        var inv = RealisticHost(v => v.Add(Vm("lab1-leftover", @"E:\elsewhere")));
        var found = Assert.Single(Of(CleanupPlanner.Plan(inv), FindingKind.OrphanVm), f => f.Target == "lab1-leftover");
        Assert.NotEmpty(found.Actions);
    }

    [Fact]
    public void OrphanVm_SharingADiskWithAnotherVm_IsReportOnly()
    {
        var inv = RealisticHost(v =>
        {
            var a = Vm("scratch-a");
            v.Add(a);
            v.Add(Vm("scratch-b") with { DiskPaths = a.DiskPaths });
        });

        Assert.All(Of(CleanupPlanner.Plan(inv), FindingKind.OrphanVm).Where(f => f.Target.StartsWith("scratch")),
            f => Assert.Empty(f.Actions));
    }

    [Fact]
    public void OrphanVm_DuplicateNames_AreReportOnly()
    {
        var inv = RealisticHost(v => { v.Add(Vm("scratch-box")); v.Add(Vm("scratch-box")); });
        Assert.All(Of(CleanupPlanner.Plan(inv), FindingKind.OrphanVm), f => Assert.Empty(f.Actions));
    }

    [Fact]
    public void OrphanVm_SkippedWhileAnyLabIsUnreadable()
    {
        var inv = RealisticHost(v => v.Add(Vm("scratch-box")));
        inv = inv with
        {
            Labs = [.. inv.Labs, new Lab { Name = "broken", DirectoryPath = Path.Combine(Fixtures, "broken"), ParseError = "bad xml" }],
        };

        var findings = CleanupPlanner.Plan(inv);
        Assert.Empty(Of(findings, FindingKind.OrphanVm));
        Assert.Single(Of(findings, FindingKind.UnreadableLab));
    }

    [Fact]
    public void OrphanDisk_UnattachedFileUnderLabFolder_IsDestructive_ButBaseAndAttachedAreSafe()
    {
        var inv = RealisticHost() with
        {
            DiskFiles =
            [
                new(@"D:\AutomatedLab-VMs\old-experiment\old.vhdx", 40L << 30, Now.AddDays(-90)),
                new(@"D:\AutomatedLab-VMs\lab1-DC01\lab1-DC01.vhdx", 20L << 30, Now),
                new(@"D:\AutomatedLab-VMs\BASE_Windows11Enterprise_10.0.22000.194_50.vhdx", 20L << 30, Now),
            ],
        };

        var finding = Assert.Single(Of(CleanupPlanner.Plan(inv), FindingKind.OrphanDisk));
        Assert.Equal(@"D:\AutomatedLab-VMs\old-experiment\old.vhdx", finding.Target);
        Assert.Equal(CleanupActionKind.DeleteDiskFile, Assert.Single(finding.Actions).Kind);
        Assert.Equal("old.vhdx", finding.Actions[0].ConfirmationName);
    }

    [Fact]
    public void OrphanDisk_BelongingToAMachineALabDefines_IsReportOnly()
    {
        // lab1-clvn109 is defined but missing from Hyper-V; its disk may be the only copy.
        var inv = RealisticHost() with
        {
            DiskFiles = [new(@"D:\AutomatedLab-VMs\lab1-clvn109\lab1-clvn109.vhdx", 30L << 30, Now)],
        };

        var finding = Assert.Single(Of(CleanupPlanner.Plan(inv), FindingKind.OrphanDisk));
        Assert.Empty(finding.Actions);
    }

    [Fact]
    public void OrphanDisk_NoFindingsWhenAttachedDiskListIsIncomplete()
    {
        var inv = RealisticHost() with
        {
            AttachedDisksComplete = false,
            DiskFiles = [new(@"D:\AutomatedLab-VMs\old-experiment\old.vhdx", 1, Now)],
        };

        Assert.Empty(Of(CleanupPlanner.Plan(inv), FindingKind.OrphanDisk));
    }

    [Fact]
    public void OrphanDisk_ParentOfAnAttachedDifferencingDisk_IsNotOrphan()
    {
        var parent = @"D:\AutomatedLab-VMs\golden\golden.vhdx";
        var inv = RealisticHost();
        inv = inv with
        {
            AttachedDiskPaths = new HashSet<string>(inv.AttachedDiskPaths, StringComparer.OrdinalIgnoreCase) { parent },
            DiskFiles = [new(parent, 1, Now)],
        };

        Assert.Empty(Of(CleanupPlanner.Plan(inv), FindingKind.OrphanDisk));
    }

    // --- lab definitions -----------------------------------------------------

    [Fact]
    public void AllMachinesMissing_OffersDeletionOfThatLabOnly()
    {
        var inv = RealisticHost(v => v.RemoveAll(x => x.Name.StartsWith("lab2-")));
        var finding = Assert.Single(Of(CleanupPlanner.Plan(inv), FindingKind.LabMachinesMissing),
            f => f.Target == "lab2");

        Assert.Equal(CleanupActionKind.DeleteLabFolder, Assert.Single(finding.Actions).Kind);
    }

    [Fact]
    public void IdenticalLabs_KeepExactlyOne()
    {
        var lab1 = RealLabs().Single(l => l.Name == "lab1");
        var inv = RealisticHost() with { Labs = [lab1, Backup(lab1, "lab1-copy")] };

        var dupes = Of(CleanupPlanner.Plan(inv), FindingKind.BackupLabDefinition).ToList();
        Assert.Equal("lab1-copy", Assert.Single(dupes).Target);
    }

    [Fact]
    public void LabsThatOnlyCoverEachOthersMachinesBetweenThem_AreNotDeleted()
    {
        // A={1,2}, B={1}, C={2}: B and C are each covered by A, A is covered by no single lab.
        Lab L(string n, params string[] ms) => new()
        {
            Name = n, DirectoryPath = Path.Combine(Fixtures, n),
            Machines = ms.Select(m => new LabMachine { Name = m }).ToList(),
        };

        var inv = RealisticHost() with { Labs = [L("a", "m1", "m2"), L("b", "m1"), L("c", "m2")], HostVms = [] };
        var kept = Of(CleanupPlanner.Plan(inv), FindingKind.BackupLabDefinition).Select(f => f.Target).ToList();

        Assert.DoesNotContain("a", kept);
    }

    // --- switches ------------------------------------------------------------

    private static Lab Scratch(params string[] switches) => new()
    {
        Name = "scratch",
        DirectoryPath = Path.Combine(Fixtures, "scratch"),
        CreatedSwitches = switches.Select(s => new CreatedSwitchRecord { SwitchName = s, CreatedBy = "AutomatedLabWorker (5.60.0)" }).ToList(),
    };

    [Fact]
    public void UnusedSwitch_CreatedForADeletedLabAndUnconnected_IsRemovable()
    {
        var inv = RealisticHost() with
        {
            Labs = [Scratch("scratchnet")],
            HostVms = [],
            Switches = [Switch("scratchnet")],
        };

        var finding = Assert.Single(Of(CleanupPlanner.Plan(inv), FindingKind.UnusedSwitch));
        Assert.Equal(CleanupActionKind.RemoveSwitch, Assert.Single(finding.Actions).Kind);
    }

    [Fact]
    public void UnusedSwitch_StillConnected_OrExternal_OrUsedByAnotherLab_IsNotRemoved()
    {
        var connected = RealisticHost() with { Labs = [Scratch("net")], HostVms = [], Switches = [Switch("net", adapters: 1)] };
        Assert.Empty(Of(CleanupPlanner.Plan(connected), FindingKind.UnusedSwitch));

        var boundByVm = RealisticHost() with { Labs = [Scratch("net")], HostVms = [Vm("x", switchName: "net")], Switches = [Switch("net")] };
        Assert.Empty(Of(CleanupPlanner.Plan(boundByVm), FindingKind.UnusedSwitch));

        var external = RealisticHost() with { Labs = [Scratch("uplink")], HostVms = [], Switches = [Switch("uplink", SwitchType.External)] };
        Assert.Empty(Assert.Single(Of(CleanupPlanner.Plan(external), FindingKind.UnusedSwitch)).Actions);

        // Another surviving lab (lab1) still plans to use the switch.
        var shared = RealisticHost() with
        {
            Labs = [.. RealLabs().Where(l => l.Name == "lab1"), Scratch("externalswitch")],
            HostVms = RealLabs().Single(l => l.Name == "lab1").Machines.Select(m => Vm(m.Name, switchName: "other")).ToList(),
            Switches = [Switch("externalswitch")],
        };
        Assert.Empty(Of(CleanupPlanner.Plan(shared), FindingKind.UnusedSwitch));
    }

    [Fact]
    public void Lab3_MarkerForASwitchThatDoesNotExistOnTheHost_ProducesNoSwitchFinding()
    {
        // Real host: lab3 recorded "external"; the host's switch is "externalswitch".
        Assert.Empty(Of(CleanupPlanner.Plan(RealisticHost()), FindingKind.UnusedSwitch));
    }

    // --- NIC bindings ----------------------------------------------------------

    [Fact]
    public void BrokenBinding_DisconnectedNicWithExistingPlannedSwitch_OffersConnect()
    {
        var inv = RealisticHost(v => v[v.FindIndex(x => x.Name == "lab1-DC01")] = Vm("lab1-DC01", switchName: null));
        var finding = Assert.Single(Of(CleanupPlanner.Plan(inv), FindingKind.BrokenBinding));

        var action = Assert.Single(finding.Actions);
        Assert.Equal(CleanupActionKind.ConnectNic, action.Kind);
        Assert.Equal("lab1-DC01", action.Target);
        Assert.Equal("externalswitch", action.SwitchName);
        Assert.False(action.Destructive);
    }

    [Fact]
    public void BrokenBinding_PlannedSwitchMissing_IsReportOnly()
    {
        var inv = RealisticHost(v => v[v.FindIndex(x => x.Name == "lab1-DC01")] = Vm("lab1-DC01", switchName: null)) with
        {
            Switches = [Switch("Default Switch")],
        };

        Assert.All(Of(CleanupPlanner.Plan(inv), FindingKind.BrokenBinding), f => Assert.Empty(f.Actions));
    }

    [Fact]
    public void BrokenBinding_IgnoresVmsNoLabDefines()
    {
        var inv = RealisticHost(v => v.Add(Vm("unmanaged", @"E:\x", switchName: null)));
        Assert.Empty(Of(CleanupPlanner.Plan(inv), FindingKind.BrokenBinding));
    }

    // --- LabManager state --------------------------------------------------------

    [Fact]
    public void StaleState_FollowsAgeAndOwnerRules()
    {
        var files = new List<StateFile>
        {
            new(StateDir + @"\worker.lock", StateFileKind.WorkerLock, Now, OwnerAlive: false),
            new(StateDir + @"\Jobs\old-dead.ndjson", StateFileKind.JobLog, Now.AddDays(-30), false),
            new(StateDir + @"\Jobs\old-alive.ndjson", StateFileKind.JobLog, Now.AddDays(-30), true),
            new(StateDir + @"\Jobs\fresh.ndjson", StateFileKind.JobLog, Now.AddDays(-1), false),
            new(StateDir + @"\Requests\r1.json", StateFileKind.Request, Now.AddDays(-2), null),
            new(StateDir + @"\Requests\r2.json", StateFileKind.Request, Now.AddHours(-1), null),
        };

        var targets = CleanupPlanner.Plan(RealisticHost() with { StateFiles = files })
            .Where(f => f.Kind == FindingKind.StaleState)
            .SelectMany(f => f.Actions).Select(a => a.Target).ToList();

        Assert.Equivalent(new[]
        {
            StateDir + @"\worker.lock", StateDir + @"\Jobs\old-dead.ndjson", StateDir + @"\Requests\r1.json",
        }, targets);
    }

    [Fact]
    public void LiveWorkerLock_IsNeverProposed()
    {
        var files = new[] { new StateFile(StateDir + @"\worker.lock", StateFileKind.WorkerLock, Now.AddDays(-99), true) };
        Assert.Empty(Of(CleanupPlanner.Plan(RealisticHost() with { StateFiles = files }), FindingKind.StaleState));
    }

    // --- folders next to the labs --------------------------------------------------

    /// <summary>Somebody can keep other files there. An empty folder is what is left of a lab that was never finished.</summary>
    [Fact]
    public void AFolderWithOtherFiles_IsNotOffered()
    {
        var store = Directory.CreateTempSubdirectory("lm-store-").FullName;
        try
        {
            foreach (var folder in new[] { "empty", "network", "notes" }) Directory.CreateDirectory(Path.Combine(store, folder));
            File.WriteAllText(Path.Combine(store, "network", "Lab.xml"), "<Lab />");
            File.WriteAllText(Path.Combine(store, "notes", "readme.txt"), "x");

            var inventory = RealisticHost() with { Labs = new LabStoreReader(store).ReadAllLabs(), Roots = new CleanupRoots(store, [VmRoot], StateDir) };

            Assert.Equal(["empty", "network"], Of(CleanupPlanner.Plan(inventory), FindingKind.StaleLabDefinition).Select(f => f.Target));
        }
        finally { Directory.Delete(store, recursive: true); }
    }

    // --- host unavailable ----------------------------------------------------------

    [Fact]
    public void HyperVUnavailable_ProducesNoHostDependentFindings()
    {
        var inv = RealisticHost() with
        {
            HostDataAvailable = false,
            HostVms = [],
            DiskFiles = [new(@"D:\AutomatedLab-VMs\old\old.vhdx", 1, Now)],
        };

        var kinds = CleanupPlanner.Plan(inv).Select(f => f.Kind).Distinct().ToList();
        Assert.DoesNotContain(FindingKind.LabMachinesMissing, kinds);
        Assert.DoesNotContain(FindingKind.OrphanVm, kinds);
        Assert.DoesNotContain(FindingKind.OrphanDisk, kinds);
        Assert.DoesNotContain(FindingKind.UnusedSwitch, kinds);
        Assert.DoesNotContain(FindingKind.BrokenBinding, kinds);
        Assert.Contains(FindingKind.StaleLabDefinition, kinds); // needs no host data
    }

    // --- invariants ----------------------------------------------------------------

    private static CleanupInventory Hostile()
    {
        var inv = RealisticHost(v => { v.Add(Vm("scratch-box")); v.Add(Vm("lab1-leftover", @"E:\x")); });
        return inv with
        {
            Labs = [.. inv.Labs,
                new Lab { Name = "evil", DirectoryPath = @"C:\Windows\System32", Networks = [] },
                new Lab { Name = "..", DirectoryPath = Path.Combine(Fixtures, "..") }],
            DiskFiles =
            [
                new(@"C:\Windows\System32\important.vhdx", 1, Now),
                new(@"D:\AutomatedLab-VMs\..\Secrets\x.vhdx", 1, Now),
                new(@"D:\AutomatedLab-VMsEvil\x.vhdx", 1, Now),
                new(@"E:\AutomatedLab-VMs\x.vhdx", 1, Now),
                new(@"D:\AutomatedLab-VMs\notes.txt", 1, Now),
                new(@"D:\AutomatedLab-VMs\ok\ok.vhdx", 1, Now),
            ],
            StateFiles =
            [
                new(@"C:\Windows\win.ini", StateFileKind.JobLog, Now.AddYears(-1), false),
                new(StateDir + @"\..\Other\x.ndjson", StateFileKind.JobLog, Now.AddYears(-1), false),
                new(StateDir + @"\Jobs\a.ndjson", StateFileKind.JobLog, Now.AddYears(-1), false),
            ],
        };
    }

    [Fact]
    public void Invariant_NoActionEverTargetsAPathOutsideTheKnownRoots()
    {
        var inv = Hostile();
        var pathActions = CleanupPlanner.Plan(inv).SelectMany(f => f.Actions)
            .Where(a => a.Kind is CleanupActionKind.DeleteLabFolder or CleanupActionKind.DeleteDiskFile or CleanupActionKind.DeleteStateFile)
            .ToList();

        Assert.NotEmpty(pathActions);
        Assert.All(pathActions, a => Assert.True(inv.Roots.IsAllowed(a.Kind, a.Target), a.Target));
        Assert.Contains(pathActions, a => a.Target == @"D:\AutomatedLab-VMs\ok\ok.vhdx");
        Assert.DoesNotContain(pathActions, a => a.Target.Contains("System32") || a.Target.Contains("Evil") || a.Target.Contains(".."));
    }

    [Fact]
    public void Invariant_NoVmClaimedByAnyLabIsEverOfferedForRemoval()
    {
        var inv = Hostile();
        var claimed = inv.Labs.SelectMany(l => l.Machines).Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = CleanupPlanner.Plan(inv).SelectMany(f => f.Actions)
            .Where(a => a.Kind == CleanupActionKind.RemoveVm).Select(a => a.Target).ToList();

        Assert.NotEmpty(removed);
        Assert.All(removed, n => Assert.DoesNotContain(n, claimed));
    }

    [Fact]
    public void Invariant_ClaimedVmsSurviveEvenWhenTheirOnlyLabIsDeleted()
    {
        // Backup labs go away, but 'lab1' still claims every VM: no VM action appears.
        var actions = CleanupPlanner.Plan(RealisticHost()).SelectMany(f => f.Actions).ToList();
        Assert.Contains(actions, a => a.Kind == CleanupActionKind.DeleteLabFolder);
        Assert.DoesNotContain(actions, a => a.Kind == CleanupActionKind.RemoveVm);
    }

    [Fact]
    public void Invariant_PlanningIsDeterministicAndOrderIndependent()
    {
        var inv = Hostile();
        var shuffled = inv with
        {
            Labs = inv.Labs.Reverse().ToList(),
            HostVms = inv.HostVms.Reverse().ToList(),
            DiskFiles = inv.DiskFiles.Reverse().ToList(),
        };

        string Sig(IEnumerable<CleanupFinding> f) =>
            string.Join("\n", f.Select(x => x.Id + ":" + string.Join(",", x.Actions.Select(a => a.Id))));

        Assert.Equal(Sig(CleanupPlanner.Plan(inv)), Sig(CleanupPlanner.Plan(inv)));
        Assert.Equal(Sig(CleanupPlanner.Plan(inv)), Sig(CleanupPlanner.Plan(shuffled)));
    }

    [Fact]
    public void Invariant_ActionsAreUniquePerFinding_AndFindingIdsAreUnique()
    {
        var findings = CleanupPlanner.Plan(Hostile());
        Assert.Equal(findings.Count, findings.Select(f => f.Id).Distinct().Count());
        Assert.All(findings, f => Assert.Equal(f.Actions.Count, f.Actions.Select(a => a.Id).Distinct().Count()));
    }

    [Fact]
    public void Invariant_AfterApplyingActions_ReplanProposesNothingFurtherForThem()
    {
        // Idempotence: remove what was proposed from the inventory, plan again.
        var inv = RealisticHost(v => v.Add(Vm("scratch-box")));
        var first = CleanupPlanner.Plan(inv);
        var deletedLabs = first.SelectMany(f => f.Actions)
            .Where(a => a.Kind == CleanupActionKind.DeleteLabFolder).Select(a => a.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removedVms = first.SelectMany(f => f.Actions)
            .Where(a => a.Kind == CleanupActionKind.RemoveVm).Select(a => a.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var after = inv with
        {
            Labs = inv.Labs.Where(l => !deletedLabs.Contains(l.DirectoryPath)).ToList(),
            HostVms = inv.HostVms.Where(v => !removedVms.Contains(v.Name)).ToList(),
        };

        var second = CleanupPlanner.Plan(after).SelectMany(f => f.Actions).Select(a => a.Id).ToHashSet();
        Assert.Empty(first.SelectMany(f => f.Actions).Select(a => a.Id).Where(second.Contains));
    }
}
