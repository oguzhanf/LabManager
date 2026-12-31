using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;
using LabManager.Core.Folders;
using LabManager.Core.Plans;
using LabManager.Core.PowerShell;
using LabManager.Core.Security;
using LabManager.Core.Tests;
using LabManager.HyperV.Folders;
using LabManager.HyperV.Readiness;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>Installing modules: where they come from, and what the user sees of it.</summary>
public sealed class ModuleSetupTests : IDisposable
{
    private static readonly ModuleSource Contoso = new("Contoso", FakeModuleSource.Address);

    /// <summary>No module needs a script.</summary>
    private sealed class NoScripts : IHyperVProcessRunner
    {
        public Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken cancellationToken) => throw new InvalidOperationException($"{invocation.Operation} ran a script.");
    }

    private readonly string _folder = Directory.CreateTempSubdirectory("lm-modules-").FullName;
    private readonly FakeModuleSource _source = new()
    {
        Releases =
        {
            ("AutomatedLab", "5.61.0", "AutomatedLabCore:(, ):|PSFramework:(, ):"), ("AutomatedLab", "5.60.0", "AutomatedLabCore:(, ):"), ("AutomatedLabCore", "5.61.0", ""), ("PSFramework", "1.15.479", ""),
            ("Az.Accounts", "5.5.5", ""), ("Az.Compute", "11.12.0", "Az.Accounts:[5.5.5, ):"), ("Az.Network", "8.0.0", ""), ("Az.Resources", "10.2.3", ""), ("Az.Security", "2.0.0", ""),
            ("Az.Storage", "9.8.0", ""), ("Az.Websites", "4.0.0", ""),
        },
    };

    private readonly ModuleInstaller _installer;
    private ModuleSourceState _from = new(Contoso);

    public ModuleSetupTests() => _installer = new ModuleInstaller(_source, _folder);

    private HostSetup Setup => new(new NoScripts(), () => _from, _installer);

    public void Dispose()
    {
        _installer.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    internal static async Task<(PlanResult Result, List<string> Log)> ApplyAsync(ChangePlan plan, IPlanExecutor executor)
    {
        var log = new List<string>();
        var result = await new PlanRunner(new FixedAccess(AccessLevel.Manage)).RunAsync(plan, new PlanApproval(plan.Id), executor,
            onEvent: e => { if (e is PlanEvent.Log line) log.Add(line.Message); });
        return (result, log);
    }

    private Task<(PlanResult Result, List<string> Log)> ApplyAsync(ChangePlan plan) => ApplyAsync(plan, new HostSetupExecutor(new NoScripts(), _installer));

    [Fact]
    public async Task TheReview_HasEveryRelease_AndExactlyTheseAreInstalled()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "PSFramework", "1.13.426"));

        foreach (var (goal, expected) in new (SetupGoal, PropertyChange[])[]
        {
            (HostSetup.InstallAutomatedLab,
                [new("From", null, Contoso.Address), new("AutomatedLab", null, "5.61.0"), new("AutomatedLabCore", null, "5.61.0"), new("PSFramework", "1.13.426", "1.15.479")]),
            (HostSetup.InstallAzureModules,
            [
                new("From", null, Contoso.Address), new("Az.Accounts", null, "5.5.5"), new("Az.Compute", null, "11.12.0"), new("Az.Network", null, "8.0.0"), new("Az.Resources", null, "10.2.3"),
                new("Az.Security", null, "2.0.0"), new("Az.Storage", null, "9.8.0"), new("Az.Websites", null, "4.0.0"),
            ]),
        })
        {
            var plan = await Setup.BuildPlanAsync(goal);
            Assert.Null(PlanGuard.FindDefect(plan));
            Assert.Equal(expected, Assert.Single(plan.Steps).Changes);
            Assert.Contains(plan.Warnings, w => w.Contains(Contoso.Address, StringComparison.Ordinal));

            // What the source has since then does not matter.
            _source.Releases.AddRange([("AutomatedLab", "9.0.0", ""), ("Az.Accounts", "9.0.0", "")]);
            var (result, log) = await ApplyAsync(plan);
            _source.Releases.RemoveAll(r => r.Version == "9.0.0");

            Assert.True(result.Succeeded, result.Error);
            Assert.Contains(log, l => l.Contains(Contoso.Address, StringComparison.Ordinal));
            Assert.Equal(expected.Skip(1).Select(c => c.After), expected.Skip(1).Select(c => _installer.FindInstalled(c.Name)));

            // Again, as after an interruption. And there is nothing left to plan.
            var asked = _source.Asked.Count;
            Assert.Equal(StepStatus.AlreadyApplied, Assert.Single((await ApplyAsync(plan)).Result.Steps).Status);
            Assert.False((await Setup.BuildPlanAsync(goal)).HasChanges);
            Assert.Equal(asked, _source.Asked.Count);
        }
    }

    [Fact]
    public async Task APlanWithAnAddressThatCannotBeChosen_InstallsNothing()
    {
        var plan = await Setup.BuildPlanAsync(HostSetup.InstallAutomatedLab);
        var other = PlanJson.ToElement(PlanJson.FromElement<SetupPayload>(plan.Payload!.Value) with { Source = new ModuleSource("Contoso", "http://modules.contoso.com/nuget") });

        Assert.Equal(PlanOutcome.Failed, (await ApplyAsync(plan with { Payload = other })).Result.Outcome);
        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }

    [Fact]
    public async Task BeforeTheUserHasChosen_NoSourceIsAsked_AndTheCapabilitySaysWhy()
    {
        _from = new ModuleSourceState(ModuleSource.Gallery, "There is no gallery.");
        var plan = await Setup.BuildPlanAsync(HostSetup.InstallAutomatedLab);

        Assert.Throws<InvalidOperationException>(() => PlanGuard.EnsureCanApply(plan, new PlanApproval(plan.Id), new FixedAccess(AccessLevel.Manage)));
        Assert.Empty(_source.Asked);

        var installed = new ComputerFacts { AutomatedLabVersion = "5.60.0" };
        foreach (var report in new[] { ComputerCapabilities.AutomatedLab(new ComputerFacts(), null, Setup), ComputerCapabilities.AutomatedLab(installed, "5.61.0", Setup) })
        {
            Assert.Empty(report.Fixes);
            Assert.StartsWith("There is no gallery.", report.ManualAction);
        }
    }

    [Fact]
    public async Task AnUpdate_IsOffered_AndNamesBothVersions_AndRunsAlone()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "AutomatedLab", "5.60.0"));

        var report = ComputerCapabilities.AutomatedLab(new ComputerFacts { AutomatedLabVersion = "5.60.0" }, "5.61.0", Setup);
        var plan = await report.Fixes.Single().BuildPlanAsync(CancellationToken.None);

        Assert.True(plan.RunsAlone);
        Assert.Contains("5.61.0 beside 5.60.0", plan.Summary);
        Assert.Contains(new PropertyChange("AutomatedLab", "5.60.0", "5.61.0"), Assert.Single(plan.Steps).Changes);
        Assert.Equal("5.60.0", _installer.FindInstalled("AutomatedLab"));

        Assert.True((await ApplyAsync(plan)).Result.Succeeded);
        Assert.Equal("5.61.0", _installer.FindInstalled("AutomatedLab"));
    }

    // ---- Lab sources ----

    private sealed class Archive(params (string Name, string Text)[] files) : HttpMessageHandler
    {
        public Action? BeforeItArrives { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(LabSourcesFolder.Address, request.RequestUri!.AbsoluteUri);
            BeforeItArrives?.Invoke();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(FakeModuleSource.Zip(files)) });
        }
    }

    private static readonly (string, string)[] Repository =
        [("AutomatedLab-master/README.md", "x"), ("AutomatedLab-master/LabSources/Tools/run 100%25.ps1", "x"), ("AutomatedLab-master/LabSources/ISOs/readme.md", "x"), ("AutomatedLab-master/Tests/LabSources/a.txt", "x")];

    private static Task CreateLabSourcesAsync(Archive archive, string folder) => LabSourcesFolder.CreateAsync(
        new ModuleInstaller(archive), new FolderTree(LabFolderKind.Sources, RightsFolder.Me), folder, null, CancellationToken.None);

    /// <summary>AutomatedLab runs programs from there as administrator, so nobody else may ever change one.</summary>
    [Fact]
    public async Task LabSources_HaveTheirRightsAndNothingElseOfTheRepository()
    {
        using var folder = new RightsFolder();

        await CreateLabSourcesAsync(new Archive(Repository), folder[@"Labs\LabSources"]);

        Assert.Equal([@"ISOs\readme.md", @"Tools\run 100%25.ps1"], Directory.GetFiles(folder[@"Labs\LabSources"], "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder[@"Labs\LabSources"], f)).Order());
        Assert.True(folder.Inspect(@"Labs\LabSources", LabFolderKind.Sources).IsProtected);
        Assert.Equal([folder[@"Labs\LabSources"]], Directory.GetFileSystemEntries(folder["Labs"]));
    }

    [Fact]
    public async Task LabSources_AreNotPutIntoAFolderThatSomebodyElseHasMadeMeanwhile()
    {
        using var folder = new RightsFolder();
        folder.Write(@"Labs\readme.txt");

        var problem = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateLabSourcesAsync(
            new Archive(Repository) { BeforeItArrives = () => folder.Write(@"Labs\LabSources\of somebody else.txt") }, folder[@"Labs\LabSources"]));

        Assert.Contains("Somebody else has made", problem.Message);
        Assert.Equal([folder[@"Labs\LabSources\of somebody else.txt"]], Directory.GetFileSystemEntries(folder[@"Labs\LabSources"]));
        Assert.Equal(2, Directory.GetFileSystemEntries(folder["Labs"]).Length);
    }

    /// <summary>Whoever can rename the folder above could put another one in the place of the lab sources.</summary>
    [Fact]
    public async Task LabSources_AreNotDownloaded_WhenSomebodyElseCanRenameTheFolderAbove()
    {
        using var folder = new RightsFolder();
        folder.Write(@"shared\readme.txt");
        folder.Allow("shared", FileSystemRights.Modify);
        var asked = false;
        using var installer = new ModuleInstaller(new Archive(Repository) { BeforeItArrives = () => asked = true });

        var plan = await new HostSetup(new NoScripts(), installer: installer).BuildPlanAsync(HostSetup.CreateLabSources, folder[@"shared\LabSources"]);
        var (result, _) = await ApplyAsync(plan, new HostSetupExecutor(new NoScripts(), installer));

        Assert.Contains($"'{folder[@"shared\LabSources"]}' cannot be protected: ", result.Error);
        Assert.False(asked);
        Assert.Equal([folder[@"shared\readme.txt"]], Directory.GetFileSystemEntries(folder["shared"]));
    }

    [Fact]
    public async Task WithoutLabSourcesInTheDownload_NothingIsLeft()
    {
        using var folder = new RightsFolder();
        folder.Write(@"Labs\readme.txt");

        await Assert.ThrowsAsync<InvalidDataException>(() => CreateLabSourcesAsync(new Archive(("AutomatedLab-master/README.md", "x")), folder[@"Labs\LabSources"]));

        Assert.Equal([folder[@"Labs\readme.txt"]], Directory.GetFileSystemEntries(folder["Labs"]));
    }
}

/// <summary>
/// Installs and updates AutomatedLab for all users of this computer, and sets up what else it needs, the way the app does.
/// For a computer that is thrown away afterwards: GitHub runs it when a commit message has [install] in it.
/// </summary>
public sealed class ModuleInstallTests(ITestOutputHelper output)
{
    private static string? WhoElseCanChange(string path)
    {
        var isFolder = Directory.Exists(path);
        FileSystemSecurity rights = isFolder ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        var entries = rights.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(r => new AceInfo(
            r.IdentityReference.Value, r.AccessControlType == AccessControlType.Allow, (uint)r.FileSystemRights, r.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)));
        return AclTrust.Evaluate(rights.GetOwner(typeof(SecurityIdentifier))?.Value, entries, isFolder);
    }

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
        var runner = new PowerShellProcessRunner();
        var setup = new HostSetup(runner);
        async Task Apply(ChangePlan plan)
        {
            var clock = Stopwatch.StartNew();
            var (result, _) = await ModuleSetupTests.ApplyAsync(plan, new HostSetupExecutor(runner));
            output.WriteLine($"{plan.Title}: {clock.Elapsed.TotalSeconds:0} s. {string.Join(", ", plan.Steps.SelectMany(s => s.Changes).Select(c => $"{c.Name} {c.Before} -> {c.After}"))}");
            Assert.True(result.Succeeded, result.Error);
        }

        // This one has no AutomatedLab. If anything else were asked as well, it would be found.
        var other = new HostSetup(runner, () => new ModuleSourceState(new ModuleSource("Contoso", "https://www.nuget.org/api/v2")));
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => other.BuildPlanAsync(HostSetup.InstallAutomatedLab));
        Assert.Contains("https://www.nuget.org/api/v2 does not have AutomatedLab", missing.Message);

        using var gallery = new ModuleInstaller(TrustedHttp.CreateHandler(followsRedirects: true));
        var newest = await gallery.FindNewestAsync(ModuleSource.Gallery, "AutomatedLab");
        Assert.NotNull(newest);
        foreach (var (from, to) in new[] { ("5.59.0", "5.60.0"), ("5.60.0", newest) })
        {
            await Apply(await setup.BuildUpdateAsync(from, to));
            Assert.Equal(to, $"{ModuleFolders.Find("AutomatedLab")?.Version}");
        }
        Assert.False((await setup.BuildPlanAsync(HostSetup.InstallAutomatedLab)).HasChanges);

        // Windows PowerShell finds them all, and nobody besides administrators can change them.
        var found = HyperVOperationResult.FromOutput("modules", await runner.RunAsync(new HyperVInvocation("modules", HyperVScripts.ComposeWithoutHyperV(
            "$global:LmResult = @{ missing = @((Get-Module -ListAvailable AutomatedLab)[0].RequiredModules | Where-Object { -not (Get-Module -ListAvailable $_.Name) } | ForEach-Object Name) -join ', ' }"),
            "{}", TimeSpan.FromMinutes(3)), CancellationToken.None));
        Assert.True(found.Success, found.Error);
        Assert.Equal("", found.GetData<Dictionary<string, string>>()!["missing"]);
        var core = ModuleFolders.Find("AutomatedLabCore")!.Folder;
        Assert.All([core, .. Directory.EnumerateFileSystemEntries(core, "*", SearchOption.AllDirectories)], path => Assert.Null(WhoElseCanChange(path)));

        // These steps load it, on a computer without LabSources. AutomatedLab reads the snippets of the user when it loads, and
        // a broken one would stop it.
        var snippets = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "automatedlab", "snippets");
        Directory.CreateDirectory(snippets);
        File.WriteAllText(Path.Combine(snippets, "AutomatedLab.Snippet.Broken.psd1"), "not PowerShell data");
        var sources = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "LabSources");
        Assert.False(Directory.Exists(sources));
        await Apply(await setup.BuildPlanAsync(HostSetup.AllowLabRemoting));
        await Apply(await setup.BuildPlanAsync(HostSetup.CreateLabSources, sources));
        await Apply(await setup.BuildPlanAsync(HostSetup.InstallAzureModules));

        Assert.True(Directory.Exists(Path.Combine(sources, "CustomRoles")));
        var report = FolderTree.Inspect(sources, LabFolderKind.Sources, CancellationToken.None);
        Assert.True(report.IsProtected, $"{report.Owner}; {string.Join(", ", report.ChangedBy)}; {string.Join(", ", report.Foreign.Take(5))}");
    }
}

/// <summary>Needs administrator rights, because it creates folders that belong to the administrators.</summary>
public sealed class ElevatedFactAttribute : FactAttribute
{
    public ElevatedFactAttribute()
    {
        using var user = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
            Skip = "Needs an elevated Windows session.";
    }
}
