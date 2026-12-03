using LabManager.Automation.Protocol;

namespace LabManager.Automation;

/// <summary>
/// Keeps one live client to the warm worker. A client whose pipe broke (the worker
/// died, was restarted, or was killed by hand) is dropped and replaced rather than
/// being reused forever; a quick command that hits a dead connection is retried once
/// on a fresh one.
/// </summary>
public sealed class WorkerConnection(Func<CancellationToken, Task<WorkerClient>> connect) : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private WorkerClient? _client;

    /// <summary>True when a client exists and its pipe is still up.</summary>
    public bool IsConnected => _client is { IsConnected: true };

    /// <summary>Records from the current client, for live logs. Null when not connected.</summary>
    public IAsyncEnumerable<WorkerRecord>? Records => _client?.Records.ReadAllAsync();

    public async Task<WorkerClient> GetClientAsync(CancellationToken cancellationToken = default)
    {
        if (_client is { IsConnected: true } existing) return existing;

        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_client is { IsConnected: true } current) return current;

            await DisposeClientAsync();
            _client = await connect(cancellationToken);
            return _client;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<T?> SendAsync<T>(
        string command,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        var client = await GetClientAsync(cancellationToken);

        try
        {
            return await client.SendAsync<T>(command, parameters, cancellationToken);
        }
        catch (WorkerConnectionException)
        {
            // The worker went away under us. Reconnect (which starts a worker if
            // none is left) and try once more.
            await ResetAsync(client);
            client = await GetClientAsync(cancellationToken);
            return await client.SendAsync<T>(command, parameters, cancellationToken);
        }
    }

    /// <summary>Drops the current client (or only <paramref name="stale"/>, if it is still current).</summary>
    public async Task ResetAsync(WorkerClient? stale = null)
    {
        await _lock.WaitAsync();
        try
        {
            if (stale is null || ReferenceEquals(stale, _client)) await DisposeClientAsync();
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task DisposeClientAsync()
    {
        var client = _client;
        _client = null;
        if (client is null) return;

        try { await client.DisposeAsync(); }
        catch (Exception) { /* a broken client is being thrown away; nothing to report */ }
    }

    public async ValueTask DisposeAsync()
    {
        await ResetAsync();
        _lock.Dispose();
    }
}
