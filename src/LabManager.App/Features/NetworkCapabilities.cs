using LabManager.App.Services;
using LabManager.Core.Capabilities;
using LabManager.Core.Networking;

namespace LabManager.App.Features;

/// <summary>What the networks of this host can do. The rules are in <see cref="NetworkReadiness"/>.</summary>
internal static class NetworkCapabilities
{
    public const string Health = "network.health";

    public static IReadOnlyList<ICapabilityProvider> Create() =>
    [
        Provider("network.switches", "Virtual switches", 10, "Connect machines to each other, to this host and to physical networks.", (r, _) => r.Switches()),
        Provider("network.nat", "NAT for labs", 20, "Machines reach other networks through the address of this host.", (r, _) => r.Nat()),
        Provider("network.external", "Physical network", 30, "Machines are on the physical network themselves, next to this host.", (r, _) => r.External()),
        Provider("network.names", "Lab names on this host", 40, "This host finds the machines of a lab by name, without a change to its own DNS servers.", (r, s) => r.Names(s.Findings)),
        Provider("network.dhcp", "DHCP server", 50, "This host gives out addresses on a lab switch.", (r, _) => r.Dhcp()),
        Provider(Health, "Network health", 60, "Looks for problems with switches, addresses, NAT and what labs need from this host.", (r, s) => r.Health(s.Findings)),
    ];

    /// <summary>
    /// Optional, because a host works without each of them. What is wrong comes to Home from the findings, and once
    /// is enough.
    /// </summary>
    private static CapabilityProvider Provider(
        string id, string title, int order, string description, Func<NetworkReadiness, NetworkState, CapabilityReport> check) =>
        new(new()
        {
            Id = id, Title = title, Area = CapabilityArea.Network, Order = order, Description = description,
            DependsOn = [MachinesFeature.HyperV], IsOptional = true,
        }, async cancellationToken =>
        {
            var state = await NetworkMonitor.Shared.CheckAsync(cancellationToken);
            return check(new NetworkReadiness(state.Overview, ToFix), state);
        });

    private static CapabilityFix ToFix(string id, NetworkRepair repair) => new()
    {
        Id = $"network.fix:{id}",
        Title = repair.Title,
        BuildPlanAsync = cancellationToken => NetworkMonitor.Shared.PlanAsync(repair.Title, repair.Plan, cancellationToken: cancellationToken),
    };
}
