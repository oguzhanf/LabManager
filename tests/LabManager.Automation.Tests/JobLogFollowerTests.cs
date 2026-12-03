using System.Text;
using LabManager.Automation.Protocol;

namespace LabManager.Automation.Tests;

/// <summary>Following a job log that another process is still appending to.</summary>
public class JobLogFollowerTests : IDisposable
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "labman-follow-tests", Guid.NewGuid().ToString("N"));

    private readonly string _path;

    public JobLogFollowerTests()
    {
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "job.ndjson");
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    private const string StartedLine =
        """{"type":"jobStarted","jobId":"j","command":"X","pid":5,"processStart":"2026-12-02T10:00:00Z"}""";

    private static string Log(string message) => $$"""{"type":"log","message":"{{message}}"}""";
    private const string ResultLine = """{"type":"result","data":null}""";

    private void Append(string text)
    {
        using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        var bytes = new UTF8Encoding(false).GetBytes(text);
        stream.Write(bytes);
    }

    private IAsyncEnumerable<WorkerRecord> Follow(Func<int, DateTimeOffset?, bool>? alive = null, CancellationToken ct = default) =>
        JobLogFollower.FollowAsync(_path, alive ?? ((_, _) => true), Poll, ct, TimeSpan.FromSeconds(2));

    private static async Task<List<WorkerRecord>> CollectAsync(IAsyncEnumerable<WorkerRecord> source)
    {
        var records = new List<WorkerRecord>();
        using var cts = new CancellationTokenSource(Limit);
        await foreach (var record in source.WithCancellation(cts.Token)) records.Add(record);
        return records;
    }

    [Fact]
    public async Task AFinishedLog_IsReplayedFromTheStartAndEndsAtTheTerminalRecord()
    {
        Append(StartedLine + "\n" + Log("a") + "\n" + Log("b") + "\n" + ResultLine + "\n" + Log("after") + "\n");

        var records = await CollectAsync(Follow());

        Assert.Equal(
            [WorkerRecordType.JobStarted, WorkerRecordType.Log, WorkerRecordType.Log, WorkerRecordType.Result],
            records.Select(r => r.Type));
    }

    [Fact]
    public async Task APartialLastLine_IsHeldBackUntilItsNewlineArrives()
    {
        Append(StartedLine + "\n" + """{"type":"log","message":"hal""");

        var seen = new List<WorkerRecord>();
        using var cts = new CancellationTokenSource(Limit);

        var follow = Task.Run(async () =>
        {
            await foreach (var record in Follow(ct: cts.Token)) seen.Add(record);
        });

        await WorkerClientFakePipeTests.WaitUntilAsync(() => seen.Count == 1);
        await Task.Delay(100);
        Assert.Single(seen);                      // the half line was NOT parsed

        Append("""f"}""" + "\n" + ResultLine + "\n");
        await follow;

        Assert.Equal(["", "half", ""], seen.Select(r => r.Message));
        Assert.Equal(WorkerRecordType.Result, seen[^1].Type);
    }

    [Fact]
    public async Task ASplitMultiByteCharacter_IsNotCorrupted()
    {
        var line = Encoding.UTF8.GetBytes(Log("café → ok") + "\n");
        var cut = Array.IndexOf(line, (byte)0xC3) + 1;   // between the two bytes of 'é'

        Append(StartedLine + "\n");
        await using (var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            var seen = new List<WorkerRecord>();
            using var cts = new CancellationTokenSource(Limit);
            var follow = Task.Run(async () =>
            {
                await foreach (var record in Follow(ct: cts.Token)) seen.Add(record);
            });

            await stream.WriteAsync(line.AsMemory(0, cut));
            await stream.FlushAsync();
            await Task.Delay(100);
            await stream.WriteAsync(line.AsMemory(cut));
            await stream.WriteAsync(Encoding.UTF8.GetBytes(ResultLine + "\n"));
            await stream.FlushAsync();

            await follow;

            Assert.Equal("café → ok", seen.Single(r => r.Type == WorkerRecordType.Log).Message);
        }
    }

    [Fact]
    public async Task RecordsAppendedWhileFollowing_AreDelivered()
    {
        Append(StartedLine + "\n");

        var seen = new List<WorkerRecord>();
        using var cts = new CancellationTokenSource(Limit);
        var follow = Task.Run(async () =>
        {
            await foreach (var record in Follow(ct: cts.Token)) seen.Add(record);
        });

        await WorkerClientFakePipeTests.WaitUntilAsync(() => seen.Count == 1);
        Append(Log("live") + "\n");
        await WorkerClientFakePipeTests.WaitUntilAsync(() => seen.Count == 2);
        Append(ResultLine + "\n");
        await follow;

        Assert.Equal(3, seen.Count);
    }

    [Fact]
    public async Task AGoneProcess_EndsTheFollowWithoutATerminalRecord()
    {
        Append(StartedLine + "\n" + Log("last words") + "\n");

        var records = await CollectAsync(Follow(alive: (_, _) => false));

        Assert.Equal(2, records.Count);
        Assert.DoesNotContain(records, r => r.IsTerminal);
    }

    [Fact]
    public async Task ARecordWrittenJustBeforeTheProcessExited_IsStillDelivered()
    {
        // Liveness flips to "gone" the moment the terminal line is on disk: the
        // follower must read once more before concluding the job was interrupted.
        Append(StartedLine + "\n");
        var firstCheck = true;

        bool Alive(int pid, DateTimeOffset? start)
        {
            if (firstCheck) { firstCheck = false; return true; }
            Append(ResultLine + "\n");
            return false;
        }

        var records = await CollectAsync(Follow(Alive));

        Assert.Equal(WorkerRecordType.Result, records[^1].Type);
    }

    [Fact]
    public async Task AReusedPid_IsNotMistakenForALiveJob()
    {
        Append(StartedLine + "\n");
        (int, DateTimeOffset?)? asked = null;

        await CollectAsync(Follow((pid, start) => { asked = (pid, start); return false; }));

        Assert.Equal(5, asked!.Value.Item1);
        Assert.NotNull(asked.Value.Item2);   // the start time travels with the pid
    }

    [Fact]
    public async Task ALogThatNeverAppears_EndsAfterTheGracePeriod()
    {
        var records = await CollectAsync(Follow());

        Assert.Empty(records);
    }

    [Fact]
    public async Task CancellingTheFollow_Stops()
    {
        Append(StartedLine + "\n");
        using var cts = new CancellationTokenSource();

        var follow = Task.Run(async () =>
        {
            await foreach (var _ in Follow(ct: cts.Token)) { }
        });

        await Task.Delay(100);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => follow.WaitAsync(Limit));
    }
}
