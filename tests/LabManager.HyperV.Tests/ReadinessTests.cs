using System.Security.AccessControl;
using System.Text;
using System.Text.Json;
using LabManager.Automation.Tests;
using LabManager.Core.Capabilities;
using LabManager.Core.Folders;
using LabManager.Core.Models;
using LabManager.Core.Plans;
using LabManager.Core.PowerShell;
using LabManager.HyperV.Folders;
using LabManager.HyperV.Guest;
using LabManager.HyperV.Readiness;

namespace LabManager.HyperV.Tests;

public class ReadinessTests
{
    private static readonly HostSetup Setup = new(new SetupRunner());

    private static readonly ComputerFacts Healthy = new()
    {
        Windows = "Windows 11 Enterprise", EditionHasHyperV = true, VirtualizationIsOn = true,
        HyperVService = ServiceState.Running, HasHyperVModule = true, AutomatedLabVersion = "5.61.0",
    };

    private static readonly ComputerFacts NoHyperV = Healthy with { HyperVService = ServiceState.Missing };

    private static (ReadinessState State, string? Fix, bool Manual) HyperV(ComputerFacts facts, HyperVAnswer? answer = null)
    {
        var report = ComputerCapabilities.HyperV(facts, answer, Setup);
        return (report.State, report.Fixes.SingleOrDefault()?.Id, report.ManualAction is not null);
    }

    [Fact]
    public void HyperV_OffersTheFixThatFitsTheCause_AndNoneThatCannotHelp()
    {
        Assert.Equal((ReadinessState.Ready, null, false), HyperV(Healthy, new HyperVAnswer(3, 2)));
        Assert.Equal((ReadinessState.NeedsSetup, "setup.hyper-v", false), HyperV(NoHyperV));
        Assert.Equal((ReadinessState.NeedsSetup, "setup.hyper-v-service", false), HyperV(Healthy with { HyperVService = ServiceState.Stopped }));

        // Turning the feature on does not help in these cases, or not alone.
        Assert.Equal((ReadinessState.Unsupported, null, true), HyperV(NoHyperV with { EditionHasHyperV = false }));
        Assert.Equal((ReadinessState.NeedsSetup, null, true), HyperV(NoHyperV with { VirtualizationIsOn = false }));
        Assert.Equal((ReadinessState.NeedsSetup, "setup.hyper-v", true), HyperV(NoHyperV with { RestartIsPending = true }));
        Assert.Equal((ReadinessState.NeedsSetup, null, true), HyperV(Healthy, new HyperVAnswer(0, 0, "Access denied")));
    }

    [Fact]
    public void AFactThatCouldNotBeRead_IsNotReportedAsAFailure()
    {
        var report = ComputerCapabilities.HyperV(
            Healthy with { Windows = "", EditionHasHyperV = null, VirtualizationIsOn = null }, new HyperVAnswer(1, 1), Setup);

        Assert.Equal(ReadinessState.Ready, report.State);
        Assert.DoesNotContain(report.Evidence, e => e.Outcome == EvidenceOutcome.Fail);
    }

    [Theory]
    [InlineData(61, 1340, ReadinessState.Ready)]
    [InlineData(3, 1340, ReadinessState.Limited)]
    [InlineData(61, 20, ReadinessState.Limited)]
    public void Capacity_LooksAtTheVolumeWhereNewLabsPutTheirMachines(int freeMemoryGb, int freeOnDataGb, ReadinessState expected)
    {
        var host = new HyperVHostInfo
        {
            ComputerName = "HOST1", TotalMemoryBytes = 128L << 30, AvailableMemoryBytes = (long)freeMemoryGb << 30,
            VirtualHardDiskPath = @"C:\ProgramData\Microsoft\Windows\Virtual Hard Disks",
            Volumes =
            [
                new HostVolume { Name = "C:", FreeBytes = 5L << 30, TotalBytes = 476L << 30 },
                new HostVolume { Name = "D:", FreeBytes = (long)freeOnDataGb << 30, TotalBytes = 3725L << 30 },
            ],
        };

        Assert.Equal(expected, ComputerCapabilities.Capacity(host, @"D:\AutomatedLab-VMs").State);
    }

    [Theory]
    [InlineData(null, null, ReadinessState.NeedsSetup)]
    [InlineData("5.61.0", null, ReadinessState.Ready)]
    [InlineData("5.61.0", "5.61.0", ReadinessState.Ready)]
    [InlineData("5.9.0", "5.61.0", ReadinessState.Limited)]
    public void AutomatedLab_ComparesVersionsAsNumbers(string? installed, string? newest, ReadinessState expected) =>
        Assert.Equal(expected, ComputerCapabilities.AutomatedLab(Healthy with { AutomatedLabVersion = installed }, newest, Setup).State);

    [Fact]
    public void AutomatedLab_OnlyInDocuments_IsNotUsed_AndTheReportSaysSo()
    {
        var copy = new InstalledModule(new Version(5, 60, 0), @"C:\Users\User\Documents\WindowsPowerShell\Modules\AutomatedLab\5.60.0");
        var report = ComputerCapabilities.AutomatedLab(Healthy with { AutomatedLabVersion = null, AutomatedLabInDocuments = copy }, null, Setup);

        Assert.Equal((ReadinessState.NeedsSetup, "setup.automatedlab"), (report.State, report.Fixes.Single().Id));
        Assert.Contains("5.60.0 is only in your Documents folder", report.Summary);
    }

    [Fact]
    public async Task EveryScript_FindsModulesOnlyInTheTrustedFolders()
    {
        var script = HyperVScripts.ComposeWithoutHyperV("$global:LmResult = @{ folders = $env:PSModulePath }");
        var output = await new PowerShellProcessRunner().RunAsync(new HyperVInvocation("folders", script, "{}", TimeSpan.FromMinutes(1)), CancellationToken.None);
        var ofHost = HyperVOperationResult.FromOutput("folders", output).GetData<Dictionary<string, string>>()!["folders"];

        var ofGuests = new List<string>();
        await GuestProcess.RunAsync(new GuestProcessSpec(GuestInvocation.DefaultPowerShell, ["-NoProfile", "-NonInteractive", "-Command", "$env:PSModulePath"]),
            ofGuests.Add, TimeSpan.FromMinutes(1), CancellationToken.None);

        foreach (var folders in new[] { ofHost, Assert.Single(ofGuests) })
            Assert.Equal(ModuleFolders.Trusted, folders.Split(';', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null, null, ReadinessState.Ready)]
    [InlineData("trusted_hosts", "server1", ReadinessState.NeedsSetup)]
    [InlineData("trusted_hosts", "server1, *", ReadinessState.NeedsSetup)] // Import-Lab takes the asterisk only alone
    [InlineData("auth_credssp", 0, ReadinessState.NeedsSetup)]
    [InlineData("AllowEncryptionOracle", null, ReadinessState.NeedsSetup)]
    [InlineData("AllowSavedCredentials", "*", ReadinessState.Ready)]
    [InlineData("AllowSavedCredentials", "TERMSRV/server1", ReadinessState.NeedsSetup)]
    [InlineData("AllowCredSSP", 1, ReadinessState.Ready)]
    public void LabRemoting_IsReady_WhenAutomatedLabWouldLoadALab(string? changed, object? to, ReadinessState expected)
    {
        var report = LabRemoting(changed is null ? [] : new() { [changed] = to });

        Assert.Equal(expected, report.State);
        Assert.Equal(expected == ReadinessState.Ready ? null : "setup.lab-remoting", report.Fixes.SingleOrDefault()?.Id);
    }

    [Fact]
    public void LabRemoting_OffersNoFix_AgainstAPolicy()
    {
        foreach (var policy in new Dictionary<string, object?>[] { new() { ["AllowCredSSP"] = 0 }, new() { ["TrustedHosts"] = 1, ["TrustedHostsList"] = "server1" } })
        {
            var report = LabRemoting(policy);

            Assert.Equal((ReadinessState.NeedsSetup, 0, true), (report.State, report.Fixes.Count, report.ManualAction is not null));
        }
    }

    /// <summary>The check on a computer where everything is set, apart from these values.</summary>
    private static CapabilityReport LabRemoting(Dictionary<string, object?> changes)
    {
        var values = new Dictionary<string, object?>
        {
            ["trusted_hosts"] = "*", ["auth_credssp"] = 1, ["AllowEncryptionOracle"] = 2, ["AllowFreshCredentials"] = "WSMAN/*",
            ["AllowFreshCredentialsWhenNTLMOnly"] = "WSMAN/*", ["AllowSavedCredentials"] = "TERMSRV/*", ["AllowSavedCredentialsWhenNTLMOnly"] = "TERMSRV/*",
        };
        foreach (var (name, value) in changes) values[name] = value;

        // The list of a policy for credentials is a key with the name of the policy, and its first value is named "1".
        var facts = ComputerProbe.FindRemoting((key, name) => values.GetValueOrDefault(name == "1" ? key[(key.LastIndexOf('\\') + 1)..] : name));
        return ComputerCapabilities.LabRemoting(Healthy with { Remoting = facts }, Setup);
    }

    // ---- Setup plans ----

    /// <summary>A computer that has the items in the list. Applying one adds it.</summary>
    private sealed class SetupRunner(params string[] present) : IHyperVProcessRunner
    {
        private readonly HashSet<string> _present = [.. present];

        public List<string> Applied { get; } = [];

        /// <summary>How many times the process ends in the middle.</summary>
        public int Ends { get; set; }

        public Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken cancellationToken)
        {
            // Only the check assigns a result with "applied".
            if (!invocation.Script.Contains("applied =", StringComparison.Ordinal))
            {
                Applied.Add(invocation.Operation);
                if (Ends-- > 0) return Task.FromResult(new HyperVProcessOutput(5, "Enabling CredSSP", "", false));
                _present.Add(invocation.Operation);
            }

            var data = $$"""{"applied":{{(_present.Contains(invocation.Operation) ? "true" : "false")}},"detail":"x"}""";
            return Task.FromResult(new HyperVProcessOutput(0, "@@LM@@{\"ok\":true,\"data\":" + data + "}", "", false));
        }
    }

    [Fact]
    public async Task ASetupPlan_ContainsOnlyWhatIsMissing_AndRunningItAgainInstallsNothingTwice()
    {
        var runner = new SetupRunner("provider:nuget");
        var plan = await new HostSetup(runner).BuildPlanAsync(HostSetup.InstallAutomatedLab);

        Assert.Equal([ChangeAction.NoChange, ChangeAction.Create], plan.Steps.Select(s => s.Action));
        Assert.Equal([CapabilityArea.Labs], plan.Areas);
        Assert.Null(PlanGuard.FindDefect(plan));

        async Task<PlanResult> Run() => await new PlanRunner(new FixedAccess(AccessLevel.Manage))
            .RunAsync(plan, new PlanApproval(plan.Id), new HostSetupExecutor(runner), null, null, CancellationToken.None);

        Assert.Equal(PlanOutcome.Succeeded, (await Run()).Outcome);
        Assert.Equal(PlanOutcome.Succeeded, (await Run()).Outcome);
        Assert.Equal(["module:automatedlab"], runner.Applied);
    }

    [Theory]
    [InlineData(1, PlanOutcome.Succeeded)]
    [InlineData(2, PlanOutcome.Failed)]
    public async Task AStepWhoseProcessEndsInTheMiddle_IsTriedOnceMore(int ends, PlanOutcome expected)
    {
        using var folder = new RightsFolder();
        var runner = new SetupRunner { Ends = ends };

        Assert.Equal(expected, (await AllowLabRemotingAsync(runner, folder)).Outcome);
        Assert.Equal(["remoting:labs", "remoting:labs"], runner.Applied);
    }

    /// <summary>A step that loads AutomatedLab, with a lab store below a temporary folder.</summary>
    private static async Task<PlanResult> AllowLabRemotingAsync(SetupRunner runner, RightsFolder folder)
    {
        var plan = await new HostSetup(runner).BuildPlanAsync(HostSetup.AllowLabRemoting);
        return await new PlanRunner(new FixedAccess(AccessLevel.Manage))
            .RunAsync(plan, new PlanApproval(plan.Id), new HostSetupExecutor(runner, new LabStoreFolder(folder["AutomatedLab"], RightsFolder.Me)), null, null, CancellationToken.None);
    }

    [Fact]
    public async Task BeforeAStepLoadsAutomatedLab_TheFoldersItWritesToHaveTheirRights()
    {
        using var folder = new RightsFolder();
        var runner = new SetupRunner();

        Assert.Equal(PlanOutcome.Succeeded, (await AllowLabRemotingAsync(runner, folder)).Outcome);

        Assert.Equal(["Assets", "Labs", "Stores"], Directory.GetDirectories(folder["AutomatedLab"]).Select(d => Path.GetFileName(d)).Order());
        Assert.True(folder.Inspect("AutomatedLab", LabFolderKind.Definitions).IsProtected);
        Assert.Equal(["remoting:labs"], runner.Applied);
    }

    /// <summary>AutomatedLab writes product keys while it is loaded, as administrator. A link would lead it to another file.</summary>
    [Theory]
    [InlineData("link", @"AutomatedLab\Stores' is a link to another place.")]
    [InlineData("folder", @"AutomatedLab' can be changed by every user of this computer.")]
    [InlineData("file", @"AutomatedLab\Assets\x.xml' can be changed by every user of this computer.")]
    [InlineData("missing", @"AutomatedLab\Assets\ProductKeys.xml' does not exist, and can be created by every user of this computer.")]
    [InlineData("lab", null)] // nothing uses a lab of somebody else
    public async Task AStepThatLoadsAutomatedLab_ChangesNothing_WhenOthersCanChangeWhereItWrites(string what, string? problem)
    {
        using var folder = new RightsFolder();
        Directory.CreateDirectory(folder[@"AutomatedLab\Assets"]);
        switch (what)
        {
            case "link": folder.Write(@"elsewhere\x.txt"); folder.Link(@"AutomatedLab\Stores", "elsewhere"); break;
            case "folder": folder.Allow("AutomatedLab", FileSystemRights.Modify); break;
            case "file": folder.Write(@"AutomatedLab\Assets\x.xml"); folder.Allow(@"AutomatedLab\Assets\x.xml", FileSystemRights.Modify); break;
            case "missing": folder.Allow(@"AutomatedLab\Assets", FileSystemRights.CreateFiles); break;
            case "lab": folder.Write(@"AutomatedLab\Labs\lab2\Lab.xml"); folder.Allow(@"AutomatedLab\Labs\lab2", FileSystemRights.Modify); break;
        }

        var runner = new SetupRunner();
        var result = await AllowLabRemotingAsync(runner, folder);

        Assert.Equal(problem is null, result.Succeeded);
        Assert.Equal(problem is null ? ["remoting:labs"] : [], runner.Applied);
        if (problem is not null) Assert.Contains(problem, result.Error);
    }

    [Fact]
    public async Task AFolderThatCannotHoldLabSources_NeverReachesAScript()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => new HostSetup(new SetupRunner()).BuildPlanAsync(HostSetup.CreateLabSources, "D:\\"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new HostSetup(new SetupRunner()).BuildPlanAsync(HostSetup.CreateLabSources, "LabSources"));

        var noRoom = await new HostSetup(new SetupRunner()).BuildPlanAsync(HostSetup.CreateLabSources, folder: null);
        Assert.Contains("choose a folder in Settings", Assert.Single(noRoom.Blockers));

        var plan = await new HostSetup(new SetupRunner()).BuildPlanAsync(HostSetup.CreateLabSources, @"D:\Labs\LabSources");
        Assert.Empty(plan.Blockers);
        Assert.Contains(new PropertyChange("Folder", null, @"D:\Labs\LabSources"), plan.Steps[0].Changes);
    }

    /// <summary>AutomatedLab runs programs from there as administrator, so nobody may change one while it is downloaded.</summary>
    [Theory]
    [InlineData("Set-Content \"$($P.folder)\\x.txt\" 'x'", true)]
    [InlineData("throw 'no network'", false)] // the next attempt starts again
    public async Task TheFolderForLabSources_HasItsRights_BeforeAnythingIsInIt(string download, bool works)
    {
        using var folder = new RightsFolder();

        var result = await CreateLabSourcesAsync(folder, download);

        Assert.Equal(works, result.Success);
        Assert.Equal(works, File.Exists(folder[@"Labs\LabSources\x.txt"]));
        Assert.Equal(works, Directory.Exists(folder[@"Labs\LabSources"]));
        if (!works) return;

        var data = result.GetData<Dictionary<string, string>>()!;
        var rights = new RawSecurityDescriptor(data["rights"]);
        Assert.Equal(folder[@"Labs\LabSources"], data["place"]);
        Assert.True(rights.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected));
        Assert.Empty(new FolderRules(LabFolderKind.Sources, RightsFolder.Me).OthersWhoCanChange(rights, isDirectory: true));
        Assert.True(folder.Inspect(@"Labs\LabSources", LabFolderKind.Sources).IsProtected);
    }

    /// <summary>Between the review and the download, everybody can make a folder with this name on most drives.</summary>
    [Theory]
    [InlineData("link")]
    [InlineData("rights")]
    [InlineData("content")]
    public async Task AFolderForLabSourcesThatSomebodyElseMade_GetsNoDownload(string what)
    {
        using var folder = new RightsFolder();
        folder.Write(@"elsewhere\y.txt");
        Directory.CreateDirectory(folder["Labs"]);
        if (what == "link") folder.Link(@"Labs\LabSources", "elsewhere");
        else new FolderTree(LabFolderKind.Sources, RightsFolder.Me).Create(folder[@"Labs\LabSources"]);
        if (what == "rights") folder.Allow(@"Labs\LabSources", FileSystemRights.Modify);
        if (what == "content") folder.Write(@"Labs\LabSources\y.txt");

        var result = await CreateLabSourcesAsync(folder, "Set-Content \"$($P.folder)\\x.txt\" 'x'");

        Assert.False(result.Success);
        Assert.Contains("Somebody else has made '", result.Error);
        Assert.False(File.Exists(folder[@"Labs\LabSources\x.txt"]));
        Assert.True(Directory.Exists(folder[@"Labs\LabSources"]));
    }

    /// <summary>Runs the setup step in Windows PowerShell with small stand-ins for the modules.</summary>
    /// <param name="download">What stands in for the download of AutomatedLab.</param>
    private static async Task<HyperVOperationResult> CreateLabSourcesAsync(RightsFolder folder, string download)
    {
        var setup = Assert.Single(HostSetup.CreateLabSources.Items).ApplyScript;
        var script = HyperVScripts.ComposeWithoutHyperV($$"""
            $folder = $P.modules
            {{FakeModules.Create}}
            {{FakeModules.NoLabSources}}
            $env:PSModulePath = "$folder;$PSHOME\Modules"
            function global:New-LabSourcesFolder {
                param([switch]$Force)
                $global:place = Get-PSFConfigValue -FullName AutomatedLab.LabSourcesLocation
                $global:rights = (Get-Acl -LiteralPath $P.folder).Sddl
                {{download}}
            }
            {{setup.Replace(new FolderRules(LabFolderKind.Sources).NewFolder, new FolderRules(LabFolderKind.Sources, RightsFolder.Me).NewFolder)}}
            $global:LmResult = @{ place = $global:place; rights = $global:rights }
            """);
        var output = await new PowerShellProcessRunner().RunAsync(
            new HyperVInvocation("labsources", script, JsonSerializer.Serialize(new { folder = folder[@"Labs\LabSources"], modules = folder["modules"] }), TimeSpan.FromMinutes(1)), CancellationToken.None);

        return HyperVOperationResult.FromOutput("labsources", output);
    }

    [Fact]
    public async Task EverySetupScript_IsValidWindowsPowerShell()
    {
        var scripts = HostSetup.Goals.SelectMany(g => g.Items).DistinctBy(i => i.Id)
            .SelectMany(i => new[] { i.CheckScript, i.ApplyScript })
            .Select(HyperVScripts.ComposeWithoutHyperV);

        const string parse =
            "[Console]::InputEncoding = New-Object System.Text.UTF8Encoding $false; " +
            "foreach ($s in [Console]::In.ReadToEnd().Split([char]0)) { $e = $null; $t = $null; " +
            "[void][System.Management.Automation.Language.Parser]::ParseInput($s, [ref]$t, [ref]$e); $e | ForEach-Object { $_.Message } }; 'PARSED'";
        var output = new List<string>();

        await GuestProcess.RunAsync(
            new GuestProcessSpec(GuestInvocation.DefaultPowerShell,
                ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(parse))],
                string.Join('\0', scripts)),
            output.Add, TimeSpan.FromSeconds(60), CancellationToken.None);

        Assert.Equal(["PARSED"], output);
    }

    [Fact]
    public async Task SetupSteps_LoadAutomatedLab_WithoutTheSettingsStoredForIt_AndWithoutLabSources()
    {
        var folder = Directory.CreateTempSubdirectory("lm-setup-").FullName;
        try
        {
            var script = HyperVScripts.ComposeWithoutHyperV($$"""
                $folder = $P.folder
                {{FakeModules.Create}}
                {{FakeModules.NoLabSources}}
                $env:PSModulePath = "$folder;$PSHOME\Modules"
                {{HostSetup.ImportAutomatedLab}}
                $global:LmResult = @{ settings = (Get-UsedSettings) }
                """);
            var output = await new PowerShellProcessRunner().RunAsync(
                new HyperVInvocation("settings", script, JsonSerializer.Serialize(new { folder }), TimeSpan.FromMinutes(1)), CancellationToken.None);

            Assert.Equal("none", HyperVOperationResult.FromOutput("settings", output).GetData<Dictionary<string, string>>()!["settings"]);
        }
        finally { Directory.Delete(folder, recursive: true); }

        // No step loads it in another way.
        var loading = HostSetup.Goals.SelectMany(g => g.Items).Where(i => i.ApplyScript.Contains("Import-Module AutomatedLab", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(loading);
        Assert.All(loading, item => Assert.Contains(HostSetup.ImportAutomatedLab, item.ApplyScript));
    }
}
