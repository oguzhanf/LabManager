using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.HyperV.Tests;

public class GuestAddressAttacherTests
{
    [Fact]
    public void Attach_GivesEachAdapterItsAddresses()
    {
        var host = new HostVirtualMachine
        {
            Id = "vm", Name = "a", NetworkAdapters = [new HostNetworkAdapter { Id = @"Microsoft:vm\port1", SwitchName = "net" }],
        };
        var overview = new HostOverview
        {
            Labs =
            [
                new LabOverview
                {
                    Definition = new Lab { Name = "lab1", DirectoryPath = "x" },
                    Machines = [new MachineOverview { LabName = "lab1", Host = host }],
                },
            ],
        };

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