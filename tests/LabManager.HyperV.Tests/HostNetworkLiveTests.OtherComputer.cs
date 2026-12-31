using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LabManager.Core.Networking;
using LabManager.Core.Plans;

namespace LabManager.HyperV.Tests;

/// <summary>What only shows with a second computer: NAT, addresses that are taken, and connections that are lost.</summary>
public sealed partial class HostNetworkLiveTests
{
    private static readonly string[] Net1 = ["switch net1: Internal", "address 192.168.150.1/24 on vEthernet (net1): Active and Persistent"];

    /// <summary>The switch net1, with this host as 192.168.150.1 and the other computer as 192.168.150.4.</summary>
    private async Task AddNet1WithOtherComputerAsync(bool useNat = false)
    {
        await _host.ApplyAsync(v => HostNetworkPlanner.CreateNetwork(v, new NewNetwork { Name = "net1", Range = Range, UseNat = useNat }));
        await RealHost.StartOtherComputerAsync((await _host.ReadAsync()).Network.FindConnection()!.DnsServers[0]);
    }

    // ---- NAT ----

    [ThrowawayHostFact]
    public async Task AMachineBehindTheNatNetwork_ReachesTheInternet_AndDoesNotWithoutIt()
    {
        await AddNet1WithOtherComputerAsync(useNat: true);
        Assert.Equal("yes", await RealHost.OtherReachesInternetAsync());

        var deleted = await _host.ApplyAsync(v => HostNetworkPlanner.DeleteNat(v.Network, NatChange.SharedName));
        Assert.Equal("no", await RealHost.OtherReachesInternetAsync());

        await _host.UndoAsync(deleted);
        Assert.Equal("yes", await RealHost.OtherReachesInternetAsync());
    }

    /// <summary>WSL has the same kind of network as the Default Switch, which Windows Server does not have.</summary>
    [ThrowawayHostFact]
    public async Task WslKeepsItsNetwork_NextToOurs_AndIsLeftAlone()
    {
        Assert.Equal("yes", await RealHost.OtherReachesInternetAsync());

        await _host.ApplyAsync(v => HostNetworkPlanner.CreateNetwork(v, new NewNetwork { Name = "net1", Range = Range }));
        Assert.Equal("yes", await RealHost.OtherReachesInternetAsync());

        var view = await _host.ReadAsync();
        var wsl = Assert.Single(view.Network.Switches, s => view.Network.FindOwner(s)?.Feature == SystemFeature.Wsl);
        Assert.Contains("belongs to WSL", HostNetworkPlanner.DeleteSwitch(view, wsl.Id).Blockers.Single());

        await _host.ApplyAsync(v => HostNetworkPlanner.DeleteSwitch(v, SwitchOf(v, "net1")));
        Assert.Equal("yes", await RealHost.OtherReachesInternetAsync());
    }

    [ThrowawayHostFact]
    public async Task PortMappingsThatSomethingElseLeftBehind_AreFound_AndDeleted()
    {
        await RealHost.AskAsync("""
            $nat = New-NetNat -Name lab0 -InternalIPInterfaceAddressPrefix 192.168.150.0/24
            $null = Add-NetNatStaticMapping -NatName lab0 -Protocol TCP -ExternalIPAddress 0.0.0.0 -ExternalPort 8080 -InternalIPAddress 192.168.150.10 -InternalPort 80
            Remove-NetNat -InputObject $nat -Confirm:$false
            """);
        await _host.AssertHasAsync("port TCP 0.0.0.0:8080 to 192.168.150.10:80, left behind by lab0");

        var view = await _host.ReadAsync();
        var finding = Assert.Single(NetworkDiagnosis.Run(view, new AddressPlan([HostAddresses.From(view)])));
        Assert.Equal("port.leftover", finding.Id);

        await _host.ApplyAsync(finding.Repairs[0].Plan);
        await _host.AssertHasAsync();
    }

    // ---- an address that is taken ----

    [ThrowawayHostFact]
    public async Task AnAddressThatAnotherComputerHas_IsRefused_AndTheEarlierSettingsComeBack()
    {
        await AddNet1WithOtherComputerAsync();

        var view = await _host.ReadAsync();
        var result = await _host.RunAsync(RealHost.Plan(HostNetworkPlanner.SetHostAddress(view.Network, "net1", Ipv4HostAddress.Parse("192.168.150.4/24"))));

        Assert.Equal("Another computer on this network has the address 192.168.150.4 already. The earlier address was put back.", result.Error);
        await _host.AssertHasAsync(Net1);
    }

    // ---- the automatic undo ----

    /// <summary>
    /// A route sends a server that this host is connected with to a lab. The connection of this host itself stays, so
    /// GitHub still reaches the machine.
    /// </summary>
    [ThrowawayHostFact]
    public async Task ARouteThatTakesAServerAway_IsUndone_AndNotEvenMadeWhileItsRouterIsOff()
    {
        await AddNet1WithOtherComputerAsync();
        var server = (await Dns.GetHostAddressesAsync("example.com", AddressFamily.InterNetwork))[0];
        using var connection = new TcpClient(AddressFamily.InterNetwork);
        await connection.ConnectAsync(server, 443);

        async Task<PlanResult> SendThroughAsync(string router)
        {
            var view = await _host.ReadAsync();
            var plan = RealHost.Plan(HostNetworkPlanner.SetRoute(view.Network, new Ipv4HostAddress(A(server.ToString()), 32).Network, A(router)));
            Assert.Contains(plan.Warnings, w => w.Contains("the change is undone"));

            var clock = Stopwatch.StartNew();
            var result = await _host.RunAsync(plan);
            output.WriteLine($"After {clock.Elapsed.TotalSeconds:0} s: {result.Error}");
            return result;
        }

        // Nobody has this address. Windows would keep to the old way, and lose the server when a machine with it starts.
        Assert.StartsWith("192.168.150.5 does not answer.", (await SendThroughAsync("192.168.150.5")).Error);
        await _host.AssertHasAsync(Net1);

        // The other computer is there, and passes nothing on.
        var result = await SendThroughAsync("192.168.150.4");
        Assert.Equal($"The connection with {server} did not come back within 90 seconds, so the change was undone.", result.Error);
        await _host.AssertHasAsync(Net1);
    }

    /// <summary>
    /// Set in a remote session on this host, where <see cref="TheAppInARemoteSession_UndoesAChangeThatCutsItsUserOff"/>
    /// runs one of these tests again.
    /// </summary>
    private static bool IsInRemoteSession => Environment.GetEnvironmentVariable("LABMANAGER_IN_REMOTE_SESSION") == "1";

    private async Task SignInAsync()
    {
        await AddNet1WithOtherComputerAsync();

        // Windows takes this router as present at all times, and what goes there is lost.
        await RealHost.AskAsync("$null = New-NetNeighbor -InterfaceAlias 'vEthernet (net1)' -IPAddress 192.168.150.6 -LinkLayerAddress '02-00-00-00-00-06' -State Permanent");
        await RealHost.SignInFromOtherComputerAsync();
    }

    [ThrowawayHostFact]
    public async Task ARemoteUserWhoIsCutOff_GetsTheChangeUndone()
    {
        if (!IsInRemoteSession) await SignInAsync();

        var view = await _host.ReadAsync();
        Assert.Equal(IsInRemoteSession, view.Network.Platform.IsRemoteSession);
        Assert.False(view.Network.HidesRemoteUser);

        var plan = RealHost.Plan(HostNetworkPlanner.SetRoute(view.Network, Ipv4Prefix.Parse("192.168.150.4/32"), A("192.168.150.6")));
        Assert.Contains(plan.Warnings, w => w.Contains("covers 192.168.150.4, from where this host is used through Remote Desktop"));

        var lost = RealHost.AskAsync("""
            $clock = [Diagnostics.Stopwatch]::StartNew()
            while ($clock.Elapsed.TotalSeconds -lt 120 -and (query.exe session | Where-Object { $_ -match '\blab\s+\d+\s+Active' })) { Start-Sleep -Milliseconds 300 }
            [int]$clock.Elapsed.TotalSeconds
            """);
        var result = await _host.RunAsync(plan);
        output.WriteLine($"Windows reported the lost session after {(await lost).Single()} s.");

        Assert.Equal((IsInRemoteSession ? "Your remote session" : "The Remote Desktop session from 192.168.150.4")
            + " did not come back within 90 seconds, so the change was undone.", result.Error);
        await _host.AssertHasAsync(Net1);
    }

    [ThrowawayHostFact]
    public async Task TheAppInARemoteSession_UndoesAChangeThatCutsItsUserOff()
    {
        await SignInAsync();

        // A task that runs in the session of its user, with administrator rights.
        var lines = await RealHost.AskAsync($$"""
            $log = 'D:\OtherComputer\session.log'
            $test = 'dotnet vstest "{{typeof(HostNetworkLiveTests).Assembly.Location}}" /TestCaseFilter:FullyQualifiedName~{{nameof(ARemoteUserWhoIsCutOff_GetsTheChangeUndone)}} /logger:console;verbosity=detailed'
            $action = New-ScheduledTaskAction -Execute cmd.exe -Argument "/c set GITHUB_ACTIONS=true&& set LABMANAGER_LIVE_CHANGES=1&& set LABMANAGER_IN_REMOTE_SESSION=1&& $test > $log 2>&1"
            $null = Register-ScheduledTask -TaskName net-remote -Action $action -Principal (New-ScheduledTaskPrincipal -UserId lab -LogonType Interactive -RunLevel Highest) -Force
            Start-ScheduledTask -TaskName net-remote
            $end = (Get-Date).AddMinutes(5)
            do { Start-Sleep -Seconds 2 } while ((Get-ScheduledTask -TaskName net-remote).State -eq 'Running' -and (Get-Date) -lt $end)
            "The test in the session ended with $((Get-ScheduledTaskInfo -TaskName net-remote).LastTaskResult)."
            Get-Content $log
            Unregister-ScheduledTask -TaskName net-remote -Confirm:$false
            """);

        foreach (var line in lines) output.WriteLine($"  {line}");
        Assert.Equal("The test in the session ended with 0.", lines[0]);
        Assert.Contains(lines, l => l.Contains("Passed") && l.Contains(nameof(ARemoteUserWhoIsCutOff_GetsTheChangeUndone)));
        await _host.AssertHasAsync(Net1);
    }
}
