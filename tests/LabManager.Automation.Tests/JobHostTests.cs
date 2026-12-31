using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using LabManager.Automation.Protocol;
using LabManager.Core.Capabilities;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.Automation.Tests;

/// <summary>Labs that are only in memory.</summary>
internal sealed class FakeLabs(params Lab[] labs) : ILabStore
{
    public string StorePath => "";

    public IReadOnlyList<Lab> ReadAllLabs() => labs;
}

/// <summary>Marks a test that needs an elevated token (it sets Administrators-only ACLs).</summary>
public sealed class ElevatedFactAttribute : FactAttribute
{
    public static bool IsElevated =>
        OperatingSystem.IsWindows() &&
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public ElevatedFactAttribute()
    {
        if (!IsElevated) Skip = "Needs an elevated Windows session.";
    }
}

/// <summary>
/// The real job machinery: a detached powershell.exe per job, its log, cancel and
/// interruption. Jobs run RunScript with importAutomatedLab=false, so nothing here
/// imports AutomatedLab or touches Hyper-V or any lab; state lives in a temp directory.
/// </summary>
public class JobHostTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private readonly string _stateDirectory =
        Path.Combine(Path.GetTempPath(), "labman-job-tests", Guid.NewGuid().ToString("N"));

    private static readonly IAccessPolicy Allowed = new FixedAccess(AccessLevel.Manage);

    private readonly WorkerHost _host;
    private readonly JobHost _jobs;

    public JobHostTests()
    {
        if (ElevatedFactAttribute.IsElevated) SecureStateRoot.Ensure(_stateDirectory);
        _host = new WorkerHost(_stateDirectory, Path.Combine(AppContext.BaseDirectory, "Worker", "worker.ps1"));
        _jobs = new JobHost(_host, new FakeLabs(new Lab { Name = "not a valid name!", DirectoryPath = "" }));
    }

    public void Dispose()
    {
        foreach (var job in _jobs.ListSnapshots().Where(j => j.IsRunning))
            try { Process.GetProcessById(job.Pid).Kill(true); } catch (Exception) { }

        try { Directory.Delete(_stateDirectory, recursive: true); } catch (Exception) { }
    }

    private static Dictionary<string, object?> Script(string script, string description = "test") => new()
    {
        ["script"] = script, ["description"] = description, ["importAutomatedLab"] = false,
    };

    private static async Task<List<WorkerRecord>> FollowAllAsync(IAsyncEnumerable<WorkerRecord> follow)
    {
        var records = new List<WorkerRecord>();
        using var cts = new CancellationTokenSource(Limit);
        await foreach (var record in follow.WithCancellation(cts.Token)) records.Add(record);
        return records;
    }

    [ElevatedFact]
    public async Task ARunScriptJob_StreamsLevelsAndReturnsItsOutputAsJson()
    {
        var jobId = await _jobs.StartJobAsync("RunScript", Script(
            "Write-Warning 'careful'; Write-Host 'hello'; [pscustomobject]@{ a = 1; b = 'x' }; 42"), Allowed);

        var records = await FollowAllAsync(_jobs.FollowAsync(jobId));

        Assert.Equal(WorkerRecordType.JobStarted, records[0].Type);
        Assert.Contains(records, r => r.Type == WorkerRecordType.Log && r.Level == "Warning" && r.Message == "careful");
        Assert.Contains(records, r => r.Type == WorkerRecordType.Log && r.Level == "Info" && r.Message == "hello");

        var result = records[^1];
        Assert.Equal(WorkerRecordType.Result, result.Type);

        var data = result.Data!.Value;
        Assert.Equal(2, data.GetProperty("objectCount").GetInt32());
        Assert.False(data.GetProperty("truncated").GetBoolean());

        using var output = JsonDocument.Parse(data.GetProperty("outputJson").GetString()!);
        Assert.Equal(1, output.RootElement[0].GetProperty("a").GetInt32());
        Assert.Equal(42, output.RootElement[1].GetInt32());

        Assert.Equal(JobStatus.Succeeded, _jobs.GetSnapshot(jobId).Status);
    }

    /// <summary>The app reads the log again and again while it starts a job. A locked one looked like a job that did not start.</summary>
    [ElevatedFact]
    public async Task TheLogOfAJob_CanBeReadAtAnyTime()
    {
        using var finished = new CancellationTokenSource();
        var reading = Task.Run(() =>
        {
            while (!finished.IsCancellationRequested)
                foreach (var jobId in _host.GetKnownJobIds()) new JobLogReader(_host.GetJobLogPath(jobId)).ReadAll();
        });

        await FollowAllAsync(_jobs.FollowAsync(await _jobs.StartJobAsync("RunScript", Script("'x'"), Allowed)));
        await finished.CancelAsync();
        await reading;
    }

    [ElevatedFact]
    public async Task TheFirstRecord_CarriesPidProcessStartAndOnlyTheDescriptionAndScript()
    {
        var jobId = await _jobs.StartJobAsync("RunScript", Script("'x'", "list things"), Allowed);
        var records = await FollowAllAsync(_jobs.FollowAsync(jobId));

        var started = records[0];
        Assert.Equal("RunScript", started.Command);
        Assert.True(started.Pid > 0);
        Assert.NotNull(started.ProcessStart);

        var parameters = started.Parameters!.Value;
        Assert.Equal("list things", parameters.GetProperty("description").GetString());
        Assert.Equal("'x'", parameters.GetProperty("script").GetString());
        Assert.False(parameters.TryGetProperty("importAutomatedLab", out _));
    }

    [ElevatedFact]
    public async Task AFailingScript_EndsAsFailedWithItsMessage()
    {
        var jobId = await _jobs.StartJobAsync("RunScript", Script("throw 'boom'"), Allowed);
        var records = await FollowAllAsync(_jobs.FollowAsync(jobId));

        Assert.Equal(WorkerRecordType.Error, records[^1].Type);
        Assert.Contains("boom", records[^1].Message);

        var snapshot = _jobs.GetSnapshot(jobId);
        Assert.Equal(JobStatus.Failed, snapshot.Status);
        Assert.Contains("boom", snapshot.ErrorMessage);
    }

    [ElevatedFact]
    public async Task TheRequestFile_IsDeletedOnceRead_AndTheDirectoryIsAdministratorsAndSystemOnly()
    {
        var jobId = await _jobs.StartJobAsync("RunScript", Script("'x'"), Allowed);
        await FollowAllAsync(_jobs.FollowAsync(jobId));

        Assert.Empty(Directory.GetFiles(_jobs.RequestDirectory));

        var security = new DirectoryInfo(_jobs.RequestDirectory).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected, "The request directory must not inherit permissions.");

        var allowed = new[]
        {
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
        };

        var principals = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(r => (SecurityIdentifier)r.IdentityReference)
            .Distinct()
            .ToList();

        Assert.NotEmpty(principals);
        Assert.All(principals, p => Assert.Contains(p, allowed));
    }

    [ElevatedFact]
    public async Task ASecretInTheRequest_NeverReachesTheJobLog()
    {
        const string secret = "S3cret-Pa55-word!";

        // The job logs its start and then ends at the name of the lab. Before that, where AutomatedLab is not installed or
        // may not connect to machines.
        var jobId = await _jobs.StartJobAsync("StartLab", new Dictionary<string, object?>
        {
            ["labName"] = "not a valid name!",
            ["installationPassword"] = secret,
        }, Allowed);

        var records = await FollowAllAsync(_jobs.FollowAsync(jobId));

        var log = await File.ReadAllTextAsync(_host.GetJobLogPath(jobId));
        Assert.DoesNotContain(secret, log);
        Assert.False(records[0].Parameters!.Value.TryGetProperty("installationPassword", out _));
        Assert.Equal(WorkerRecordType.Error, records[^1].Type);
        Assert.Matches("not a valid lab name|AutomatedLab is not installed|remoting to lab machines is not set up", records[^1].Message);
    }

    [ElevatedFact]
    public async Task CancellingARunningJob_StopsItsProcessAndRecordsCancelled()
    {
        var jobId = await _jobs.StartJobAsync("RunScript", Script("Start-Sleep -Seconds 120"), Allowed);

        var running = _jobs.GetSnapshot(jobId);
        Assert.Equal(JobStatus.Running, running.Status);
        var pid = running.Pid;

        await _jobs.CancelAsync(jobId);

        Assert.Equal(JobStatus.Cancelled, _jobs.GetSnapshot(jobId).Status);
        Assert.False(ProcessIdentity.IsSame(pid, running.ProcessStart, "powershell"), "The job process is still alive.");

        var records = await FollowAllAsync(_jobs.FollowAsync(jobId));
        Assert.Equal(WorkerRecordType.Cancelled, records[^1].Type);
    }

    [ElevatedFact]
    public async Task AJobProcessKilledFromOutside_IsReportedInterrupted()
    {
        var jobId = await _jobs.StartJobAsync("RunScript", Script("Start-Sleep -Seconds 120"), Allowed);
        var running = _jobs.GetSnapshot(jobId);

        using (var process = Process.GetProcessById(running.Pid))
        {
            process.Kill(true);
            await process.WaitForExitAsync().WaitAsync(Limit);
        }

        Assert.Equal(JobStatus.Interrupted, _jobs.GetSnapshot(jobId).Status);

        // Following it ends instead of waiting forever.
        var records = await FollowAllAsync(_jobs.FollowAsync(jobId));
        Assert.DoesNotContain(records, r => r.IsTerminal);

        // Cancelling something that is already gone changes nothing.
        await _jobs.CancelAsync(jobId);
        Assert.Equal(JobStatus.Interrupted, _jobs.GetSnapshot(jobId).Status);
    }

    /// <summary>An update of AutomatedLab, for example: the processes of a lab job would take what is there of the new one.</summary>
    [Fact]
    public async Task APlanThatRunsAlone_DoesNotStartBesideAnotherJob_AndNoneStartsBesideIt()
    {
        var jobs = new JobHost(_host, new FakeLabs(), (_, _) => true, new PlanRunnerProcess("not-started.exe"), new PlainStateFiles());
        var plan = Review();
        var alone = plan with { Title = "Update AutomatedLab", Scope = "host:setup", RunsAlone = true };
        Directory.CreateDirectory(_host.JobDirectory);

        void SaysItRuns(object parameters) => File.WriteAllText(_host.GetJobLogPath(Guid.NewGuid().ToString()),
            JsonSerializer.Serialize(new { type = "jobStarted", command = "RunScript", pid = 4242, parameters }) + "\n");
        static async Task<string> RefusalAsync(Task<string> start) => (await Assert.ThrowsAsync<InvalidOperationException>(() => start)).Message;

        SaysItRuns(new { });
        Assert.Contains("while a job is running", await RefusalAsync(jobs.StartPlanJobAsync(alone, new PlanApproval(alone.Id), Allowed)));

        SaysItRuns(new { plan = new { runsAlone = true } });
        Assert.Contains("no other job can run", await RefusalAsync(jobs.StartPlanJobAsync(plan, new PlanApproval(plan.Id), Allowed)));
        Assert.Contains("no other job can run", await RefusalAsync(jobs.StartJobAsync("RunScript", Script("1"), Allowed)));
    }

    [Fact]
    public async Task JobsAndTheWorker_RefuseUntilTheStateRootHasPassedTheFullCheck()
    {
        var unvetted = Path.Combine(Path.GetTempPath(), "labman-unvetted", Guid.NewGuid().ToString("N"));
        var host = new WorkerHost(unvetted, Path.Combine(AppContext.BaseDirectory, "Worker", "worker.ps1"));
        var jobs = new JobHost(host, new FakeLabs());

        Assert.False(SecureStateRoot.IsVetted(unvetted));
        await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.StartJobAsync("RunScript", Script("1"), Allowed));
        Assert.Throws<InvalidOperationException>(() => host.StartWorker());
        Assert.False(Directory.Exists(unvetted), "A refused start must not create anything.");
    }

    [Fact]
    public async Task AJob_NeedsManageOnTheAreaItChanges_AndAScriptHasItsOwnArea()
    {
        var noLabs = new FixedAccess(AccessLevel.Manage, (CapabilityArea.Labs, AccessLevel.View));
        var noScripts = new FixedAccess(AccessLevel.Manage, (CapabilityArea.HostScripts, AccessLevel.View));

        foreach (var command in JobHost.LongCommands)
        {
            var refused = await Assert.ThrowsAsync<AccessDeniedException>(
                () => _jobs.StartJobAsync(command, new Dictionary<string, object?>(), command == "RunScript" ? noScripts : noLabs));
            Assert.Contains("set to View", refused.Message);
        }

        Assert.Empty(_jobs.ListSnapshots());
    }

    /// <summary>What the user saw before an Azure job: two resources, one of which costs money.</summary>
    private static ChangePlan Review(params string[] blockers) => new()
    {
        Id = Guid.NewGuid(), Kind = "azure.lab", Areas = [CapabilityArea.Azure, CapabilityArea.Labs], Scope = "azure-lab:azlab1", Title = "Deploy 'azlab1'",
        Steps =
        [
            new ChangeStep
            {
                Id = "create:azlab1", Action = ChangeAction.Create, Resource = new("Resource group", "azlab1"), Title = "Create the resource group",
                IsDestructive = false, IsReversible = true,
            },
        ],
        Blockers = blockers, CreatedAt = DateTimeOffset.UtcNow,
    };

    [Theory]
    [InlineData("DeployAzureLab")]
    [InlineData("InstallAzureLab")]
    [InlineData("ModifyAzureLab")]
    [InlineData("RemoveAzureLab")]
    public async Task AnAzureLabJob_NeedsManageOnAzureToo_AndTheReviewedPlan(string command)
    {
        var onlyLabs = new FixedAccess(AccessLevel.Manage, (CapabilityArea.Azure, AccessLevel.View));
        var nothing = new Dictionary<string, object?>();
        var review = Review();

        foreach (var start in new[]
                 {
                     () => _jobs.StartJobAsync(command, nothing, onlyLabs),
                     () => _jobs.StartReviewedJobAsync(command, nothing, review, new PlanApproval(review.Id), onlyLabs),
                 })
            Assert.Equal(CapabilityArea.Azure, (await Assert.ThrowsAsync<AccessDeniedException>(start)).Area);

        var blocked = Review("The region has no quota.");
        var refusals = new[]
        {
            (await Assert.ThrowsAsync<InvalidOperationException>(() => _jobs.StartJobAsync(command, nothing, Allowed))).Message,
            (await Assert.ThrowsAsync<InvalidOperationException>(() => _jobs.StartReviewedJobAsync(command, nothing, review, new PlanApproval(Guid.NewGuid()), Allowed))).Message,
            (await Assert.ThrowsAsync<InvalidOperationException>(() => _jobs.StartReviewedJobAsync(command, nothing, blocked, new PlanApproval(blocked.Id), Allowed))).Message,
        };

        Assert.Contains("only starts after a review", refusals[0]);
        Assert.Contains("changed after it was reviewed", refusals[1]);
        Assert.Contains("The region has no quota.", refusals[2]);
        Assert.Empty(_jobs.ListSnapshots());
    }

    [Theory]
    [InlineData("DeployAzureLab", "Deploy azlab1")]
    [InlineData("InstallAzureLab", "Install azlab1")]
    [InlineData("ModifyAzureLab", "Add machines to azlab1")]
    [InlineData("RemoveAzureLab", "Remove azlab1")]
    public async Task OneJobAtATime_ChangesAnAzureLab(string running, string title)
    {
        var jobs = new JobHost(_host, new FakeLabs(), (_, _) => true);
        Directory.CreateDirectory(_host.JobDirectory);
        File.WriteAllText(_host.GetJobLogPath(Guid.NewGuid().ToString()),
            $$$"""{"type":"jobStarted","command":"{{{running}}}","pid":4242,"parameters":{"labName":"azlab1","scope":"azure-lab:azlab1"}}""" + "\n");

        var review = Review();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => jobs.StartReviewedJobAsync("RemoveAzureLab", new Dictionary<string, object?>(), review, new PlanApproval(review.Id), Allowed));

        Assert.Contains($"'{title}' is still running", refused.Message);
    }

    // ---- the definition of the lab ----

    /// <summary>Every command that works on a lab.</summary>
    public static TheoryData<string> LabCommands => [.. JobHost.LongCommands.Where(c => c != "RunScript")];

    private static Lab Lab1(string? trustProblem = null) => new() { Name = "lab1", DirectoryPath = @"C:\Labs\lab1", TrustProblem = trustProblem };

    /// <summary>The last thing before a job starts, so it says that nothing else stood in the way.</summary>
    private const string OnlyTheStateFolder = "has not been verified as secure";

    /// <summary>Why a job on lab1 does not start. Its state folder was never checked, so no job can start here.</summary>
    private static async Task<string> RefusalAsync(string command, params Lab[] labs)
    {
        var host = new WorkerHost(Path.Combine(Path.GetTempPath(), "labman-unvetted", Guid.NewGuid().ToString("N")), Path.Combine(AppContext.BaseDirectory, "Worker", "worker.ps1"));
        var jobs = new JobHost(host, new FakeLabs(labs));
        var parameters = new Dictionary<string, object?> { ["labName"] = "LAB1" };
        var review = Review();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => JobHost.AzureCommands.Contains(command)
            ? jobs.StartReviewedJobAsync(command, parameters, review, new PlanApproval(review.Id), Allowed)
            : jobs.StartJobAsync(command, parameters, Allowed));
        return refused.Message;
    }

    [Theory]
    [MemberData(nameof(LabCommands))]
    public async Task NoJobStarts_ForALabWhoseDefinitionOthersCanChange(string command)
    {
        const string owner = "it is owned by S-1-5-21-1-2-3-1001";

        Assert.StartsWith($"The definition of lab 'lab1' is not used, because somebody besides administrators can change it. Lab.xml: {owner}. Open Capabilities",
            await RefusalAsync(command, Lab1($"Lab.xml: {owner}; Machines.xml: {owner}")));
        Assert.Contains(OnlyTheStateFolder, await RefusalAsync(command, Lab1()));
    }

    [Theory]
    [MemberData(nameof(LabCommands))]
    public async Task OnlyANewDeployment_StartsWithoutADefinition(string command) =>
        Assert.Contains(command is "DeployLab" or "DeployAzureLab" ? OnlyTheStateFolder : "There is no definition of 'LAB1' any more.", await RefusalAsync(command));

    [Fact]
    public async Task OnlyJobCommands_CanBeStartedAsJobs()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => _jobs.StartJobAsync("Ping", new Dictionary<string, object?>(), Allowed));
    }

    [Fact]
    public void InterruptedJobs_DoNotCountAsRunning()
    {
        // An old log from before the job model has no pid: it must not block updates.
        Directory.CreateDirectory(_host.JobDirectory);
        File.WriteAllText(_host.GetJobLogPath(Guid.NewGuid().ToString()),
            """{"type":"jobStarted","command":"InstallLab"}""" + "\n");

        Assert.Equal(0, _jobs.CountRunningJobs());
        Assert.Equal(JobStatus.Interrupted, _jobs.ListSnapshots().Single().Status);
    }

    [Fact]
    public void AJobThatWasReadBefore_IsReadAgainWhenItsProcessEnds_AndWhenItsLogGrows()
    {
        var alive = true;
        var jobs = new JobHost(_host, new FakeLabs(), (_, _) => alive);
        var jobId = Guid.NewGuid().ToString();
        Directory.CreateDirectory(_host.JobDirectory);
        File.WriteAllText(_host.GetJobLogPath(jobId), """{"type":"jobStarted","command":"InstallLab","pid":4242}""" + "\n");

        Assert.Equal(JobStatus.Running, jobs.GetSnapshot(jobId).Status);

        alive = false;
        Assert.Equal(JobStatus.Interrupted, jobs.GetSnapshot(jobId).Status);

        File.AppendAllText(_host.GetJobLogPath(jobId), """{"type":"result"}""" + "\n");
        Assert.Equal(JobStatus.Succeeded, jobs.GetSnapshot(jobId).Status);
    }

    [Theory]
    [InlineData("DeployLab")]
    [InlineData("InstallLab")]
    [InlineData("StartLab")]
    [InlineData("StopLab")]
    [InlineData("StartLabVM")]
    [InlineData("StopLabVM")]
    [InlineData("RemoveLab")]
    [InlineData("CheckpointLab")]
    [InlineData("RestoreLabCheckpoint")]
    [InlineData("RemoveLabCheckpoint")]
    [InlineData("ExportLab")]
    [InlineData("RunScript")]
    [InlineData("ModifyLab")]
    public void EveryContractCommand_IsAJobCommand(string command) =>
        Assert.Contains(command, JobHost.LongCommands);

    [Fact]
    public void JobIds_MustBeGuids()
    {
        Assert.True(JobHost.IsValidJobId(Guid.NewGuid().ToString()));
        Assert.False(JobHost.IsValidJobId("..\\..\\evil"));
        Assert.False(JobHost.IsValidJobId(""));
        Assert.False(JobHost.IsValidJobId(null));
    }
}
