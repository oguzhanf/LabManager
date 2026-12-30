using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.HyperV.Tests;

public class SwitchUsageTests
{
    private static HostVirtualSwitch Switch(string name) =>
        new() { Id = Guid.NewGuid().ToString(), Name = name, SwitchType = SwitchType.Internal };

    private static LabMachine Defined(string name, params string[] switches) =>
        new()
        {
            Name = name,
            NetworkAdapters = switches.Select(s => new LabNetworkAdapter { SwitchName = s }).ToList(),
        };

    private static HostVirtualMachine Live(string name, params HostNetworkAdapter[] nics) =>
        new() { Id = Guid.NewGuid().ToString(), Name = name, NetworkAdapters = nics };

    private static HostNetworkAdapter Nic(string sw, int vlan = 0, VlanMode mode = VlanMode.Untagged) =>
        new() { SwitchName = sw, SwitchId = "x", VlanMode = mode, VlanId = vlan };

    private static HostOverview Overview(
        IReadOnlyList<MachineOverview> labMachines, IReadOnlyList<HostVirtualSwitch> switches,
        IReadOnlyList<VirtualNetworkDefinition>? networks = null) =>
        new()
        {
            Labs =
            [
                new LabOverview
                {
                    Definition = new Lab { Name = "lab1", DirectoryPath = "x", Networks = networks ?? [] },
                    Machines = labMachines,
                },
            ],
            Switches = switches,
        };

    [Fact]
    public void PlannedBindingsOfUndeployedMachines_AreNotCountedAsUsage()
    {
        var overview = Overview(
            [
                new MachineOverview { LabName = "lab1", Definition = Defined("deployed", "net"), Host = Live("deployed", Nic("net")) },
                new MachineOverview { LabName = "lab1", Definition = Defined("ghost1", "net") },
                new MachineOverview { LabName = "lab1", Definition = Defined("ghost2", "net") },
            ],
            [Switch("net")]);

        var usage = SwitchUsage.Compute(overview)["net"];

        Assert.Equal(1, usage.LabMachineCount);
        Assert.Equal(2, usage.PlannedOnlyMachineCount);
    }

    [Fact]
    public void DeployedMachine_UsesItsLiveBinding_NotItsPlan()
    {
        var overview = Overview(
            [new MachineOverview { LabName = "lab1", Definition = Defined("vm", "planned-sw"), Host = Live("vm", Nic("actual-sw")) }],
            [Switch("planned-sw"), Switch("actual-sw")]);

        var usage = SwitchUsage.Compute(overview);

        Assert.Equal(0, usage["planned-sw"].LabMachineCount);
        Assert.Equal(1, usage["actual-sw"].LabMachineCount);
    }

    [Fact]
    public void UnmanagedMachines_AreNotLabUsage()
    {
        var overview = Overview([], [Switch("net")]) with
        {
            UnmanagedMachines = [new MachineOverview { Host = Live("hand-built", Nic("net")) }],
        };

        Assert.Equal(0, SwitchUsage.Compute(overview)["net"].LabMachineCount);
    }

    [Fact]
    public void Vlans_AreCollectedFromLiveAdapters()
    {
        var overview = Overview(
            [
                new MachineOverview { LabName = "lab1", Definition = Defined("a"), Host = Live("a", Nic("net", 30, VlanMode.Access)) },
                new MachineOverview { LabName = "lab1", Definition = Defined("b"), Host = Live("b", Nic("net", 10, VlanMode.Access), Nic("net", 30, VlanMode.Access)) },
                new MachineOverview { LabName = "lab1", Definition = Defined("c"), Host = Live("c", Nic("net")) },
                new MachineOverview { LabName = "lab1", Definition = Defined("d"), Host = Live("d", Nic("net", 5, VlanMode.Trunk)) },
            ],
            [Switch("net")]);

        var usage = SwitchUsage.Compute(overview)["net"];

        Assert.Equal([5, 10, 30], usage.VlanIds);
        Assert.True(usage.HasTrunk);
    }

    [Fact]
    public void LabNetworks_MapToTheSwitchOfTheSameName()
    {
        var overview = Overview([], [Switch("corp"), Switch("other")],
            [new VirtualNetworkDefinition { Name = "CORP" }]);

        var usage = SwitchUsage.Compute(overview);

        Assert.Equal(["lab1 / CORP"], usage["corp"].LabNetworks);
        Assert.Empty(usage["other"].LabNetworks);
    }

    [Fact]
    public void AnAzureNetworkWithTheNameOfASwitch_IsNotUsageOfTheSwitch()
    {
        var machine = new LabMachine
        {
            Name = "web1", Platform = LabPlatform.Azure, NetworkAdapters = [new LabNetworkAdapter { SwitchName = "corp" }],
        };
        var overview = Overview(
            [new MachineOverview { LabName = "lab1", Definition = machine }],
            [Switch("corp")],
            [new VirtualNetworkDefinition { Name = "corp", Platform = LabPlatform.Azure }]);

        var usage = SwitchUsage.Compute(overview)["corp"];

        Assert.Equal(0, usage.PlannedOnlyMachineCount);
        Assert.Empty(usage.LabNetworks);
    }

    [Fact]
    public void GuestAttacher_AttachesPerAdapterAddresses()
    {
        var nic = new HostNetworkAdapter { Id = @"Microsoft:vm\port1", SwitchName = "net" };
        var host = Live("a", nic) with { Id = "vm" };
        var overview = Overview([new MachineOverview { LabName = "lab1", Definition = Defined("a"), Host = host }], [Switch("net")]);

        var attached = GuestAddressAttacher.Attach(overview,
            new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>>
            {
                ["vm"] = new Dictionary<string, IReadOnlyList<string>> { ["port1"] = ["10.0.0.4"] },
            });

        var machine = attached.Labs[0].Machines[0];
        Assert.Equal("10.0.0.4", machine.Host!.PrimaryIpv4Address);
        Assert.Equal(["10.0.0.4"], machine.Host.NetworkAdapters[0].GuestIpAddresses);
    }
}
