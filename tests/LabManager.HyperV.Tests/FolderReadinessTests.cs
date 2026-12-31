using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;
using LabManager.Core.Folders;
using LabManager.HyperV.Folders;

namespace LabManager.HyperV.Tests;

/// <summary>What Capabilities says about the folders of the labs. Nothing here looks at a real folder.</summary>
public class FolderReadinessTests
{
    private const string Users = "S-1-5-32-545", Person = "S-1-5-21-1-2-3-1001", Me = "S-1-5-21-1-2-3-500";
    private const string Store = @"C:\ProgramData\AutomatedLab", Folder = @"D:\AutomatedLab-VMs";

    private sealed class NoHyperV : IHyperVProcessRunner
    {
        public Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken cancellationToken) => throw new InvalidOperationException("A check only reads files.");
    }

    private static readonly FolderPlans Plans = new(new NoHyperV(), @"C:\State");

    private static FolderReport Report(LabFolderKind kind, params string[] changedBy) => new(kind == LabFolderKind.Definitions ? Store : Folder, kind)
    {
        Exists = true, Owner = AclTrust.Administrators, ChangedBy = changedBy,
    };

    private static (ReadinessState State, string Fixes) Of(CapabilityReport report) => (report.State, string.Join(' ', report.Fixes.Select(f => f.Id)));

    // ---- Lab definitions ----

    private static CapabilityReport Definitions(FolderReport store, params string[] damaged) => FolderReadiness.Definitions(store, ["lab1", "lab2"], damaged, Plans, Me);

    [Fact]
    public void TheLabStore_IsJudgedLikeTheJobsDo()
    {
        const string protect = "folders.protect.definitions";
        var store = Report(LabFolderKind.Definitions);

        Assert.Equal((ReadinessState.Ready, ""), Of(Definitions(store)));
        Assert.Equal((ReadinessState.NeedsSetup, protect), Of(Definitions(store with { ChangedBy = [Person] })));
        Assert.Equal((ReadinessState.NeedsSetup, protect), Of(Definitions(store with { ChangedBy = [Me] })));
        Assert.Contains("because programs that you run without administrator rights can change", Definitions(store with { ChangedBy = [Me] }).Summary);
        Assert.Equal((ReadinessState.Limited, protect), Of(Definitions(store with { SeenBy = [Users] })));
        Assert.Contains("Every user of this computer can read the passwords", Definitions(store with { SeenBy = [Users] }).Summary);

        var link = Definitions(store with { Obstacle = "It is a link." });
        Assert.Equal((ReadinessState.NeedsSetup, ""), Of(link));
        Assert.Equal("It is a link.", link.ManualAction);
    }

    [Fact]
    public void ALabOfSomebodyElse_IsNamed_AndEachCanBeTakenOver()
    {
        var store = Report(LabFolderKind.Definitions) with
        {
            Foreign = [new(@"Labs\lab2", Person), new(@"Labs\lab2\Lab.xml", Person), new(@"Labs\lab3\Machines.xml", Users)],
        };

        var report = Definitions(store);

        Assert.Equal((ReadinessState.Limited, "folders.takeover folders.takeover"), Of(report));
        Assert.Equal(["Take over 'lab2'", "Take over 'lab3'"], report.Fixes.Select(f => f.Title));
        Assert.Contains("lab2, lab3", report.Summary);

        // The store comes first: a lab that is taken over could be changed again.
        Assert.StartsWith("folders.protect.definitions folders.takeover", Of(Definitions(store with { ChangedBy = [Person] })).Fixes);
    }

    /// <summary>Explorer gives the user rights on every lab when he looks into the store, and then no job uses them. One plan is enough.</summary>
    [Fact]
    public void LabsThatOnlyTheUserHimselfCanChange_AreNamed_AndProtectedWithTheStore()
    {
        var report = Definitions(Report(LabFolderKind.Definitions) with
        {
            Foreign = [new(@"Labs\lab1", Me), new(@"Labs\lab2", Me), new(@"Labs\lab2\Lab.xml", Person), new(@"Labs\lab3", Me), new(@"Labs\lab3\closed", "")],
        });

        Assert.StartsWith("3 labs are not used", report.Summary);
        Assert.Contains(report.Evidence, e => e is { Label: "Can change the others", Value: "Only administrators" });
        Assert.Equal((ReadinessState.Limited, "folders.protect.definitions folders.takeover folders.takeover"), Of(report));
        Assert.Equal(["Take over 'lab2'", "Take over 'lab3'"], report.Fixes.Skip(1).Select(f => f.Title)); // something there is of another person, or nobody knows whose
    }

    [Fact]
    public void ADamagedDefinition_IsNamed_WhenNothingElseIsWrong()
    {
        Assert.Equal((ReadinessState.Limited, ""), Of(Definitions(Report(LabFolderKind.Definitions), "lab2")));
        Assert.Contains(Definitions(Report(LabFolderKind.Definitions), "lab2").Evidence, e => e is { Label: "Cannot be read", Value: "lab2" });
    }

    // ---- Lab sources ----

    [Fact]
    public void LabSources_SayWhoCanChangeWhatRunsAsAdministrator()
    {
        const string protect = "folders.protect.sources";
        CapabilityReport Sources(FolderReport folder) => FolderReadiness.Sources(folder, isos: 2, roles: 1, Plans, Me);
        var folder = Report(LabFolderKind.Sources);

        Assert.Equal((ReadinessState.Ready, ""), Of(Sources(folder)));
        Assert.Equal((ReadinessState.NeedsSetup, protect), Of(Sources(folder with { ChangedBy = [Users] })));
        Assert.Equal((ReadinessState.NeedsSetup, protect), Of(Sources(folder with { Foreign = [new(@"Tools\WinSAT.exe", Person)] })));
        Assert.Equal((ReadinessState.NeedsSetup, protect), Of(Sources(folder with { ChangedBy = [Me] })));

        // Nothing changes what is behind a link, so there is no button.
        var link = Sources(folder with { Foreign = [new("ISOs", "", IsLink: true)], ChangedBy = [Users] });
        Assert.Equal((ReadinessState.NeedsSetup, ""), Of(link));
        Assert.Contains("Remove 'ISOs'", link.ManualAction);
    }

    // ---- Machines ----

    private static CapabilityReport Machines(params MachineFolder[] folders) => FolderReadiness.Machines(folders, Plans, Me);

    [Fact]
    public void TheMachineFolder_StopsNewLabs_WhenOthersCanChangeTheBaseImages()
    {
        const string protect = "folders.protect.machines";
        var folder = Report(LabFolderKind.Machines);

        Assert.Equal((ReadinessState.Ready, ""), Of(Machines(new MachineFolder(folder, []))));
        Assert.Equal((ReadinessState.Ready, ""), Of(Machines(new MachineFolder(new FolderReport(Folder, LabFolderKind.Machines), [])))); // created with the first lab
        Assert.Equal((ReadinessState.NeedsSetup, protect), Of(Machines(new MachineFolder(folder with { ChangedBy = [Users] }, []))));
        Assert.Equal((ReadinessState.NeedsSetup, protect), Of(Machines(new MachineFolder(folder with { Foreign = [new("BASE_Server.vhdx", Person)] }, []))));
        Assert.Equal((ReadinessState.NeedsSetup, protect), Of(Machines(new MachineFolder(folder with { ChangedBy = [Me] }, []))));

        // Other machines are not touched when one is created.
        Assert.Equal((ReadinessState.Limited, protect), Of(Machines(new MachineFolder(folder with { Foreign = [new(@"lab1-DC1\lab1-DC1.vhdx", Person)] }, ["lab1"]))));
    }

    /// <summary>The first lab would create the folder. It has to be said before that when nobody could protect it.</summary>
    [Fact]
    public void AMachineFolderThatIsNotThereYet_StopsNewLabs_WhenItCannotBeProtected()
    {
        var report = Machines(new MachineFolder(new FolderReport(Folder, LabFolderKind.Machines) { Obstacle = "Somebody can rename 'D:\\Shared'." }, []));

        Assert.Equal((ReadinessState.NeedsSetup, ""), Of(report));
        Assert.StartsWith("Somebody can rename 'D:\\Shared'. You can choose another folder", report.ManualAction);
        Assert.DoesNotContain(report.Evidence, e => e.Value == "Only administrators");
    }

    /// <summary>Labs from before can be in folders of their own. They do not stop a new lab.</summary>
    [Fact]
    public void TheFolderOfAnExistingLab_LimitsOnlyThatLab()
    {
        var old = new FolderReport(@"E:\Old", LabFolderKind.Machines) { Exists = true, Owner = AclTrust.Administrators, ChangedBy = [Users] };

        var report = Machines(new MachineFolder(Report(LabFolderKind.Machines), []), new MachineFolder(old, ["lab1", "lab2"]));

        Assert.Equal((ReadinessState.Limited, "folders.protect.machines"), Of(report));
        Assert.StartsWith("Machines of lab1, lab2 cannot be added or removed, because every user of this computer", report.Summary);
        Assert.Contains(report.Evidence, e => e is { Label: "Machines of lab1, lab2", Value: @"E:\Old" });
    }

    [Fact]
    public void AWholeDrive_IsNotOffered()
    {
        var drive = new FolderReport(@"D:\", LabFolderKind.Machines) { Exists = true, Owner = AclTrust.Administrators, ChangedBy = [Users] };

        var report = Machines(new MachineFolder(drive, []));

        Assert.Equal((ReadinessState.NeedsSetup, ""), Of(report));
        Assert.StartsWith("This is a whole drive.", report.ManualAction);
    }
}
