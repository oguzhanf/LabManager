using System.Diagnostics;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>
/// The overview graph refreshes live state from WMI, so the fast pass has to stay
/// quick. These record real cost and fail only on a gross regression.
/// </summary>
public class HyperVInventoryPerformanceTests(ITestOutputHelper output)
{
    [LiveHostFact]
    public void FastInventory_IsQuickEnoughToDriveTheGraph()
    {
        var inventory = new HyperVInventory();

        // Warm up: the first WMI call in a process pays connection setup.
        _ = inventory.GetVirtualMachines();

        var stopwatch = Stopwatch.StartNew();
        var machines = inventory.GetVirtualMachines();
        var switches = inventory.GetVirtualSwitches();
        stopwatch.Stop();

        output.WriteLine(
            $"fast pass: {machines.Count} machines, {switches.Count} switches in {stopwatch.ElapsedMilliseconds} ms");

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4),
            $"Fast inventory took {stopwatch.ElapsedMilliseconds} ms, too slow to drive the graph.");
    }

    [LiveHostFact]
    public void GuestAddressLookup_IsTheExpensivePass()
    {
        var inventory = new HyperVInventory();
        _ = inventory.GetVirtualMachines();

        var fast = Stopwatch.StartNew();
        _ = inventory.GetVirtualMachines();
        fast.Stop();

        var guest = Stopwatch.StartNew();
        var addresses = inventory.GetGuestIpAddresses();
        guest.Stop();

        output.WriteLine(
            $"fast pass {fast.ElapsedMilliseconds} ms vs guest addresses {guest.ElapsedMilliseconds} ms " +
            $"for {addresses.Count} machines");

        // Without a running machine, there is nobody to ask.
        if (addresses.Count == 0) return;

        // Documents why the two are separate. If this ever stops holding, the
        // split has lost its purpose and should be revisited.
        Assert.True(guest.Elapsed > fast.Elapsed,
            "Guest address lookup is no longer the expensive pass; reconsider the split.");
    }
}
