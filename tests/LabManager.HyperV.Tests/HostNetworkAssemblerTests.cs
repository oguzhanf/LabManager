using System.Net;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.HyperV.Networking;
using static LabManager.Core.Tests.SampleNetwork;

namespace LabManager.HyperV.Tests;

/// <summary>The rules that turn rows into the picture of the host, with rows in the form Windows returns them.</summary>
public class HostNetworkAssemblerTests
{
    private const string Lab1Switch = "0A1B5A75-A539-485E-8897-2C419875132C";
    private const string External = "7B0C6E32-0000-4000-8000-0000000000E1";
    private const string Vm = "02308452-92FB-432B-A339-39845DE5123C";

    private static readonly string EthernetId = IdOf("Ethernet");
    private static readonly string Lab1Id = IdOf("vEthernet (lab1)");

    private static AdapterRow Adapter(string name, int index, string description = "Contoso Gigabit Ethernet Adapter", bool hardware = true, bool hidden = false, string mac = "00155D000001") =>
        new(IdOf(name), index, name, description, hidden, hardware, mac, AdminStatus: 1, MediaState: 1, 1_000_000_000, PhysicalMedium: 14);

    private static AdapterRow SwitchAdapter(string name, int index, string mac = "00155D000002") =>
        Adapter(name, index, "Hyper-V Virtual Ethernet Adapter", hardware: false, mac: mac);

    private static string Reference(string className, string key, string value) =>
        $@"\\HOST\root\virtualization\v2:{className}.CreationClassName=""{className}"",{key}=""{value}""";

    private static SwitchPortRow HostPort(string switchId, string port, string name) =>
        new($@"Microsoft:{switchId}\{IdOf(port)}", name, [Reference("Msvm_ComputerSystem", "Name", "HOST")]);

    private static SwitchPortRow UplinkPort(string switchId, string deviceId) =>
        new($@"Microsoft:{switchId}\{IdOf("uplink port")}", "External", [Reference("Msvm_ExternalEthernetPort", "DeviceID", deviceId)]);

    private static string Endpoint(string name, string system, string systemClass) =>
        $@"\\HOST\root\virtualization\v2:Msvm_LANEndpoint.CreationClassName=""Msvm_LANEndpoint"",Name=""Microsoft:{name}"",SystemCreationClassName=""{systemClass}"",SystemName=""{system}""";

    /// <summary>An adapter of the host on a port of a switch.</summary>
    private static SwitchConnectionRow Connection(string adapterId, string switchId, string port) =>
        new(Endpoint(IdOf(port), switchId, "Msvm_VirtualEthernetSwitch"), Endpoint("{" + adapterId + "}", "HOST", "Msvm_ComputerSystem"));

    private static HostNetworkRows OneLab() => new()
    {
        Adapters = [Adapter("Ethernet", 5), SwitchAdapter("vEthernet (lab1)", 20)],
        IpInterfaces = [new(5, "Ethernet", UsesDhcp: true, Forwards: false, 25), new(20, "vEthernet (lab1)", false, false, 15), new(1, "Loopback Pseudo-Interface 1", false, false, 75)],
        Addresses = [new(5, "192.168.1.10", 24, 3, 3), new(20, "192.168.100.1", 24, 1, 1), new(1, "127.0.0.1", 8, 2, 2)],
        Switches = [new(Lab1Switch, "lab1")],
        SwitchPorts = [HostPort(Lab1Switch, "port1", "lab1")],
        HostPorts = [new("Microsoft:{" + Lab1Id + "}", "lab1")],
        SwitchConnections = [Connection(Lab1Id, Lab1Switch, "port1")],
    };

    // ---- adapters and switches ----

    [Fact]
    public void AnAdapterOfTheHost_IsTiedToItsSwitchAndVlan()
    {
        var rows = OneLab();
        rows.Vlans = [new VlanRow($@"Microsoft:{Lab1Switch}\{IdOf("port1")}\C885BFD1-ABB7-418F-8163-9F379C9F7166\X", OperationMode: 1, AccessVlanId: 42, NativeVlanId: 0, "")];

        var network = HostNetworkAssembler.Assemble(rows);

        var adapter = network.FindInterface(Lab1Id)!;
        Assert.Equal((HostInterfaceKind.Switch, Lab1Switch, "lab1"), (adapter.Kind, adapter.SwitchId, adapter.PortName));
        Assert.Equal((VlanMode.Access, 42), (adapter.VlanMode, adapter.VlanId));
        Assert.Equal(SwitchType.Internal, Assert.Single(network.Switches).Type);
        Assert.Equal(["Ethernet", "vEthernet (lab1)"], network.Interfaces.Select(i => i.Name));
    }

    [Fact]
    public void AdaptersWithOneName_AreToldApartByTheirConnection_WhateverTheirPortIsCalled()
    {
        var second = IdOf("vEthernet (lab1) 2");
        var rows = OneLab();
        rows.Adapters = [.. rows.Adapters, SwitchAdapter("vEthernet (lab1) 2", 21)];
        rows.Switches = [.. rows.Switches, new(External, "nat")];
        rows.HostPorts = [.. rows.HostPorts, new("Microsoft:{" + second + "}", "lab1")];
        rows.SwitchPorts = [.. rows.SwitchPorts, HostPort(External, "port2", "Host Vnic " + External)];

        // The ends in the other order, and a machine on the same switch.
        var other = Connection(second, External, "port2");
        rows.SwitchConnections = [.. rows.SwitchConnections, new(other.Dependent, other.Antecedent), Connection(Vm, External, "port3")];

        var network = HostNetworkAssembler.Assemble(rows);
        Assert.Equal(Lab1Switch, network.FindInterface(Lab1Id)!.SwitchId);
        Assert.Equal((External, "lab1"), (network.FindInterface(second)!.SwitchId, network.FindInterface(second)!.PortName));
    }

    [Fact]
    public void AnExternalSwitch_KeepsItsType_WhenItsPhysicalAdapterIsGone()
    {
        var device = @"Microsoft:{" + EthernetId + "}";
        var rows = new HostNetworkRows
        {
            Switches = [new(External, "External"), new(IdOf("isolated"), "isolated")],
            SwitchPorts =
            [
                UplinkPort(External, device),
                // A machine on the private switch does not make it an internal one.
                new($@"Microsoft:{Vm}\{IdOf("nic")}\C", "Network Adapter", [Reference("Msvm_VirtualEthernetSwitch", "Name", IdOf("isolated"))]),
            ],
            ExternalPorts = [new(device, "Contoso Gigabit Ethernet Adapter")],
        };

        var network = HostNetworkAssembler.Assemble(rows);
        Assert.Equal([SwitchType.External, SwitchType.Private], network.Switches.Select(s => s.Type));
        Assert.Equal(new SwitchUplink(EthernetId, "Contoso Gigabit Ethernet Adapter"), Assert.Single(network.Switches[0].Uplinks));

        rows.ExternalPorts = [];
        Assert.Equal(new SwitchUplink(EthernetId, ""), Assert.Single(HostNetworkAssembler.Assemble(rows).Switches[0].Uplinks));
    }

    [Fact]
    public void HiddenAdapters_AreShownOnlyWhenTheyHaveAnIpInterface()
    {
        var rows = OneLab();
        rows.Adapters =
        [
            .. rows.Adapters,
            Adapter("WAN Miniport (IP)", 8, hardware: false, hidden: true),
            SwitchAdapter("vEthernet (WSL)", 30) with { IsHidden = true },
        ];
        rows.IpInterfaces = [.. rows.IpInterfaces, new(30, "vEthernet (WSL)", false, true, 15), new(50, "Contoso VPN", false, false, 35)];
        rows.Addresses = [.. rows.Addresses, new(30, "172.24.0.1", 20, 1, 1), new(50, "10.99.0.5", 32, 1, 1)];

        var network = HostNetworkAssembler.Assemble(rows);

        // Neither the miniport nor the loopback. A VPN connection has no adapter, but it does have an address.
        Assert.Equal(["Ethernet", "vEthernet (lab1)", "vEthernet (WSL)", "Contoso VPN"], network.Interfaces.Select(i => i.Name));
        Assert.Equal(HostInterfaceKind.Other, network.Interfaces[^1].Kind);
    }

    [Fact]
    public void AddressesSayWhereTheyComeFrom()
    {
        var rows = OneLab();
        rows.Addresses = [.. rows.Addresses, new(20, "169.254.10.20", 16, 2, 4)];

        var network = HostNetworkAssembler.Assemble(rows);

        Assert.Equal(AddressOrigin.Dhcp, Assert.Single(network.FindInterface(EthernetId)!.Addresses).Origin);
        Assert.Equal([AddressOrigin.LinkLocal, AddressOrigin.Manual], network.FindInterface(Lab1Id)!.Addresses.Select(a => a.Origin));
    }

    // ---- routes ----

    [Fact]
    public void OnlyRoutesThatSaySomethingAboutTheNetwork_AreKept_AndBothStoresBecomeOne()
    {
        var rows = OneLab();
        rows.Routes =
        [
            new("0.0.0.0/0", "192.168.1.1", 5, 0, IsSaved: false),
            new("192.168.1.0/24", "0.0.0.0", 5, 256, false),
            new("192.168.1.10/32", "0.0.0.0", 5, 256, false),
            new("192.168.1.255/32", "0.0.0.0", 5, 256, false),
            new("224.0.0.0/4", "0.0.0.0", 5, 256, false),
            new("255.255.255.255/32", "0.0.0.0", 5, 256, false),
            new("127.0.0.0/8", "0.0.0.0", 1, 256, false),
            new("10.1.0.0/16", "192.168.100.4", 20, 256, false),
            new("10.1.0.0/16", "192.168.100.4", 20, 256, true),
            new("10.2.0.0/16", "192.168.100.5", 20, 256, true),
        ];

        var routes = HostNetworkAssembler.Assemble(rows).Routes;

        Assert.Equal(["0.0.0.0/0", "10.1.0.0/16", "10.2.0.0/16", "192.168.1.0/24"], routes.Select(r => r.Destination.ToString()));
        Assert.True(routes[1] is { IsActive: true, IsSaved: true });
        Assert.True(routes[2] is { IsActive: false, IsSaved: true });
        Assert.Null(routes[3].NextHop);
    }

    // ---- NAT ----

    [Fact]
    public void NatNetworksAndMappings_AreReadWithTheirDefaults()
    {
        var network = HostNetworkAssembler.Assemble(new HostNetworkRows
        {
            Nats = [new("lab1", "192.168.100.0/24"), new("odd", "")],
            Mappings = [new("lab1", 17, "0.0.0.0", 5353, "192.168.100.40", 0, ""), new("lab1", 6, "0.0.0.0", 8080, "fd00::1", 80, "")],
        });

        Assert.Equal([P("192.168.100.0/24"), null], network.NatNetworks.Select(n => n.Range));

        var mapping = Assert.Single(network.PortMappings);
        Assert.Equal((PortProtocol.Udp, 5353, "0.0.0.0/0"), (mapping.Protocol, mapping.InternalPort, mapping.RemoteRange.ToString()));
    }

    [Fact]
    public void PortMappingsOfADeletedNatNetwork_AreKeptApart_ButNotWhileTheServiceIsStopped()
    {
        static MappingRow Row(string nat, bool active) => new(nat, 6, "0.0.0.0", 8080, "192.168.100.10", 80, "", active);

        var network = HostNetworkAssembler.Assemble(new HostNetworkRows
        {
            // "lab1" was deleted and made again.
            Nats = [new("lab1", "192.168.100.0/24"), new("stopped", "192.168.101.0/24", IsActive: false)],
            Mappings = [Row("lab1", active: false), Row("lab1", active: true), Row("deleted", active: false), Row("stopped", active: false)],
        });

        Assert.Equal(["lab1", "stopped"], network.PortMappings.Select(m => m.NatName));
        Assert.Equal(["lab1", "deleted"], network.LeftoverMappings.Select(m => m.NatName));
    }

    // ---- networks of Windows features ----

    private const string Container = """
        {"ID":"3f5a1c77-0000-4000-8000-000000000001","Name":"nat","Type":"NAT","Ipams":[{"Type":"Static","Subnets":[
          {"IpAddressPrefix":"172.20.0.0/16","Routes":[{"NextHop":"172.20.0.1","DestinationPrefix":"0.0.0.0/0"}]},{"IpAddressPrefix":"fd00::/64"}]}],"Flags":0}
        """;

    [Fact]
    public void AContainerNetwork_OwnsTheSwitchThatHoldsItsAddress_AlsoWhenTheIdsDiffer()
    {
        var rows = OneLab();
        rows.SystemNetworks = [Container];
        rows.Addresses = [new(20, "172.20.0.1", 16, 1, 1)];

        var network = HostNetworkAssembler.Assemble(rows);
        var owner = Assert.Single(network.SystemNetworks);

        Assert.Equal(("NAT", "172.20.0.0/16", SystemFeature.Other), (owner.Type, Assert.Single(owner.Ranges).ToString(), owner.Feature));
        Assert.Contains("container network 'nat'", network.FindLock(network.Switches[0]));
        Assert.Null(HostNetworkAssembler.Assemble(OneLab()).FindLock(network.Switches[0]));
    }

    /// <param name="type">Null for NAT: Windows leaves out what is the default.</param>
    private static string Document(string id, string name, string? type, string switchId) =>
        $$$"""
        {"ID":"{{{id.ToLowerInvariant()}}}","Name":"{{{name}}}","Health":{"Extra":{"SwitchGuid":"{{{switchId.ToLowerInvariant()}}}"}},
         "SchemaVersion":{"Major":2,"Minor":0},{{{(type is null ? "" : $"\"Type\":\"{type}\",")}}}"Ipams":[{"Subnets":[{"IpAddressPrefix":"172.22.32.0/20"}]}]}
        """;

    [Theory]
    [InlineData("Internal")]
    [InlineData("Private")]
    [InlineData("Transparent")] // an external switch
    public void TheEntryThatWindowsMakesForEverySwitch_IsNoOwner_AndItsRangeIsNotInUse(string type)
    {
        var rows = OneLab();
        rows.SystemNetworks = [Document(Lab1Switch, "lab1", type, Lab1Switch)];

        var network = HostNetworkAssembler.Assemble(rows);

        Assert.Empty(network.SystemNetworks);
        Assert.Null(network.FindLock(network.Switches[0]));
    }

    [Theory]
    [InlineData("ICS", "sandbox", "lab1", "ICS")]
    [InlineData(null, "nat", "lab1", "NAT")]
    [InlineData("Transparent", "15f9c4c2a1d5bc85cd2ac17d1db07546e8114df866e2875648491d2f8e615805", "lab1", "Transparent")] // "docker network create"
    [InlineData("Internal", "web", "Host Vnic 0A1B5A75-A539-485E-8897-2C419875132C", "Internal")]
    [InlineData("Internal", "web", "Container NIC 4f1a2b3c", "Internal")]
    public void ASwitchOfAContainerNetwork_IsLeftAlone(string? type, string name, string port, string expectedType)
    {
        var rows = OneLab();
        rows.SwitchPorts = [HostPort(Lab1Switch, "port1", port)];
        rows.SystemNetworks = [Document(Lab1Switch, name, type, Lab1Switch)];

        var network = HostNetworkAssembler.Assemble(rows);

        Assert.Equal((expectedType, name[..Math.Min(name.Length, 12)]), (network.SystemNetworks[0].Type, network.SystemNetworks[0].Name));
        Assert.Contains("belongs to the container network", network.FindLock(network.Switches[0]));
    }

    [Fact]
    public void ASwitchOfHyperV_ThatContainersUseToo_IsLeftAlone()
    {
        var rows = OneLab();
        rows.SystemNetworks = [Document(Lab1Switch, "lab1", "Internal", Lab1Switch), Document(IdOf("web"), "web", null, Lab1Switch)];

        var network = HostNetworkAssembler.Assemble(rows);

        Assert.Equal("web", network.FindOwner(Assert.Single(network.Switches))?.Name);
    }

    [Fact]
    public void TheDefaultSwitchIsKnown_AlsoWhenWindowsDoesNotListItsNetworks()
    {
        var rows = OneLab();
        rows.Switches = [new(DefaultSwitchId, "Default Switch")];
        rows.SwitchPorts = [HostPort(DefaultSwitchId, "port1", "Default Switch")];
        rows.HostPorts = [new("Microsoft:{" + Lab1Id + "}", "Default Switch")];
        rows.SwitchConnections = [Connection(Lab1Id, DefaultSwitchId, "port1")];
        rows.Addresses = [new(20, "172.28.80.1", 20, 1, 1)];

        var network = HostNetworkAssembler.Assemble(rows);
        var owner = Assert.Single(network.SystemNetworks);

        Assert.Equal(SystemFeature.DefaultSwitch, owner.Feature);
        Assert.Equal(P("172.28.80.0/20"), Assert.Single(owner.Ranges));
    }

    [Fact]
    public void ANetworkDocumentThatCannotBeRead_MakesTheOwnersUnknown_InsteadOfDisappearing()
    {
        var rows = OneLab();
        rows.SystemNetworks = [Container, """{"Name":"no id"}"""];

        var network = HostNetworkAssembler.Assemble(rows);

        Assert.False(network.Knows(HostNetworkParts.SystemNetworks));
        Assert.Contains("not known whether", network.FindLock(network.Switches[0]));
    }

    [Fact]
    public void OpenConnections_TellWhoUsesThisHost_AndWhichServersItUses()
    {
        static IPEndPoint At(string address, int port) => new(IPAddress.Parse(address), port);

        var peers = HostNetworkReader.ToPeers(
        [
            (At("192.168.1.10", 3390), At("10.7.0.21", 51000)), // Remote Desktop, not on its usual port
            (At("192.168.1.10", 445), At("10.9.0.9", 51001)),
            (At("192.168.1.10", 445), At("10.9.0.9", 51002)),
            (At("192.168.1.10", 52000), At("10.8.0.5", 445)),
            (At("192.168.1.10", 52001), At("192.168.1.10", 445)),
            (At("127.0.0.1", 52002), At("127.0.0.1", 5000)),
            (At("fd00::10", 52003), At("fd00::5", 443)),
        ], listening: new HashSet<int> { 445, 3390 }, remoteDesktopPort: 3390);

        Assert.Equal(
        [
            new HostPeer { Address = A("10.7.0.21"), IsRemoteDesktop = true },
            new HostPeer { Address = A("10.8.0.5"), ServicePort = 445 },
            new HostPeer { Address = A("10.9.0.9") },
        ], peers);
    }}
