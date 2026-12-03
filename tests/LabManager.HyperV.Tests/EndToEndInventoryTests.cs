using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>
/// The whole read path against the real machine: AutomatedLab's lab store joined
/// to live Hyper-V state, then turned into the graph the overview draws.
///
/// This is what proves the application shows real data rather than merely
/// starting without crashing.
/// </summary>
public class EndToEndInventoryTests(ITestOutputHelper output)
{
    private static HostOverview BuildOverview(bool includeAddresses = false)
    {
        var inventory = new HyperVInventory();
        var labs = new LabStoreReader().ReadAllLabs();
        var machines = inventory.GetVirtualMachines();

        if (includeAddresses)
        {
            var addresses = inventory.GetGuestIpAddresses();
            machines = machines
                .Select(m => addresses.TryGetValue(m.Id, out var ips)
                    ? m with { GuestIpAddresses = ips }
                    : m)
                .ToList();
        }

        return LabInventoryBuilder.Build(
            labs, machines, inventory.GetVirtualSwitches(), inventory.GetHostInfo());
    }

    [LiveHostFact]
    public void RealHost_ProducesLabsMachinesAndSwitches()
    {
        var overview = BuildOverview();

        output.WriteLine($"{overview.Labs.Count} labs, {overview.DistinctMachines.Count} machines, " +
                         $"{overview.Switches.Count} switches");

        foreach (var lab in overview.Labs)
            output.WriteLine($"  {lab.Name}: {lab.DefinedCount} defined, {lab.DeployedCount} deployed, " +
                             $"{lab.RunningCount} running, health {lab.Health}");

        Assert.NotEmpty(overview.Labs);
        Assert.NotEmpty(overview.DistinctMachines);
        Assert.NotEmpty(overview.Switches);
        Assert.NotNull(overview.Host);
    }

    [LiveHostFact]
    public void RealHost_EveryDeployedMachineResolvesAState()
    {
        var deployed = BuildOverview().DistinctMachines.Where(m => m.IsDeployed).ToList();

        Assert.NotEmpty(deployed);
        Assert.All(deployed, m => Assert.NotEqual(VmState.Unknown, m.State));
    }

    [LiveHostFact]
    public void RealHost_LabManagedMachinesCarryRoles()
    {
        var overview = BuildOverview();

        var withRoles = overview.DistinctMachines.Where(m => m.RoleNames.Count > 0).ToList();

        output.WriteLine($"{withRoles.Count} machines carry roles");
        foreach (var machine in withRoles.Take(10))
            output.WriteLine($"  {machine.Name}: {string.Join(", ", machine.RoleNames)}");

        Assert.NotEmpty(withRoles);

        // Every role name must exist in the catalogue, or the picker and the
        // deployed reality have diverged.
        Assert.All(withRoles.SelectMany(m => m.RoleNames), roleName =>
            Assert.NotNull(Core.Roles.RoleCatalog.Find(roleName)));
    }

    [LiveHostFact]
    public void RealHost_MachinesReportAddresses()
    {
        var overview = BuildOverview(includeAddresses: true);

        var addressed = overview.DistinctMachines
            .Where(m => m.DisplayIpAddress is not null)
            .ToList();

        output.WriteLine($"{addressed.Count} of {overview.DistinctMachines.Count} machines have an address");
        foreach (var machine in addressed.Take(8))
            output.WriteLine($"  {machine.Name}: {machine.DisplayIpAddress}" +
                             (machine.HasAddressDrift ? " (drifted from plan)" : ""));

        Assert.NotEmpty(addressed);
    }

    [LiveHostFact]
    public void RealHost_GraphIsWellFormed()
    {
        var graph = LabGraphBuilder.Build(BuildOverview(includeAddresses: true));

        output.WriteLine($"graph: {graph.Nodes.Count} nodes, {graph.Edges.Count} edges");

        Assert.NotEmpty(graph.Nodes);

        var ids = graph.Nodes.Select(n => n.Id).ToHashSet();
        Assert.All(graph.Edges, e =>
        {
            Assert.Contains(e.FromId, ids);
            Assert.Contains(e.ToId, ids);
        });

        Assert.Equal(graph.Nodes.Count, ids.Count);
    }

    [LiveHostFact]
    public void RealHost_GraphLaysOutWithoutDegeneratepositions()
    {
        var graph = LabGraphBuilder.Build(BuildOverview());

        var positions = ForceDirectedLayout.Compute(graph);

        Assert.Equal(graph.Nodes.Count, positions.Count);
        Assert.All(positions, p =>
        {
            Assert.False(double.IsNaN(p.X) || double.IsNaN(p.Y), $"{p.Id} has no position");
            Assert.False(double.IsInfinity(p.X) || double.IsInfinity(p.Y));
        });

        // Nodes must not all pile onto one point.
        var distinct = positions.Select(p => (Math.Round(p.X), Math.Round(p.Y))).Distinct().Count();
        output.WriteLine($"{distinct} distinct positions for {positions.Count} nodes");

        Assert.True(distinct > positions.Count * 0.9,
            "Layout collapsed: most nodes share a position.");
    }

    [LiveHostFact]
    public void RealHost_EveryLabGetsAHealthVerdictWithAnExplanation()
    {
        var overview = BuildOverview();

        foreach (var lab in overview.Labs)
        {
            output.WriteLine($"{lab.Name}: {lab.Health} — {lab.HealthDetail}");

            // An unhealthy lab must say why, or the badge is not actionable.
            if (lab.Health != LabHealth.Healthy)
                Assert.False(string.IsNullOrWhiteSpace(lab.HealthDetail),
                    $"Lab {lab.Name} is {lab.Health} but gives no explanation.");
        }
    }

    [LiveHostFact]
    public void RealHost_MachineNamesAreNotDuplicatedInTheGraph()
    {
        var graph = LabGraphBuilder.Build(BuildOverview());

        var duplicates = graph.Nodes
            .Where(n => n.Kind == GraphNodeKind.Machine)
            .GroupBy(n => n.Label, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        Assert.True(duplicates.Count == 0,
            $"These machines are drawn more than once: {string.Join(", ", duplicates)}");
    }
}
