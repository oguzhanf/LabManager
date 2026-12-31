using System.Security.AccessControl;
using LabManager.Core.Cleanup;
using LabManager.Core.Folders;

namespace LabManager.HyperV.Tests;

/// <summary>
/// Who may do what in the folders of labs. Rights are text here, so nothing of this computer is read. WorkerFolderTests
/// compares the rules with those of the jobs.
/// </summary>
public class FolderRulesTests
{
    private const string Users = "S-1-5-32-545", Person = "S-1-5-21-1-2-3-1001", Machine = "S-1-5-83-1-151595173-1205986706-4119140776-3488306278";
    private const string Full = "(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";

    private static RawSecurityDescriptor Rights(string sddl) => new(sddl);

    /// <summary>"AR" only asks Windows to keep "AI", which says that the list has entries from the folder.</summary>
    private static string Text(RawSecurityDescriptor? rights) =>
        rights?.GetSddlForm(AccessControlSections.Owner | AccessControlSections.Access).Replace("D:ARAI", "D:AI") ?? "no change";

    [Theory]
    [InlineData(LabFolderKind.Definitions)]
    [InlineData(LabFolderKind.Sources)]
    [InlineData(LabFolderKind.Machines)]
    public void ANewFolder_IsOpenForNobodyElse(LabFolderKind kind)
    {
        var rules = new FolderRules(kind);
        var rights = Rights(rules.NewFolder);

        Assert.Empty(rules.OthersWhoCanChange(rights, isDirectory: true));
        Assert.Empty(rules.OthersWhoCanLook(rights));
        Assert.True(rights.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected)); // the drive passes nothing on
    }

    /// <summary>By default, everybody may add a folder in C:\ProgramData. That changes no lab, but others can read the passwords.</summary>
    [Fact]
    public void AStoreWithTheRightsOfWindows_CanBeReadByEverybody_AndChangedByNobody()
    {
        var rules = new FolderRules(LabFolderKind.Definitions);
        var rights = Rights($"O:BAG:BAD:{Full}(A;CI;DCLCRPCR;;;BU)(A;OICI;0x1200a9;;;BU)");

        Assert.Empty(rules.OthersWhoCanChange(rights, isDirectory: true));
        Assert.Equal([Users], rules.OthersWhoCanLook(rights));
        Assert.Equal([Users], new FolderRules(LabFolderKind.Sources).OthersWhoCanChange(rights, isDirectory: true)); // but a tool can be added there
    }

    /// <summary>A disk keeps the entry of its machine. Without it, the machine does not start.</summary>
    [Fact]
    public void AProtectedDisk_BelongsToAdministrators_AndToItsMachine()
    {
        var rules = new FolderRules(LabFolderKind.Machines);
        var folder = Rights(rules.NewFolder);
        var disk = Rights($"O:{Person}G:BUD:AI(A;;FA;;;{Person})(A;;FA;;;{Machine})(A;ID;0x1301bf;;;AU)");

        var clean = rules.Clean(disk, folder, isDirectory: false);

        Assert.Equal($"O:BAD:AI(A;;FA;;;{Machine})(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;0x1200a9;;;S-1-5-83-0)", Text(clean));
        Assert.Null(rules.Clean(clean!, folder, isDirectory: false)); // a second run changes nothing
        Assert.Null(rules.FindOtherOn(clean!));
    }

    /// <summary>Hyper-V gives a machine the right to read an ISO that it uses. Without it, the machine could not start.</summary>
    [Fact]
    public void AnIso_StaysReadable_ForTheMachineThatUsesIt()
    {
        var rules = new FolderRules(LabFolderKind.Sources);
        var iso = Rights($"O:BAG:BAD:AI(A;;FR;;;{Machine})(A;;0x1301bf;;;{Person})(A;ID;0x1301bf;;;AU)");

        Assert.Equal(Person, rules.FindOtherOn(iso));
        Assert.Equal($"O:BAD:AI(A;;FR;;;{Machine})(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;0x1200a9;;;BU)", Text(rules.Clean(iso, Rights(rules.NewFolder), isDirectory: false)));
    }

    [Fact]
    public void TheAccountOfAMachine_ComesFromItsId() => // the example that Microsoft publishes
        Assert.Equal(Machine, FolderRules.AccountOf(Guid.Parse("090928A5-E592-47E1-A819-85F56654EBCF")));

    [Fact]
    public void AMachineWithoutAnEntry_GetsOneOnItsDisk_AndOnlyReadsTheDiskItIsBasedOn()
    {
        var id = Guid.Parse("090928A5-E592-47E1-A819-85F56654EBCF");
        var disk = Rights("O:BAG:BAD:AI(A;ID;FA;;;BA)(A;ID;0x1301bf;;;AU)");

        var own = FolderRules.Grant(disk, id, isOwn: true);
        Assert.Equal($"O:BAD:AI(A;;FA;;;{Machine})(A;ID;FA;;;BA)(A;ID;0x1301bf;;;AU)", Text(own));
        Assert.Null(FolderRules.Grant(own!, id, isOwn: true));
        Assert.Contains($"(A;;0x1200a9;;;{Machine})", Text(FolderRules.Grant(disk, id, isOwn: false)));
    }

    /// <summary>The plan takes away the right that the machine has used so far, so this must not count.</summary>
    [Theory]
    [InlineData($"D:AI(A;ID;FA;;;{Machine})(A;ID;FA;;;SY)(A;ID;FA;;;BA)")] // it came from the folder that the disk was in before
    [InlineData("D:NO_ACCESS_CONTROL")] // everybody may do everything
    [InlineData("D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1301bf;;;BU)")] // takes nothing from its folder
    public void ADisk_CanBeOpenedByItsMachineAfterwards_NoMatterWhyItCouldBefore(string before)
    {
        var rules = new FolderRules(LabFolderKind.Machines);
        var folder = Rights($"O:BAG:BAD:P{Full}");
        (Guid, bool)[] machine = [(Guid.Parse("090928A5-E592-47E1-A819-85F56654EBCF"), true)];

        var clean = rules.Clean(Rights("O:BAG:BA" + before), folder, isDirectory: false, machine);

        Assert.Contains($"(A;;FA;;;{Machine})", Text(clean));
        Assert.EndsWith("(A;ID;FA;;;SY)(A;ID;FA;;;BA)", Text(clean));
        Assert.Null(rules.Clean(clean!, folder, isDirectory: false, machine));
    }

    /// <summary>Machines that are created later are based on it as well, so it needs more than an entry for those of today.</summary>
    [Fact]
    public void ABaseImageThatTookNothingFromItsFolder_CanBeReadByEveryMachineAfterwards()
    {
        var rules = new FolderRules(LabFolderKind.Machines);
        var image = Rights("O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;BU)");

        Assert.EndsWith("(A;ID;0x1200a9;;;S-1-5-83-0)", Text(rules.Clean(image, Rights(rules.NewFolder), isDirectory: false)));
    }

    /// <summary>Whoever owned the item can have left such an entry, and administrators could not open it any more.</summary>
    [Fact]
    public void AnEntryThatRefusesAdministrators_Goes() =>
        Assert.Equal("O:BAD:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)", Text(new FolderRules(LabFolderKind.Definitions)
            .Clean(Rights($"O:{Person}G:BUD:AI(D;;FA;;;WD)(A;;FA;;;{Person})"), Rights($"O:BAG:BAD:P{Full}"), isDirectory: false)));

    /// <summary>
    /// A machine that runs writes the files of a checkpoint itself, next to its disk, and opens them again. Hyper-V only gives
    /// it these rights when it creates the machine in a folder where nobody else may add something.
    /// </summary>
    [Fact]
    public void AMachine_CanAddFilesNextToItsDisk_InAFolderThatEverybodyCouldChange()
    {
        var rules = new FolderRules(LabFolderKind.Machines);
        var before = Rights("O:BAG:BAD:AI(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)(A;OICIID;0x1301bf;;;AU)");

        var folder = rules.Protect(before);
        var below = rules.Clean(before, folder, isDirectory: true)!;

        Assert.Contains("(A;CI;0x12008f;;;S-1-5-83-0)(A;OICIIO;GA;;;CO)", Text(folder)); // a disk can also be directly in the folder
        Assert.Equal("O:BAD:AI(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)(A;CIID;0x12008f;;;S-1-5-83-0)(A;OICIIOID;GA;;;CO)", Text(below));

        // What it has added until now.
        var file = Rights($"O:{Machine}G:BAD:AI(A;ID;0x1301bf;;;AU)");
        Assert.Equal($"O:{Machine}D:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;FA;;;{Machine})", Text(rules.Clean(file, below, isDirectory: false)));
    }

    /// <summary>Hyper-V sets these when it creates a machine, and checkpoints fail without them.</summary>
    [Fact]
    public void WhatHyperVHasSetOnAFolder_StaysWhenItIsProtected()
    {
        const string group = "(A;OICI;FW;;;S-1-5-83-0)", sandbox = "(A;OICI;0x1200a9;;;S-1-15-3-1024-1-2-3-4)";
        var before = Rights($"O:{Person}G:BUD:AI{group}{sandbox}(A;OICIID;0x1301bf;;;AU)");

        var after = Text(new FolderRules(LabFolderKind.Machines).Protect(before));

        Assert.StartsWith("O:BAD:P", after);
        Assert.Contains("S-1-5-83-0", after);
        Assert.Contains("S-1-15-3-1024-1-2-3-4", after);
        Assert.DoesNotContain(";;;AU)", after);
        Assert.DoesNotContain("S-1-15-3", Text(new FolderRules(LabFolderKind.Sources).Protect(before)));
    }

    /// <summary>An item can refuse what its folder gives. It must not stay closed for administrators then.</summary>
    [Fact]
    public void AnItemThatTakesNothingFromItsFolder_OnlyStaysSo_WhenAdministratorsHaveEveryRight()
    {
        var rules = new FolderRules(LabFolderKind.Definitions);
        var folder = Rights(rules.NewFolder);

        Assert.Null(rules.Clean(Rights("O:BAG:BAD:PAI(A;;FA;;;SY)(A;;FA;;;BA)"), folder, isDirectory: false));
        Assert.Equal("O:BAD:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)", Text(rules.Clean(Rights($"O:BAG:BAD:PAI(A;;FA;;;{Person})"), folder, isDirectory: false)));
    }

    [Theory]
    [InlineData("(A;OICI;0x1301bf;;;AU)", false, "S-1-5-11")] // Modify, as on the root of a data drive, lets others rename it
    [InlineData("(A;OICI;0x1301bf;;;AU)", true, "")] // a drive cannot be renamed
    [InlineData("(A;;DT;;;BU)", true, Users)] // may delete what is on the drive
    [InlineData("(A;OICIIO;SDGXGWGR;;;AU)(A;;LC;;;AU)", true, "")] // what C:\ has
    public void AFolderAboveCanBeReplaced_ByWhoeverMayRenameIt(string entry, bool isDrive, string who) =>
        Assert.Equal(who, string.Join(' ', new FolderRules(LabFolderKind.Sources).OthersWhoCanReplace(Rights($"O:BAG:BAD:P{Full}{entry}"), isDrive)));

    [Fact]
    public void TheOwner_CanAlwaysChangeAnItem() =>
        Assert.Equal([Person], new FolderRules(LabFolderKind.Sources).OthersWhoCanChange(Rights($"O:{Person}G:BAD:P{Full}"), isDirectory: true));

    [Fact]
    public void Administrators_AreTheDefault() => Assert.StartsWith($"O:{AclTrust.Administrators}", new FolderRules(LabFolderKind.Sources).NewFolder);
}
