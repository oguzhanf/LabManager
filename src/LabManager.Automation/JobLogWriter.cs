using System.Text;
using System.Text.Json.Nodes;
using LabManager.Core.Plans;

namespace LabManager.Automation;

/// <summary>
/// Writes a job's durable log from .NET, one JSON record per line, in the format worker.ps1 writes. Readers
/// do not need to know which of the two a job used.
///
/// Every record passes through the redactor on its way to disk, whatever produced its text.
/// </summary>
internal sealed class JobLogWriter : IDisposable
{
    private readonly FileStream _stream;
    private readonly string _jobId;
    private readonly SecretRedactor _redactor;
    private readonly object _gate = new();

    public JobLogWriter(IStateFiles files, string path, string jobId, SecretRedactor redactor)
    {
        // Shared for writing too: when a job is killed, the app adds the final "cancelled" record.
        _stream = files.CreateNewFile(path, FileShare.ReadWrite);
        _jobId = jobId;
        _redactor = redactor;
    }

    public void Started(string command, string title, int pid, DateTimeOffset processStart, JsonNode? parameters) =>
        Write(new JsonObject
        {
            ["type"] = "jobStarted",
            ["command"] = command,
            ["title"] = title,
            ["pid"] = pid,
            ["processStart"] = processStart.ToUniversalTime().ToString("o"),
            ["parameters"] = parameters,
        });

    public void Log(string level, string message) =>
        Write(new JsonObject { ["type"] = "log", ["level"] = level, ["message"] = message });

    public void Progress(string stage, string message, int stageIndex, int stageCount, JsonNode? data) =>
        Write(new JsonObject
        {
            ["type"] = "progress",
            ["stage"] = stage,
            ["message"] = message,
            ["stageIndex"] = stageIndex,
            ["stageCount"] = stageCount,
            ["data"] = data,
        });

    public void Result(JsonNode? data) => Write(new JsonObject { ["type"] = "result", ["data"] = data });

    public void Error(string message, string details, JsonNode? data = null) =>
        Write(new JsonObject { ["type"] = "error", ["message"] = message, ["details"] = details, ["data"] = data });

    public void Cancelled(JsonNode? data) =>
        Write(new JsonObject { ["type"] = "cancelled", ["message"] = "Cancelled by the user.", ["data"] = data });

    private void Write(JsonObject record)
    {
        record["id"] = _jobId;
        record["jobId"] = _jobId;
        record["timestamp"] = DateTimeOffset.UtcNow.ToString("o");
        _redactor.Redact(record);

        var bytes = new UTF8Encoding(false).GetBytes(record.ToJsonString() + "\n");

        // Executors report progress from several threads; a record must reach the file whole.
        lock (_gate)
        {
            _stream.Write(bytes);
            _stream.Flush();
        }
    }

    public void Dispose() => _stream.Dispose();
}
