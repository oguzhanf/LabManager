using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Tests;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;
using static LabManager.Core.Tests.SampleNetwork;

namespace LabManager.Hybrid.Tests;

public class WayOutTests
{
    private static readonly HostNetwork Lab1 = Host.WithSwitch("lab1", "192.168.100.1/24");

    [Fact]
    public void OneAdapterBehindTheHostsNat_IsAllAMachineNeeds() =>
        AssertWayOut(WayOutKind.HostNat, null, Machine("192.168.100.4/24", "192.168.100.1", "lab1"), Lab1.WithNat("LabManager-NAT", "192.168.0.0/16"));

    [Fact]
    public void AHostWithoutNatForTheLab_LeadsNowhere()
    {
        var machine = Machine("192.168.100.4/24", "192.168.100.1", "lab1");

        AssertWayOut(WayOutKind.HostNat, "This host has no NAT for 192.168.100.4.", machine, Lab1);
        AssertWayOut(WayOutKind.HostNat, "This host has no NAT for 192.168.100.4.", machine, Lab1.WithNat("other", "192.168.110.0/24"));

        // Not knowing is not the same as having none.
        AssertWayOut(WayOutKind.HostNat, null, machine, Lab1 with { Problems = [new(HostNetworkParts.Nat, "NAT could not be read.")] });
    }

    [Fact]
    public void WithoutADefaultGateway_ThereIsNoWayOut()
    {
        AssertWayOut(WayOutKind.None, "It has no default gateway.", Machine("192.168.100.4/24", null, "lab1"), Lab1);
        AssertWayOut(WayOutKind.None, "Its default gateway 192.168.200.1 is in none of its networks.", Machine("192.168.100.4/24", "192.168.200.1", "lab1"), Lab1);
    }

    [Fact]
    public void TheDefaultSwitch_HasANatOfItsOwn() =>
        AssertWayOut(WayOutKind.DefaultSwitch, null, Machine("172.28.80.20/20", "172.28.80.1", "Default Switch"), Host.WithDefaultSwitch());

    [Fact]
    public void AnExternalSwitch_WorksOnARealNetwork_ButNotWhenTheHostIsInAzure()
    {
        var network = Host with { Switches = [new HostSwitch { Id = IdOf("switch External"), Name = "External", Type = SwitchType.External }] };
        var machine = Machine("192.168.1.60/24", "192.168.1.1", "External");

        AssertWayOut(WayOutKind.ExternalSwitch, null, machine, network);
        AssertWayOut(WayOutKind.ExternalSwitch, WayOut.NoExternalSwitchInAzure, machine, network, isInAzure: true);
    }

    [Fact]
    public void AnotherMachineCanBeTheRouter_ButAnAddressNobodyHasCannot()
    {
        var machine = Machine("192.168.100.4/24", "192.168.100.254", "lab1");
        var withoutHost = Host.WithSwitch("lab1", null);

        AssertWayOut(WayOutKind.OtherRouter, "Nothing on the switch 'lab1' has the address of its default gateway, 192.168.100.254.", machine, withoutHost);
        AssertWayOut(WayOutKind.OtherRouter, null, machine, withoutHost with
        {
            Machines = [new HostVirtualMachine { Id = IdOf("router"), Name = "lab1-RT1", GuestIpAddresses = ["192.168.100.254"] }],
        });
    }

    private static void AssertWayOut(WayOutKind kind, string? problem, GatewayMachineFacts machine, HostNetwork network, bool isInAzure = false)
    {
        var wayOut = WayOut.Of(machine, new HostFacts { Network = network, IsInAzure = isInAzure });

        Assert.Equal((kind, problem), (wayOut.Kind, wayOut.Problem));
    }

    private static GatewayMachineFacts Machine(string address, string? router, string switchName) => new()
    {
        Machine = ScriptSandbox.Machine,
        OperatingSystem = "Microsoft Windows Server 2022 Datacenter",
        IsWindowsServer = true,
        Service = new VpnServiceFacts(),
        DefaultGateway = router is null ? null : A(router),
        Adapters =
        [
            new MachineAdapterFacts
            {
                Name = "Ethernet", Index = 5, Addresses = [Ipv4HostAddress.Parse(address)],
                SwitchId = switchName == "Default Switch" ? DefaultSwitchId : IdOf("switch " + switchName),
            },
        ],
    };
}
