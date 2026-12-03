using LabManager.Core.Models;

namespace LabManager.HyperV.Tests;

public class AddressDriftTests
{
    private static LabNetworkAdapter Planned(string mac, string ip, bool dhcp = false) =>
        new() { MacAddress = mac, Ipv4Address = ip, UseDhcp = dhcp };

    private static HostNetworkAdapter Nic(string mac, params string[] ips) =>
        new() { Id = $@"Microsoft:vm\{mac}", MacAddress = mac, GuestIpAddresses = ips };

    private static LabMachine Plan(params LabNetworkAdapter[] adapters) =>
        new() { Name = "DC1", NetworkAdapters = adapters };

    private static HostVirtualMachine Host(params HostNetworkAdapter[] nics) =>
        new() { Id = "1", Name = "DC1", NetworkAdapters = nics };

    [Fact]
    public void MatchesByMac_AndExposesBothValues()
    {
        // The NICs are listed in a different order on each side; only the MAC lines them up.
        var plan = Plan(Planned("00-17-FB-00-00-01", "10.0.0.5"), Planned("0017FB000002", "192.168.1.5"));
        var host = Host(Nic("0017FB000002", "192.168.1.5"), Nic("0017FB000001", "10.0.0.99"));

        var result = AddressDrift.Compare(plan, host);

        Assert.Equal(2, result.Count);
        Assert.Equal(("10.0.0.5", "10.0.0.99", true), (result[0].PlannedIpv4, result[0].ActualIpv4, result[0].HasDrift));
        Assert.False(result[1].HasDrift);
        Assert.Equal("192.168.1.5", result[1].ActualIpv4);
    }

    [Fact]
    public void LinkLocalAddress_IsNotDrift()
    {
        var plan = Plan(Planned("0017FB000001", "10.0.0.5"));
        var host = Host(Nic("0017FB000001", "169.254.10.20", "fe80::1"));

        var result = Assert.Single(AddressDrift.Compare(plan, host));

        Assert.Null(result.ActualIpv4);
        Assert.False(result.HasDrift);
    }

    [Fact]
    public void LinkLocalListedFirst_DoesNotHideTheRealAddress()
    {
        var plan = Plan(Planned("0017FB000001", "10.0.0.5"));
        var host = Host(Nic("0017FB000001", "169.254.10.20", "10.0.0.77"));

        var result = Assert.Single(AddressDrift.Compare(plan, host));

        Assert.True(result.HasDrift);
        Assert.Equal("10.0.0.77", result.ActualIpv4);
    }

    [Fact]
    public void DhcpPlan_IsNeverDrift()
    {
        var plan = Plan(Planned("0017FB000001", "", dhcp: true));
        var host = Host(Nic("0017FB000001", "10.0.0.77"));

        Assert.False(AddressDrift.HasDrift(plan, host));
    }

    [Fact]
    public void NoMacInThePlan_FallsBackToPosition()
    {
        var plan = Plan(Planned("", "10.0.0.5"));
        var host = Host(Nic("0017FB000001", "10.0.0.6"));

        Assert.True(AddressDrift.HasDrift(plan, host));
    }

    [Fact]
    public void SingleNicWithOnlyVmLevelAddresses_StillCompares()
    {
        var plan = Plan(Planned("0017FB000001", "10.0.0.5"));
        var host = Host(Nic("0017FB000001")) with { GuestIpAddresses = ["10.0.0.9"] };

        Assert.True(AddressDrift.HasDrift(plan, host));
    }

    [Fact]
    public void MissingSide_ProducesNoComparison()
    {
        Assert.Empty(AddressDrift.Compare(null, Host()));
        Assert.Empty(AddressDrift.Compare(Plan(), null));
    }

    [Fact]
    public void PrimaryIpv4Address_SkipsLinkLocalAndIpv6()
    {
        var vm = Host() with { GuestIpAddresses = ["fe80::1", "169.254.1.1", "10.1.1.1"] };

        Assert.Equal("10.1.1.1", vm.PrimaryIpv4Address);
        Assert.Null((Host() with { GuestIpAddresses = ["169.254.1.1"] }).PrimaryIpv4Address);
    }

    [Fact]
    public void WithGuestAddresses_AttachesPerNicAndPerVm()
    {
        var vm = Host(Nic("0017FB000001"), Nic("0017FB000002"));
        var byAdapter = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["0017FB000002"] = ["10.0.0.2"],
        };

        var attached = vm.WithGuestAddresses(byAdapter);

        Assert.Equal(["10.0.0.2"], attached.GuestIpAddresses);
        Assert.Empty(attached.NetworkAdapters[0].GuestIpAddresses);
        Assert.Equal(["10.0.0.2"], attached.NetworkAdapters[1].GuestIpAddresses);
    }
}
