using System.IO.Pipes;
using System.Text;
using System.Threading.Channels;
using LabManager.Automation.Protocol;

namespace LabManager.Automation;

/// <summary>
/// Talks to the AutomatedLab worker over its named pipe.
///
/// The worker is the pipe server and this is the client, so closing the app does
/// not destroy the endpoint a running deployment reports to. Records arrive
/// asynchronously and are fanned out to whoever is waiting on a request, plus a
/// broadcast stream the UI uses for live logs.
/// </summary>
public sealed class WorkerClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private readonly Dictionary<string, TaskCompletionSource<WorkerRecord>> _pending = [];
    private readonly Channel<WorkerRecord> _broadcast =
        Channel.CreateUnbounded<WorkerRecord>(new UnboundedChannelOptions { SingleReader = false });

    private Task? _readLoop;
    private bool _closed;

    private WorkerClient(NamedPipeClientStream pipe)
    {
        _pipe = pipe;

        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        // Both wrap the same pipe, so neither may own it: whichever was disposed
        // first would close the pipe and make the other's flush throw. The pipe is
        // disposed once, explicitly, in DisposeAsync.
        _reader = new StreamReader(pipe, encoding, detectEncodingFromByteOrderMarks: false,
            bufferSize: -1, leaveOpen: true);
        _writer = new StreamWriter(pipe, encoding, bufferSize: -1, leaveOpen: true)
        {
            AutoFlush = true,
        };
    }

    /// <summary>False once the pipe broke or the worker closed the connection.</summary>
    public bool IsConnected
    {
        get
        {
            lock (_pending) if (_closed) return false;
            return _pipe.IsConnected;
        }
    }

    /// <summary>Every record the worker emits, including those answering requests.</summary>
    public ChannelReader<WorkerRecord> Records => _broadcast.Reader;

    /// <summary>Connects to a worker's pipe.</summary>
    public static async Task<WorkerClient> ConnectAsync(
        string pipeName, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        // The worker runs as administrator, so its pipe belongs to the administrators. A program without these rights cannot
        // make such a pipe, also when it knows the name and is faster than the worker.
        var pipe = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        try
        {
            await pipe.ConnectAsync(
                (int)(timeout ?? TimeSpan.FromSeconds(15)).TotalMilliseconds, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            await pipe.DisposeAsync();
            throw new WorkerConnectionException("Another program answers in place of the AutomatedLab worker. Restart the worker in Settings.");
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }

        var client = new WorkerClient(pipe);
        client._readLoop = Task.Run(client.ReadLoopAsync);
        return client;
    }

    /// <summary>
    /// Sends a command and waits for its terminal record.
    ///
    /// Long-running commands also emit log and progress records; those go to
    /// <see cref="Records"/> while this waits for the result or error.
    /// </summary>
    public async Task<WorkerRecord> SendAsync(
        string command,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        var request = new WorkerRequest
        {
            Id = Guid.NewGuid().ToString(),
            Command = command,
            Parameters = parameters ?? new Dictionary<string, object?>(),
        };

        var completion = new TaskCompletionSource<WorkerRecord>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_pending)
        {
            // The read loop sets _closed under this lock when it fails the pending
            // requests, so a request registered after that can never be completed.
            if (_closed)
                throw new WorkerConnectionException("The connection to the AutomatedLab worker was lost.");

            _pending[request.Id] = completion;
        }

        try
        {
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                await _writer.WriteLineAsync(request.ToJson());
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                _ = completion.Task.Exception; // the read loop may have said the same, and nobody else looks at it
                throw new WorkerConnectionException("The connection to the AutomatedLab worker was lost.");
            }
            finally
            {
                _writeLock.Release();
            }

            await using var registration = cancellationToken.Register(
                () => completion.TrySetCanceled(cancellationToken));

            return await completion.Task;
        }
        finally
        {
            lock (_pending) _pending.Remove(request.Id);
        }
    }

    /// <summary>Sends a command and deserialises its result payload.</summary>
    public async Task<T?> SendAsync<T>(
        string command,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        var record = await SendAsync(command, parameters, cancellationToken);

        if (record.Type == WorkerRecordType.Error)
            throw new WorkerCommandException(command, record.Message, record.Details);

        return WorkerRecordParser.GetData<T>(record);
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                var line = await _reader.ReadLineAsync(_shutdown.Token);
                if (line is null) break; // Worker closed the connection.

                var record = WorkerRecordParser.TryParse(line);
                if (record is null) continue;

                if (record.IsTerminal && record.Id.Length > 0)
                {
                    TaskCompletionSource<WorkerRecord>? completion;
                    lock (_pending) _pending.TryGetValue(record.Id, out completion);
                    completion?.TrySetResult(record);
                }

                await _broadcast.Writer.WriteAsync(record, _shutdown.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (IOException)
        {
            // Pipe broke; fail anything still waiting rather than hang.
        }
        finally
        {
            FailPendingRequests();
            _broadcast.Writer.TryComplete();
        }
    }

    private void FailPendingRequests()
    {
        lock (_pending)
        {
            _closed = true;

            foreach (var completion in _pending.Values)
                completion.TrySetException(
                    new WorkerConnectionException("The connection to the AutomatedLab worker was lost."));

            _pending.Clear();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();

        if (_readLoop is not null)
        {
            try { await _readLoop; }
            catch (OperationCanceledException) { }
        }

        // The pipe may already be broken, in which case flushing throws. Closing a
        // client is never a failure worth surfacing.
        try { _writer.Dispose(); } catch (Exception) { /* pipe already gone */ }
        try { _reader.Dispose(); } catch (Exception) { /* pipe already gone */ }

        await _pipe.DisposeAsync();

        // Not the lock: a request that has just failed still has to give it back.
        _shutdown.Dispose();
    }
}

/// <summary>Thrown when a worker command returns an error record.</summary>
public sealed class WorkerCommandException(string command, string message, string details)
    : Exception($"AutomatedLab command '{command}' failed: {message}")
{
    public string Command { get; } = command;

    /// <summary>The full AutomatedLab error record.</summary>
    public string Details { get; } = details;
}

/// <summary>Thrown when the pipe to the worker breaks.</summary>
public sealed class WorkerConnectionException(string message) : Exception(message);
