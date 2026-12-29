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
        if (visible)
        {
            inventory.Changed += OnChanged;
            _ = RefreshAsync();
        }
        else
        {
            inventory.Changed -= OnChanged;
        }
    }

    private void OnChanged(object? sender, EventArgs e) => _queue?.TryEnqueue(() => _ = RefreshAsync());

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
