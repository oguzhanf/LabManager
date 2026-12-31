using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Core.Folders;
using LabManager.Core.LabStore;
using LabManager.Core.Plans;
using LabManager.Core.PowerShell;
using LabManager.HyperV.Folders;
using LabManager.HyperV.Readiness;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>
/// Jobs of the app on a lab of the real AutomatedLab, with a machine on a real Hyper-V host. The machine has no operating
/// system, so AutomatedLab can start it and make checkpoints, and waits in vain for Windows in it.
/// </summary>
[Collection("Real host")]
public sealed class LabJobLiveTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string Lab = "live1", Machine = "live1-dc01";
    private const string ProtectStore = "Protect the lab definitions", TakeOver = $"Take over '{Lab}'";

    private static readonly PowerShellProcessRunner Runner = new();
    private static readonly FixedAccess Access = new(AccessLevel.Manage);

    // Where the app and AutomatedLab have them on every computer.
    private static readonly string State = WorkerHost.DefaultStateDirectory;
    private static readonly string Store = Path.GetDirectoryName(LabStoreReader.DefaultStorePath)!;
    private static readonly string Definition = Path.Combine(LabStoreReader.DefaultStorePath, Lab);

    private static readonly CheckedLabStore Labs = new(LabStoreReader.DefaultStorePath, LabTrustChecker.CreateOpener(LabStoreReader.DefaultStorePath));
    private static readonly WorkerHost Worker = new();
    private static readonly JobHost Jobs = new(Worker, Labs);

    private readonly string _root = $@"C:\live-{Guid.NewGuid():N}"[..16];
    private string Machines => Path.Combine(_root, "AutomatedLab-VMs");

    public async Task InitializeAsync()
    {
        try { await PrepareAsync(); }
        catch
        {
            await DisposeAsync(); // xUnit does not when this fails, and the next test would find a second machine with this name
            throw;
        }
    }

    /// <summary>A lab store with the rights that Windows gives it, as after using only AutomatedLab: everybody can read it and add a lab.</summary>
    private async Task PrepareAsync()
    {
        new FolderTree(LabFolderKind.Machines).Create(Machines);
        WriteDefinition();

        var disk = Path.Combine(Machines, Machine, $"{Machine}.vhdx");
        await RealHost.AskAsync($"""
            $null = New-Item '{Path.GetDirectoryName(disk)}' -ItemType Directory
            $null = New-VHD -Path '{disk}' -SizeBytes 1GB -Dynamic
            $null = New-VM -Name {Machine} -Path '{Machines}' -Generation 2 -MemoryStartupBytes 512MB -VHDPath '{disk}'
            """);

        SecureStateRoot.Ensure();
        WorkProfile.Use(WorkProfileFolder.Prepare(State));
        await LabFolderLiveTests.ApplyAsync(await new HostSetup(Runner).BuildPlanAsync(HostSetup.AllowLabRemoting), new HostSetupExecutor(Runner), output);
    }

    public Task DisposeAsync() => RealHost.AskAsync($$"""
        $ErrorActionPreference = 'Continue'
        Get-VM | Where-Object { $_.Name -like '{{Lab}}-*' } | ForEach-Object { if ($_.State -ne 'Off') { Stop-VM -VM $_ -TurnOff -Force }; Remove-VM -VM $_ -Force }
        Remove-Item '{{_root}}', '{{Store}}', '{{State}}*' -Recurse -Force
        Get-LocalUser | Where-Object { $_.Name -like 'live-*' } | Remove-LocalUser
        exit 0
        """);

    /// <summary>What AutomatedLab has written for a lab on another computer, with one of its machines and another name.</summary>
    private void WriteDefinition()
    {
        Directory.CreateDirectory(Definition);
        foreach (var file in (string[])["Lab.xml", "Machines.xml", "Disks.xml", "lab2-dc01.xml"])
        {
            var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "lab2", file));
            var content = XDocument.Parse(text.Replace("lab2", Lab).Replace(@"D:\AutomatedLab-VMs", Machines));
            content.Descendants("Machine").Where(m => (string?)m.Element("Name") != Machine).Remove();
            content.Save(Path.Combine(Definition, file.Replace("lab2", Lab)));
        }
    }

    /// <summary>Everybody can make a lab, for example one in Azure, and it belongs to him then.</summary>
    [ThrowawayHostFact]
    public async Task ALabOfSomebodyElse_IsUsed_OnceItIsTakenOver()
    {
        var other = await AddUserAsync("live-other");
        await RealHost.AskAsync($$"""
            $null = icacls '{{Definition}}' /grant '*{{other}}:(OI)(CI)F' /t
            $null = icacls '{{Definition}}' /setowner '*{{other}}' /t
            """);
        Assert.NotEmpty(FindRightsOf(other, Definition));
        await AssertRefusedAsync();

        Assert.Equal([ProtectStore, TakeOver], await FixDefinitionsAsync());

        await AssertJobsWorkAsync();
        AssertTheNextStartKeepsTheProfile();
    }

    [ThrowawayHostFact]
    public Task AfterTheUserLookedIntoTheFolders_JobsWork_OnceTheLabsAreProtected() =>
        AssertJobsWorkAfterALookAsync(WindowsIdentity.GetCurrent().User!.Value, ProtectStore);

    [ThrowawayHostFact]
    public async Task AfterAnotherAdministratorLookedIntoTheFolders_JobsWork_OnceTheLabIsTakenOver() =>
        await AssertJobsWorkAfterALookAsync(await AddUserAsync("live-admin", isAdministrator: true), ProtectStore, TakeOver);

    /// <summary>AutomatedLab logs the parameters of its commands, also the passwords in them. Programs of the user must not find that log.</summary>
    [ThrowawayHostFact]
    public async Task APasswordThatAutomatedLabLogs_IsNotInTheProfileOfTheUser()
    {
        var (started, password) = (DateTime.UtcNow, $"Aa1!{Guid.NewGuid():N}");
        await RunAsync("RunScript", ("description", "Live check"), ("importAutomatedLab", "true"), ("script", $$"""
            try { Add-LabDomainDefinition -Name contoso.com -AdminUser Install -AdminPassword '{{password}}' }
            catch { "As expected, there is no lab to add it to: $($_.Exception.Message)" }
            Wait-PSFMessage
            """));

        IReadOnlyList<string> FindIn(string folder) =>
        [
            .. new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Where(f => f.LastWriteTimeUtc >= started && f.Length < 100 << 20).Select(f => f.FullName).Where(f => Contains(f, password)),
        ];

        var logs = FindIn(Path.Combine(State, WorkProfile.FolderName));
        output.WriteLine($"The password is in: {string.Join(", ", logs)}");
        Assert.NotEmpty(logs); // otherwise the next line proves nothing
        Assert.Empty(FindIn(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        AssertTheNextStartKeepsTheProfile();
    }

    private static bool Contains(string file, string text)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var content = new byte[stream.Length];
            stream.ReadExactly(content);
            return content.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0 || content.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text)) >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; } // in use by somebody else
    }

    private async Task AssertJobsWorkAfterALookAsync(string account, params string[] fixes)
    {
        Assert.Equal([ProtectStore], await FixDefinitionsAsync());
        var earlier = await RunAsync("RunScript", ("description", "Live check"), ("script", "'works'"));

        await LookIntoFoldersAsync(account);

        // This job needs no lab. The right on the state folder is taken away again when it starts.
        await RunAsync("RunScript", ("description", "Live check"), ("script", "'works'"));
        AssertStateIsKept(account);
        Assert.Contains(earlier.JobId, Jobs.ListSnapshots().Select(j => j.JobId));

        await AssertRefusedAsync();
        Assert.Equal(fixes, await FixDefinitionsAsync());
        await AssertJobsWorkAsync();

        // The same when the app starts.
        await LookIntoFoldersAsync(account);
        var start = SecureStateRoot.Ensure();
        Assert.Null(start.QuarantinedPath);
        Assert.Equal([Path.Combine(State, WorkProfile.FolderName)], start.QuarantinedChildren);
        AssertStateIsKept(account);
    }

    /// <summary>AutomatedLab deletes the folder of a machine by its path, and everything that is in it.</summary>
    [ThrowawayHostFact]
    public async Task ALab_IsRemovedWithItsMachine_OnceOnlyAdministratorsCanChangeWhatIsDeleted()
    {
        Assert.Equal([ProtectStore], await FixDefinitionsAsync());
        await RealHost.AskAsync($"$null = icacls '{Machines}' /grant '*S-1-5-32-545:(OI)(CI)M' /t");
        var folder = Path.Combine(Machines, Machine);

        var refused = await FinishAsync("RemoveLab", ("labName", Lab));
        Assert.StartsWith($"Refusing to remove '{Machine}'. '{folder}' can be changed by every user of this computer.", refused.ErrorMessage);
        Assert.True(Directory.Exists(folder));

        await LabFolderLiveTests.ApplyAsync(await new FolderPlans(Runner, State).ProtectAsync(Machines, LabFolderKind.Machines, [Lab]), new FolderPlanExecutor(Runner), output);
        await RunAsync("RemoveLab", ("labName", Lab));

        Assert.False(Directory.Exists(folder));
        Assert.False(File.Exists(Path.Combine(Definition, "Lab.xml")));
        Assert.Empty(await RealHost.AskAsync($"(Get-VM | Where-Object {{ $_.Name -eq '{Machine}' }}).Name"));
        AssertTheNextStartKeepsTheProfile();
    }

    /// <summary>
    /// What Explorer does when an administrator looks into the folders and chooses Continue: his account gets every right on
    /// each folder, and on everything in it, also on what takes no rights from its folder. Explorer itself does not ask
    /// here, because the account of the tests has every right already.
    /// </summary>
    private async Task LookIntoFoldersAsync(string account)
    {
        await RealHost.AskAsync($$"""
            foreach ($folder in '{{State}}', '{{Store}}') {
                foreach ($right in '(OI)(CI)F', 'F') { $null = icacls $folder /grant "*{{account}}:$right" /t; if ($LASTEXITCODE) { throw "icacls ended with code $LASTEXITCODE" } }
            }
            """);

        var (inState, inStore) = (FindRightsOf(account, State), FindRightsOf(account, Store));
        output.WriteLine($"Has rights now: {string.Join(", ", inState.Concat(inStore))}");
        Assert.Contains(State, inState);
        Assert.Contains(Path.Combine(Definition, "Lab.xml"), inStore);
    }

    /// <summary>Only the profile of the jobs is made again, because PowerShell loads programs from it.</summary>
    private static void AssertStateIsKept(string account)
    {
        Assert.Empty(FindRightsOf(account, State));
        Assert.All(Directory.GetDirectories(Path.GetDirectoryName(State)!, $"{Path.GetFileName(State)}.untrusted-*"),
            aside => Assert.Equal([WorkProfile.FolderName], Directory.GetFileSystemEntries(aside).Select(Path.GetFileName)));
        Assert.All(WorkProfile.FoldersIn(Path.Combine(State, WorkProfile.FolderName)), folder => Assert.True(Directory.Exists(folder), folder));
    }

    /// <summary>
    /// AutomatedLab and its modules write into the profile of the jobs. If the user could change one of these files, the app would
    /// make the profile again at every start, and say so.
    /// </summary>
    private void AssertTheNextStartKeepsTheProfile()
    {
        var written = Directory.GetFiles(Path.Combine(State, WorkProfile.FolderName), "*", SearchOption.AllDirectories);
        output.WriteLine($"In the profile of the jobs: {string.Join(", ", written)}");
        Assert.NotEmpty(written); // otherwise the rest proves nothing

        var start = SecureStateRoot.Ensure();
        Assert.Null(start.QuarantinedPath);
        Assert.Empty(start.QuarantinedChildren);
    }

    /// <summary>What in a folder an account owns or has a right on.</summary>
    private static IReadOnlyList<string> FindRightsOf(string account, string folder)
    {
        bool HasRights(FileSystemInfo item)
        {
            FileSystemSecurity rights = item is DirectoryInfo directory ? directory.GetAccessControl() : ((FileInfo)item).GetAccessControl();
            return rights.GetOwner(typeof(SecurityIdentifier))?.Value == account
                || rights.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(r => r.IdentityReference.Value == account);
        }

        var root = new DirectoryInfo(folder);
        return [.. root.EnumerateFileSystemInfos("*", SearchOption.AllDirectories).Prepend(root).Where(HasRights).Select(i => i.FullName)];
    }

    /// <returns>His SID.</returns>
    private static async Task<string> AddUserAsync(string name, bool isAdministrator = false) => Assert.Single(await RealHost.AskAsync($$"""
        $user = New-LocalUser -Name '{{name}}' -Password (ConvertTo-SecureString "Aa1!$([guid]::NewGuid())" -AsPlainText -Force)
        if ('{{isAdministrator}}' -eq 'True') { Add-LocalGroupMember -SID 'S-1-5-32-544' -Member $user }
        $user.SID.Value
        """));

    // ---- how the app does it ----

    /// <summary>Applies what Capabilities offers for the lab definitions, one after the other, until they are ready.</summary>
    /// <returns>What it offered.</returns>
    private async Task<IReadOnlyList<string>> FixDefinitionsAsync()
    {
        var plans = new FolderPlans(Runner, State);
        var done = new List<string>();
        while (true)
        {
            var labs = Labs.ReadAllLabs();
            var report = FolderReadiness.Definitions(FolderTree.Inspect(Store, LabFolderKind.Definitions, CancellationToken.None),
                [.. labs.Select(l => l.Name)], [.. labs.Where(l => l.ParseError is not null).Select(l => l.Name)], plans);
            output.WriteLine($"Capabilities: {report.State}. {report.Summary} It offers: {string.Join(", ", report.Fixes.Select(f => f.Title))}");

            if (report.Fixes.Count == 0)
            {
                Assert.Equal(ReadinessState.Ready, report.State);
                return done;
            }

            Assert.True(done.Count < 5, "It offers the same again and again.");
            done.Add(report.Fixes[0].Title);
            await LabFolderLiveTests.ApplyAsync(await report.Fixes[0].BuildPlanAsync(CancellationToken.None), new FolderPlanExecutor(Runner), output);
        }
    }

    private async Task AssertRefusedAsync()
    {
        var problem = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync("CheckpointLab", ("labName", Lab), ("checkpointName", "refused")));
        output.WriteLine($"Refused: {problem.Message}");
        Assert.Contains("is not used, because somebody besides administrators can change it", problem.Message);
    }

    private async Task AssertJobsWorkAsync()
    {
        await RunAsync("CheckpointLab", ("labName", Lab), ("checkpointName", "job"));
        Assert.Equal(["job"], await RealHost.AskAsync($"(Get-VMSnapshot -VMName {Machine}).Name"));

        // This job waits for Windows in the machine, so it is cancelled as soon as the machine runs.
        var start = await StartAsync("StartLabVM", ("labName", Lab), ("machineName", Machine));
        var state = "";
        for (var i = 0; i < 60 && state != "Running" && Jobs.GetSnapshot(start).IsRunning; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            state = Assert.Single(await RealHost.AskAsync($"(Get-VM -Name {Machine}).State.ToString()"));
        }
        await Jobs.CancelAsync(start);

        WriteLog(start);
        Assert.Equal(("Running", JobStatus.Cancelled), (state, Jobs.GetSnapshot(start).Status));
    }

    private static Task<string> StartAsync(string command, params (string Name, string Value)[] parameters)
    {
        var all = parameters.ToDictionary(p => p.Name, p => (object?)p.Value);
        all["folders"] = new { labSources = "", machines = @"D:\AutomatedLab-VMs" };
        return Jobs.StartJobAsync(command, all, Access);
    }

    /// <summary>Starts a job and waits until it has succeeded.</summary>
    private async Task<JobSnapshot> RunAsync(string command, params (string Name, string Value)[] parameters)
    {
        var job = await FinishAsync(command, parameters);
        Assert.True(job.Status == JobStatus.Succeeded, $"{job.Title}: {job.Status}. {job.ErrorMessage}");
        return job;
    }

    /// <summary>Starts a job and waits until it ends.</summary>
    private async Task<JobSnapshot> FinishAsync(string command, params (string Name, string Value)[] parameters)
    {
        var id = await StartAsync(command, parameters);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try { await foreach (var _ in Jobs.FollowAsync(id, limit.Token)) { } }
        finally { WriteLog(id); }

        return Jobs.GetSnapshot(id);
    }

    private void WriteLog(string id)
    {
        foreach (var record in new JobLogReader(Worker.GetJobLogPath(id)).ReadAll())
            output.WriteLine($"  {record.Type} {record.Level} {record.Command}{record.Message} {record.Details}".TrimEnd());
    }
}
