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
/// assistant and the capability checks. A page shows <see cref="Current"/> at once and again on <see cref="Updated"/>.
/// </summary>
public sealed class NetworkMonitor
{
    /// <summary>How old a reading may be when a check asks. So checks that run at the same time share one.</summary>
    private static readonly TimeSpan FreshEnough = TimeSpan.FromSeconds(3);

    /// <summary>How long a page that opens shows a reading before it asks for a new one.</summary>
    private static readonly TimeSpan ShownFor = TimeSpan.FromSeconds(20);

    /// <summary>Without the test of the connection, which waits for answers. Only a plan needs that.</summary>
    private const HostNetworkParts ToShow = HostNetworkParts.Picture & ~HostNetworkParts.Connection;

    public static NetworkMonitor Shared { get; } = new();

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly Lazy<AddressPlanner> _addresses = new(() => new AddressPlanner(
        FeatureModules.All.OfType<IAddressPlanFeature>().SelectMany(f => f.CreateAddressPlanContributors()).ToList(), AppServices.Access));

    private DispatcherQueue? _queue;
    private bool _refreshing;
    private bool _refreshAgain;

    /// <summary>Null until the first read.</summary>
    public NetworkState? Current { get; private set; }

    /// <summary>Why the last read failed as a whole, or null. A part that failed is a finding.</summary>
    public string? Error { get; private set; }

    /// <summary>Raised on the UI thread after each read.</summary>
    public event Action? Updated;

    /// <summary>
    /// Follows the host from now on: reads again when a lab, a machine or a job changed something. Call it on the
    /// UI thread, as often as you like.
    /// </summary>
    public void Watch()
    {
        if (_queue is not null) return;

        _queue = DispatcherQueue.GetForCurrentThread();
        App.Host.Updated += () => _ = RefreshAsync();
        if (App.Host.Current is not null) _ = RefreshAsync();
    }

    /// <summary>
    /// For a page that opens: follows the host, and reads again unless that was done a moment ago. Nothing tells the
    /// app when someone changes a route or a NAT network by other means.
    /// </summary>
    public void Open()
    {
        Watch();
        if (Current is not { } current || DateTimeOffset.Now - current.ReadAt > ShownFor) _ = RefreshAsync();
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
                var before = Current;
                await Task.Run(() => ReadAsync(ToShow, notBefore: null, CancellationToken.None));

                // Home and the Capabilities page follow the checks, not this monitor.
                if (before is not null && !SameFindings(before, Current)) _ = AppServices.Capabilities.CheckAsync(NetworkCapabilities.Health);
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

    private static bool SameFindings(NetworkState before, NetworkState? now) =>
        now is not null && before.Findings.Select(f => f.Id).SequenceEqual(now.Findings.Select(f => f.Id));

    /// <summary>The state as it is, for a check in the background. A reading that is a few seconds old will do.</summary>
    public Task<NetworkState> GetAsync(CancellationToken cancellationToken) => ReadAsync(ToShow, DateTimeOffset.Now - FreshEnough, cancellationToken);

    /// <summary>Builds a plan for the host as it is now. For <see cref="Design.PlanFlow"/> and for fixes.</summary>
    /// <param name="confirm">What the user types when something is deleted. Null for the name of the first thing that is.</param>
    public Task<ChangePlan> PlanAsync(
        string title, Func<NetworkOverview, NetworkPlanPart> request, string? confirm = null, CancellationToken cancellationToken = default) =>
        PlanAsync(title, (state, _) => request(state), confirm, cancellationToken);

    /// <summary>The same for a request that also needs the addresses of the other features.</summary>
    public async Task<ChangePlan> PlanAsync(
        string title, Func<NetworkOverview, AddressPlan, NetworkPlanPart> request, string? confirm = null, CancellationToken cancellationToken = default)
    {
        AppServices.Access.RequireView(CapabilityArea.Network, "Planning a change to the network");

        var state = await ReadAsync(HostNetworkParts.Picture, notBefore: null, cancellationToken);
        return HostNetworkPlan.Create(title, request(state.Overview, state.Addresses), confirm: confirm);
    }

    /// <param name="notBefore">A reading that started at this time or later will do. Null for a new one.</param>
    private async Task<NetworkState> ReadAsync(HostNetworkParts parts, DateTimeOffset? notBefore, CancellationToken cancellationToken)
    {
        await _oneAtATime.WaitAsync(cancellationToken);
        try
        {
            if (Current is { } current && current.ReadAt >= notBefore) return current;

            var started = DateTimeOffset.Now;
            var network = NetworkBackend.Reader.ReadAsync(parts, cancellationToken);
            var (host, labProblem) = await Task.Run(ReadHost, cancellationToken);

            var overview = new NetworkOverview(await network with { ReadAt = started }, WithAddresses(host), labProblem);
            var addresses = await _addresses.Value.BuildAsync(overview, cancellationToken);

            Current = new NetworkState(overview, addresses, NetworkDiagnosis.Run(overview, addresses));
            Publish(null);
            return Current;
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
    }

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
