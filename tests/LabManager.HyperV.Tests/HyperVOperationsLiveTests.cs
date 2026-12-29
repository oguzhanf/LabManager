using LabManager.Core.Models;

namespace LabManager.HyperV.Tests;

/// <summary>
/// Read-only checks of the real PowerShell plumbing and the new inventory fields.
/// These only run operations that contain no mutating cmdlet (listing and
/// inspection) and only when LABMANAGER_LIVE_TESTS=1. No test here starts, stops or
/// changes anything.
/// </summary>
public class HyperVOperationsLiveTests
{
    private static HostVirtualMachine FirstVm() => new HyperVInventory().GetVirtualMachines().First();

    [LiveHostFact]
    public async Task ListHostAdapters_RunsEndToEnd()
    {
        var result = await new HyperVOperations(new FixedAccess(LabManager.Core.Capabilities.AccessLevel.View)).ListHostAdaptersAsync();

        Assert.True(result.Success, result.Error);
        Assert.NotNull(result.GetData<List<System.Text.Json.JsonElement>>());
    }

    [LiveHostFact]
    public async Task GetVmDetails_ReturnsConfigurationFirmwareDisksAndServices()
    {
        var vm = FirstVm();

        var result = await new HyperVOperations(new FixedAccess(LabManager.Core.Capabilities.AccessLevel.View)).GetVmDetailsAsync(vm.Id);

        Assert.True(result.Success, result.Error);
        using var doc = System.Text.Json.JsonDocument.Parse(result.DataJson!);
        Assert.Equal(vm.Name, doc.RootElement.GetProperty("Name").GetString());
        Assert.Equal(vm.Generation, doc.RootElement.GetProperty("Generation").GetInt32());
        Assert.True(doc.RootElement.TryGetProperty("IntegrationServices", out _));
        Assert.True(doc.RootElement.GetProperty("Firmware").TryGetProperty("BootOrder", out _));
    }

    [LiveHostFact]
    public async Task GetRemovalPlan_ListsDisksAndChangesNothing()
    {
        var vm = FirstVm();

        var result = await new HyperVOperations(new FixedAccess(LabManager.Core.Capabilities.AccessLevel.View)).GetRemovalPlanAsync(vm.Id);

        Assert.True(result.Success, result.Error);
        Assert.Contains("Disks", result.DataJson);
        Assert.Equal(vm.Name, new HyperVInventory().GetVirtualMachines().First(m => m.Id == vm.Id).Name);
    }

    [LiveHostFact]
    public async Task UnknownVmId_ComesBackAsAnError()
    {
        var result = await new HyperVOperations(new FixedAccess(LabManager.Core.Capabilities.AccessLevel.View)).ListCheckpointsAsync(Guid.NewGuid().ToString());

        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [LiveHostFact]
    public void Adapters_AreNeverUnresolvedOnAHealthyHost()
    {
        var machines = new HyperVInventory().GetVirtualMachines();
        var unresolved = machines.SelectMany(m => m.NetworkAdapters.Select(n => (m.Name, n)))
            .Where(x => x.n.Binding == SwitchBinding.Unresolved)
            .ToList();

        Assert.Empty(unresolved);
    }

    [LiveHostFact]
    public void SwitchConnectionCounts_MatchTheAdaptersOfRealVms()
    {
        var inventory = new HyperVInventory();
        var perSwitch = inventory.GetVirtualMachines()
            .SelectMany(m => m.NetworkAdapters)
            .Where(n => n.SwitchId.Length > 0)
            .GroupBy(n => n.SwitchId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        foreach (var sw in inventory.GetVirtualSwitches())
            Assert.Equal(perSwitch.GetValueOrDefault(sw.Id), sw.ConnectedAdapterCount);
    }

    [LiveHostFact]
    public void HostInfo_ReportsFreeMemoryAndVolumes()
    {
        var host = new HyperVInventory().GetHostInfo();

        Assert.InRange(host.AvailableMemoryBytes, 1, host.TotalMemoryBytes);
        Assert.NotEmpty(host.Volumes);
        Assert.All(host.Volumes, v => Assert.InRange(v.FreeBytes, 0, v.TotalBytes));
    }

    [LiveHostFact]
    public void GuestAddressesByAdapter_MatchAdaptersOfTheSameVm()
    {
        var inventory = new HyperVInventory();
        var machines = inventory.GetVirtualMachines().ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var (vmId, byAdapter) in inventory.GetGuestIpAddressesByAdapter())
        {
            if (!machines.TryGetValue(vmId, out var vm)) continue;

            var attached = vm.WithGuestAddresses(byAdapter);
            Assert.True(attached.NetworkAdapters.Any(n => n.GuestIpAddresses.Count > 0),
                $"{vm.Name}: guest addresses matched none of its adapters.");
        }
    }
}
