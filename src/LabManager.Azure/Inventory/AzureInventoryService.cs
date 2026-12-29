using LabManager.Azure.Arm;

namespace LabManager.Azure.Inventory;

/// <summary>
/// What was last read from Azure, for everyone in the app who shows it. Reading takes seconds, so pages show
/// <see cref="Current"/> at once and again after <see cref="Updated"/>.
/// </summary>
public sealed class AzureInventoryService : IDisposable
{
    private readonly IAzureSession _session;
    private readonly object _gate = new();
    private Task<AzureInventory?>? _reading;
    private bool _readAgain;

    public AzureInventoryService(IAzureSession session)
    {
        _session = session;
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
                catch (Exception ex) when (ex is ArmException or AzureNotSignedInException)
                {
                    error = ex.Message;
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
            // An expired sign-in does not make wrong what was read. Another subscription does.
            if (Current is null || (session.Subscription?.SubscriptionId == Current.SubscriptionId && session.Tenant?.TenantId == Current.TenantId)) return;
            Current = null;
            Error = null;
        }

        Updated?.Invoke();
    }
}
