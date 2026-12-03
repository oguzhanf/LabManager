using System.Text.Json;
using LabManager.Automation.Protocol;

namespace LabManager.Automation.Tests;

/// <summary>
/// The worker's output shares a channel with anything AutomatedLab or PowerShell
/// itself might print, so the parser has to survive junk without throwing.
/// </summary>
public class WorkerRecordParserTests
{
    [Fact]
    public void TryParse_ReadsAReadyRecord()
    {
        var record = WorkerRecordParser.TryParse(
            """{"type":"ready","pid":1234,"automatedLabVersion":"5.61.0","timestamp":"2026-08-06T12:00:00.000Z"}""");

        Assert.NotNull(record);
        Assert.Equal(WorkerRecordType.Ready, record.Type);
        Assert.Equal(2026, record.Timestamp.Year);
    }

    [Fact]
    public void TryParse_ReadsALogRecord()
    {
        var record = WorkerRecordParser.TryParse(
            """{"type":"log","id":"abc","jobId":"job1","level":"Warning","message":"Disk is nearly full"}""");

        Assert.NotNull(record);
        Assert.Equal(WorkerRecordType.Log, record.Type);
        Assert.Equal("abc", record.Id);
        Assert.Equal("job1", record.JobId);
        Assert.Equal("Warning", record.Level);
        Assert.Equal("Disk is nearly full", record.Message);
        Assert.False(record.IsTerminal);
    }

    [Fact]
    public void TryParse_ReadsAProgressRecordWithItsStage()
    {
        var record = WorkerRecordParser.TryParse(
            """{"type":"progress","id":"abc","stage":"BaseImages","message":"Preparing base images","stageIndex":2,"stageCount":13}""");

        Assert.NotNull(record);
        Assert.Equal(WorkerRecordType.Progress, record.Type);
        Assert.Equal("BaseImages", record.Stage);
        Assert.Equal(2, record.StageIndex);
        Assert.Equal(13, record.StageCount);
    }

    [Fact]
    public void TryParse_ReadsAnErrorRecordAsTerminal()
    {
        var record = WorkerRecordParser.TryParse(
            """{"type":"error","id":"abc","message":"Lab not found","details":"full record here"}""");

        Assert.NotNull(record);
        Assert.Equal(WorkerRecordType.Error, record.Type);
        Assert.True(record.IsTerminal);
        Assert.Equal("Lab not found", record.Message);
        Assert.Equal("full record here", record.Details);
    }

    [Fact]
    public void TryParse_ResultCarriesItsPayload()
    {
        var record = WorkerRecordParser.TryParse(
            """{"type":"result","id":"abc","data":{"labName":"lab1","phasesRun":["VMs","Domains"]}}""");

        Assert.NotNull(record);
        Assert.True(record.IsTerminal);
        Assert.NotNull(record.Data);
        Assert.Equal("lab1", record.Data.Value.GetProperty("labName").GetString());
    }

    [Fact]
    public void GetData_DeserialisesTheResultPayload()
    {
        var record = WorkerRecordParser.TryParse(
            """{"type":"result","id":"abc","data":{"installedVersion":"5.61.0","updateAvailable":false}}""");

        var info = WorkerRecordParser.GetData<ModuleInfoPayload>(record!);

        Assert.NotNull(info);
        Assert.Equal("5.61.0", info.InstalledVersion);
        Assert.False(info.UpdateAvailable);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json at all")]
    [InlineData("{ this is broken")]
    [InlineData("[1,2,3]")]      // valid JSON, wrong shape
    [InlineData("\"a string\"")] // valid JSON, wrong shape
    public void TryParse_ReturnsNullForAnythingUnusable(string line) =>
        Assert.Null(WorkerRecordParser.TryParse(line));

    [Fact]
    public void TryParse_HandlesAPartialLineWithoutThrowing()
    {
        // A truncated write is what a killed worker leaves behind.
        Assert.Null(WorkerRecordParser.TryParse("""{"type":"log","message":"half a rec"""));
    }

    [Fact]
    public void TryParse_UnknownTypeIsNotMistakenForTerminal()
    {
        var record = WorkerRecordParser.TryParse("""{"type":"somethingNew","id":"abc"}""");

        Assert.NotNull(record);
        Assert.Equal(WorkerRecordType.Unknown, record.Type);
        Assert.False(record.IsTerminal);
    }

    [Fact]
    public void TryParse_MissingFieldsDefaultRatherThanThrow()
    {
        var record = WorkerRecordParser.TryParse("""{"type":"log"}""");

        Assert.NotNull(record);
        Assert.Equal("", record.Id);
        Assert.Equal("", record.Message);
        Assert.Equal(0, record.StageIndex);
        Assert.Null(record.Data);
    }

    [Fact]
    public void TryParse_TypeMatchingIsCaseSensitiveByDesign()
    {
        // The worker always lower-cases the discriminator; anything else is a bug
        // we would rather see than silently accept.
        var record = WorkerRecordParser.TryParse("""{"type":"RESULT","id":"abc"}""");

        Assert.NotNull(record);
        Assert.Equal(WorkerRecordType.Unknown, record.Type);
    }

    [Fact]
    public void Request_SerialisesWithItsCommandAndParameters()
    {
        var request = new WorkerRequest
        {
            Id = "req-1",
            Command = "InstallLab",
            Parameters = new Dictionary<string, object?> { ["labName"] = "lab1" },
        };

        using var document = JsonDocument.Parse(request.ToJson());
        var root = document.RootElement;

        Assert.Equal("request", root.GetProperty("type").GetString());
        Assert.Equal("req-1", root.GetProperty("id").GetString());
        Assert.Equal("InstallLab", root.GetProperty("command").GetString());
        Assert.Equal("lab1", root.GetProperty("parameters").GetProperty("labName").GetString());
    }

    [Fact]
    public void Request_SerialisesToASingleLine()
    {
        // Framing is newline-delimited, so an embedded newline would corrupt it.
        var json = new WorkerRequest { Id = "req-1", Command = "Ping" }.ToJson();

        Assert.DoesNotContain('\n', json);
        Assert.DoesNotContain('\r', json);
    }

    private sealed record ModuleInfoPayload
    {
        public string InstalledVersion { get; init; } = "";
        public bool UpdateAvailable { get; init; }
    }
}
