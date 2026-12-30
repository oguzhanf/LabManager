namespace LabManager.Azure;

/// <summary>
/// Reads each thing once and keeps it for a while. Everyone who asks in the meantime shares the same read. A failed
/// one is not kept.
/// </summary>
internal sealed class ReadCache<T>(TimeSpan fresh, TimeProvider clock)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTimeOffset ReadAt, Task<T> Value)> _read = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="cancellationToken">Ends the wait of this caller, not the read that others may share.</param>
    public async Task<T> GetAsync(string key, Func<Task<T>> read, CancellationToken cancellationToken)
    {
        Task<T> reading;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (_read.TryGetValue(key, out var known) && now - known.ReadAt < fresh) reading = known.Value;
            else _read[key] = (now, reading = Task.Run(read));
        }

        try
        {
            return await reading.WaitAsync(cancellationToken);
        }
        catch when (reading.IsFaulted || reading.IsCanceled)
        {
            lock (_gate) if (_read.TryGetValue(key, out var failed) && failed.Value == reading) _read.Remove(key);
            throw;
        }
    }
}
