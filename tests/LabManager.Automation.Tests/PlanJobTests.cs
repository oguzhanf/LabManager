using System.Diagnostics;
using System.Text.Json;
using LabManager.Automation.Protocol;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;

namespace LabManager.Automation.Tests;

/// <summary>
/// Plan jobs with real, detached processes: this test assembly started as a program (see <see cref="Program"/>).
/// The plans only create files in a temp folder, so nothing here touches Hyper-V, the network or Azure.
/// </summary>
public class PlanJobTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private readonly string _base = Path.Combine(Path.GetTempPath(), "labman-plan-tests", Guid.NewGuid().ToString("N"));
    private readonly string _world;
    private readonly WorkerHost _host;
    private readonly JobHost _jobs;

    public PlanJobTests()
    {
        _world = Directory.CreateDirectory(Path.Combine(_base, "world")).FullName;
        var state = Directory.CreateDirectory(Path.Combine(_base, "state")).FullName;

        _host = new WorkerHost(state);
        _jobs = NewJobHost();
    }

    public void Dispose()
    {
        foreach (var job in _jobs.ListSnapshots().Where(j => j.IsRunning))
            try { Process.GetProcessById(job.Pid).Kill(true); } catch (Exception) { }

        try { Directory.Delete(_base, recursive: true); } catch (Exception) { }
    }

    /// <summary>dotnet.exe of the runtime these tests run on, so no machine-wide .NET 10 is needed.</summary>
    internal static readonly string DotnetPath = Path.GetFullPath(
        Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..", "dotnet.exe"));

    private static PlanRunnerProcess Runner(params string[] extra) =>
        new(DotnetPath, [typeof(PlanJobTests).Assembly.Location, .. extra]);

    /// <summary>A new one stands for the app after a restart: it knows only what is on disk.</summary>
    private JobHost NewJobHost(TimeSpan? cancelGrace = null) =>
        new(_host, new FakeLabs(), null, Runner(), new PlainStateFiles()) { PlanCancelGrace = cancelGrace ?? TimeSpan.FromSeconds(30) };

    private static readonly IAccessPolicy Allowed = new FixedAccess(AccessLevel.Manage);

    private ChangePlan Plan(Func<FolderPlan, FolderPlan>? configure = null, string scope = "test:one", bool withSecret = false)
    {
        var payload = new FolderPlan { Folder = _world };

        return new ChangePlan
        {
            Id = Guid.NewGuid(),
            Kind = FolderExecutor.Kind,
            Areas = [CapabilityArea.Network],
            Scope = scope,
            Title = "Create three files",
            CreatedAt = DateTimeOffset.UtcNow,
            Payload = PlanJson.ToElement(configure?.Invoke(payload) ?? payload),
            Secrets = withSecret ? [new PlanSecret("key", "Shared key")] : [],
            Steps = new[] { "a", "b", "c" }.Select(name => new ChangeStep
            {
                Id = $"file:{name}",
                Action = ChangeAction.Create,
                Resource = new PlanResource("File", name),
                Title = $"Create {name}",
                IsDestructive = false,
                IsReversible = true,
            }).ToList(),
        };
    }

    private Task<string> StartAsync(ChangePlan plan, IReadOnlyDictionary<string, string>? secrets = null, JobHost? jobs = null) =>
        (jobs ?? _jobs).StartPlanJobAsync(plan, new PlanApproval(plan.Id), Allowed, secrets);

    private static async Task<List<WorkerRecord>> FollowAsync(JobHost jobs, string jobId)
    {
        var records = new List<WorkerRecord>();
        using var cts = new CancellationTokenSource(Limit);
        await foreach (var record in jobs.FollowAsync(jobId, cts.Token)) records.Add(record);
        return records;
    }

    private PlanJobView View(string jobId) =>
        PlanJobView.FromRecords(new JobLogReader(_host.GetJobLogPath(jobId)).ReadAll(), _jobs.GetSnapshot(jobId).IsRunning)!;

    private IEnumerable<StepStatus> Statuses(string jobId) => View(jobId).Steps.Select(s => s.Status);

    private Task WaitForMessageAsync(string jobId, string message) =>
        WorkerClientFakePipeTests.WaitUntilAsync(() => View(jobId).CurrentMessage == message);

    [Fact]
    public void ProgressCountsTimeNotSteps_SoALongStepIsNotShownAsNearlyDone()
    {
        static ChangeStep Step(string id, ChangeAction action, int minutes) => new()
        {
            Id = id, Action = action, Resource = new PlanResource("Thing", id), Title = id,
            IsDestructive = false, IsReversible = true, ExpectedDuration = TimeSpan.FromMinutes(minutes),
        };
        static StepResult Result(string id, StepStatus status) => new() { StepId = id, Status = status };

        var view = new PlanJobView
        {
            Plan = Plan() with
            {
                Steps = [Step("network", ChangeAction.NoChange, 30), Step("address", ChangeAction.Create, 1), Step("gateway", ChangeAction.Create, 39)],
            },
            Steps = [Result("network", StepStatus.NoChange), Result("address", StepStatus.Applied), Result("gateway", StepStatus.Running)],
            CurrentFraction = 0.5,
        };

        Assert.Equal((1 + 39 * 0.5) / 40, view.Fraction, precision: 6);
    }

    [Fact]
    public async Task APlanRunsInItsOwnProcess_AndItsLogRebuildsThePlanAndEveryResult()
    {
        var plan = Plan();
        var jobId = await StartAsync(plan);
        var records = await FollowAsync(_jobs, jobId);

        Assert.Equal(WorkerRecordType.JobStarted, records[0].Type);
        Assert.NotEqual(Environment.ProcessId, records[0].Pid);
        Assert.Equal(WorkerRecordType.Result, records[^1].Type);

        var snapshot = _jobs.GetSnapshot(jobId);
        Assert.Equal(JobStatus.Succeeded, snapshot.Status);
        Assert.Equal("Create three files", snapshot.Title);

        var view = View(jobId);
        Assert.Equal(JsonSerializer.Serialize(plan, PlanJson.Options), JsonSerializer.Serialize(view.Plan, PlanJson.Options));
        Assert.All(view.Steps, s => Assert.Equal(StepStatus.Applied, s.Status));
        Assert.True(File.Exists(Path.Combine(_world, "c.txt")));
    }

    [Fact]
    public async Task ARunAfterAKilledProcess_CreatesWhatIsMissing_AndNothingTwice()
    {
        File.WriteAllText(Path.Combine(_world, FolderExecutor.HangFile), "");
        var plan = Plan(p => p with { HangAt = "file:c" });

        var first = await StartAsync(plan);
        await WaitForMessageAsync(first, "Waiting for the resource");

        using (var process = Process.GetProcessById(_jobs.GetSnapshot(first).Pid))
        {
            process.Kill(true);
            await process.WaitForExitAsync().WaitAsync(Limit);
        }

        Assert.Equal(JobStatus.Interrupted, _jobs.GetSnapshot(first).Status);
        Assert.Equal([StepStatus.Applied, StepStatus.Applied, StepStatus.Cancelled], Statuses(first));

        File.Delete(Path.Combine(_world, FolderExecutor.HangFile));
        var second = await StartAsync(plan);
        await FollowAsync(_jobs, second);

        Assert.Equal([StepStatus.AlreadyApplied, StepStatus.AlreadyApplied, StepStatus.Applied], Statuses(second));
        Assert.All(["a", "b", "c"], name =>
            Assert.Equal("created\n", File.ReadAllText(Path.Combine(_world, name + ".txt"))));
    }

    [Fact]
    public async Task AfterAnAppRestart_ARunningPlanIsFoundAndFollowedToItsEnd()
    {
        var hang = Path.Combine(_world, FolderExecutor.HangFile);
        File.WriteAllText(hang, "");
        var jobId = await StartAsync(Plan(p => p with { HangAt = "file:b" }));
        await WaitForMessageAsync(jobId, "Waiting for the resource");

        var restarted = NewJobHost();
        Assert.Equal(1, restarted.CountRunningJobs()); // what keeps the app from updating itself meanwhile
        Assert.Equal(0.5, View(jobId).CurrentFraction);

        var following = FollowAsync(restarted, jobId);
        File.Delete(hang);

        Assert.Equal(WorkerRecordType.Result, (await following)[^1].Type);
        Assert.Equal(0, restarted.CountRunningJobs());
    }

    [Fact]
    public async Task ACancelledPlan_StopsItself_AndRecordsWhichStepsAreDone()
    {
        File.WriteAllText(Path.Combine(_world, FolderExecutor.HangFile), "");
        var jobId = await StartAsync(Plan(p => p with { HangAt = "file:b" }));
        await WaitForMessageAsync(jobId, "Waiting for the resource");

        await _jobs.CancelAsync(jobId);

        Assert.Equal(JobStatus.Cancelled, _jobs.GetSnapshot(jobId).Status);
        Assert.NotNull(View(jobId).Result); // written by the job itself, so it was not killed
        Assert.Equal([StepStatus.Applied, StepStatus.Cancelled, StepStatus.NotRun], Statuses(jobId));
        await WorkerClientFakePipeTests.WaitUntilAsync(() => Directory.GetFiles(_jobs.RequestDirectory).Length == 0);
    }

    [Fact]
    public async Task AJobThatIgnoresTheCancel_IsKilledAfterTheGracePeriod()
    {
        var impatient = NewJobHost(TimeSpan.FromSeconds(1));
        var jobId = await StartAsync(Plan(p => p with { IgnoreCancelAt = "file:b" }), jobs: impatient);
        await WaitForMessageAsync(jobId, "Stuck");
        var running = impatient.GetSnapshot(jobId);

        await impatient.CancelAsync(jobId);

        Assert.Equal(JobStatus.Cancelled, impatient.GetSnapshot(jobId).Status);
        Assert.False(ProcessIdentity.IsSame(running.Pid, running.ProcessStart), "The job process is still alive.");
        Assert.Empty(Directory.GetFiles(impatient.RequestDirectory));
    }

    [Fact]
    public async Task ASecret_LeavesWithTheRequestFile_AndIsHiddenWhenAnExecutorLogsIt()
    {
        const string secret = "Sh4red \"key\" + more";

        var jobId = await StartAsync(Plan(p => p with { LogSecret = true }, withSecret: true),
            new Dictionary<string, string> { ["key"] = secret });
        var records = await FollowAsync(_jobs, jobId);

        Assert.Equal(WorkerRecordType.Result, records[^1].Type);
        Assert.Contains(records, r => r.Message == $"The shared key is {PropertyChange.Hidden}, as typed.");
        Assert.Empty(Directory.GetFiles(_jobs.RequestDirectory));

        // Shared for writing, because the job may not have closed its log yet.
        using var log = new StreamReader(new FileStream(
            _host.GetJobLogPath(jobId), FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        Assert.DoesNotContain("Sh4red", await log.ReadToEndAsync());
    }

    [Fact]
    public async Task AFailingStep_EndsTheJobAsFailed_AndLeavesTheRestAlone()
    {
        var jobId = await StartAsync(Plan(p => p with { FailAt = "file:b" }));
        await FollowAsync(_jobs, jobId);

        var snapshot = _jobs.GetSnapshot(jobId);
        Assert.Equal(JobStatus.Failed, snapshot.Status);
        Assert.Equal("The quota is used up.", snapshot.ErrorMessage);
        Assert.Equal([StepStatus.Applied, StepStatus.Failed, StepStatus.NotRun], Statuses(jobId));
        Assert.False(File.Exists(Path.Combine(_world, "c.txt")));
    }

    [Fact]
    public async Task WithoutManage_NoProcessIsStarted()
    {
        var plan = Plan();

        await Assert.ThrowsAsync<AccessDeniedException>(() =>
            _jobs.StartPlanJobAsync(plan, new PlanApproval(plan.Id), new FixedAccess(AccessLevel.View)));

        Assert.Empty(_host.GetKnownJobIds());
    }

    [Fact]
    public async Task TheJobReadsTheStoredLevelItself_SoACallerThatSkipsTheCheckGetsNowhere()
    {
        new SecureAccessLevelStore(_host.StateDirectory, new PlainStateFiles())
            .Save(new Dictionary<CapabilityArea, AccessLevel> { [CapabilityArea.Network] = AccessLevel.View });

        var jobId = await StartAsync(Plan()); // this caller claims Manage
        await FollowAsync(_jobs, jobId);

        Assert.Contains("set to View", _jobs.GetSnapshot(jobId).ErrorMessage);
        Assert.Empty(Directory.GetFiles(_world));
    }

    [Fact]
    public async Task TwoPlansForTheSameScope_DoNotRunAtTheSameTime()
    {
        File.WriteAllText(Path.Combine(_world, FolderExecutor.HangFile), "");
        await StartAsync(Plan(p => p with { HangAt = "file:a" }));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(Plan()));
        Assert.Contains("still running", refused.Message);

        var other = await StartAsync(Plan(scope: "test:two"));
        Assert.Equal(WorkerRecordType.Result, (await FollowAsync(_jobs, other))[^1].Type);
    }

    [ElevatedFact]
    public async Task WithTheRealProtectedFiles_APlanRunsToItsEnd()
    {
        var state = Path.Combine(_base, "secured");
        SecureStateRoot.Ensure(state);
        var host = new WorkerHost(state);
        var jobs = new JobHost(host, new FakeLabs(), planRunner: Runner(Program.SecureSwitch));

        var jobId = await StartAsync(Plan(), jobs: jobs);
        await FollowAsync(jobs, jobId);

        Assert.Equal(JobStatus.Succeeded, jobs.GetSnapshot(jobId).Status);
        SecureStateRoot.AssertTrusted(host.GetJobLogPath(jobId));
        Assert.Empty(Directory.GetFiles(jobs.RequestDirectory));
    }

    [Fact]
    public void TheCommandLine_RoundTrips_AndIsNotConfusedWithANormalStart()
    {
        var arguments = new PlanJobArguments(Guid.NewGuid().ToString(), @"C:\state\Requests\r.json", @"C:\state");

        Assert.True(PlanJobArguments.TryParse(arguments.ToArguments(), @"C:\State\", out var parsed));
        Assert.Equal(arguments, parsed);

        Assert.False(PlanJobArguments.TryParse([], @"C:\state", out _));
        Assert.Throws<ArgumentException>(() => PlanJobArguments.TryParse([PlanJobArguments.Switch, "..\\evil"], @"C:\state", out _));
    }

    /// <summary>It would bring its own access levels, plan and approval.</summary>
    [Fact]
    public void AStateFolderFromTheCommandLine_IsRefused()
    {
        var arguments = new PlanJobArguments(Guid.NewGuid().ToString(), @"C:\other\Requests\r.json", @"C:\other").ToArguments();

        Assert.Contains(@"C:\state", Assert.Throws<ArgumentException>(() => PlanJobArguments.TryParse(arguments, @"C:\state", out _)).Message);
    }
}
