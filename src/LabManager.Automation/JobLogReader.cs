using LabManager.Automation.Protocol;

namespace LabManager.Automation;

/// <summary>
/// Reads a job's durable log.
///
/// The log, not the pipe, is the source of truth. The worker appends every record
/// before trying to push it, and pipe writes are best-effort, so a deployment that
/// ran while the app was closed is fully recoverable from here.
/// </summary>
public sealed class JobLogReader(string jobLogPath)
{
    public string Path { get; } = jobLogPath;

    public bool Exists => File.Exists(Path);

    /// <summary>
    /// Reads every record written so far. Opened share-all because the worker has
    /// the file open for appending while a deployment is running.
    /// </summary>
    public IReadOnlyList<WorkerRecord> ReadAll()
    {
        if (!Exists) return [];

        var records = new List<WorkerRecord>();

        using var stream = new FileStream(
            Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);

        while (reader.ReadLine() is { } line)
        {
            var record = WorkerRecordParser.TryParse(line);
            if (record is not null) records.Add(record);
        }

        return records;
    }

    /// <summary>
    /// True when the job has finished, judged by a terminal record in the log
    /// rather than by whether anything is currently connected.
    /// </summary>
    public bool IsComplete() => ReadAll().Any(r => r.IsTerminal);

    /// <summary>The last progress record, or null if the job never reported a stage.</summary>
    public WorkerRecord? GetLatestProgress() =>
        ReadAll().LastOrDefault(r => r.Type == WorkerRecordType.Progress);
}
