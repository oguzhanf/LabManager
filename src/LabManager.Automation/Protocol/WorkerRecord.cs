using System.Text.Json;
using System.Text.Json.Serialization;

namespace LabManager.Automation.Protocol;

/// <summary>The kind of record the worker emitted.</summary>
public enum WorkerRecordType
{
    Unknown,

    /// <summary>The worker accepted a connection and is ready for requests.</summary>
    Ready,

    /// <summary>A long-running command started and now has a durable job log.</summary>
    JobStarted,

    /// <summary>A command completed successfully. Carries its payload.</summary>
    Result,

    /// <summary>A command failed.</summary>
    Error,

    /// <summary>A line of AutomatedLab output.</summary>
    Log,

    /// <summary>A deployment moved to a new phase.</summary>
    Progress,

    /// <summary>The user cancelled a job; its process was stopped. Terminal.</summary>
    Cancelled,
}

/// <summary>
/// One newline-delimited JSON record from the worker.
///
/// AutomatedLab writes heavily to the information and verbose streams, so the
/// worker republishes everything as tagged records rather than leaving the app to
/// scrape console text.
/// </summary>
public sealed record WorkerRecord
{
    public WorkerRecordType Type { get; init; } = WorkerRecordType.Unknown;

    /// <summary>Correlates with the request that produced it. Empty for unsolicited records.</summary>
    public string Id { get; init; } = "";

    /// <summary>Set on records belonging to a long-running job.</summary>
    public string JobId { get; init; } = "";

    public DateTimeOffset Timestamp { get; init; }

    /// <summary>Human-readable text for log, progress and error records.</summary>
    public string Message { get; init; } = "";

    /// <summary>Severity for log records: Info, Warning or Error.</summary>
    public string Level { get; init; } = "";

    /// <summary>Full error detail, including the AutomatedLab error record.</summary>
    public string Details { get; init; } = "";

    /// <summary>The deployment phase for progress records, e.g. "BaseImages".</summary>
    public string Stage { get; init; } = "";

    /// <summary>The command that started the job. Set on jobStarted records.</summary>
    public string Command { get; init; } = "";

    /// <summary>What the job does, in the user's words. Set on jobStarted records of plan jobs.</summary>
    public string Title { get; init; } = "";

    /// <summary>Process id of the job process. Set on jobStarted records.</summary>
    public int Pid { get; init; }

    /// <summary>
    /// When that process started (UTC). With the pid it identifies the process:
    /// pids are reused, so a pid alone proves nothing.
    /// </summary>
    public DateTimeOffset? ProcessStart { get; init; }

    /// <summary>Sanitised request parameters (no secrets). Set on jobStarted records.</summary>
    public JsonElement? Parameters { get; init; }

    public int StageIndex { get; init; }
    public int StageCount { get; init; }

    /// <summary>Result payload, left as raw JSON for the caller to deserialise.</summary>
    public JsonElement? Data { get; init; }

    /// <summary>True for records that end a request.</summary>
    public bool IsTerminal =>
        Type is WorkerRecordType.Result or WorkerRecordType.Error or WorkerRecordType.Cancelled;
}

/// <summary>Parses the worker's newline-delimited JSON.</summary>
public static class WorkerRecordParser
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>
    /// Parses a single line. Returns null for blank lines and for lines that are
    /// not valid JSON — the worker shares its stdout with anything AutomatedLab
    /// or PowerShell itself might print, so unparseable lines are expected and
    /// must not throw.
    /// </summary>
    public static WorkerRecord? TryParse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object) return null;

            return new WorkerRecord
            {
                Type = ParseType(GetString(root, "type")),
                Id = GetString(root, "id"),
                JobId = GetString(root, "jobId"),
                Timestamp = ParseTimestamp(GetString(root, "timestamp")),
                Message = GetString(root, "message"),
                Level = GetString(root, "level"),
                Details = GetString(root, "details"),
                Stage = GetString(root, "stage"),
                Command = GetString(root, "command"),
                Title = GetString(root, "title"),
                Pid = GetInt(root, "pid"),
                ProcessStart = root.TryGetProperty("processStart", out var ps)
                               && ps.ValueKind == JsonValueKind.String
                               && DateTimeOffset.TryParse(ps.GetString(), out var psv)
                    ? psv
                    : null,
                Parameters = root.TryGetProperty("parameters", out var prm) ? prm.Clone() : null,
                StageIndex = GetInt(root, "stageIndex"),
                StageCount = GetInt(root, "stageCount"),
                Data = root.TryGetProperty("data", out var data) ? data.Clone() : null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static WorkerRecordType ParseType(string value) => value switch
    {
        "ready" => WorkerRecordType.Ready,
        "jobStarted" => WorkerRecordType.JobStarted,
        "result" => WorkerRecordType.Result,
        "error" => WorkerRecordType.Error,
        "log" => WorkerRecordType.Log,
        "progress" => WorkerRecordType.Progress,
        "cancelled" => WorkerRecordType.Cancelled,
        _ => WorkerRecordType.Unknown,
    };

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : default;

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static int GetInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : 0;

    /// <summary>Deserialises a result record's payload.</summary>
    public static T? GetData<T>(WorkerRecord record) =>
        record.Data is null ? default : record.Data.Value.Deserialize<T>(Options);
}

/// <summary>A request sent to the worker.</summary>
public sealed record WorkerRequest
{
    public required string Id { get; init; }
    public required string Command { get; init; }
    public IReadOnlyDictionary<string, object?> Parameters { get; init; } =
        new Dictionary<string, object?>();

    public string ToJson() => JsonSerializer.Serialize(new
    {
        type = "request",
        id = Id,
        command = Command,
        parameters = Parameters,
    });
}
