using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace LabManager.Automation.Tests;

/// <summary>
/// A stand-in for the worker: a real named pipe server that the test drives by
/// hand, so framing and failure handling can be tested without PowerShell.
/// </summary>
internal sealed class FakePipeServer : IAsyncDisposable
{
    /// <summary>Only for a hang. A busy computer can take some seconds for what usually takes milliseconds.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly NamedPipeServerStream _server;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private readonly TaskCompletionSource _connected = new();

    public FakePipeServer()
    {
        PipeName = $"LabManager.Test.{Guid.NewGuid():N}";
        _server = new NamedPipeServerStream(
            PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    public string PipeName { get; }

    /// <summary>Connects a client and waits until both ends are up.</summary>
    public async Task<WorkerClient> ConnectClientAsync()
    {
        var accept = _server.WaitForConnectionAsync();
        var client = await WorkerClient.ConnectAsync(PipeName, Limit);
        await accept;

        var encoding = new UTF8Encoding(false);
        _reader = new StreamReader(_server, encoding, false, -1, leaveOpen: true);
        _writer = new StreamWriter(_server, encoding, -1, leaveOpen: true) { AutoFlush = true };
        _connected.SetResult();
        return client;
    }

    /// <summary>Waits for the next request and returns its id and command.</summary>
    public async Task<(string Id, string Command)> ReadRequestAsync()
    {
        await _connected.Task.WaitAsync(Limit);
        var line = await _reader!.ReadLineAsync().WaitAsync(Limit);
        using var document = JsonDocument.Parse(line!);
        return (document.RootElement.GetProperty("id").GetString()!,
            document.RootElement.GetProperty("command").GetString()!);
    }

    /// <summary>Writes raw text exactly as given: no newline is added.</summary>
    public async Task WriteRawAsync(string text)
    {
        await _writer!.WriteAsync(text);
        await _writer.FlushAsync();
    }

    public Task WriteLineAsync(string line) => WriteRawAsync(line + "\n");

    /// <summary>Drops the connection, as a worker that died would.</summary>
    public void Disconnect() => _server.Disconnect();

    public ValueTask DisposeAsync()
    {
        try { _server.Dispose(); } catch (Exception) { }
        return ValueTask.CompletedTask;
    }
}
