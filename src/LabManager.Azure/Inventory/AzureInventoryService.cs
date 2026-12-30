using LabManager.Azure.Arm;

namespace LabManager.Azure.Inventory;

/// <summary>
/// What was last read from Azure, for everyone in the app who shows it. Reading takes seconds, so pages show
/// <see cref="Current"/> at once and again after <see cref="Updated"/>.
/// </summary>
public sealed class AzureInventoryService : IDisposable
{
    private readonly IAzureSession _session;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private Task<AzureInventory?>? _reading;
    private bool _readAgain;
    private DateTimeOffset? _lastAttempt;

    public AzureInventoryService(IAzureSession session, TimeProvider? clock = null)
    {
        _session = session;
        _clock = clock ?? TimeProvider.System;
        session.Changed += OnSessionChanged;
    }

    /// <summary>Null until the first read, and again after another account, directory or subscription was chosen.</summary>
    public AzureInventory? Current { get; private set; }

    /// <summary>Why the last read failed. <see cref="Current"/> then holds what was read before.</summary>
    public string? Error { get; private set; }

    /// <summary>Raised after every read and when <see cref="Current"/> was dropped, on any thread.</summary>
    public event Action? Updated;

    public void Dispose() => _session.Changed -= OnSessionChanged;

    /// <summary>
    /// Reads now. While a read is under way, everyone who asks waits for one more: the running one may have
    /// missed the change they are about.
    /// </summary>
    /// <returns>What was read, or null when nobody is signed in or Azure did not answer.</returns>
    public Task<AzureInventory?> RefreshAsync()
    {
        lock (_gate)
        {
            if (_reading is not null)
            {
                _readAgain = true;
                return _reading;
            }

            return _reading = Task.Run(ReadAsync);
        }
    }

    /// <summary>
    /// For whoever asks often, such as an open map: starts a read when the last attempt is older than this, and does
    /// not wait for it. A failed attempt counts too, because it raises <see cref="Updated"/> like any other: whoever
    /// answers that by asking again would otherwise keep Azure busy without end.
    /// </summary>
    public void RefreshIfOlderThan(TimeSpan age)
    {
        lock (_gate)
            if (!_session.Current.IsSignedIn || _reading is not null || IsRecent(age)) return;

        _ = RefreshAsync();
    }

    /// <summary>What is in the subscription, read again first when the last attempt is older than <paramref name="maxAge"/>.</summary>
    /// <exception cref="InvalidOperationException">Nobody is signed in, or Azure did not answer. The message says why.</exception>
    public async Task<AzureInventory> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken = default)
    {
        Task<AzureInventory?>? reading;
        lock (_gate) reading = _reading ?? (_session.Current.IsSignedIn && !IsRecent(maxAge) ? RefreshAsync() : null);
        if (reading is not null) await reading.WaitAsync(cancellationToken);

        lock (_gate)
            return !_session.Current.IsSignedIn ? throw new AzureNotSignedInException(_session.Current)
                : Error is null && Current is { } current ? current
                : throw new InvalidOperationException(Error ?? "Azure has not been read yet.");
    }

    private bool IsRecent(TimeSpan age) => _clock.GetUtcNow() - _lastAttempt < age;

    private async Task<AzureInventory?> ReadAsync()
    {
        while (true)
        {
            var session = _session.Current;
            AzureInventory? read = null;
            string? error = null;

            if (session.IsSignedIn)
            {
                try
                {
                    read = await AzureReader.ReadAsync(new ArmApi(_session.GetArmClient()), session);
                }
                catch (Exception ex)
                {
                    // Nothing may escape: this task is what the next one who asks would wait for.
                    error = ex is ArmException or AzureNotSignedInException ? ex.Message : $"Azure answered something the app cannot read. {ex.Message}";
                }
            }

            lock (_gate)
            {
                // Another subscription was chosen in the meantime: what was read is not what is asked for now.
                if (_session.Current != session || _readAgain)
                {
                    _readAgain = false;
                    continue;
                }

                if (read is not null || !session.IsSignedIn) Current = read;
                Error = error;
                _lastAttempt = _clock.GetUtcNow();
                _reading = null;
            }

            Updated?.Invoke();
            return read;
        }
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        var session = _session.Current;
        lock (_gate)
        {
            // Where the last attempt failed, the new sign-in can succeed.
            _lastAttempt = null;

            // An expired sign-in does not make wrong what was read. Another subscription does.
            if (Current is null || (session.Subscription?.SubscriptionId == Current.SubscriptionId && session.Tenant?.TenantId == Current.TenantId)) return;
            Current = null;
            Error = null;
        }

        Updated?.Invoke();
    }
}
