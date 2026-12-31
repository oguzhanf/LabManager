using System.Text.Json;
using LabManager.App.Features;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.HyperV;

namespace LabManager.App.Services;

/// <summary>Reports how a refresh went, so the UI can show partial results honestly.</summary>
public sealed record InventoryResult
{
    public required HostOverview Overview { get; init; }

    /// <summary>Set when Hyper-V could not be reached. Lab structure is still valid.</summary>
    public string? HyperVError { get; init; }

    /// <summary>Set when the lab store could not be read.</summary>
    public string? LabStoreError { get; init; }

    public bool HasErrors => HyperVError is not null || LabStoreError is not null;
}

/// <summary>
/// Assembles the host view from its three sources.
///
/// Lab structure comes from AutomatedLab's XML, which is effectively instant.
/// Live state comes from Hyper-V WMI in about 1.2 seconds. Guest addresses cost
/// another 3 seconds, so they are fetched separately and merged in afterwards —
/// the UI shows machines and their state without waiting for addresses.
/// Machines in Azure are added as <see cref="AzureFeature.Inventory"/> last read them.
///
/// Failures degrade rather than block: if Hyper-V is unreachable the lab
/// structure still renders, with live state simply unknown.
/// </summary>
public sealed class InventoryService(ILabStore labStore, IHyperVInventory hyperV) : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(800);

    private readonly ILabStore _labStore = labStore;
    private readonly IHyperVInventory _hyperV = hyperV;

    private readonly object _watchLock = new();
    private EventHandler? _changed;
    private FileSystemWatcher? _watcher;
    private Timer? _poll;
    private Timer? _debounce;
    private string? _stateSignature;
    private string? _azureSeen;
    private volatile bool _hasAzureLabs;
    private int _polling;

    /// <summary>What the guests last reported, so a new load does not lose the addresses until they are read again.</summary>
    private IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> _addresses =
        new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>>();

    public string LabStorePath => _labStore.StorePath;

    /// <summary>
    /// Raised, on a thread-pool thread, when the lab store changed on disk, the
    /// Hyper-V power state of any VM changed, or Azure was read and has other
    /// machines than before. Subscribers marshal to the UI thread
    /// and refresh. Watching starts with the first subscriber and stops with the
    /// last, so a page that is not showing costs nothing.
    /// </summary>
    public event EventHandler? Changed
    {
        add
        {
            lock (_watchLock)
            {
                _changed += value;
                StartWatching();
            }
        }
        remove
        {
            lock (_watchLock)
            {
                _changed -= value;
                if (_changed is null) StopWatching();
            }
        }
    }

    private void StartWatching()
    {
        if (_poll is not null) return;

        _poll = new Timer(_ => _ = PollAsync(), null, PollInterval, PollInterval);
        _debounce = new Timer(_ => RaiseChanged(), null, Timeout.Infinite, Timeout.Infinite);
        AzureFeature.Inventory.Updated += OnAzureRead;

        TryAttachWatcher();
    }

    private void StopWatching()
    {
        AzureFeature.Inventory.Updated -= OnAzureRead;
        _poll?.Dispose();
        _poll = null;
        _debounce?.Dispose();
        _debounce = null;
        _watcher?.Dispose();
        _watcher = null;
    }

    /// <summary>
    /// Watches the lab store recursively. The folder may not exist yet on a host that
    /// has never run AutomatedLab, so this is retried on each poll until it works.
    /// </summary>
    private void TryAttachWatcher()
    {
        if (_watcher is not null || !Directory.Exists(_labStore.StorePath)) return;

        try
        {
            var watcher = new FileSystemWatcher(_labStore.StorePath)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                             | NotifyFilters.LastWrite | NotifyFilters.Size,
            };

            watcher.Changed += OnStoreChanged;
            watcher.Created += OnStoreChanged;
            watcher.Deleted += OnStoreChanged;
            watcher.Renamed += OnStoreChanged;
            watcher.Error += (_, _) => ScheduleChange();
            watcher.EnableRaisingEvents = true;

            _watcher = watcher;
        }
        catch (Exception ex)
        {
            App.Log($"Could not watch the lab store '{_labStore.StorePath}': {ex.Message}");
        }
    }

    private void OnStoreChanged(object sender, FileSystemEventArgs e) => ScheduleChange();

    private void OnAzureRead()
    {
        var now = Describe(AzureFeature.Inventory.Current?.ToMachineView());
        lock (_watchLock)
        {
            if (now == _azureSeen) return;
            _azureSeen = now;
        }

        ScheduleChange();
    }

    /// <summary>As text, because records that hold lists are never equal.</summary>
    private static string Describe(AzureMachineView? azure) => JsonSerializer.Serialize(azure);

    /// <summary>One AutomatedLab operation rewrites many files; wait for the burst to end.</summary>
    private void ScheduleChange()
    {
        lock (_watchLock) _debounce?.Change(Debounce, Timeout.InfiniteTimeSpan);
    }

    private void RaiseChanged()
    {
        EventHandler? handler;
        lock (_watchLock) handler = _changed;

        try
        {
            handler?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            App.Log($"Inventory change handler failed: {ex}");
        }
    }

    /// <summary>
    /// Cheap Hyper-V check (one WMI query, about a second) that raises
    /// <see cref="Changed"/> only when a VM appeared, vanished or changed state.
    /// </summary>
    private async Task PollAsync()
    {
        // A slow WMI call must not stack polls on top of each other.
        if (Interlocked.Exchange(ref _polling, 1) == 1) return;

        try
        {
            TryAttachWatcher();
            if (_hasAzureLabs) AzureMonitor.Watch();

            var signature = await Task.Run(() =>
            {
                try
                {
                    return StateSignature(_hyperV.GetVirtualMachines());
                }
                catch (Exception)
                {
                    return "unavailable";
                }
            });

            bool changed;
            lock (_watchLock)
            {
                changed = _stateSignature is not null && _stateSignature != signature;
                _stateSignature = signature;
            }

            if (changed) RaiseChanged();
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    private static string StateSignature(IReadOnlyList<HostVirtualMachine> machines) =>
        string.Join(";", machines.OrderBy(m => m.Id, StringComparer.Ordinal).Select(m => $"{m.Id}:{m.Name}:{m.State}"));

    public void Dispose()
    {
        lock (_watchLock)
        {
            _changed = null;
            StopWatching();
        }
    }

    /// <summary>
    /// Loads labs and live state, without the slow guest address pass. Running machines keep the addresses they
    /// were last seen with.
    /// </summary>
    public Task<InventoryResult> LoadAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            IReadOnlyList<Lab> labs = [];
            string? labStoreError = null;

            try
            {
                labs = _labStore.ReadAllLabs();
            }
            catch (Exception ex)
            {
                labStoreError = ex.Message;
            }

            cancellationToken.ThrowIfCancellationRequested();

            IReadOnlyList<HostVirtualMachine> machines = [];
            IReadOnlyList<HostVirtualSwitch> switches = [];
            HyperVHostInfo? hostInfo = null;
            string? hyperVError = null;
            var machinesKnown = false;

            try
            {
                machines = _hyperV.GetVirtualMachines();
                machinesKnown = true;

                switches = _hyperV.GetVirtualSwitches();
                hostInfo = _hyperV.GetHostInfo();
            }
            catch (Exception ex)
            {
                hyperVError = ex.Message;
            }

            _hasAzureLabs = labs.Any(l => !l.IsHyperVOnly);
            if (_hasAzureLabs) AzureMonitor.Watch();
            var azure = AzureFeature.Inventory.Current?.ToMachineView();

            // Remember what this load saw, so the poll only reports later differences.
            lock (_watchLock)
            {
                _stateSignature = machinesKnown ? StateSignature(machines) : "unavailable";
                _azureSeen = Describe(azure);
            }

            // Without the VM list nothing can be called missing: the build marks
            // every machine's state unknown instead of "not on this host". The same
            // goes for a machine in Azure while Azure has not been read.
            var overview = LabInventoryBuilder.Build(labs, machines, switches, hostInfo, machinesKnown, azure) with { MachineFolder = FindMachineFolder() };
            var running = machines.Where(m => m.State == VmState.Running).Select(m => m.Id).ToHashSet();

            return new InventoryResult
            {
                Overview = GuestAddressAttacher.Attach(overview, _addresses.Where(a => running.Contains(a.Key)).ToDictionary()),
                HyperVError = hyperVError,
                LabStoreError = labStoreError,
            };
        }, cancellationToken);

    private static string? FindMachineFolder()
    {
        try { return FolderBackend.Folders.Current.Machines; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException) { return null; } // Settings says why
    }

    /// <summary>
    /// Fetches guest-reported addresses and returns an overview with them attached.
    /// Run after <see cref="LoadAsync"/> so the first paint is not delayed.
    /// </summary>
    public Task<HostOverview> AttachGuestAddressesAsync(
        HostOverview overview, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> addresses;

            try
            {
                addresses = _hyperV.GetGuestIpAddressesByAdapter();
            }
            catch (Exception)
            {
                // Addresses are an enhancement; failing to get them must not lose
                // the overview the user is already looking at.
                return overview;
            }

            cancellationToken.ThrowIfCancellationRequested();
            _addresses = addresses;
            return GuestAddressAttacher.Attach(overview, addresses);
        }, cancellationToken);
}
