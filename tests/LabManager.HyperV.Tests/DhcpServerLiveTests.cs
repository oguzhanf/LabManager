using LabManager.Core.Networking;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>
/// The DHCP Server role on a real Windows Server. Windows needs minutes to install it, and it stays. So this runs after
/// all other tests of the network.
/// </summary>
[Collection("Real host")]
public sealed class DhcpServerLiveTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly RealHost _host = new(output);

    private static readonly Ipv4Prefix Range = Ipv4Prefix.Parse("192.168.150.0/24");

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _host.CleanAsync();

    private static Ipv4Address A(string text) => Ipv4Address.Parse(text);

    private static string SwitchOf(NetworkOverview view, string name) => view.Network.Switches.Single(s => s.Name == name).Id;

    [ThrowawayHostFact]
    public async Task TheDhcpServer_IsInstalled_AndGivesOutAddressesOnTheLabSwitchOnly()
    {
        const string windows = """
            "answers on: $(@(Get-DhcpServerv4Binding | Where-Object { $_.BindingState } | ForEach-Object { $_.InterfaceAlias }) -join ', ')"
            Get-DhcpServerv4Scope | ForEach-Object {
                "$($_.ScopeId) $($_.Name): $($_.StartRange) to $($_.EndRange), active: $("$($_.State)" -eq 'Active')"
                Get-DhcpServerv4OptionValue -ScopeId $_.ScopeId | Where-Object { $_.OptionId -in 3, 6, 15 } | Sort-Object OptionId | ForEach-Object { "option $($_.OptionId): $($_.Value -join ', ')" }
            }
            """;
        const string others = """Get-HnsNetwork | Where-Object { $_.Name -notlike 'net*' } | ForEach-Object { "$($_.Name) $($_.Type)" } | Sort-Object""";
        Assert.Equal("yes", await _host.OtherReachesInternetAsync());
        var networks = await RealHost.AskAsync(others);
        output.WriteLine($"Networks of Windows and Docker: {string.Join(", ", networks)}");

        await _host.ApplyAsync(v => HostNetworkPlanner.CreateNetwork(v, new NewNetwork { Name = "net1", Range = Range, UseNat = false }));
        var scope = new DhcpScope
        {
            Network = Range, Name = "Lab 1", First = A("192.168.150.100"), Last = A("192.168.150.200"),
            Router = A("192.168.150.1"), DnsServers = [A("192.168.150.10"), A("192.168.150.11")], DnsSuffix = "contoso.com",
        };
        string[] options = ["option 3: 192.168.150.1", "option 6: 192.168.150.10, 192.168.150.11", "option 15: contoso.com"];
        string[] complete = ["answers on: vEthernet (net1)", "192.168.150.0 Lab 1: 192.168.150.100 to 192.168.150.200, active: True", .. options];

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
        Assert.Equal(["answers on: vEthernet (net1)", "192.168.150.0 Lab: 192.168.150.100 to 192.168.150.180, active: False", .. options[1..]], await RealHost.AskAsync(windows));

        await _host.UndoAsync(changed);
        Assert.Equal(complete, await RealHost.AskAsync(windows));

        await _host.ApplyAsync(v => HostNetworkPlanner.DeleteDhcpScope(v, Range));
        Assert.Equal(["answers on: vEthernet (net1)"], await RealHost.AskAsync(windows));

        // Whether the role takes anything away from WSL or from containers.
        var (after, reaches) = (await RealHost.AskAsync(others), await _host.OtherReachesInternetAsync());
        output.WriteLine($"Networks of Windows and Docker afterwards: {string.Join(", ", after)}");
        Assert.Equal((string.Join(", ", networks), "yes"), (string.Join(", ", after), reaches));
    }
}
