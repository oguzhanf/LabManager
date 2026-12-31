using System.Security.AccessControl;
using System.Text;
using System.Text.Json;
using LabManager.Automation.Tests;
using LabManager.Core.Capabilities;
using LabManager.Core.Folders;
using LabManager.Core.Models;
using LabManager.Core.Plans;
using LabManager.Core.PowerShell;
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

        /// <summary>How many times PowerShell ends in the middle of the work.</summary>
        public int Deaths { get; set; }

        public Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken cancellationToken)
        {
            // Only the check assigns a result with "applied".
            if (!invocation.Script.Contains("applied =", StringComparison.Ordinal))
            {
                if (Deaths-- > 0) return Task.FromResult(new HyperVProcessOutput(5, "", "Access is denied.", false));
                Applied.Add(invocation.Operation);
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

    /// <summary>AutomatedLab ends the process when Windows reads the policies while they are changed.</summary>
    [Theory]
    [InlineData(2, PlanOutcome.Succeeded)]
    [InlineData(3, PlanOutcome.Failed)]
    public async Task LabRemoting_IsTriedTwiceMore_WhenPowerShellDies(int deaths, PlanOutcome expected)
    {
        var runner = new SetupRunner { Deaths = deaths };
        var plan = await new HostSetup(runner).BuildPlanAsync(HostSetup.AllowLabRemoting);
        var log = new List<string>();

        var result = await new PlanRunner(new FixedAccess(AccessLevel.Manage)).RunAsync(plan, new PlanApproval(plan.Id), new HostSetupExecutor(runner) { Pause = TimeSpan.Zero },
            onEvent: e => { if (e is PlanEvent.Log line) log.Add(line.Message); });

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(2, log.Count(l => l.Contains("PowerShell exited with code 5: Access is denied.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task WhenPowerShellEndsWithoutAResult_ItsErrorsAreReadable()
    {
        var script = HyperVScripts.ComposeWithoutHyperV("""
            Write-Warning 'This is no error.'
            [Console]::Error.WriteLine('Access is denied.')
            [Environment]::Exit(5)
            """);

        var output = await new PowerShellProcessRunner().RunAsync(new HyperVInvocation("ends", script, "{}", TimeSpan.FromMinutes(1)), CancellationToken.None);

        Assert.Equal("PowerShell exited with code 5: Access is denied.", HyperVOperationResult.FromOutput("ends", output).Error);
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

        var result = HyperVOperationResult.FromOutput("labsources", output);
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
