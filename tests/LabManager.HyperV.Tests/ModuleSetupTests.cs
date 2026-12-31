using LabManager.Core.Capabilities;
using LabManager.Core.Folders;
using LabManager.Core.Plans;
using LabManager.Core.PowerShell;
using LabManager.HyperV.Folders;
using LabManager.HyperV.Guest;
using LabManager.HyperV.Readiness;

namespace LabManager.HyperV.Tests;

/// <summary>Installing modules: where they come from, whose settings count, and what the user sees of it.</summary>
public sealed class ModuleSetupTests
{
    private static readonly ModuleSource Contoso = new("Contoso", "https://modules.contoso.com/nuget/powershell");

    /// <summary>A computer without modules. It has each one after it was installed.</summary>
    private sealed class Recorder : IHyperVProcessRunner
    {
        public List<HyperVInvocation> Installations { get; } = [];

        public Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken cancellationToken)
        {
            // Only the check assigns a result with "applied".
            if (!invocation.Script.Contains("applied =", StringComparison.Ordinal)) Installations.Add(invocation);

            var isThere = Installations.Any(i => i.Operation == invocation.Operation) ? "true" : "false";
            return Task.FromResult(new HyperVProcessOutput(0, "@@LM@@{\"ok\":true,\"data\":{\"applied\":" + isThere + ",\"detail\":\"x\"}}", "", false));
        }
    }

    internal static async Task<(PlanResult Result, List<string> Log)> ApplyAsync(ChangePlan plan, IHyperVProcessRunner runner)
    {
        var log = new List<string>();
        var result = await new PlanRunner(new FixedAccess(AccessLevel.Manage)).RunAsync(plan, new PlanApproval(plan.Id), new HostSetupExecutor(runner),
            onEvent: e => { if (e is PlanEvent.Log line) log.Add(line.Message); });
        return (result, log);
    }

    [Fact]
    public async Task TheAddress_IsInTheReviewAndTheLog_AndReachesTheScriptOnlyAsData()
    {
        foreach (var goal in new[] { HostSetup.InstallAutomatedLab, HostSetup.InstallAzureModules })
        {
            var runner = new Recorder();
            var plan = await new HostSetup(runner, () => new ModuleSourceState(Contoso)).BuildPlanAsync(goal);

            Assert.All(plan.Steps, s => Assert.Contains(s.Changes, c => c.Name == "From" && c.After!.StartsWith("https://", StringComparison.Ordinal)));
            Assert.Contains(plan.Steps[^1].Changes, c => c.After == Contoso.Address);
            Assert.Contains(plan.Warnings, w => w.Contains(Contoso.Address, StringComparison.Ordinal));

            var (result, log) = await ApplyAsync(plan, runner);

            Assert.Equal(PlanOutcome.Succeeded, result.Outcome);
            Assert.Contains(log, l => l.Contains(Contoso.Address, StringComparison.Ordinal));
            Assert.Equal(plan.Steps.Count, runner.Installations.Count);
            Assert.All(runner.Installations, i => Assert.True(i.NeedsCleanProfile));
            Assert.All(runner.Installations, i => Assert.DoesNotContain("contoso", i.Script, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(Contoso.Address, runner.Installations[^1].ParametersJson);
        }
    }

    [Fact]
    public async Task APlanWithAnAddressThatCannotBeChosen_InstallsNothing()
    {
        var runner = new Recorder();
        var plan = await new HostSetup(runner).BuildPlanAsync(HostSetup.InstallAutomatedLab);
        var other = PlanJson.ToElement(new SetupPayload { Source = new ModuleSource("Contoso", "http://modules.contoso.com/nuget") });

        Assert.Equal(PlanOutcome.Failed, (await ApplyAsync(plan with { Payload = other }, runner)).Result.Outcome);
        Assert.Empty(runner.Installations);
    }

    [Fact]
    public async Task BeforeTheUserHasChosen_NoModuleIsInstalled_AndTheCapabilitySaysWhy()
    {
        var setup = new HostSetup(new Recorder(), () => new ModuleSourceState(ModuleSource.Gallery, "There is no gallery."));
        var plan = await setup.BuildPlanAsync(HostSetup.InstallAutomatedLab);

        Assert.Throws<InvalidOperationException>(() => PlanGuard.EnsureCanApply(plan, new PlanApproval(plan.Id), new FixedAccess(AccessLevel.Manage)));
        Assert.Empty((await setup.BuildPlanAsync(HostSetup.AddSshClient)).Blockers);

        var installed = new ComputerFacts { AutomatedLabVersion = "5.60.0" };
        foreach (var report in new[] { ComputerCapabilities.AutomatedLab(new ComputerFacts(), null, setup), ComputerCapabilities.AutomatedLab(installed, "5.61.0", setup) })
        {
            Assert.Empty(report.Fixes);
            Assert.StartsWith("There is no gallery.", report.ManualAction);
        }
    }

    [Fact]
    public async Task AnUpdate_NamesBothVersions_AndRunsAlone()
    {
        var runner = new Recorder();
        var report = ComputerCapabilities.AutomatedLab(new ComputerFacts { AutomatedLabVersion = "5.60.0" }, "5.61.0", new HostSetup(runner));
        var plan = await report.Fixes.Single().BuildPlanAsync(CancellationToken.None);

        Assert.Empty(runner.Installations);
        Assert.True(plan.RunsAlone);
        Assert.Contains("5.61.0 beside 5.60.0", plan.Summary);
        Assert.Contains(new PropertyChange("Version", null, "5.61.0"), plan.Steps[^1].Changes);

        await ApplyAsync(plan, runner);
        Assert.Contains("\"version\":\"5.61.0\"", runner.Installations[^1].ParametersJson);
    }

    [ElevatedFact]
    public async Task AnInstallation_GetsAProfileThatOnlyAdministratorsCanOpen_AndNothingIsLeftOfIt()
    {
        var state = Path.Combine(AppContext.BaseDirectory, $"state-{Guid.NewGuid():N}");
        var profiles = Path.Combine(state, CleanProfile.FolderName);
        try
        {
            // From an installation that was stopped, and what other processes use at the same time.
            foreach (var name in new[] { "left", CleanProfile.TemporaryFolderName }) new DirectoryInfo(Path.Combine(profiles, name)).Create(KeyAcl.NewDirectorySecurity());

            var script = HyperVScripts.ComposeWithoutHyperV("""
                Set-Content -Path "$env:TEMP\file.txt" -Value 'x'
                $rights = [IO.Directory]::GetAccessControl($env:USERPROFILE).GetSecurityDescriptorSddlForm('Owner, Access')
                $global:LmResult = @{ profile = $env:USERPROFILE; rights = $rights; folders = "$([IO.Directory]::GetDirectories((Split-Path $env:USERPROFILE)).Count)" }
                """);
            var output = await new PowerShellProcessRunner(state).RunAsync(
                new HyperVInvocation("profile", script, "{}", TimeSpan.FromMinutes(1)) { NeedsCleanProfile = true }, CancellationToken.None);
            var found = HyperVOperationResult.FromOutput("profile", output).GetData<Dictionary<string, string>>()!;

            Assert.StartsWith(profiles, found["profile"]);
            Assert.Matches(@"^O:BAD:P[A-Z]*(\(A;OICI;FA;;;(SY|BA)\)){2}$", found["rights"]);
            Assert.Equal("2", found["folders"]);
            Assert.Equal([Path.Combine(profiles, CleanProfile.TemporaryFolderName)], Directory.GetFileSystemEntries(profiles));
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }
}

/// <summary>
/// Installs and updates AutomatedLab for all users of this computer, and sets up what else it needs, the way the app does.
/// For a computer that is thrown away afterwards: GitHub runs it when a commit message has [install] in it.
/// </summary>
public sealed class ModuleInstallTests
{
    private sealed class InstallFactAttribute : FactAttribute
    {
        public InstallFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("LABMANAGER_INSTALL_TESTS") != "1") Skip = "Set LABMANAGER_INSTALL_TESTS=1 to install AutomatedLab on this computer.";
        }
    }

    [InstallFact]
    public async Task AutomatedLab_IsInstalledAndUpdated_FromTheChosenSourceOnly_AndSetUp()
    {
        var state = Path.Combine(AppContext.BaseDirectory, $"state-{Guid.NewGuid():N}");
        var runner = new PowerShellProcessRunner(state);
        var before = File.Exists(RegisteredSources.DefaultPath) ? File.GetLastWriteTimeUtc(RegisteredSources.DefaultPath) : default;
        try
        {
            // This one has no AutomatedLab. If anything else were asked as well, the installation would work.
            var other = new HostSetup(runner, () => new ModuleSourceState(new ModuleSource("Contoso", "https://www.nuget.org/api/v2")));
            var (refused, _) = await ModuleSetupTests.ApplyAsync(await other.BuildPlanAsync(HostSetup.InstallAutomatedLab), runner);
            Assert.Equal(PlanOutcome.Failed, refused.Outcome);
            Assert.Contains("No match was found", refused.Error);
            Assert.Null(ModuleFolders.Find("AutomatedLab"));

            using var feed = new ModuleFeed(new HttpClientHandler());
            var newest = await feed.FindNewestAsync(ModuleSource.Gallery, "AutomatedLab");
            Assert.NotNull(newest);

            var setup = new HostSetup(runner);
            foreach (var (from, to) in new[] { ("5.59.0", "5.60.0"), ("5.60.0", $"{newest}") })
            {
                var (result, _) = await ModuleSetupTests.ApplyAsync(await setup.BuildUpdateAsync(from, to), runner);
                Assert.True(result.Succeeded, result.Error);
                Assert.Equal(to, $"{ModuleFolders.Find("AutomatedLab")?.Version}");
            }

            // What the profile of the user had is as it was.
            Assert.Equal(before, File.Exists(RegisteredSources.DefaultPath) ? File.GetLastWriteTimeUtc(RegisteredSources.DefaultPath) : default);
            Assert.False((await setup.BuildPlanAsync(HostSetup.InstallAutomatedLab)).HasChanges);

            // These steps load it, on a computer without LabSources. AutomatedLab reads the snippets of the user when it
            // loads, and a broken one would stop it.
            var snippets = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "automatedlab", "snippets");
            Directory.CreateDirectory(snippets);
            File.WriteAllText(Path.Combine(snippets, "AutomatedLab.Snippet.Broken.psd1"), "not PowerShell data");
            var sources = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "LabSources");
            Assert.False(Directory.Exists(sources));
            foreach (var (goal, folder) in new (SetupGoal, string?)[] { (HostSetup.AllowLabRemoting, null), (HostSetup.CreateLabSources, sources) })
            {
                var (result, _) = await ModuleSetupTests.ApplyAsync(await setup.BuildPlanAsync(goal, folder), runner);
                Assert.True(result.Succeeded, result.Error);
            }

            Assert.True(Directory.Exists(Path.Combine(sources, "CustomRoles")));
            var report = FolderTree.Inspect(sources, LabFolderKind.Sources, CancellationToken.None);
            Assert.True(report.IsProtected, $"{report.Owner}; {string.Join(", ", report.ChangedBy)}; {string.Join(", ", report.Foreign.Take(5))}");
        }
        finally
        {
            if (Directory.Exists(state)) Directory.Delete(state, recursive: true);
        }
    }
}

/// <summary>Needs administrator rights, because it creates folders that belong to the administrators.</summary>
public sealed class ElevatedFactAttribute : FactAttribute
{
    public ElevatedFactAttribute()
    {
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!new System.Security.Principal.WindowsPrincipal(user).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            Skip = "Needs an elevated Windows session.";
    }
}
