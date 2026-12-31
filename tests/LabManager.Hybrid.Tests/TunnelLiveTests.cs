using LabManager.Hybrid.Model;
using Xunit.Abstractions;
using static LabManager.Hybrid.Tests.TunnelWorld;

namespace LabManager.Hybrid.Tests;

/// <summary>A link between real machines. .github/scripts/tunnel.ps1 makes them, and starts one of these.</summary>
public class TunnelLiveTests(ITestOutputHelper output)
{
    [TunnelFact("Basic")]
    public async Task ALink_WithAGatewayOfTheSizeBasic_ConnectsComesBackAndGoes()
    {
        var world = new TunnelWorld(output);
        var before = await world.ReadTracesAsync();

        await world.TryAsync("A new link with a gateway of the size Basic, in a lab without a way out", async () =>
        {
            await world.ApplyAsync(await world.PlanNewAsync(GatewaySizes.Basic, hostUsesLink: true));
            await world.WaitForTunnelAsync(isUp: true);
        }, isNeeded: true);

        await world.TryAsync("Machines on both sides reach each other", world.AssertTrafficAsync, isNeeded: true);
        await world.TryAsync("A file gets to the other side, both ways", () => AssertFilesAsync(world));
        await world.TryAsync("This host reaches the machine in Azure", async () =>
            Assert.Equal(4, (await AskHostAsync($"ping.exe -n 4 -w 3000 {AzureMachineAddress}; exit 0")).Count(l => l.Contains("TTL="))));
        await world.TryAsync("Both ends say that all is well", () => AssertIsHealthyAsync(world));
        await world.TryAsync("How large a packet can be", () => MeasurePacketsAsync(world));

        await world.TryAsync("The tunnel comes back after a restart of the gateway machine", async () =>
        {
            await world.RestartAsync(Router);
            await world.WaitForTunnelAsync(isUp: true, minutes: 10);
            await world.AssertTrafficAsync();
        });

        await world.TryAsync("The tunnel comes back after some minutes without a connection", async () =>
        {
            await AskHostAsync("Get-VMNetworkAdapter -VMName azgw | Where-Object { $_.SwitchName -eq 'wan' } | Disconnect-VMNetworkAdapter");
            await world.WaitForTunnelAsync(isUp: false);
            await Task.Delay(TimeSpan.FromMinutes(6));
            await AskHostAsync("Get-VMNetworkAdapter -VMName azgw | Where-Object { -not $_.SwitchName } | Connect-VMNetworkAdapter -SwitchName wan");
            await world.WaitForTunnelAsync(isUp: true, minutes: 10);
            await world.AssertTrafficAsync();
        });

        await world.TryAsync("The tunnel stays up without traffic", async () =>
        {
            await Task.Delay(TimeSpan.FromMinutes(7));
            Assert.Equal(4, await world.PingAsync(AzureMachine, MachineAddress));
        });

        await world.TryAsync("Removing the link takes away what it has made", async () =>
        {
            await world.ApplyAsync(await world.Service.PlanRemovalAsync(await world.FindLinkAsync(), null, default));
            Assert.Empty((await world.Service.ListAsync(default)).Links);
            await AssertIsAsBeforeAsync(world, before);
        });

        await world.TryAsync("No log has a secret", world.AssertNoSecretInLogsAsync);
        world.AssertAllWorked();
    }

    /// <summary>Each receiver sees the address of the machine that sends, so nothing on the way translates it.</summary>
    private static async Task AssertFilesAsync(TunnelWorld world)
    {
        Assert.Equal(MachineAddress, await world.SendFileAsync(Machine, AzureMachine, AzureMachineAddress, megabytes: 100));
        Assert.Equal(AzureMachineAddress, await world.SendFileAsync(AzureMachine, Machine, MachineAddress, megabytes: 100));
    }

    private static async Task AssertIsHealthyAsync(TunnelWorld world)
    {
        var report = await world.DiagnoseAsync();
        Assert.Empty(report.Diagnosis.Problems.Select(p => p.Text));
        Assert.True(report.Diagnosis.IsConnected);

        var entry = Assert.Single((await world.Service.ReadTunnelsAsync(null, default)).Links);
        world.Log($"  In the list: {entry.StatusText}, {entry.Tunnel?.Value?.BytesIn} bytes in, {entry.Tunnel?.Value?.BytesOut} bytes out");
        Assert.Equal("Connected", entry.StatusText);
        Assert.True(entry.IsUp);
        Assert.True(entry.Tunnel?.Value is { BytesIn: > 100_000_000, BytesOut: > 100_000_000 }, "The interface has not counted the files.");
    }

    /// <summary>For the documentation: Azure drops packets in pieces, and this tells which ones fit.</summary>
    private static async Task MeasurePacketsAsync(TunnelWorld world)
    {
        foreach (var size in (int[])[1300, 1332, 1360, 1372, 1400, 1472])
            world.Log($"  {size} bytes in one piece: {await world.PingAsync(Machine, AzureMachineAddress, size, inOnePiece: true)} of 4 from the lab, {await world.PingAsync(AzureMachine, MachineAddress, size, inOnePiece: true)} of 4 from Azure");
    }

    /// <summary>The review of a removal says that these stay.</summary>
    private static readonly string[] Stays =
    [
        $"{Router} feature ", $"{Router} service RemoteAccess", $"{Router} site-to-site", "this host nat ", "this host address 192.168.100.1/24",
        $"{Router} route 0.0.0.0/0 through 192.168.100.1",
    ];

    private static async Task AssertIsAsBeforeAsync(TunnelWorld world, IReadOnlyList<string> before)
    {
        var after = await world.ReadTracesAsync();
        var (more, less) = (after.Except(before).ToList(), before.Except(after).ToList());
        foreach (var line in more) world.Log($"  New: {line}");
        foreach (var line in less) world.Log($"  Gone: {line}");
        Assert.DoesNotContain(more.Concat(less), l => !Stays.Any(l.StartsWith));
    }
}
