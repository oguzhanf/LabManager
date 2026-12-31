using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Core.Tests;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>
/// Reading the network of a real host, and each kind of change to it once: planned, applied, compared with what Windows
/// has, and taken back.
/// </summary>
[Collection("Real host")]
public sealed class HostNetworkLiveTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly RealHost _host = new(output);

    private static readonly Ipv4Prefix Range = Ipv4Prefix.Parse("192.168.150.0/24");

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _host.CleanAsync();

    private static Ipv4Address A(string text) => Ipv4Address.Parse(text);

    private static string SwitchOf(NetworkOverview view, string name) => view.Network.Switches.Single(s => s.Name == name).Id;

    private static HostInterface AdapterOf(HostNetwork network, string name) => network.Interfaces.Single(i => i.PortName == name);

    /// <summary>An internal switch net1 on which this host is 192.168.150.1. Without NAT.</summary>
    private Task<ChangePlan> AddNet1Async() =>
        _host.ApplyAsync(v => HostNetworkPlanner.CreateNetwork(v, new NewNetwork { Name = "net1", Range = Range, UseNat = false }));

    // ---- reading ----

    [ThrowawayHostFact]
    public async Task TheReader_SaysTheSameAsWindows()
    {
        await RealHost.AskAsync("""
            $null = New-VMSwitch -Name net1 -SwitchType Internal
            Add-VMNetworkAdapter -ManagementOS -SwitchName net1 -Name net1-vlan
            Set-VMNetworkAdapterVlan -ManagementOS -VMNetworkAdapterName net1-vlan -Access -VlanId 12
            while (-not (Get-NetIPInterface -InterfaceAlias 'vEthernet (net1)' -AddressFamily IPv4 -ErrorAction SilentlyContinue)) { Start-Sleep -Milliseconds 200 }
            $null = New-NetIPAddress -InterfaceAlias 'vEthernet (net1)' -IPAddress 192.168.150.1 -PrefixLength 24
            $null = New-NetNat -Name other -InternalIPInterfaceAddressPrefix 192.168.150.0/24
            $null = Add-NetNatStaticMapping -NatName other -Protocol TCP -ExternalIPAddress 0.0.0.0 -ExternalPort 8080 -InternalIPAddress 192.168.150.10 -InternalPort 80
            $null = New-NetRoute -InterfaceAlias 'vEthernet (net1)' -DestinationPrefix 10.77.0.0/16 -NextHop 192.168.150.4
            """);

        var now = await _host.Reader.ReadAsync(HostNetworkParts.Picture | HostNetworkParts.Machines);
        output.WriteLine(JsonSerializer.Serialize(now with { PortsInUse = [], Peers = [] }, new JsonSerializerOptions(PlanJson.Options) { WriteIndented = true }));

        var adapters = await RealHost.AskAsync("""Get-NetAdapter | ForEach-Object { "$($_.ifIndex) $($_.Name) $($_.InterfaceGuid.Trim('{}').ToUpper()), on: $($_.Status -ne 'Disabled')" }""");
        var ports = await RealHost.AskAsync("""
            Get-VMNetworkAdapter -ManagementOS | ForEach-Object {
                $vlan = Get-VMNetworkAdapterVlan -VMNetworkAdapter $_
                "$($_.Name) on $($_.SwitchName), VLAN $(if ("$($vlan.OperationMode)" -eq 'Access') { $vlan.AccessVlanId } else { 0 }), $($_.MacAddress)"
            }
            """);
        var switches = await RealHost.AskAsync("""Get-VMSwitch | ForEach-Object { "$($_.Name) $($_.Id.ToString().ToUpper()) $($_.SwitchType)" }""");
        var addresses = await RealHost.AskAsync("""Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.InterfaceAlias -notlike 'Loopback*' -and $_.IPAddress -notlike '169.254.*' } | ForEach-Object { "$($_.InterfaceIndex) $($_.IPAddress)/$($_.PrefixLength)" }""");
        var servers = await RealHost.AskAsync("""Get-DnsClientServerAddress -AddressFamily IPv4 | Where-Object { $_.InterfaceAlias -notlike 'Loopback*' } | ForEach-Object { "$($_.InterfaceIndex): $($_.ServerAddresses -join ', ')" }""");
        var saved = await RealHost.AskAsync("""Get-NetRoute -AddressFamily IPv4 -PolicyStore PersistentStore | ForEach-Object { "$($_.DestinationPrefix) through $($_.NextHop) on $($_.InterfaceIndex), metric $($_.RouteMetric)" }""");
        var nats = await RealHost.AskAsync("""
            Get-NetNat | ForEach-Object { "$($_.Name): $($_.InternalIPInterfaceAddressPrefix)" }
            Get-NetNatStaticMapping | ForEach-Object { "$($_.NatName): $($_.Protocol) $($_.ExternalIPAddress):$($_.ExternalPort) to $($_.InternalIPAddress):$($_.InternalPort) for $($_.RemoteExternalIPAddressPrefix)" }
            """);
        var features = await RealHost.AskAsync("""Get-HnsNetwork | ForEach-Object { "$($_.Name) $("$($_.ID)".ToUpper()) $("$($_.Type)".ToUpper()): $(@($_.Subnets | ForEach-Object { $_.AddressPrefix }) -join ', ')" }""");
        var way = await RealHost.AskAsync("(Get-NetRoute -AddressFamily IPv4 -DestinationPrefix 0.0.0.0/0 | Sort-Object { $_.RouteMetric + $_.InterfaceMetric } | Select-Object -First 1).InterfaceAlias");

        static void Same(IEnumerable<string> windows, IEnumerable<string> app) =>
            Assert.Equal(windows.Order(StringComparer.Ordinal), app.Order(StringComparer.Ordinal));

        Assert.Multiple(
            () => Assert.Empty(now.Problems),
            () => Assert.Empty(adapters.Except(now.Interfaces.Select(i => $"{i.Index} {i.Name} {i.Id}, on: {i.IsEnabled}"))),
            () => Same(ports, now.Interfaces.Where(i => i.SwitchId.Length > 0).Select(i => $"{i.PortName} on {now.FindSwitch(i.SwitchId)!.Name}, VLAN {i.VlanId}, {i.MacAddress}")),
            () => Same(switches, now.Switches.Select(s => $"{s.Name} {s.Id} {s.Type}")),
            () => Same(addresses, now.Interfaces.SelectMany(i => i.Addresses, (i, a) => (i.Index, a)).Where(x => x.a.Origin != AddressOrigin.LinkLocal).Select(x => $"{x.Index} {x.a.Address}")),
            () => Same(servers, now.Interfaces.Where(i => i.HasIpv4).Select(i => $"{i.Index}: {string.Join(", ", i.DnsServers)}".Trim())),
            () => Same(saved, now.Routes.Where(r => r.IsSaved).Select(r => $"{r.Destination} through {r.NextHop ?? default} on {now.FindInterface(r.InterfaceId)!.Index}, metric {r.Metric}")),
            () => Same(nats, now.NatNetworks.Select(n => $"{n.Name}: {n.Range}").Concat(now.PortMappings.Select(m =>
                $"{m.NatName}: {m.Protocol.ToString().ToUpperInvariant()} {m.ExternalAddress}:{m.ExternalPort} to {m.InternalAddress}:{m.InternalPort} for {m.RemoteRange}"))),
            () => Same(features, now.SystemNetworks.Select(n => $"{n.Name} {n.Id.ToUpperInvariant()} {n.Type.ToUpperInvariant()}: {string.Join(", ", n.Ranges)}")),
            () => Assert.Equal(way.Single(), now.FindConnection()?.Name));
    }

    [ThrowawayHostFact]
    public async Task AHostThatNobodyChanged_HasNoFindings()
    {
        var view = await _host.ReadAsync();

        Assert.Empty(NetworkDiagnosis.Run(view, new AddressPlan([HostAddresses.From(view)])).Select(f => $"{f.Id}: {f.Title}"));
    }

    // ---- switches, NAT and port mappings ----

    [ThrowawayHostFact]
    public async Task ASwitch_IsMade_Changed_AndTakenBack()
    {
        var made = await _host.ApplyAsync(v => HostNetworkPlanner.CreateSwitch(v, new SwitchSettings { Name = "net1", Type = SwitchType.Private }));
        await _host.AssertHasAsync("switch net1: Private");

        var changed = await _host.ApplyAsync(v => HostNetworkPlanner.ChangeSwitch(v, SwitchOf(v, "net1"), new SwitchSettings { Name = "net2", Type = SwitchType.Internal }));
        await _host.AssertHasAsync("switch net2: Internal");

        await _host.UndoAsync(changed);
        await _host.AssertHasAsync("switch net1: Private");

        await _host.UndoAsync(made);
        await _host.AssertHasAsync();
    }

    [ThrowawayHostFact]
    public async Task Networks_ShareOneNat_WithPortMappings_AndTakeTheirPartsAlongWhenTheyGo()
    {
        const string containers = """Get-HnsNetwork | ForEach-Object { "$($_.Name) $($_.ID) $($_.Subnets.AddressPrefix)" }""";
        var before = await RealHost.AskAsync(containers);

        await _host.ApplyAsync(v => HostNetworkPlanner.CreateNetwork(v, new NewNetwork { Name = "net1", Range = Range }));
        await _host.AssertHasAsync("switch net1: Internal", "address 192.168.150.1/24 on vEthernet (net1): Active and Persistent", "nat LabManager-NAT: 192.168.150.0/24");

        await _host.ApplyAsync(v => HostNetworkPlanner.CreateNetwork(v, new NewNetwork { Name = "net2", Range = Ipv4Prefix.Parse("192.168.151.0/24") }));
        string[] both =
        [
            "switch net1: Internal", "switch net2: Internal",
            "address 192.168.150.1/24 on vEthernet (net1): Active and Persistent", "address 192.168.151.1/24 on vEthernet (net2): Active and Persistent",
            "nat LabManager-NAT: 192.168.150.0/23",
        ];
        await _host.AssertHasAsync(both);

        static PortMapping To(string address, int port) => new() { NatName = "", ExternalPort = 8443, InternalAddress = A(address), InternalPort = port };
        await _host.ApplyAsync(v => HostNetworkPlanner.SetPortMapping(v.Network, To("192.168.151.10", 443)));
        await _host.AssertHasAsync([.. both, "port TCP 0.0.0.0:8443 to 192.168.151.10:443"]);

        var moved = await _host.ApplyAsync(v => HostNetworkPlanner.SetPortMapping(v.Network, To("192.168.150.10", 8080), v.Network.PortMappings.Single()));
        await _host.AssertHasAsync([.. both, "port TCP 0.0.0.0:8443 to 192.168.150.10:8080"]);

        await _host.UndoAsync(moved);
        await _host.AssertHasAsync([.. both, "port TCP 0.0.0.0:8443 to 192.168.151.10:443"]);

        // The NAT network is made again with another range, and its port mapping has to survive that.
        var smaller = await _host.ApplyAsync(v => HostNetworkPlanner.SetNatRange(v.Network, Ipv4Prefix.Parse("192.168.151.0/24")));
        await _host.AssertHasAsync([.. both[..^1], "nat LabManager-NAT: 192.168.151.0/24", "port TCP 0.0.0.0:8443 to 192.168.151.10:443"]);

        await _host.UndoAsync(smaller);
        await _host.AssertHasAsync([.. both, "port TCP 0.0.0.0:8443 to 192.168.151.10:443"]);

        // One of two: the NAT network stays for the other.
        await _host.ApplyAsync(v => HostNetworkPlanner.DeleteSwitch(v, SwitchOf(v, "net2")));
        await _host.AssertHasAsync("switch net1: Internal", "address 192.168.150.1/24 on vEthernet (net1): Active and Persistent", "nat LabManager-NAT: 192.168.150.0/23");

        await _host.ApplyAsync(v => HostNetworkPlanner.DeleteSwitch(v, SwitchOf(v, "net1")));
        await _host.AssertHasAsync();

        // The network of the containers had nothing to do with any of this.
        Assert.Equal(before, await RealHost.AskAsync(containers));
    }

    // ---- routes, adapters and addresses of this host ----

    [ThrowawayHostFact]
    public async Task ARoute_IsUsedAndSaved_Changed_AndTakenBack()
    {
        await AddNet1Async();
        string[] net1 = ["switch net1: Internal", "address 192.168.150.1/24 on vEthernet (net1): Active and Persistent"];
        var destination = Ipv4Prefix.Parse("10.77.0.0/16");

        await _host.ApplyAsync(v => HostNetworkPlanner.SetRoute(v.Network, destination, A("192.168.150.4")));
        await _host.AssertHasAsync([.. net1, "route 10.77.0.0/16 through 192.168.150.4, metric 256: Active and Persistent"]);

        var changed = await _host.ApplyAsync(v => HostNetworkPlanner.SetRoute(v.Network, destination, A("192.168.150.5"), metric: 50));
        await _host.AssertHasAsync([.. net1, "route 10.77.0.0/16 through 192.168.150.5, metric 50: Active and Persistent"]);

        await _host.UndoAsync(changed);
        await _host.AssertHasAsync([.. net1, "route 10.77.0.0/16 through 192.168.150.4, metric 256: Active and Persistent"]);

        await _host.ApplyAsync(v => HostNetworkPlanner.DeleteRoute(v.Network, destination, A("192.168.150.4")));
        await _host.AssertHasAsync(net1);

        // A saved route that stays behind when its switch goes would never show again.
        await _host.ApplyAsync(v => HostNetworkPlanner.SetRoute(v.Network, destination, A("192.168.150.4")));
        await _host.ApplyAsync(v => HostNetworkPlanner.DeleteSwitch(v, SwitchOf(v, "net1")));
        await _host.AssertHasAsync();
    }

    [ThrowawayHostFact]
    public async Task AnAdapterOfThisHost_IsAdded_GetsAnotherVlan_AndIsDeleted()
    {
        await _host.ApplyAsync(v => HostNetworkPlanner.CreateSwitch(v, new SwitchSettings { Name = "net1", Type = SwitchType.Internal }));

        var added = await _host.ApplyAsync(v => HostNetworkPlanner.AddHostAdapter(v, SwitchOf(v, "net1"), new HostAdapterSettings { Name = "net1-second", VlanId = 12 }));
        await _host.AssertHasAsync("switch net1: Internal", "adapter net1-second on net1: Access 12");

        var changed = await _host.ApplyAsync(v => HostNetworkPlanner.SetHostAdapterVlan(v, AdapterOf(v.Network, "net1-second").Id, null));
        await _host.AssertHasAsync("switch net1: Internal", "adapter net1-second on net1: Untagged 0");

        await _host.UndoAsync(changed);
        await _host.AssertHasAsync("switch net1: Internal", "adapter net1-second on net1: Access 12");

        await _host.UndoAsync(added);
        await _host.AssertHasAsync("switch net1: Internal");

        await _host.ApplyAsync(v => HostNetworkPlanner.AddHostAdapter(v, SwitchOf(v, "net1"), new HostAdapterSettings { Name = "net1-second" }));
        await _host.ApplyAsync(v => HostNetworkPlanner.DeleteHostAdapter(v, AdapterOf(v.Network, "net1-second").Id));
        await _host.AssertHasAsync("switch net1: Internal");
    }

    [ThrowawayHostFact]
    public async Task Addresses_AreUsedAndSaved_AndTheEarlierOnesComeBack()
    {
        const string dhcp = "(Get-NetIPInterface -InterfaceAlias 'vEthernet (net1)' -AddressFamily IPv4).Dhcp";
        const string net1 = "switch net1: Internal";
        await _host.ApplyAsync(v => HostNetworkPlanner.CreateSwitch(v, new SwitchSettings { Name = "net1", Type = SwitchType.Internal }));

        NetworkPlanPart Set(NetworkOverview view, Ipv4Settings wanted) => HostNetworkPlanner.SetAddresses(view, AdapterOf(view.Network, "net1").Id, wanted);
        static Ipv4HostAddress H(string text) => Ipv4HostAddress.Parse(text);

        var first = await _host.ApplyAsync(v => Set(v, new Ipv4Settings { Addresses = [H("192.168.150.1/24"), H("192.168.152.1/24")] }));
        string[] two = ["address 192.168.150.1/24 on vEthernet (net1): Active and Persistent", "address 192.168.152.1/24 on vEthernet (net1): Active and Persistent"];
        await _host.AssertHasAsync([net1, .. two]);
        Assert.Equal(["Disabled"], await RealHost.AskAsync(dhcp));

        // Windows prefers the router of the runner, so this host keeps its connection and nothing is undone.
        var gateway = await _host.ApplyAsync(v => Set(v, new Ipv4Settings { Addresses = [H("192.168.150.1/24")], Gateway = A("192.168.150.4") }));
        await _host.AssertHasAsync(net1, two[0], "route 0.0.0.0/0 through 192.168.150.4, metric 256: Active and Persistent");

        await _host.UndoAsync(gateway);
        await _host.AssertHasAsync([net1, .. two]);

        var third = await _host.ApplyAsync(v => HostNetworkPlanner.SetHostAddress(v.Network, "net1", H("192.168.153.1/24")));
        await _host.AssertHasAsync([net1, .. two, "address 192.168.153.1/24 on vEthernet (net1): Active and Persistent"]);
        await _host.UndoAsync(third);

        var automatic = await _host.ApplyAsync(v => Set(v, new Ipv4Settings { UseDhcp = true }));
        await _host.AssertHasAsync(net1);
        Assert.Equal(["Enabled"], await RealHost.AskAsync(dhcp));

        await _host.UndoAsync(automatic);
        await _host.AssertHasAsync([net1, .. two]);
        Assert.Equal(["Disabled"], await RealHost.AskAsync(dhcp));

        await _host.UndoAsync(first);
        await _host.AssertHasAsync(net1);
        Assert.Equal(["Enabled"], await RealHost.AskAsync(dhcp));
    }

    /// <summary>The other computer is a container. It is on the switch that Docker made, so this host gets an adapter there.</summary>
    [ThrowawayHostFact]
    public async Task AnAddressThatAnotherComputerHas_IsRefused_AndTheEarlierSettingsComeBack()
    {
        const string windows = """
            "DHCP: $((Get-NetIPInterface -InterfaceAlias 'vEthernet (probe)' -AddressFamily IPv4).Dhcp)"
            foreach ($store in 'ActiveStore', 'PersistentStore') { Get-NetIPAddress -InterfaceAlias 'vEthernet (probe)' -AddressFamily IPv4 -PolicyStore $store -ErrorAction SilentlyContinue | Where-Object { $_.PrefixOrigin -eq 'Manual' } | ForEach-Object { "$store $($_.IPAddress)" } }
            """;
        try
        {
            var address = (await RealHost.AskAsync("""
                cmd /c "docker run --detach --name other mcr.microsoft.com/windows/nanoserver:ltsc2025 ping -t 127.0.0.1 >nul 2>&1"
                if ($LASTEXITCODE -ne 0) { throw "The container did not start ($LASTEXITCODE)." }
                docker inspect --format '{{.NetworkSettings.Networks.nat.IPAddress}}' other
                Add-VMNetworkAdapter -ManagementOS -SwitchName nat -Name probe
                while (-not (Get-NetIPInterface -InterfaceAlias 'vEthernet (probe)' -AddressFamily IPv4 -ErrorAction SilentlyContinue)) { Start-Sleep -Milliseconds 200 }
                """)).Single();

            // The planner leaves this switch alone, so the change is made by hand here. The executor is the same.
            var now = await _host.Reader.ReadAsync(HostNetworkParts.Picture);
            var adapter = AdapterOf(now, "probe");
            var result = await _host.RunAsync(RealHost.Plan(NetworkPlanPart.For(new Ipv4Change
            {
                Interface = InterfaceRef.To(adapter),
                Before = Ipv4Settings.From(adapter, now),
                After = new Ipv4Settings { Addresses = [new Ipv4HostAddress(A(address), 20)] },
            })));

            output.WriteLine(result.Error);
            Assert.Equal(["DHCP: Enabled"], await RealHost.AskAsync(windows));
            Assert.Equal($"Another computer on this network has the address {address} already. The earlier address was put back.", result.Error);
        }
        finally
        {
            await RealHost.AskAsync("""
                $ErrorActionPreference = 'Continue'
                cmd /c "docker rm --force other >nul 2>&1"
                Get-VMNetworkAdapter -ManagementOS | Where-Object { $_.Name -eq 'probe' } | Remove-VMNetworkAdapter
                exit 0
                """);
        }
    }

    [ThrowawayHostFact]
    public async Task TheDnsSettingsOfAnAdapter_AreSet_AndTakenBack()
    {
        const string windows = """
            $dns = Get-DnsClient -InterfaceAlias 'vEthernet (net1)'
            "Servers: $((Get-DnsClientServerAddress -InterfaceAlias 'vEthernet (net1)' -AddressFamily IPv4).ServerAddresses -join ', '); suffix: $($dns.ConnectionSpecificSuffix); registers: $($dns.RegisterThisConnectionsAddress)"
            """;
        await AddNet1Async();
        var before = await RealHost.AskAsync(windows);

        var plan = await _host.ApplyAsync(v => HostNetworkPlanner.SetDnsClient(v, AdapterOf(v.Network, "net1").Id,
            new DnsClientSettings { Servers = [A("192.168.150.10"), A("192.168.150.11")], Suffix = "contoso.com", Registers = false }));
        Assert.Equal(["Servers: 192.168.150.10, 192.168.150.11; suffix: contoso.com; registers: False"], await RealHost.AskAsync(windows));

        await _host.UndoAsync(plan);
        Assert.Equal(before, await RealHost.AskAsync(windows));
    }

    [ThrowawayHostFact]
    public async Task AnAdapterAndAService_AreTurnedOnAgain()
    {
        await AddNet1Async();
        await RealHost.AskAsync("Disable-NetAdapter -Name 'vEthernet (net1)' -Confirm:$false; Stop-Service -Name WinNat -Force");

        await _host.ApplyAsync(v => HostNetworkPlanner.EnableAdapter(v, AdapterOf(v.Network, "net1").Id));
        await _host.ApplyAsync(v => HostNetworkPlanner.StartService(v, HostService.WinNat));

        Assert.Equal(["Up", "Running"], await RealHost.AskAsync("(Get-NetAdapter -Name 'vEthernet (net1)').Status; (Get-Service -Name WinNat).Status"));
        await _host.AssertHasAsync("switch net1: Internal", "address 192.168.150.1/24 on vEthernet (net1): Active and Persistent");
    }

    [ThrowawayHostFact]
    public async Task TheVlanOfAMachine_IsSet_AndTakenBack()
    {
        const string windows = """Get-VMNetworkAdapterVlan -VMName net-machine | ForEach-Object { "$($_.OperationMode) $($_.AccessVlanId)" }""";
        await RealHost.AskAsync("$null = New-VMSwitch -Name net1 -SwitchType Internal; $null = New-VM -Name net-machine -Generation 2 -MemoryStartupBytes 512MB -NoVHD -SwitchName net1");

        var plan = await _host.ApplyAsync(v =>
        {
            var machine = v.Host.DistinctMachines.Single(m => m.Name == "net-machine");
            return HostNetworkPlanner.SetMachineVlan(v, machine, machine.Host!.NetworkAdapters.Single(), 12);
        });
        Assert.Equal(["Access 12"], await RealHost.AskAsync(windows));

        await _host.UndoAsync(plan);
        Assert.Equal(["Untagged 0"], await RealHost.AskAsync(windows));

        // With a machine on it, the switch goes all the same: the review said who loses the network.
        await _host.ApplyAsync(v => HostNetworkPlanner.DeleteSwitch(v, SwitchOf(v, "net1")));
        await _host.AssertHasAsync();
    }

    // ---- what a lab needs from this host ----

    [ThrowawayHostFact]
    public async Task ALab_GetsItsAddressAndNat_AndTheFindingGoesAway()
    {
        var lab = SampleNetwork.Lab("net1", "192.168.150.0/24", ("net-machine", "192.168.150.10"));
        await RealHost.AskAsync("$null = New-VMSwitch -Name net1 -SwitchType Internal; $null = New-VM -Name net-machine -Generation 2 -MemoryStartupBytes 512MB -NoVHD -SwitchName net1");

        async Task<string[]> FindingsAsync()
        {
            var view = await _host.ReadAsync(lab);
            return NetworkDiagnosis.Run(view, new AddressPlan([HostAddresses.From(view)])).Select(f => f.Id).ToArray();
        }

        Assert.Equal(["lab.address:net1"], await FindingsAsync());

        var plan = await _host.ApplyAsync(v => HostNetworkPlanner.PrepareLab(v, v.LabNetworks.Single()), lab);
        await _host.AssertHasAsync("switch net1: Internal", "address 192.168.150.1/24 on vEthernet (net1): Active and Persistent", "nat LabManager-NAT: 192.168.150.0/24");
        Assert.Empty(await FindingsAsync());

        await _host.UndoAsync(plan);
        await _host.AssertHasAsync("switch net1: Internal");
    }

    // ---- names ----

    [ThrowawayHostFact]
    public async Task ANameRule_SendsNamesToTheServerOfTheLab_UnlessAPolicyManagesTheRules()
    {
        const string rules = """Get-DnsClientNrptRule | ForEach-Object { "$($_.Namespace -join ', ') to $($_.NameServers -join ', ')" }""";
        const string policy = @"HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig";
        await AddNet1Async();
        using var server = new OneAddressDns(IPAddress.Parse("192.168.150.1"), IPAddress.Parse("192.168.150.77"));

        async Task<string> LookUpAsync(string name)
        {
            await RealHost.AskAsync("Clear-DnsClientCache");
            try { return string.Join(", ", (await Dns.GetHostAddressesAsync(name, AddressFamily.InterNetwork)).Select(a => a.ToString())); }
            catch (SocketException ex) { return $"{ex.SocketErrorCode}"; }
        }

        var before = await LookUpAsync("dc1.lab.contoso.com");
        Assert.NotEqual("192.168.150.77", before);

        await _host.ApplyAsync(v => HostNetworkPlanner.SetNameRule(v.Network, "lab.contoso.com", [A("192.168.150.1")]));
        Assert.Equal([".lab.contoso.com, lab.contoso.com to 192.168.150.1"], await RealHost.AskAsync(rules));
        Assert.Equal("192.168.150.77", await LookUpAsync("dc1.lab.contoso.com"));
        Assert.Equal("192.168.150.77", await LookUpAsync("lab.contoso.com"));

        var changed = await _host.ApplyAsync(v => HostNetworkPlanner.SetNameRule(v.Network, "lab.contoso.com", [A("192.168.150.10")]));
        Assert.Equal([".lab.contoso.com, lab.contoso.com to 192.168.150.10"], await RealHost.AskAsync(rules));

        await _host.UndoAsync(changed);
        Assert.Equal([".lab.contoso.com, lab.contoso.com to 192.168.150.1"], await RealHost.AskAsync(rules));

        try
        {
            // What Group Policy writes: first the key alone, which stays behind when a policy was taken away, then a rule.
            await RealHost.AskAsync($"$null = New-Item -Path '{policy}' -Force");
            var withKey = await LookUpAsync("dc1.lab.contoso.com");

            await RealHost.AskAsync($$"""
                $rule = New-Item -Path '{{policy}}\{0F1E2D3C-0000-0000-0000-000000000001}' -Force
                $null = New-ItemProperty -Path $rule.PSPath -Name Name -PropertyType MultiString -Value '.policy.contoso.com'
                $null = New-ItemProperty -Path $rule.PSPath -Name GenericDNSServers -PropertyType String -Value '192.168.150.99'
                $null = New-ItemProperty -Path $rule.PSPath -Name ConfigOptions -PropertyType DWord -Value 8
                $null = New-ItemProperty -Path $rule.PSPath -Name Version -PropertyType DWord -Value 2
                """);
            var withRule = await LookUpAsync("dc1.lab.contoso.com");
            output.WriteLine($"With the key of a policy: {withKey}. With a rule of a policy: {withRule}. Without any rule: {before}.");

            var view = await _host.ReadAsync();
            Assert.True(view.Network.NameRulesComeFromPolicy);
            Assert.Contains("Group Policy manages", HostNetworkPlanner.SetNameRule(view.Network, "other.contoso.com", [A("192.168.150.1")]).Blockers.Single());
            Assert.Equal((before, before), (withKey, withRule));
        }
        finally
        {
            await RealHost.AskAsync($"Remove-Item -Path '{policy}' -Recurse -Force");
        }

        await _host.ApplyAsync(v => HostNetworkPlanner.DeleteNameRule(v.Network, "lab.contoso.com"));
        Assert.Empty(await RealHost.AskAsync(rules));
        Assert.Equal(before, await LookUpAsync("dc1.lab.contoso.com"));
    }

    /// <summary>A DNS server that gives every name the same address.</summary>
    private sealed class OneAddressDns : IDisposable
    {
        private readonly UdpClient _socket;

        public OneAddressDns(IPAddress listenOn, IPAddress answer)
        {
            _socket = new UdpClient(new IPEndPoint(listenOn, 53));
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    var asked = await _socket.ReceiveAsync();
                    await _socket.SendAsync(Reply(asked.Buffer, answer.GetAddressBytes()), asked.RemoteEndPoint);
                }
            });
        }

        private static byte[] Reply(byte[] query, byte[] address)
        {
            // The question ends after the name, which ends with a zero, its type and its class.
            var end = Array.IndexOf(query, (byte)0, 12) + 5;
            var asksForIpv4 = query[end - 3] == 1;
            byte[] head = [query[0], query[1], 0x81, 0x80, 0, 1, 0, (byte)(asksForIpv4 ? 1 : 0), 0, 0, 0, 0];

            // The name of the question, an address, on the Internet, for one second, four bytes long.
            byte[] record = asksForIpv4 ? [0xC0, 12, 0, 1, 0, 1, 0, 0, 0, 1, 0, 4, .. address] : [];
            return [.. head, .. query[12..end], .. record];
        }

        public void Dispose() => _socket.Dispose();
    }

    // ---- DHCP ----

    [ThrowawayHostFact]
    public async Task TheDhcpServer_IsInstalled_AndGivesOutAddressesOnTheLabSwitchOnly()
    {
        const string windows = """
            "answers on: $(@(Get-DhcpServerv4Binding | Where-Object { $_.BindingState } | ForEach-Object { $_.InterfaceAlias }) -join ', ')"
            Get-DhcpServerv4Scope | ForEach-Object {
                "$($_.ScopeId) $($_.Name): $($_.StartRange) to $($_.EndRange), $($_.State)"
                Get-DhcpServerv4OptionValue -ScopeId $_.ScopeId | Where-Object { $_.OptionId -in 3, 6, 15 } | Sort-Object OptionId | ForEach-Object { "option $($_.OptionId): $($_.Value -join ', ')" }
            }
            """;
        await AddNet1Async();
        var scope = new DhcpScope
        {
            Network = Range, Name = "Lab 1", First = A("192.168.150.100"), Last = A("192.168.150.200"),
            Router = A("192.168.150.1"), DnsServers = [A("192.168.150.10"), A("192.168.150.11")], DnsSuffix = "contoso.com",
        };
        string[] options = ["option 3: 192.168.150.1", "option 6: 192.168.150.10, 192.168.150.11", "option 15: contoso.com"];
        string[] complete = ["answers on: vEthernet (net1)", "192.168.150.0 Lab 1: 192.168.150.100 to 192.168.150.200, Active", .. options];

        await _host.ApplyAsync(v => HostNetworkPlanner.SetDhcpScope(v, SwitchOf(v, "net1"), scope));
        Assert.Equal(complete, await RealHost.AskAsync(windows));

        // Another adapter on the switch asks for an address, like a machine would.
        var lease = await RealHost.AskAsync("""
            Add-VMNetworkAdapter -ManagementOS -SwitchName net1 -Name net1-client
            $end = (Get-Date).AddSeconds(60)
            do {
                Start-Sleep -Seconds 1
                $got = Get-NetIPAddress -InterfaceAlias 'vEthernet (net1-client)' -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.PrefixOrigin -eq 'Dhcp' }
            } until ($got -or (Get-Date) -gt $end)
            "$($got.IPAddress)"
            Get-VMNetworkAdapter -ManagementOS | Where-Object { $_.Name -eq 'net1-client' } | Remove-VMNetworkAdapter
            """);
        output.WriteLine($"An adapter on the switch got the address: {string.Join(" ", lease)}");
        Assert.StartsWith("192.168.150.1", lease.SingleOrDefault());

        var changed = await _host.ApplyAsync(v => HostNetworkPlanner.SetDhcpScope(v, SwitchOf(v, "net1"), scope with { Name = "Lab", Last = A("192.168.150.180"), Router = null, IsActive = false }));
        Assert.Equal(["answers on: vEthernet (net1)", "192.168.150.0 Lab: 192.168.150.100 to 192.168.150.180, InActive", .. options[1..]], await RealHost.AskAsync(windows));

        await _host.UndoAsync(changed);
        Assert.Equal(complete, await RealHost.AskAsync(windows));

        await _host.ApplyAsync(v => HostNetworkPlanner.DeleteDhcpScope(v, Range));
        Assert.Equal(["answers on: vEthernet (net1)"], await RealHost.AskAsync(windows));
    }

    // ---- the automatic undo ----

    /// <summary>
    /// A route sends a server that this host is connected with to a lab network, where nobody answers. The connection of
    /// this host itself is not touched, so the machine of GitHub stays reachable.
    /// </summary>
    [ThrowawayHostFact]
    public async Task ARouteThatTakesAServerAway_IsUndone()
    {
        await AddNet1Async();
        var server = (await Dns.GetHostAddressesAsync("example.com", AddressFamily.InterNetwork))[0];
        using var connection = new TcpClient(AddressFamily.InterNetwork);
        await connection.ConnectAsync(server, 443);

        var view = await _host.ReadAsync();
        var plan = RealHost.Plan(HostNetworkPlanner.SetRoute(view.Network, new Ipv4HostAddress(A(server.ToString()), 32).Network, A("192.168.150.4")));
        Assert.Contains(plan.Warnings, w => w.Contains("the change is undone"));

        var clock = Stopwatch.StartNew();
        var result = await _host.RunAsync(plan);
        output.WriteLine($"After {clock.Elapsed.TotalSeconds:0} s: {result.Error}");

        await _host.AssertHasAsync("switch net1: Internal", "address 192.168.150.1/24 on vEthernet (net1): Active and Persistent");
        Assert.Equal($"The connection with {server} did not come back within 90 seconds, so the change was undone.", result.Error);
        Assert.InRange(clock.Elapsed.TotalSeconds, 90, 150);
    }
}
