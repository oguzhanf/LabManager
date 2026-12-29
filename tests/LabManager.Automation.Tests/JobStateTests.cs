using LabManager.Automation.Protocol;

namespace LabManager.Automation.Tests;

/// <summary>Job state transitions, judged from the log plus process liveness.</summary>
public class JobStateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ProcessStart = T0.AddSeconds(-1);

    private static WorkerRecord Started(int pid = 4242, DateTimeOffset? start = null) => new()
    {
        Type = WorkerRecordType.JobStarted, Command = "DeployLab", Pid = pid,
        ProcessStart = start ?? ProcessStart, Timestamp = T0,
    };

    private static WorkerRecord Of(WorkerRecordType type, int seconds = 1, string message = "") => new()
    {
        Type = type, Message = message, Timestamp = T0.AddSeconds(seconds),
    };

    private static JobSnapshot Evaluate(Func<int, DateTimeOffset?, bool> alive, params WorkerRecord[] records) =>
        JobStateEvaluator.Evaluate("job", records, alive);

    private static readonly Func<int, DateTimeOffset?, bool> Alive = (_, _) => true;
    private static readonly Func<int, DateTimeOffset?, bool> Gone = (_, _) => false;

    [Fact]
    public void AStartedJobWithALiveProcess_IsRunning()
    {
        var job = Evaluate(Alive, Started(), Of(WorkerRecordType.Log));

        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Equal("DeployLab", job.Command);
        Assert.Null(job.Ended);
    }

    [Fact]
    public void AResultRecord_MeansSucceeded_EvenIfTheProcessIsGone()
    {
        var job = Evaluate(Gone, Started(), Of(WorkerRecordType.Result, 90));

        Assert.Equal(JobStatus.Succeeded, job.Status);
        Assert.Equal(TimeSpan.FromSeconds(90), job.Elapsed(T0.AddDays(1)));
    }

    [Fact]
    public void AnErrorRecord_MeansFailed_AndKeepsTheMessage()
    {
        var job = Evaluate(Gone, Started(), Of(WorkerRecordType.Error, 5, "disk full"));

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("disk full", job.ErrorMessage);
    }

    [Fact]
    public void ACancelledRecord_MeansCancelled()
    {
        var job = Evaluate(Gone, Started(), Of(WorkerRecordType.Cancelled, 5));

        Assert.Equal(JobStatus.Cancelled, job.Status);
    }

    [Fact]
    public void TheFirstTerminalRecordWins_SoARacingCancelCannotOverwriteAResult()
    {
        var job = Evaluate(Gone, Started(), Of(WorkerRecordType.Result, 5), Of(WorkerRecordType.Cancelled, 6));

        Assert.Equal(JobStatus.Succeeded, job.Status);
    }

    [Fact]
    public void AGoneProcessWithoutATerminalRecord_IsInterrupted()
    {
        var job = Evaluate(Gone, Started(), Of(WorkerRecordType.Log, 30));

        Assert.Equal(JobStatus.Interrupted, job.Status);
        Assert.Equal(T0.AddSeconds(30), job.Ended);
    }

    [Theory]
    [InlineData("InstallLab", """{"labName":"lab2"}""", "Install lab2", "lab2")]
    [InlineData("StopLabVM", """{"labName":"lab1","machineName":"lab1-DC1"}""", "Stop lab1-DC1", "lab1")]
    [InlineData("RunScript", """{"description":"Restart DNS"}""", "Script: Restart DNS", "")]
    [InlineData("InstallLab", "{}", "InstallLab", "")] // an old log without parameters
    [InlineData("FutureCommand", """{"labName":"lab1"}""", "FutureCommand", "lab1")]
    public void AWorkerJob_IsNamedInTheUsersWords_AndKnowsItsLab(string command, string parameters, string title, string lab)
    {
        var job = Evaluate(Alive, Started() with
        {
            Command = command, Parameters = System.Text.Json.JsonDocument.Parse(parameters).RootElement,
        });

        Assert.Equal((title, lab), (job.Title, job.LabName));
    }

    [Fact]
    public void LivenessIsAskedWithBothThePidAndTheRecordedStartTime()
    {
        (int, DateTimeOffset?)? asked = null;

        Evaluate((pid, start) => { asked = (pid, start); return true; }, Started(pid: 77));

        Assert.Equal((77, ProcessStart), asked);
    }

    [Fact]
    public void AReusedPid_IsNotTreatedAsTheJobStillRunning()
    {
        // The pid exists, but the process now owning it started at a different time.
        bool Identity(int pid, DateTimeOffset? start) => pid == 4242 && start == ProcessStart.AddHours(5);

        var job = Evaluate(Identity, Started(pid: 4242), Of(WorkerRecordType.Log));

        Assert.Equal(JobStatus.Interrupted, job.Status);
    }

    [Fact]
    public void AnOldLogWithoutAPid_IsInterruptedNotRunning()
    {
        var old = new WorkerRecord { Type = WorkerRecordType.JobStarted, Command = "InstallLab", Timestamp = T0 };

        var job = Evaluate(Alive, old, Of(WorkerRecordType.Progress));

        Assert.Equal(JobStatus.Interrupted, job.Status);
    }

    [Fact]
    public void ALogWithNoRecordsAtAll_IsInterruptedNotACrash()
    {
        var job = Evaluate(Alive);

        Assert.Equal(JobStatus.Interrupted, job.Status);
        Assert.Equal("Job", job.Command);
    }

    [Fact]
    public void ARunningJobsElapsedTimeRunsToNow()
    {
        var job = Evaluate(Alive, Started());

        Assert.Equal(TimeSpan.FromMinutes(5), job.Elapsed(T0.AddMinutes(5)));
    }

    [Fact]
    public void TheLatestProgressRecord_IsKept()
    {
        var job = Evaluate(Alive, Started(),
            new WorkerRecord { Type = WorkerRecordType.Progress, Stage = "VMs", StageIndex = 3, StageCount = 8 },
            new WorkerRecord { Type = WorkerRecordType.Progress, Stage = "Domains", StageIndex = 4, StageCount = 8 });

        Assert.Equal("Domains", job.LatestProgress!.Stage);
    }

    [Fact]
    public void JobStartedRecords_ParsePidProcessStartAndSanitisedParameters()
    {
        var record = WorkerRecordParser.TryParse(
            """{"type":"jobStarted","jobId":"j","command":"RunScript","pid":99,"processStart":"2026-12-02T09:59:59.0000000Z","parameters":{"description":"x"},"timestamp":"2026-12-02T10:00:00Z"}""")!;

        Assert.Equal(99, record.Pid);
        Assert.Equal(ProcessStart, record.ProcessStart);
        Assert.Equal("x", record.Parameters!.Value.GetProperty("description").GetString());
    }

    [Fact]
    public void CancelledRecords_AreTerminal()
    {
        var record = WorkerRecordParser.TryParse("""{"type":"cancelled","jobId":"j"}""")!;

        Assert.Equal(WorkerRecordType.Cancelled, record.Type);
        Assert.True(record.IsTerminal);
    }
}
