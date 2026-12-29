using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Core.Tests;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;
using static LabManager.Core.Tests.SampleNetwork;

namespace LabManager.Hybrid.Tests;

/// <summary>
/// The lab 'lab1' (192.168.100.0/24), linked to the virtual network 'vnet-hub' (10.0.0.0/16) by the machine
/// lab1-GW1, which has one adapter and sits behind this host's NAT.
/// </summary>
internal static class SampleLink
{
    public static readonly Ipv4Prefix LabRange = P("192.168.100.0/24");
    public static readonly Ipv4Prefix AzureRange = P("10.0.0.0/16");
    public static readonly Ipv4Address GatewayMachine = A("192.168.100.4");
    public static readonly MachineRef Dc = new(Guid.Parse("6f1c8a52-0c1b-4b6e-9f1e-0a5d6c1f0010"), "lab1-DC1", "lab1");
    public static readonly DateTimeOffset Now = new(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);

    public static LinkDefinition Link { get; } = new()
    {
        Id = Guid.Parse("0b0e7f43-1f0c-4b0e-8f0d-7a3c0f5e0001"),
        Name = "lab1 to hub",
        Labs = ["lab1"],
        HyperV = new HyperVEnd
        {
            Gateway = ScriptSandbox.Machine,
            InterfaceName = "Azure-hub",
            PublicEndpoint = new PublicEndpoint { Address = A("198.51.100.7"), Source = PublicAddressSource.Machine },
            Networks = [LabRange],
        },
        Azure = new AzureEnd
        {
            VirtualNetworkId = Hub.Network, Location = "westeurope", GatewayId = Hub.Gateway, GatewaySize = "Basic",
            PublicIpId = Hub.PublicIp, LocalGatewayId = Hub.LocalGateway, ConnectionId = Hub.Connection,
        },
    };

    public static LinkRecord KnownLink { get; } = new()
    {
        Link = Link,
        Owned =
        [
            new(OwnedKind.AzureSubnet, $"{Hub.Network}/subnets/GatewaySubnet"),
            new(OwnedKind.AzureResource, Hub.PublicIp),
            new(OwnedKind.AzureResource, Hub.Gateway),
            new(OwnedKind.AzureResource, Hub.LocalGateway),
            new(OwnedKind.AzureResource, Hub.Connection),
            new(OwnedKind.VpnInterface, "Azure-hub", ScriptSandbox.Machine),
            new(OwnedKind.MachineRoute, "10.0.0.0/16", Dc, "192.168.100.4"),
        ],
        CreatedAt = Now.AddDays(-7),
        ChangedAt = Now.AddDays(-7),
    };

    private static readonly Dictionary<string, string> Tags = new() { [LinkTags.Name] = "lab1 to hub" };

    public static HostNetwork HostWithNat { get; } = Host.WithSwitch("lab1", "192.168.100.1/24").WithNat("LabManager-NAT", "192.168.0.0/16") with
    {
        Machines = [OnHost(ScriptSandbox.Machine), OnHost(Dc)],
    };

    public static HostVirtualMachine OnHost(MachineRef machine) =>
        new() { Id = machine.Id.ToString("D").ToUpperInvariant(), Name = machine.Name, State = VmState.Running, Generation = 2 };

    private static NetworkFacts Network { get; } = new()
    {
        Id = Hub.Network, Name = "vnet-hub", Location = "westeurope", AddressSpace = [AzureRange],
        Subnets = [new SubnetFacts { Id = $"{Hub.Network}/subnets/machines", Name = "machines", Prefixes = [P("10.0.1.0/24")] }],
    };

    /// <summary>Everything is in place and works.</summary>
    public static LinkFacts Healthy { get; } = new()
    {
        ReadAt = Now,
        Network = Reading.Of(Network with
        {
            Subnets =
            [
                .. Network.Subnets,
                new SubnetFacts { Id = $"{Hub.Network}/subnets/GatewaySubnet", Name = "GatewaySubnet", Prefixes = [P("10.0.255.0/27")], UsedBy = [$"{Hub.Gateway}/ipConfigurations/default"] },
            ],
        }),
        Gateway = Reading.Of(new GatewayFacts
        {
            Id = Hub.Gateway, Name = "vpngw-hub", Location = "westeurope", VirtualNetworkId = Hub.Network, Size = "Basic", IsVpn = true, IsRouteBased = true,
            State = "Succeeded", PublicIpId = Hub.PublicIp, PublicAddress = "203.0.113.10", HasBasicPublicIp = false, Tags = Tags,
        }),
        PublicIp = Reading.Of(new PublicIpFacts
        {
            Id = Hub.PublicIp, Name = "pip-vpngw-hub", Address = "203.0.113.10", UsedBy = $"{Hub.Gateway}/ipConfigurations/default", Tags = Tags,
        }),
        LocalGateway = Reading.Of(new LocalGatewayFacts
        {
            Id = Hub.LocalGateway, Name = "lgw-lab1", Address = "198.51.100.7", Networks = [LabRange], State = "Succeeded", Tags = Tags,
        }),
        Connection = Reading.Of(new ConnectionFacts
        {
            Id = Hub.Connection, Name = "cn-lab1", Location = "westeurope", GatewayId = Hub.Gateway, LocalGatewayId = Hub.LocalGateway,
            Status = "Connected", State = "Succeeded", Key = KeyKind.Own, Tags = Tags, BytesIn = 2000, BytesOut = 1000,
        }),
        Access = Reading.Of(new AccessFacts()),
        Permissions = Reading.Of(new PermissionFacts { Missing = [] }),
        Host = Reading.Of(new HostFacts { Network = HostWithNat }),
        Machine = Reading.Of(new GatewayMachineFacts
        {
            Machine = ScriptSandbox.Machine, OperatingSystem = "Microsoft Windows Server 2022 Datacenter", IsWindowsServer = true, Build = 20348,
            DefaultGateway = A("192.168.100.1"),
            Adapters = [new MachineAdapterFacts { Name = "Ethernet", Index = 5, Addresses = [Ipv4HostAddress.Parse("192.168.100.4/24")], SwitchId = IdOf("switch lab1") }],
            Service = new VpnServiceFacts { IsSiteToSiteOn = true, ServiceState = "Running", StartType = "Automatic" },
            Interfaces = [Interface],
        }),
        PublicAddress = Reading.Of(new PublicAddressFacts { Addresses = [A("198.51.100.7")], Source = PublicAddressSource.Machine }),
        LabMachines = [DcFacts],
        LabNetworks = [new LabNetworkFacts { Lab = "lab1", Name = "lab1", Range = LabRange }, new LabNetworkFacts { Lab = "lab2", Name = "lab2", Range = P("192.168.110.0/24") }],
    };

    public static VpnInterfaceFacts Interface => new()
    {
        Name = "Azure-hub", Destinations = ["203.0.113.10"], State = "Connected", Routes = [AzureRange], Encryption = EncryptionSettings.AzureDefault,
    };

    public static LabMachineFacts DcFacts => new()
    {
        Machine = Dc, Addresses = [Ipv4HostAddress.Parse("192.168.100.10/24")], DefaultGateway = A("192.168.100.1"),
        Routes = [new MachineRouteFacts(AzureRange, GatewayMachine)], Paths = new Dictionary<Ipv4Prefix, Ipv4Address?> { [AzureRange] = GatewayMachine },
        IsDnsServer = true,
    };

    /// <summary>A virtual network without a gateway, and a lab that knows nothing about Azure yet.</summary>
    public static LinkFacts Unlinked { get; } = Healthy with
    {
        Network = Reading.Of(Network),
        Gateway = Reading.Of<GatewayFacts>(null),
        PublicIp = Reading.Of<PublicIpFacts>(null),
        LocalGateway = Reading.Of<LocalGatewayFacts>(null),
        Connection = Reading.Of<ConnectionFacts>(null),
        Machine = Reading.Of(Healthy.Machine.Value! with
        {
            Interfaces = [],
            Service = new VpnServiceFacts { MissingFeatures = ["DirectAccess-VPN", "Routing"] },
        }),
        LabMachines = [DcFacts with { Routes = [], Paths = new Dictionary<Ipv4Prefix, Ipv4Address?> { [AzureRange] = A("192.168.100.1") } }],
    };

    public static LinkFacts With(this LinkFacts facts, Func<NetworkFacts, NetworkFacts> change) => facts with { Network = Reading.Of(change(facts.Network.Value!)) };
    public static LinkFacts With(this LinkFacts facts, Func<GatewayFacts, GatewayFacts> change) => facts with { Gateway = Reading.Of(change(facts.Gateway.Value!)) };
    public static LinkFacts With(this LinkFacts facts, Func<PublicIpFacts, PublicIpFacts> change) => facts with { PublicIp = Reading.Of(change(facts.PublicIp.Value!)) };
    public static LinkFacts With(this LinkFacts facts, Func<LocalGatewayFacts, LocalGatewayFacts> change) => facts with { LocalGateway = Reading.Of(change(facts.LocalGateway.Value!)) };
    public static LinkFacts With(this LinkFacts facts, Func<ConnectionFacts, ConnectionFacts> change) => facts with { Connection = Reading.Of(change(facts.Connection.Value!)) };
    public static LinkFacts With(this LinkFacts facts, Func<GatewayMachineFacts, GatewayMachineFacts> change) => facts with { Machine = Reading.Of(change(facts.Machine.Value!)) };
    public static LinkFacts With(this LinkFacts facts, Func<HostFacts, HostFacts> change) => facts with { Host = Reading.Of(change(facts.Host.Value!)) };
    public static LinkFacts With(this LinkFacts facts, Func<AccessFacts, AccessFacts> change) => facts with { Access = Reading.Of(change(facts.Access.Value!)) };

    public static LinkFacts WithInterface(this LinkFacts facts, Func<VpnInterfaceFacts, VpnInterfaceFacts> change) =>
        facts.With((GatewayMachineFacts m) => m with { Interfaces = [change(m.Interfaces.Single())] });

    public static LinkFacts WithHost(this LinkFacts facts, HostNetwork network) => facts.With((HostFacts h) => h with { Network = network });

    public static LinkPlanRequest Request(LinkFacts facts, LinkRecord? known = null, LinkDefinition? wanted = null) => new()
    {
        Wanted = wanted ?? Link, Facts = facts, Known = known, Title = "Test", Now = Now,
    };

    public static IEnumerable<string> Changing(this ChangePlan plan) => plan.Steps.Where(s => s.Action != ChangeAction.NoChange).Select(s => s.Id);

    public static LinkPlanPayload Payload(this ChangePlan plan) => PlanJson.FromElement<LinkPlanPayload>(plan.Payload!.Value);
}
