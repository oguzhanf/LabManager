using System.Runtime.CompilerServices;
using System.Text;
using LabManager.Automation.Protocol;

namespace LabManager.Automation;

/// <summary>
/// Replays a job log from the start and then follows it as it grows.
///
/// Reads by byte offset and only emits complete lines: the job process appends
/// while we read, so the last line can be half written (even half of a UTF-8
/// sequence). Holding the tail back until its newline arrives avoids ever parsing
/// a torn record.
/// </summary>
public static class JobLogFollower
{
    /// <summary>
    /// How long to wait for the first record of a log. A job writes jobStarted
    /// before importing AutomatedLab, so this is short.
    /// </summary>
    public static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(60);

    public static async IAsyncEnumerable<WorkerRecord> FollowAsync(
        string path,
        Func<int, DateTimeOffset?, bool> isProcessAlive,
        TimeSpan pollInterval,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        TimeSpan? startupGrace = null)
    {
        var grace = startupGrace ?? StartupGrace;
        var waitStarted = DateTime.UtcNow;

        // The log appears when the job process writes jobStarted.
        while (!File.Exists(path))
        {
            if (DateTime.UtcNow - waitStarted > grace) yield break;
            await Task.Delay(pollInterval, cancellationToken);
        }

        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        var pending = new List<byte>();
        var buffer = new byte[16 * 1024];
        WorkerRecord? started = null;
        var sawAnything = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Decide liveness BEFORE reading: if the process is gone now, everything
            // it ever wrote is already on disk, so one more read is conclusive.
            var gone = started is not null
                ? !(started.Pid > 0 && isProcessAlive(started.Pid, started.ProcessStart))
                : !sawAnything && DateTime.UtcNow - waitStarted > grace;

            var gotBytes = false;
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                gotBytes = true;
                sawAnything = true;
                for (var i = 0; i < read; i++) pending.Add(buffer[i]);
            }

            int newline;
            while ((newline = pending.IndexOf((byte)'\n')) >= 0)
            {
                var line = Encoding.UTF8.GetString(pending.GetRange(0, newline).ToArray()).TrimEnd('\r');
                pending.RemoveRange(0, newline + 1);

                var record = WorkerRecordParser.TryParse(line);
                if (record is null) continue;

                if (record.Type == WorkerRecordType.JobStarted) started ??= record;

                yield return record;

                if (record.IsTerminal) yield break;
            }

            if (!gotBytes)
            {
                if (gone) yield break;
                await Task.Delay(pollInterval, cancellationToken);
            }
        }
    }
}
