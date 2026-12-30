using LabManager.App.Features;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using Microsoft.UI.Dispatching;

namespace LabManager.App.Services;

/// <summary>The networks of this host as they were at one moment, and what follows from them.</summary>
public sealed record NetworkState(NetworkOverview Overview, AddressPlan Addresses, IReadOnlyList<NetworkFinding> Findings)
{
    public DateTimeOffset ReadAt => Overview.Network.ReadAt;

    public NetworkFinding? FindFinding(string? id) => Findings.FirstOrDefault(f => f.Id == id);
}

/// <summary>
/// The networks of this host as they were last seen, shared by the pages, Home, the map, the search box, the
/// assistant and the capability checks. From its first use on it follows the host: it reads again when a lab, a
/// machine or a job changed something.
/// </summary>
public sealed class NetworkMonitor
{
    /// <summary>How old a reading may be when a check asks. So checks that run at the same time share one.</summary>
    private static readonly TimeSpan FreshEnough = TimeSpan.FromSeconds(3);

    /// <summary>The same for a page that opens.</summary>
    private static readonly TimeSpan ShownFor = TimeSpan.FromSeconds(20);

    /// <summary>The same for Home and the map, which ask once a minute as long as they are open.</summary>
    private static readonly TimeSpan KnownFor = TimeSpan.FromSeconds(50);

    /// <summary>
    /// How long a page waits for the networks of other features. How fast Azure answers must not decide when someone
    /// sees the switches of this host.
    /// </summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);

    /// <summary>Without the test of the connection, which waits for answers. Only a plan needs that.</summary>
    private const HostNetworkParts ToShow = HostNetworkParts.Picture & ~HostNetworkParts.Connection;

    public static NetworkMonitor Shared { get; } = new();

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly Lazy<AddressPlanner> _addresses;

    /// <summary>When the last reading began, also when it failed.</summary>
    private long _lastTry = long.MinValue / 2;

    private DispatcherQueue? _queue;
    private bool _refreshing;
    private bool _refreshAgain;
    private int _isLooking;

    private NetworkMonitor()
    {
        App.Host.Updated += OnHostUpdated;
        _addresses = new Lazy<AddressPlanner>(() =>
        {
            var planner = new AddressPlanner(
                FeatureModules.All.OfType<IAddressPlanFeature>().SelectMany(f => f.CreateAddressPlanContributors()).ToList(), AppServices.Access);
            planner.Answered += () => _ = AddAnswerAsync(planner);
            return planner;
        });
    }

    /// <summary>Null until the first read.</summary>
    public NetworkState? Current { get; private set; }

    /// <summary>Why the last read failed as a whole, or null. A part that failed is a finding.</summary>
    public string? Error { get; private set; }

    /// <summary>For pages: raised on the UI thread after each read, also when it failed.</summary>
    public event Action? Updated;

    /// <summary>
    /// Raised after each read that succeeded, on any thread. Not after one that failed: whoever asks again because of
    /// this would start the next one.
    /// </summary>
    public event Action? Changed;

    /// <summary>For a page that opens, on the UI thread: reads again, unless that was done a moment ago.</summary>
    public void Open()
    {
        _queue ??= DispatcherQueue.GetForCurrentThread();
        if (IsOlderThan(ShownFor)) _ = RefreshAsync();
    }

    /// <summary>
    /// What is known, for Home and the map, from any thread. When it is old, it is read again in the background:
    /// nothing tells the app when someone changes a route or a NAT network by other means.
    /// </summary>
    public NetworkState? Look()
    {
        // Until the host was read once, that read comes first. This one follows it.
        if (IsOlderThan(KnownFor) && App.Host.Current is not null && AppServices.Access.CanView(CapabilityArea.Network)
            && Interlocked.Exchange(ref _isLooking, 1) == 0)
            _ = LookAgainAsync();

        return Current;
    }

    private async Task LookAgainAsync()
    {
        try
        {
            await Task.Run(() => ReadAsync(ToShow, DateTimeOffset.Now - KnownFor, Patience, CancellationToken.None));
        }
        catch (Exception ex)
        {
            App.Log($"Reading the networks of this host failed: {ex}");
        }
        finally
        {
            Volatile.Write(ref _isLooking, 0);
        }
    }

    private bool IsOlderThan(TimeSpan age) => Environment.TickCount64 - Volatile.Read(ref _lastTry) > age.TotalMilliseconds;

    /// <summary>Raised on the UI thread, also when something in the background was the first to use this monitor.</summary>
    private void OnHostUpdated()
    {
        _queue ??= DispatcherQueue.GetForCurrentThread();
        _ = RefreshAsync();
    }

    /// <summary>Reads now, unless the area is off. Call it on the UI thread.</summary>
    public async Task RefreshAsync()
    {
        if (!AppServices.Access.CanView(CapabilityArea.Network)) return;

        if (_refreshing)
        {
            // The read that is under way may have missed the change this call is about.
            _refreshAgain = true;
            return;
        }

        _refreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                var asked = DateTimeOffset.Now;
                await Task.Run(() => ReadAsync(ToShow, notBefore: asked, Patience, CancellationToken.None));
            }
            while (_refreshAgain);
        }
        catch (Exception ex)
        {
            App.Log($"Reading the networks of this host failed: {ex}");
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>The state as it is, for a check in the background. A reading that is a few seconds old will do.</summary>
    public Task<NetworkState> CheckAsync(CancellationToken cancellationToken) => ReadAsync(ToShow, DateTimeOffset.Now - FreshEnough, Patience, cancellationToken);

    /// <summary>The same with everything the other features know, which can take longer. For the assistant and for new networks.</summary>
    public Task<NetworkState> GetAsync(CancellationToken cancellationToken) => ReadAsync(ToShow, DateTimeOffset.Now - FreshEnough, patience: null, cancellationToken);

    /// <summary>Builds a plan for the host as it is now. For <see cref="Design.PlanFlow"/> and for fixes.</summary>
    /// <param name="confirm">What the user types when something is deleted. Null for the name of the first thing that is.</param>
    public async Task<ChangePlan> PlanAsync(
        string title, Func<NetworkOverview, NetworkPlanPart> request, string? confirm = null, CancellationToken cancellationToken = default)
    {
        var state = await ReadToPlanAsync(Patience, cancellationToken);
        return HostNetworkPlan.Create(title, request(state.Overview), confirm: confirm);
    }

    /// <summary>The same for a request that also needs the addresses of the other features. It waits for all of them.</summary>
    public async Task<ChangePlan> PlanAsync(
        string title, Func<NetworkOverview, AddressPlan, NetworkPlanPart> request, string? confirm = null, CancellationToken cancellationToken = default)
    {
        var state = await ReadToPlanAsync(patience: null, cancellationToken);
        return HostNetworkPlan.Create(title, request(state.Overview, state.Addresses), confirm: confirm);
    }

    private Task<NetworkState> ReadToPlanAsync(TimeSpan? patience, CancellationToken cancellationToken)
    {
        AppServices.Access.RequireView(CapabilityArea.Network, "Planning a change to the network");
        return ReadAsync(HostNetworkParts.Picture, notBefore: null, patience, cancellationToken);
    }

    /// <param name="notBefore">A reading that started at this time or later will do. Null for a new one.</param>
    /// <param name="patience">How long to wait for the other features. Null to have all their answers.</param>
    private async Task<NetworkState> ReadAsync(HostNetworkParts parts, DateTimeOffset? notBefore, TimeSpan? patience, CancellationToken cancellationToken)
    {
        NetworkState? before;
        NetworkState now;

        await _oneAtATime.WaitAsync(cancellationToken);
        try
        {
            before = Current;
            if (before is not null && before.ReadAt >= notBefore && (patience is not null || !before.Addresses.IsWaiting)) return before;

            Volatile.Write(ref _lastTry, Environment.TickCount64);
            Current = now = await ReadNowAsync(parts, patience, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Publish(ex.Message);
            throw;
        }
        finally
        {
            _oneAtATime.Release();
        }

        Announce(before, now);
        return now;
    }

    /// <summary>Another feature has said something after the last reading. This host is still as it was then.</summary>
    private async Task AddAnswerAsync(AddressPlanner planner)
    {
        try
        {
            NetworkState before, now;

            await _oneAtATime.WaitAsync();
            try
            {
                if (Current is not { } known) return;

                before = known;
                Current = now = Judge(before.Overview, planner.Build(before.Overview));
            }
            finally
            {
                _oneAtATime.Release();
            }

            Announce(before, now);
        }
        catch (Exception ex)
        {
            App.Log($"The networks of another feature could not be added: {ex}");
        }
    }

    private void Announce(NetworkState? before, NetworkState now)
    {
        Publish(null);
        Changed?.Invoke();

        // The Capabilities page follows the checks, not this monitor.
        if (!(before?.Findings ?? []).Select(f => f.Id).SequenceEqual(now.Findings.Select(f => f.Id)))
            _ = AppServices.Capabilities.CheckAsync(NetworkCapabilities.Health);
    }

    private async Task<NetworkState> ReadNowAsync(HostNetworkParts parts, TimeSpan? patience, CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.Now;
        var network = NetworkBackend.Reader.ReadAsync(parts, cancellationToken);
        var (host, labProblem) = await Task.Run(ReadHost, cancellationToken);

        var overview = new NetworkOverview(await network with { ReadAt = started }, WithAddresses(host), labProblem);
        return Judge(overview, await _addresses.Value.BuildAsync(overview, patience, cancellationToken));
    }

    private static NetworkState Judge(NetworkOverview overview, AddressPlan addresses) =>
        new(overview, addresses, NetworkDiagnosis.Run(overview, addresses));

    private void Publish(string? error)
    {
        Error = error;
        _queue?.TryEnqueue(() => Updated?.Invoke());
    }

    /// <summary>
    /// The labs and machines as they are now. Not through <see cref="InventoryService"/>: its watch reports what has
    /// changed since the last read there, so a read for this monitor would hide a change from all other pages.
    /// </summary>
    private static (HostOverview Host, string? LabProblem) ReadHost()
    {
        IReadOnlyList<Lab> labs = [];
        string? labProblem = null;

        try
        {
            labs = Backend.LabStore.ReadAllLabs();
        }
        catch (Exception ex)
        {
            labProblem = $"The lab definitions could not be read: {ex.Message}";
        }

        try
        {
            return (LabInventoryBuilder.Build(labs, Backend.HyperVInventory.GetVirtualMachines()), labProblem);
        }
        catch (Exception ex)
        {
            App.Log($"The networks are shown without the machines, because Hyper-V did not answer: {ex.Message}");
            return (LabInventoryBuilder.Build(labs, [], hostStateKnown: false), labProblem);
        }
    }

    /// <summary>
    /// Adds the addresses the machines report. Asking for them takes seconds, so they come from the last look the app
    /// took. The rest of the host view is new.
    /// </summary>
    private static HostOverview WithAddresses(HostOverview host)
    {
        var known = (App.Host.Current?.DistinctMachines ?? []).Where(m => m.Host is { GuestIpAddresses.Count: > 0 })
            .DistinctBy(m => m.Host!.Id).ToDictionary(m => m.Host!.Id, m => m.Host!.GuestIpAddresses);

        MachineOverview Add(MachineOverview machine) => machine.Host is { GuestIpAddresses.Count: 0 } live && known.TryGetValue(live.Id, out var addresses)
            ? machine with { Host = live with { GuestIpAddresses = addresses } }
            : machine;

        return known.Count == 0 ? host : host with
        {
            Labs = host.Labs.Select(l => l with { Machines = l.Machines.Select(Add).ToList() }).ToList(),
            UnmanagedMachines = host.UnmanagedMachines.Select(Add).ToList(),
        };
    }
}
