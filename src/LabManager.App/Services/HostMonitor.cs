using LabManager.App.Features;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using Microsoft.UI.Dispatching;

namespace LabManager.App.Services;

/// <summary>
/// The labs and machines of this host as they were last seen, shared by the pages, the map and the search box.
/// A page shows <see cref="Current"/> at once and again on each <see cref="Updated"/>, instead of loading its
/// own copy each time it opens.
///
/// Everything here is used on the UI thread. Only the reading happens elsewhere.
/// </summary>
public sealed class HostMonitor(InventoryService inventory)
{
    private DispatcherQueue? _queue;
    private DispatcherQueueTimer? _minute;
    private bool _watching;
    private bool _reading;
    private bool _readAgain;

    /// <summary>Null until the first read.</summary>
    public HostOverview? Current { get; private set; }

    /// <summary>Set when Hyper-V could not be read. Machine states are then unknown, not missing.</summary>
    public string? HyperVError { get; private set; }

    public string? LabStoreError { get; private set; }

    public DateTimeOffset? ReadAt { get; private set; }

    /// <summary>Raised when a read brought something, also when it failed.</summary>
    public event Action? Updated;

    /// <summary>
    /// Raised once a minute while the window can be seen, also when nothing changed. A page that shows what the
    /// features know asks them again then: Azure does not announce a change, so a feature reads it when it is asked.
    /// </summary>
    public event Action? MinutePassed;

    public LabOverview? FindLab(string name) =>
        Current?.Labs.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Watches the host while the window can be seen, and reads at once when it is seen again. Watching asks
    /// Hyper-V every few seconds, which nobody needs behind a minimized window.
    /// </summary>
    public void Watch(DispatcherQueue queue, bool visible)
    {
        _queue = queue;
        if (visible == _watching) return;

        _watching = visible;
        if (_minute is null)
        {
            _minute = queue.CreateTimer();
            _minute.Interval = TimeSpan.FromMinutes(1);
            _minute.Tick += (_, _) => MinutePassed?.Invoke();
        }

        if (visible)
        {
            inventory.Changed += OnChanged;
            _minute.Start();
            _ = RefreshAsync();
        }
        else
        {
            inventory.Changed -= OnChanged;
            _minute.Stop();
        }
    }

    private void OnChanged(object? sender, EventArgs e) => _queue?.TryEnqueue(() => _ = RefreshAsync());

    /// <summary>For a refresh button, and after a change in Azure: reads what labs have there as well.</summary>
    public async Task RefreshAllAsync()
    {
        // An expired sign-in keeps what was read last. Reading without one would drop it.
        if (AzureFeature.Session.Current.IsSignedIn && AppServices.Access.CanView(CapabilityArea.Azure)) await AzureFeature.Inventory.RefreshAsync();
        await RefreshAsync();
    }

    /// <summary>Reads now. Call it on the UI thread.</summary>
    public async Task RefreshAsync()
    {
        if (_reading)
        {
            // The read that is under way may have missed the change this call is about.
            _readAgain = true;
            return;
        }

        _reading = true;
        try
        {
            do
            {
                _readAgain = false;

                // Structure and state first. The addresses take several seconds longer.
                var result = await inventory.LoadAsync();
                Publish(result.Overview, result.HyperVError, result.LabStoreError);
                Publish(await inventory.AttachGuestAddressesAsync(result.Overview), result.HyperVError, result.LabStoreError);
            }
            while (_readAgain);
        }
        catch (Exception ex)
        {
            App.Log($"Reading the host failed: {ex}");
            Publish(Current ?? new HostOverview { HostStateKnown = false }, ex.Message, LabStoreError);
        }
        finally
        {
            _reading = false;
        }
    }

    private void Publish(HostOverview overview, string? hyperVError, string? labStoreError)
    {
        Current = overview;
        HyperVError = hyperVError;
        LabStoreError = labStoreError;
        ReadAt = DateTimeOffset.Now;
        Updated?.Invoke();
    }
}
