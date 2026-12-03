using LabManager.Core.Models;

namespace LabManager.HyperV.Tests;

/// <summary>
/// Tests that read the real Hyper-V host. They are read-only, but they need
/// Hyper-V and an elevated process, so they only run when LABMANAGER_LIVE_TESTS=1.
/// </summary>
public class HyperVInventoryLiveTests
{
    [LiveHostFact]
    public void GetVirtualMachines_ReturnsMachinesWithIdentity()
    {
        var machines = new HyperVInventory().GetVirtualMachines();

        Assert.NotEmpty(machines);
        Assert.All(machines, m =>
        {
            Assert.False(string.IsNullOrWhiteSpace(m.Name));
            Assert.True(Guid.TryParse(m.Id, out _), $"{m.Name} has a non-GUID id '{m.Id}'");
        });
    }

    [LiveHostFact]
    public void GetVirtualMachines_ResolvesStateForEveryMachine()
    {
        var machines = new HyperVInventory().GetVirtualMachines();

        Assert.All(machines, m => Assert.NotEqual(VmState.Unknown, m.State));
    }

    [LiveHostFact]
    public void GetVirtualMachines_ReportsPlausibleHardware()
    {
        var machines = new HyperVInventory().GetVirtualMachines();

        Assert.All(machines, m =>
        {
            Assert.InRange(m.ProcessorCount, 1, 512);
            Assert.True(m.MemoryStartupBytes > 0, $"{m.Name} reported no startup memory");
            Assert.InRange(m.Generation, 1, 2);
        });
    }

    [LiveHostFact]
    public void GetVirtualMachines_MachineIdsAreUnique()
    {
        var machines = new HyperVInventory().GetVirtualMachines();

        Assert.Equal(machines.Count, machines.Select(m => m.Id).Distinct().Count());
    }

    [LiveHostFact]
    public void GetVirtualMachines_DoesNotIncludeGuestAddresses()
    {
        // Guest addresses come from a separate, much slower query. Keeping them out
        // of the fast path is the whole point of the split.
        var machines = new HyperVInventory().GetVirtualMachines();

        Assert.All(machines, m => Assert.Empty(m.GuestIpAddresses));
    }

    [LiveHostFact]
    public void GetGuestIpAddresses_ReportsAddressesForRunningMachines()
    {
        var inventory = new HyperVInventory();
        var running = inventory.GetVirtualMachines().Where(m => m.IsRunning).ToList();

        if (running.Count == 0) return; // Nothing running; nothing to assert.

        var addresses = inventory.GetGuestIpAddresses();

        // Integration services need a moment after boot, so assert the mechanism
        // works at all rather than that every VM has reported in.
        Assert.Contains(running, m => addresses.ContainsKey(m.Id));
    }

    [LiveHostFact]
    public void GuestAddresses_AttachToMachinesAndYieldAnIpv4Address()
    {
        var inventory = new HyperVInventory();
        var addresses = inventory.GetGuestIpAddresses();

        if (addresses.Count == 0) return;

        var withAddresses = inventory.GetVirtualMachines()
            .Select(m => addresses.TryGetValue(m.Id, out var ips)
                ? m with { GuestIpAddresses = ips }
                : m)
            .Where(m => m.GuestIpAddresses.Count > 0)
            .ToList();

        Assert.NotEmpty(withAddresses);
        Assert.Contains(withAddresses, m => m.PrimaryIpv4Address is not null);
    }

    [LiveHostFact]
    public void GetVirtualSwitches_ReturnsNamedSwitches()
    {
        var switches = new HyperVInventory().GetVirtualSwitches();

        Assert.NotEmpty(switches);
        Assert.All(switches, s => Assert.False(string.IsNullOrWhiteSpace(s.Name)));
    }

    [LiveHostFact]
    public void NetworkAdapters_ResolveToRealSwitchNames()
    {
        var inventory = new HyperVInventory();
        var switchNames = inventory.GetVirtualSwitches().Select(s => s.Name).ToHashSet();

        var connected = inventory.GetVirtualMachines()
            .SelectMany(m => m.NetworkAdapters)
            .Where(a => a.IsConnected)
            .ToList();

        if (connected.Count == 0) return;

        Assert.All(connected, a => Assert.Contains(a.SwitchName, switchNames));
    }

    [LiveHostFact]
    public void GetHostInfo_ReportsHostCapacity()
    {
        var host = new HyperVInventory().GetHostInfo();

        Assert.False(string.IsNullOrWhiteSpace(host.ComputerName));
        Assert.True(host.LogicalProcessorCount > 0);
        Assert.True(host.TotalMemoryBytes > 0);
    }
}
