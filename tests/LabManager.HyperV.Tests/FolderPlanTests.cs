using System.Diagnostics;
using System.Security.AccessControl;
using System.Text.Json;
using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;
using LabManager.Core.Folders;
using LabManager.Core.Plans;
using LabManager.HyperV.Folders;

namespace LabManager.HyperV.Tests;


/// <summary>Plans that protect a folder of the labs, applied to folders below the temporary folder. See <see cref="RightsFolder"/>.</summary>
public sealed class FolderPlanTests : IDisposable
{
    private const string NoDisks = """@@LM@@{"ok":true,"data":{"disks":[]}}""";

    private readonly RightsFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private sealed class HyperV(string answer) : IHyperVProcessRunner
    {
        public Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken cancellationToken) =>
            Task.FromResult(new HyperVProcessOutput(0, answer, "", false));
    }

    private FolderPlans Plans(string hyperV = NoDisks) =>
        new(new HyperV(hyperV), _folder["state"], (path, kind, cancellationToken) => new FolderTree(kind, RightsFolder.Me).Inspect(path, cancellationToken));

    private static Task<PlanResult> RunAsync(ChangePlan plan, string hyperV = NoDisks) =>
        new PlanRunner(new FixedAccess(AccessLevel.Manage)).RunAsync(plan, new PlanApproval(plan.Id), new FolderPlanExecutor(new HyperV(hyperV), RightsFolder.Me));

    private static string After(ChangePlan plan, string name) => plan.Steps[0].Changes.Single(c => c.Name == name).After!;

    private static string Before(ChangePlan plan, string name) => plan.Steps[0].Changes.Single(c => c.Name == name).Before!;

    [Fact]
    public async Task TheReview_NamesTheFolderItsOwnerAndTheLabs_AndTheFolderIsProtectedAfterwards()
    {
        var disk = _folder.Write(@"Machines\lab1-DC1\lab1-DC1.vhdx");
        _folder.Write(@"Machines\BASE_Server.vhdx");
        _folder.Allow("Machines", FileSystemRights.Modify);
        var hyperV = "@@LM@@" + JsonSerializer.Serialize(new { ok = true, data = new { disks = new[] { new { id = "090928A5-E592-47E1-A819-85F56654EBCF", name = "lab1-DC1", path = disk, isOwn = true } } } });

        var plan = await Plans(hyperV).ProtectAsync(_folder["Machines"], LabFolderKind.Machines, ["lab1"]);

        Assert.Null(PlanGuard.FindDefect(plan));
        Assert.Empty(plan.Blockers);
        Assert.Equal(_folder["Machines"], plan.Steps[0].Resource.Name);
        Assert.Equal(Accounts.NameOf(_folder.Inspect("Machines", LabFolderKind.Machines).Owner), Before(plan, "Belongs to"));
        Assert.Equal("Also every user of this computer", Before(plan, "Can change it"));
        Assert.Equal(("lab1", "lab1-DC1"), (Before(plan, "Labs in it"), Before(plan, "Machines with disks in it")));

        Assert.Equal(PlanOutcome.Succeeded, (await RunAsync(plan, hyperV)).Outcome);
        Assert.True(_folder.Inspect("Machines", LabFolderKind.Machines).IsProtected);
        Assert.Contains(FolderRules.AccountOf(Guid.Parse("090928A5-E592-47E1-A819-85F56654EBCF")), _folder.Rights(@"Machines\lab1-DC1\lab1-DC1.vhdx"));

        // A job that starts again, for example after a crash, finds nothing to do.
        Assert.Equal(StepStatus.AlreadyApplied, Assert.Single((await RunAsync(plan, hyperV)).Steps).Status);
    }

    /// <summary>The way back has to work when nothing else does, so it is a tool of Windows.</summary>
    [ElevatedFact]
    public async Task TheRightsOfBefore_AreSetAgain_ByTheCommandInTheReview()
    {
        _folder.Write(@"LabSources\Tools\WinSAT.exe");
        _folder.Allow("LabSources", FileSystemRights.Modify);
        var before = Entries();

        var plan = await Plans().ProtectAsync(_folder["LabSources"], LabFolderKind.Sources, []);
        Assert.Equal(PlanOutcome.Succeeded, (await RunAsync(plan)).Outcome);
        Assert.NotEqual(before, Entries());

        var command = plan.Steps[0].ReversalNote![plan.Steps[0].ReversalNote!.IndexOf("icacls ", StringComparison.Ordinal)..];
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c {command}") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(before, Entries());

        // Without the flags in front of them.
        string Entries() => string.Join(' ', new[] { "LabSources", @"LabSources\Tools\WinSAT.exe" }.Select(p => _folder.Rights(p)).Select(r => r[r.IndexOf('(')..]));
    }

    /// <summary>The user agreed to take something from the people in the review, not from anybody else.</summary>
    [Fact]
    public async Task SomebodyWhoGetsARightAfterTheReview_StopsThePlan()
    {
        _folder.Write(@"LabSources\Tools\WinSAT.exe");
        var plan = await Plans().ProtectAsync(_folder["LabSources"], LabFolderKind.Sources, []);
        _folder.Allow(@"LabSources\Tools\WinSAT.exe", FileSystemRights.Write);
        var before = _folder.Rights(@"LabSources\Tools\WinSAT.exe");

        var result = await RunAsync(plan);

        Assert.True(result.NeedsNewPlan);
        Assert.Contains(@"every user of this computer can change something in", result.Error);
        Assert.Contains(@"such as 'Tools\WinSAT.exe'", result.Error);
        Assert.Equal(before, _folder.Rights(@"LabSources\Tools\WinSAT.exe"));
    }

    [Fact]
    public async Task WhatCannotBeProtected_IsSaidInTheReview()
    {
        _folder.Write(@"LabSources\ISOs\server.iso");
        _folder.Write(@"elsewhere\x.txt");
        _folder.Link(@"LabSources\Tools", "elsewhere");

        async Task<string> BlockerAsync(string path, LabFolderKind kind, string hyperV = NoDisks) => Assert.Single((await Plans(hyperV).ProtectAsync(path, kind, [])).Blockers);

        Assert.Contains("'Tools' in it is a link", await BlockerAsync(_folder["LabSources"], LabFolderKind.Sources));
        Assert.Contains("is a link to", await BlockerAsync(_folder[@"LabSources\Tools"], LabFolderKind.Sources));
        Assert.Contains("does not exist", await BlockerAsync(_folder["nothing"], LabFolderKind.Machines));

        // Machines could lose their disks when nobody knows which they are.
        Assert.Contains("Hyper-V did not say", await BlockerAsync(_folder["elsewhere"], LabFolderKind.Machines, """@@LM@@{"ok":false,"error":"Access denied"}"""));

        var windows = await Plans().ProtectAsync(Environment.GetFolderPath(Environment.SpecialFolder.System), LabFolderKind.Machines, []);
        Assert.Contains(windows.Blockers, b => b.Contains("belongs to Windows", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALabOfSomebodyElse_IsLeftOut_AndHasAPlanOfItsOwnThatWarns()
    {
        _folder.Write(@"AutomatedLab\Labs\lab1\Lab.xml");
        _folder.Write(@"AutomatedLab\Labs\lab2\Lab.xml");
        _folder.Allow("AutomatedLab", FileSystemRights.ReadAndExecute);
        _folder.Allow(@"AutomatedLab\Labs\lab2\Lab.xml", FileSystemRights.Write);

        var store = await Plans().ProtectAsync(_folder["AutomatedLab"], LabFolderKind.Definitions, ["lab1", "lab2"]);

        Assert.Contains(store.Warnings, w => w.StartsWith("The lab 'lab2' stays as it is", StringComparison.Ordinal));
        Assert.Equal(PlanOutcome.Succeeded, (await RunAsync(store)).Outcome);
        Assert.Equal("lab2", Assert.Single(FolderReadiness.LabsOfOthers(_folder.Inspect("AutomatedLab", LabFolderKind.Definitions))).Name);

        var lab = Plans().TakeOver(_folder[@"AutomatedLab\Labs\lab2"]);

        Assert.Equal("Take over the lab 'lab2'", lab.Title);
        Assert.StartsWith("Every user of this computer decided what is in this lab.", lab.Warnings[0]);
        Assert.Equal(PlanOutcome.Succeeded, (await RunAsync(lab)).Outcome);
        Assert.True(_folder.Inspect("AutomatedLab", LabFolderKind.Definitions).IsProtected);
    }

    /// <summary>The user agreed to what was in the lab during the review. Its owner can change it until it is taken over.</summary>
    [Fact]
    public async Task ALabThatWasChangedAfterTheReview_IsNotTakenOver()
    {
        var definition = _folder.Write(@"AutomatedLab\Labs\lab2\Lab.xml", "reviewed");
        _folder.Allow(@"AutomatedLab\Labs\lab2", FileSystemRights.Modify);
        var plan = Plans().TakeOver(_folder[@"AutomatedLab\Labs\lab2"]);

        File.WriteAllText(definition, "changed");
        var result = await RunAsync(plan);

        Assert.True(result.NeedsNewPlan);
        Assert.Contains("something in", result.Error);
        Assert.Equal("changed", File.ReadAllText(definition));
        Assert.Equal("lab2", Assert.Single(FolderReadiness.LabsOfOthers(_folder.Inspect("AutomatedLab", LabFolderKind.Definitions))).Name);
        Assert.Equal(["Labs"], Directory.GetFileSystemEntries(_folder["AutomatedLab"]).Select(Path.GetFileName));

        Assert.Equal(PlanOutcome.Succeeded, (await RunAsync(Plans().TakeOver(_folder[@"AutomatedLab\Labs\lab2"]))).Outcome);
        Assert.Equal("changed", File.ReadAllText(definition));
    }

    [Theory]
    [InlineData("AutomatedLab")]
    [InlineData(@"AutomatedLab\Labs")]
    public void ALab_CanOnlyBeTakenOver_WhenTheFoldersAroundItAreProtected(string open)
    {
        _folder.Write(@"AutomatedLab\Labs\lab2\Lab.xml");
        Assert.Empty(Plans().TakeOver(_folder[@"AutomatedLab\Labs\lab2"]).Blockers);

        _folder.Allow(open, FileSystemRights.Modify);

        Assert.Equal("Every user of this computer can change the folder that this lab is in, and so put another one in its place. Protect the lab definitions first.",
            Assert.Single(Plans().TakeOver(_folder[@"AutomatedLab\Labs\lab2"]).Blockers));
    }

    [Fact]
    public async Task AFileThatIsInAnotherPlaceAsWell_StopsThePlan()
    {
        _folder.Write(@"elsewhere\x.txt");
        _folder.HardLink(@"LabSources\Tools\x.txt", @"elsewhere\x.txt");

        Assert.StartsWith($@"'Tools\x.txt' in it is the same file as '{_folder[@"elsewhere\x.txt"]}' (a hard link)",
            Assert.Single((await Plans().ProtectAsync(_folder["LabSources"], LabFolderKind.Sources, [])).Blockers));
    }

    /// <summary>The review and the job have to agree on whose labs are left out. The group of all users stands in for the user himself.</summary>
    [Fact]
    public async Task ALabThatOnlyTheUserHimselfCanChange_IsPartOfThePlanForTheStore()
    {
        _folder.Write(@"AutomatedLab\Labs\lab1\Lab.xml");
        _folder.Allow(@"AutomatedLab\Labs\lab1", FileSystemRights.FullControl);
        var plans = new FolderPlans(new HyperV(NoDisks), _folder["state"],
            (path, kind, cancellationToken) => new FolderTree(kind, RightsFolder.Me, own: RightsFolder.Users).Inspect(path, cancellationToken), own: RightsFolder.Users);

        var plan = await plans.ProtectAsync(_folder["AutomatedLab"], LabFolderKind.Definitions, ["lab1"]);

        Assert.StartsWith("Programs that you run without administrator rights could change lab1 until now", plan.Warnings[1]);
        Assert.Equal(2, plan.Warnings.Count);
        var result = await new PlanRunner(new FixedAccess(AccessLevel.Manage))
            .RunAsync(plan, new PlanApproval(plan.Id), new FolderPlanExecutor(new HyperV(NoDisks), RightsFolder.Me, own: RightsFolder.Users));
        Assert.Equal(PlanOutcome.Succeeded, result.Outcome);
        Assert.True(_folder.Inspect("AutomatedLab", LabFolderKind.Definitions).IsProtected);
    }

    /// <summary>Jobs refuse these labs until then, and use them afterwards, whoever has written them.</summary>
    [Theory]
    [InlineData(LabFolderKind.Definitions, "delete the labs that you do not know")]
    [InlineData(LabFolderKind.Sources, "look at Tools, CustomRoles")]
    [InlineData(LabFolderKind.Machines, "delete the files that start with BASE_")]
    public async Task WhatOthersCouldChangeUntilNow_HasToBeLookedAt(LabFolderKind kind, string text)
    {
        _folder.Write(@"folder\Labs\lab1\x.txt");
        _folder.Allow("folder", FileSystemRights.Modify);

        var warnings = (await Plans().ProtectAsync(_folder["folder"], kind, ["lab1"])).Warnings;

        Assert.Contains($"When you do not trust every user of this computer, {text}", warnings[0]);

        // What is open stays open. Labs are replaced by copies, which nobody has open.
        Assert.Equal(kind != LabFolderKind.Definitions, warnings[1].Contains("Close the program or restart this computer", StringComparison.Ordinal));
    }

    /// <summary>Somebody who has a folder of labs from before needs to know what else changes for him.</summary>
    [Theory]
    [InlineData(LabFolderKind.Definitions, "PowerShell without administrator rights can no longer read these labs")]
    [InlineData(LabFolderKind.Sources, "To copy an ISO into the folder")]
    [InlineData(LabFolderKind.Machines, "General access denied error")]
    public async Task EachFolder_SaysWhatChangesForTheUser(LabFolderKind kind, string text)
    {
        _folder.Write(@"folder\x.txt");
        Assert.Contains(text, Assert.Single((await Plans().ProtectAsync(_folder["folder"], kind, [])).Warnings));
    }

    [Fact]
    public void TheOwnerInTheReview_IsNamed() => Assert.Contains(@"\", Accounts.NameOf(AclTrust.Administrators));
}
