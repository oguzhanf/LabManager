using LabManager.Automation;
using LabManager.Automation.Protocol;

namespace LabManager.Automation.Tests;

/// <summary>
/// The job log is what makes a deployment survive the app closing, so replaying it
/// has to work while the worker still holds the file open for appending.
/// </summary>
public class JobLogReaderTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "labman-tests", Guid.NewGuid().ToString("N"));

    public JobLogReaderTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    private string WriteLog(params string[] lines)
    {
        var path = Path.Combine(_directory, "job.ndjson");
        File.WriteAllLines(path, lines);
        return path;
    }

    [Fact]
    public void ReadAll_ReturnsEmptyWhenTheLogDoesNotExist()
    {
        var reader = new JobLogReader(Path.Combine(_directory, "missing.ndjson"));

        Assert.False(reader.Exists);
        Assert.Empty(reader.ReadAll());
    }

    [Fact]
    public void ReadAll_ReplaysRecordsInOrder()
    {
        var path = WriteLog(
            """{"type":"jobStarted","id":"j1","jobId":"j1","command":"InstallLab"}""",
            """{"type":"progress","id":"j1","stage":"NetworkSwitches","stageIndex":1,"stageCount":3}""",
            """{"type":"log","id":"j1","message":"Creating switch"}""",
            """{"type":"progress","id":"j1","stage":"BaseImages","stageIndex":2,"stageCount":3}""");

        var records = new JobLogReader(path).ReadAll();

        Assert.Equal(4, records.Count);
        Assert.Equal(WorkerRecordType.JobStarted, records[0].Type);
        Assert.Equal("BaseImages", records[3].Stage);
    }

    [Fact]
    public void ReadAll_SkipsCorruptLinesInsteadOfFailing()
    {
        // A worker killed mid-write leaves a truncated final line.
        var path = WriteLog(
            """{"type":"log","id":"j1","message":"good"}""",
            "garbage that is not json",
            """{"type":"log","id":"j1","message":"also good"}""",
            """{"type":"log","id":"j1","messa""");

        var records = new JobLogReader(path).ReadAll();

        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.Equal(WorkerRecordType.Log, r.Type));
    }

    [Fact]
    public void IsComplete_IsFalseWhileTheJobIsStillRunning()
    {
        var path = WriteLog(
            """{"type":"jobStarted","id":"j1","jobId":"j1"}""",
            """{"type":"progress","id":"j1","stage":"VMs"}""");

        Assert.False(new JobLogReader(path).IsComplete());
    }

    [Fact]
    public void IsComplete_IsTrueOnceAResultIsLogged()
    {
        var path = WriteLog(
            """{"type":"progress","id":"j1","stage":"VMs"}""",
            """{"type":"result","id":"j1","data":{"labName":"lab1"}}""");

        Assert.True(new JobLogReader(path).IsComplete());
    }

    [Fact]
    public void IsComplete_IsTrueWhenTheJobFailed()
    {
        var path = WriteLog(
            """{"type":"progress","id":"j1","stage":"VMs"}""",
            """{"type":"error","id":"j1","message":"out of disk"}""");

        Assert.True(new JobLogReader(path).IsComplete());
    }

    [Fact]
    public void GetLatestProgress_ReturnsTheMostRecentStage()
    {
        var path = WriteLog(
            """{"type":"progress","id":"j1","stage":"NetworkSwitches","stageIndex":1,"stageCount":3}""",
            """{"type":"log","id":"j1","message":"noise"}""",
            """{"type":"progress","id":"j1","stage":"Domains","stageIndex":3,"stageCount":3}""");

        var progress = new JobLogReader(path).GetLatestProgress();

        Assert.NotNull(progress);
        Assert.Equal("Domains", progress.Stage);
        Assert.Equal(3, progress.StageIndex);
    }

    [Fact]
    public void GetLatestProgress_ReturnsNullWhenNoStageWasReported()
    {
        var path = WriteLog("""{"type":"log","id":"j1","message":"only logs"}""");

        Assert.Null(new JobLogReader(path).GetLatestProgress());
    }

    [Fact]
    public void ReadAll_WorksWhileAnotherProcessHoldsTheFileForAppending()
    {
        // This is the reattach case: the worker is still writing the deployment log.
        var path = WriteLog("""{"type":"log","id":"j1","message":"first"}""");

        using var holder = new FileStream(
            path, FileMode.Append, FileAccess.Write, FileShare.Read);

        var records = new JobLogReader(path).ReadAll();

        Assert.Single(records);
    }
}
