using System.Diagnostics;
using LabManager.Core.Cleanup;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Tests;

public class CleanupIncompleteOwnershipTests
{
    private const string Store = @"C:\ProgramData\AutomatedLab\Labs";
    private const string VmRoot = @"D:\AutomatedLab-VMs";
    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    private static Lab Scratch() => new()
    {
        Name = "scratch",
        DirectoryPath = Store + @"\scratch",
        CreatedSwitches = [new CreatedSwitchRecord { SwitchName = "scratchnet" }],
    };

    private static CleanupInventory Inventory(
        Lab[] extraLabs, IReadOnlyDictionary<string, string>? trust = null) => new()
    {
        Labs = [Scratch(), .. extraLabs],
        HostVms =
        [
            new CleanupHostVm
            {
                Id = "1", Name = "scratch-box", State = VmState.Off, Path = VmRoot + @"\scratch-box",
                DiskPaths = [VmRoot + @"\scratch-box\scratch-box.vhdx"],
            },
        ],
        Switches = [new HostVirtualSwitch { Id = "s", Name = "scratchnet", SwitchType = SwitchType.Internal }],
        AttachedDiskPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { VmRoot + @"\scratch-box\scratch-box.vhdx" },
        DiskFiles = [new HostDiskFile(VmRoot + @"\old\old.vhdx", 1, Now)],
        Roots = new CleanupRoots(Store, [VmRoot], @"C:\ProgramData\LabManager"),
        NowUtc = Now,
        LabTrustProblems = trust ?? new Dictionary<string, string>(),
    };

    private static readonly Lab Broken = new() { Name = "broken", DirectoryPath = Store + @"\broken", ParseError = "bad xml" };
    private static readonly Lab Edited = new() { Name = "edited", DirectoryPath = Store + @"\edited" };

    [Fact]
    public void Baseline_WithCompleteData_DiskSwitchAndVmAreActionable()
    {
        var kinds = CleanupPlanner.Plan(Inventory([]))
            .Where(f => f.Actions.Count > 0).Select(f => f.Kind).ToList();

        Assert.Contains(FindingKind.OrphanDisk, kinds);
        Assert.Contains(FindingKind.UnusedSwitch, kinds);
        Assert.Contains(FindingKind.OrphanVm, kinds);
    }

    public static IEnumerable<object[]> Incomplete()
    {
        yield return [Inventory([Broken])];
        yield return [Inventory([Edited], new Dictionary<string, string> { ["edited"] = "S-1-5-32-545 has write access to it" })];
    }

    [Theory]
    [MemberData(nameof(Incomplete))]
    public void Invariant_IncompleteOwnershipData_ProposesNoVmDiskOrSwitchAction(CleanupInventory inv)
    {
        var findings = CleanupPlanner.Plan(inv);

        Assert.DoesNotContain(findings.SelectMany(f => f.Actions),
            a => a.Kind is CleanupActionKind.RemoveVm or CleanupActionKind.DeleteDiskFile or CleanupActionKind.RemoveSwitch);

        // The findings are still shown, as report-only.
        Assert.Contains(findings, f => f.Kind == FindingKind.OrphanDisk);
        Assert.Contains(findings, f => f.Kind == FindingKind.UnusedSwitch);
        Assert.Contains(findings, f => f.Kind == FindingKind.UnreadableLab);
    }

    [Fact]
    public void UntrustedLab_IsNotUsedToCoverOrClaim()
    {
        var copy = new Lab
        {
            Name = "evil-cover",
            DirectoryPath = Store + @"\evil-cover",
            Machines = [new LabMachine { Name = "m1" }],
        };
        var victim = new Lab
        {
            Name = "victim", DirectoryPath = Store + @"\victim",
            Machines = [new LabMachine { Name = "m1" }],
        };
        var inv = Inventory([copy, victim], new Dictionary<string, string> { ["evil-cover"] = "writable by Users" });

        var findings = CleanupPlanner.Plan(inv);

        Assert.DoesNotContain(findings, f => f.Kind == FindingKind.BackupLabDefinition);
    }
}

public class AclTrustTests
{
    private const long FullControl = 0x1F01FF;
    private const long ReadExecute = 0x1200A9;
    private const long Modify = 0x1301BF;

    [Fact]
    public void AdminsAndSystemOnly_IsTrusted() => Assert.Null(AclTrust.Evaluate(AclTrust.Administrators,
    [
        new(AclTrust.System, true, FullControl),
        new(AclTrust.Administrators, true, FullControl),
        new("S-1-5-32-545", true, ReadExecute),
    ]));

    [Theory]
    [InlineData("S-1-5-32-545", Modify)]          // Users can modify
    [InlineData("S-1-5-11", 0x2L)]                // Authenticated Users can create files
    [InlineData("S-1-1-0", 0x40000L)]             // Everyone can change permissions
    [InlineData("S-1-5-21-1-2-3-1001", 0x80000L)] // a user can take ownership
    [InlineData("S-1-5-32-545", 0x10000000L)]     // GenericAll
    public void WritableByAnotherPrincipal_IsNotTrusted(string sid, long rights)
    {
        var reason = AclTrust.Evaluate(AclTrust.Administrators,
            [new(AclTrust.Administrators, true, FullControl), new(sid, true, rights)]);

        Assert.NotNull(reason);
        Assert.Contains(sid, reason);
    }

    [Fact]
    public void ProgramDataDefault_UsersMayAddEntriesToAFolder_ButNotToChangeAFile()
    {
        var usersWrite = new AceInfo("S-1-5-32-545", true, 0x116); // Write: add file/folder, EA, attributes
        var admin = new AceInfo(AclTrust.Administrators, true, FullControl);

        Assert.Null(AclTrust.Evaluate(AclTrust.Administrators, [admin, usersWrite], isFolder: true));
        Assert.NotNull(AclTrust.Evaluate(AclTrust.Administrators, [admin, usersWrite], isFolder: false));
    }

    [Theory]
    [InlineData(0x40L)]     // delete children
    [InlineData(0x10000L)]  // delete
    [InlineData(0x40000L)]  // change permissions
    [InlineData(0x80000L)]  // take ownership
    public void OnAFolder_DeletingOrReownershipByOthersIsStillUntrusted(long rights) =>
        Assert.NotNull(AclTrust.Evaluate(AclTrust.Administrators,
            [new AceInfo(AclTrust.Administrators, true, FullControl), new AceInfo("S-1-5-32-545", true, rights)], isFolder: true));

    [Fact]
    public void OwnedByAnOrdinaryUser_IsNotTrusted() =>
        Assert.NotNull(AclTrust.Evaluate("S-1-5-21-1-2-3-1001", [new(AclTrust.Administrators, true, FullControl)]));

    [Fact]
    public void MissingOwner_IsNotTrusted() => Assert.NotNull(AclTrust.Evaluate(null, []));

    [Fact]
    public void DenyEntries_AndInheritOnlyEntries_DoNotCount() => Assert.Null(AclTrust.Evaluate(AclTrust.System,
    [
        new("S-1-5-32-545", false, Modify),
        new("S-3-0-0", true, FullControl, InheritOnly: true), // CREATOR OWNER style, children only
    ]));

    [Fact]
    public void TrustedInstallerOwner_IsTrusted() => Assert.Null(AclTrust.Evaluate(AclTrust.TrustedInstaller, []));
}

public class SafeDeleteTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "labman-safedelete-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly string _outside;

    public SafeDeleteTests()
    {
        _root = Path.Combine(_temp, "root");
        _outside = Path.Combine(_temp, "outside");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "precious.txt"), "keep");
    }

    public void Dispose()
    {
        // Remove junctions first so cleanup never follows them.
        foreach (var dir in Directory.EnumerateDirectories(_temp, "*", SearchOption.AllDirectories)
                     .Where(d => new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)).ToList())
            try { Directory.Delete(dir); } catch (IOException) { }
        try { Directory.Delete(_temp, true); } catch (IOException) { }
    }

    private static bool Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
        return p.ExitCode == 0 && Directory.Exists(link);
    }

    private string Precious => Path.Combine(_outside, "precious.txt");

    [Fact]
    public void DeletesAFile_AndReportsAlreadyGoneOnTheSecondTry()
    {
        var file = Path.Combine(_root, "a.vhdx");
        File.WriteAllText(file, "x");

        Assert.True(SafeDelete.DeleteFile(file, _root));
        Assert.False(File.Exists(file));
        Assert.False(SafeDelete.DeleteFile(file, _root));
    }

    [Fact]
    public void DeletesReadOnlyFiles()
    {
        var file = Path.Combine(_root, "ro.vhdx");
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly);

        Assert.True(SafeDelete.DeleteFile(file, _root));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void DeletesAWholeTree()
    {
        var dir = Path.Combine(_root, "lab");
        Directory.CreateDirectory(Path.Combine(dir, "sub", "deeper"));
        File.WriteAllText(Path.Combine(dir, "Lab.xml"), "x");
        File.WriteAllText(Path.Combine(dir, "sub", "deeper", "f.txt"), "x");

        Assert.True(SafeDelete.DeleteTree(dir, _root));
        Assert.False(Directory.Exists(dir));
        Assert.True(Directory.Exists(_root));
    }

    [Fact]
    public void RefusesThePathOfTheRootItself_AndAnythingOutsideIt()
    {
        Assert.Throws<IOException>(() => SafeDelete.DeleteTree(_root, _root));
        Assert.Throws<IOException>(() => SafeDelete.DeleteFile(Precious, _root));
        Assert.True(File.Exists(Precious));
    }

    [Fact]
    public void RefusesAFileReachedThroughAJunctionInAnAncestor()
    {
        if (!Junction(Path.Combine(_root, "j"), _outside)) return;

        Assert.Throws<IOException>(() => SafeDelete.DeleteFile(Path.Combine(_root, "j", "precious.txt"), _root));
        Assert.True(File.Exists(Precious));
    }

    /// <summary>
    /// Both places are in the root, and still nobody has confirmed that one. A folder of a lab can become such a link while
    /// the lab is deleted, and would then lead to the definition of another one.
    /// </summary>
    [Fact]
    public void RefusesAFileBehindAJunction_ThatLeadsToAnotherFolderInTheRoot()
    {
        var other = Path.Combine(_root, "lab1", "Lab.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, "<Lab />");
        if (!Junction(Path.Combine(_root, "link"), Path.Combine(_root, "lab1"))) return;

        Assert.Contains("is really", Assert.Throws<IOException>(() => SafeDelete.DeleteFile(Path.Combine(_root, "link", "Lab.xml"), _root)).Message);
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void RefusesAJunctionAsTheTarget_AndLeavesItsDestinationAlone()
    {
        var link = Path.Combine(_root, "linkdir");
        if (!Junction(link, _outside)) return;

        Assert.Throws<IOException>(() => SafeDelete.DeleteTree(link, _root));
        Assert.True(File.Exists(Precious));
    }

    [Fact]
    public void RefusesATreeContainingAJunction_NeverFollowingIt()
    {
        var dir = Path.Combine(_root, "lab");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Lab.xml"), "x");
        if (!Junction(Path.Combine(dir, "zzz-link"), _outside)) return;

        Assert.Throws<IOException>(() => SafeDelete.DeleteTree(dir, _root));
        Assert.True(File.Exists(Precious));
    }

    /// <summary>A folder in a lab folder can become a link while the definition is deleted.</summary>
    [Fact]
    public void ALabDefinition_IsDeletedInTheSameWay()
    {
        var lab = Path.Combine(_root, "lab1");
        Directory.CreateDirectory(lab);
        File.WriteAllText(Path.Combine(lab, "Lab.xml"), "<Lab />");
        if (!Junction(Path.Combine(lab, "Certificates"), _outside)) return;

        Assert.Throws<IOException>(() => LabDefinitionDeleter.Delete(lab, _root, MemoryAccessStore.Policy()));
        Assert.True(File.Exists(Precious));

        Directory.Delete(Path.Combine(lab, "Certificates"));
        LabDefinitionDeleter.Delete(lab, _root, MemoryAccessStore.Policy());
        Assert.False(Directory.Exists(lab));
    }

    [Fact]
    public void RefusesWhenTheRootItselfIsReachedOnlyThroughALinkToElsewhere()
    {
        // Root passed as a path; the target resolves outside the canonical root.
        var other = Path.Combine(_temp, "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "x.vhdx"), "x");

        Assert.Throws<IOException>(() => SafeDelete.DeleteFile(Path.Combine(other, "x.vhdx"), _root));
        Assert.True(File.Exists(Path.Combine(other, "x.vhdx")));
    }

    /// <summary>Whoever puts a link in the place of the lab store must not decide what is deleted.</summary>
    [Theory]
    [InlineData("store", "store")]
    [InlineData("store", @"store\Labs")]
    public void RefusesARootThatIsALink_OrIsBehindOne(string link, string root)
    {
        Directory.CreateDirectory(Path.Combine(_outside, "Labs", "lab1"));
        Directory.CreateDirectory(Path.Combine(_outside, "lab1"));
        if (!Junction(Path.Combine(_temp, link), _outside)) return;

        var store = Path.Combine(_temp, root);
        Assert.Contains("is a link", Assert.Throws<IOException>(() => SafeDelete.DeleteTree(Path.Combine(store, "lab1"), store)).Message);

        Assert.True(Directory.Exists(Path.Combine(_outside, "Labs", "lab1")));
        Assert.True(Directory.Exists(Path.Combine(_outside, "lab1")));
    }

    [Fact]
    public void DotDotTraversal_ResolvingOutsideTheRoot_IsRefused()
    {
        Assert.Throws<IOException>(() =>
            SafeDelete.DeleteFile(Path.Combine(_root, "..", "outside", "precious.txt"), _root));
        Assert.True(File.Exists(Precious));
    }
}
