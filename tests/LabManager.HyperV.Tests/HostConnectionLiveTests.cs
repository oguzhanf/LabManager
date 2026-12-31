using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.HyperV.Networking;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>
/// Changes to the adapter that connects this host, and whether its connection comes back. GitHub loses the machine for a
/// while, so these run in a job of their own, each in its own step.
/// </summary>
[Collection("Real host")]
public sealed class HostConnectionLiveTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly RealHost _host = new(output);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _host.CleanAsync();

    private void Say(string text) => output.WriteLine($"[{_clock.Elapsed.TotalSeconds,4:0} s] {text}");

    /// <summary>Applies a plan, and says each time the DNS server of this host stops or starts to answer.</summary>
    private async Task<PlanResult> RunAndWatchAsync(ChangePlan plan, Ipv4Address dnsServer)
    {
        using var stop = new CancellationTokenSource();
        var server = new IPEndPoint(IPAddress.Parse(dnsServer.ToString()), 53);

        async Task WatchAsync()
        {
            var (answered, had) = (true, "");
            while (!stop.IsCancellationRequested)
            {
                var has = string.Join(", ", NetworkInterface.GetAllNetworkInterfaces().Where(i => i.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .SelectMany(i => i.GetIPProperties().UnicastAddresses).Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork));
                if (has != had) Say($"This host has {has}.");
                had = has;

                var answers = await HostConnection.AnswersDnsAsync(server, CancellationToken.None);
                if (answers != answered) Say(answers ? "The DNS server answers again." : "The DNS server does not answer.");
                answered = answers;
                await Task.Delay(300);
            }
        }

        var watch = WatchAsync();
        var result = await _host.RunAsync(plan);
        Say(result.Succeeded ? "The change stays." : $"The plan ended with: {result.Error}");

        // An address from DHCP comes a moment after the setting.
        for (var i = 0; i < 60 && !await HostConnection.AnswersDnsAsync(server, CancellationToken.None); i++) await Task.Delay(1000);

        await stop.CancelAsync();
        await watch;
        return result;
    }

    private async Task SayWhatWindowsHasAsync(string when)
    {
        Say($"{when}:");
        foreach (var line in await RealHost.AskAsync("""
            Get-NetAdapter | Sort-Object ifIndex | ForEach-Object { "adapter $($_.Name): $($_.InterfaceDescription), $($_.Status), $($_.MacAddress)" }
            Get-VMSwitch | ForEach-Object { "switch $($_.Name): $($_.SwitchType) $($_.NetAdapterInterfaceDescription)" }
            Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.InterfaceAlias -notlike 'Loopback*' } | ForEach-Object { "address $($_.IPAddress)/$($_.PrefixLength) on $($_.InterfaceAlias), $($_.PrefixOrigin)" }
            Get-NetRoute -AddressFamily IPv4 -DestinationPrefix 0.0.0.0/0 -ErrorAction SilentlyContinue | ForEach-Object { "default route through $($_.NextHop) on $($_.InterfaceAlias)" }
            """))
            output.WriteLine($"         {line}");
    }

    private const string Lost = "The network connection of this host did not come back within 90 seconds, so the change was undone.";

    /// <summary>
    /// Windows prefers the new route and does not use it, because nobody has the address of its router. The connection would
    /// be lost when a machine with that address starts.
    /// </summary>
    [ThrowawayHostFact]
    public async Task ADefaultRouterThatIsOff_CountsAsLost_AndIsUndone()
    {
        await _host.ApplyAsync(v => HostNetworkPlanner.CreateNetwork(v, new NewNetwork { Name = "net1", Range = Ipv4Prefix.Parse("192.168.150.0/24"), UseNat = false }));
        await RealHost.AskAsync("Set-NetIPInterface -InterfaceAlias 'vEthernet (net1)' -InterfaceMetric 1");

        var view = await _host.ReadAsync();
        var connection = view.Network.FindConnection()!;
        var plan = RealHost.Plan(HostNetworkPlanner.SetRoute(view.Network, default, Ipv4Address.Parse("192.168.150.5"), metric: 1));

        var result = await RunAndWatchAsync(plan, connection.DnsServers[0]);

        Assert.Equal("The connection with the router 192.168.150.5 did not come back within 90 seconds, so the change was undone.", result.Error);
        await _host.AssertHasAsync("switch net1: Internal", "address 192.168.150.1/24 on vEthernet (net1): Active and Persistent");
        await AssertConnectedAsBeforeAsync(connection);
    }

    /// <summary>
    /// Whether Azure lets this host through behind a switch is not known. Either way, it has to end up connected. When it
    /// does, a wrong VLAN cuts this host off.
    /// </summary>
    [ThrowawayHostFact]
    public async Task AnExternalSwitch_TakesTheConnectionOver_OrIsUndone()
    {
        var view = await _host.ReadAsync();
        var connection = view.Network.FindConnection()!;
        await SayWhatWindowsHasAsync("Before");

        var plan = RealHost.Plan(HostNetworkPlanner.CreateSwitch(view,
            new SwitchSettings { Name = "net-external", Type = SwitchType.External, Device = connection.Description, HostHasAccess = true }));
        Assert.Contains(plan.Warnings, w => w.Contains("the change is undone"));

        var result = await RunAndWatchAsync(plan, connection.DnsServers[0]);
        await SayWhatWindowsHasAsync("With the switch, or after it was undone");

        if (result.Succeeded)
        {
            var now = await _host.ReadAsync();
            Assert.Equal("vEthernet (net-external)", now.Network.FindConnection()?.Name);
            Assert.Equal(connection.Addresses, now.Network.FindConnection()!.Addresses);
            Assert.Equal([new SwitchUplink(connection.Id, connection.Description)], now.Network.Switches.Single(s => s.Name == "net-external").Uplinks);

            // Nobody answers in this VLAN, so now the host is cut off for certain.
            var vlan = await RunAndWatchAsync(RealHost.Plan(HostNetworkPlanner.SetHostAdapterVlan(now, now.Network.FindConnection()!.Id, 12)), connection.DnsServers[0]);
            Assert.Equal(Lost, vlan.Error);

            now = await _host.ReadAsync();
            Assert.Equal(connection.Addresses, now.Network.FindConnection()!.Addresses);

            var deleted = await RunAndWatchAsync(RealHost.Plan(HostNetworkPlanner.DeleteSwitch(now, now.Network.Switches.Single(s => s.Name == "net-external").Id)), connection.DnsServers[0]);
            Assert.True(deleted.Succeeded, deleted.Error);
            await SayWhatWindowsHasAsync("Without the switch again");
        }
        else Assert.Equal(Lost, result.Error);

        await AssertConnectedAsBeforeAsync(connection);
    }

    [ThrowawayHostFact]
    public async Task AWrongAddress_CutsThisHostOff_AndIsUndone()
    {
        var view = await _host.ReadAsync();
        var connection = view.Network.FindConnection()!;
        await SayWhatWindowsHasAsync("Before");

        var plan = RealHost.Plan(HostNetworkPlanner.SetAddresses(view, connection.Id,
            new Ipv4Settings { Addresses = [Ipv4HostAddress.Parse("192.168.159.2/24")], Gateway = Ipv4Address.Parse("192.168.159.1") }));
        Assert.Contains(plan.Warnings, w => w.Contains("the change is undone"));

        var result = await RunAndWatchAsync(plan, connection.DnsServers[0]);
        await SayWhatWindowsHasAsync("Afterwards");

        Assert.Equal("The connection with the router 192.168.159.1 did not come back within 90 seconds, so the change was undone.", result.Error);
        await AssertConnectedAsBeforeAsync(connection);
    }

    private async Task AssertConnectedAsBeforeAsync(HostInterface before)
    {
        var now = (await _host.ReadAsync()).Network;
        var connection = now.FindConnection();

        Assert.Equal(before.Name, connection?.Name);
        Assert.Equal(before.UsesDhcp, connection!.UsesDhcp);
        Assert.Equal(before.Addresses, connection.Addresses);
        Assert.Equal(before.DnsServers, connection.DnsServers);
        Assert.True(now.Connection?.Works);
        Assert.DoesNotContain(now.Switches, s => s.Type == SwitchType.External);
    }
}
