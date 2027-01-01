using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using Xunit.Abstractions;
using static LabManager.Hybrid.Tests.TunnelWorld;

namespace LabManager.Hybrid.Tests;

/// <summary>A link between real machines. .github/scripts/tunnel.ps1 makes them, and starts one of these.</summary>
public class TunnelLiveTests(ITestOutputHelper output)
{
    [TunnelFact("Basic")]
    public async Task ALink_WithAGatewayOfTheSizeBasic_CarriesTrafficAndLeavesNothingBehind()
    {
        var world = new TunnelWorld(output);
        var before = await world.ReadTracesAsync();

        await LinkAsync(world, "A new link with a gateway of the size Basic, in a lab without a way out", GatewaySizes.Basic, hostUsesLink: true, withNames: true);
        await world.TryAsync("A file gets to the other side, both ways", () => AssertFilesAsync(world));
        await world.TryAsync("This host reaches the machine in Azure", async () =>
            Assert.Equal(4, (await AskHostAsync($"ping.exe -n 4 -w 3000 {AzureMachineAddress}; exit 0")).Count(l => l.Contains("TTL="))));
        await world.TryAsync("Both sides and this host find the names of the other side", () => AssertNamesAsync(world));
        await world.TryAsync("Both ends say that all is well", () => AssertIsHealthyAsync(world));
        await world.TryAsync("How large a packet can be", () => MeasurePacketsAsync(world));

        await world.TryAsync("Found and repaired: the DNS server of the lab does not ask Azure any more", async () =>
        {
            await world.DoAsync(Machine, $"Remove-DnsServerZone -Name {AzureZone} -Force; Clear-DnsServerCache -Force");
            Assert.Equal("names", (await world.DiagnoseAsync()).Diagnosis.Cause?.Id);

            await world.ApplyAsync(await world.Service.PlanRepairAsync(await world.FindLinkAsync(), null, KeySource.Generated, null, default));
            await AssertNamesAsync(world);
        });

        await world.TryAsync("Removing the link takes away what it has made", async () =>
        {
            var plan = await world.Service.PlanRemovalAsync(await world.FindLinkAsync(), null, default);
            Assert.Contains($"'{Router}' still reaches the internet through this host, because this link has set that up. If nothing else needs that, delete the address 192.168.100.1/24 of this " +
                            $"host and the NAT network 'LabManager-NAT' on the Networks page, and the default gateway in '{Router}'.", plan.Warnings);
            await world.ApplyAsync(plan);
            Assert.Empty((await world.Service.ListAsync(default)).Links);
            await AssertIsAsBeforeAsync(world, before, [.. Stays, "this host nat ", "this host address 192.168.100.1/24", $"{Router} route 0.0.0.0/0 through 192.168.100.1"]);
        });

        await world.TryAsync("The lab is on its own again without what the review names", async () =>
        {
            await AskHostAsync("Get-NetNat -Name LabManager-NAT | Remove-NetNat -Confirm:$false; Remove-NetIPAddress -InterfaceAlias 'vEthernet (lab1)' -IPAddress 192.168.100.1 -Confirm:$false");
            await world.DoAsync(Router, "Remove-NetRoute -DestinationPrefix 0.0.0.0/0 -Confirm:$false");
            await AssertIsAsBeforeAsync(world, before, Stays);
        });

        await world.TryAsync("No log has a secret", world.AssertNoSecretInLogsAsync);
        world.AssertAllWorked();
    }

    [TunnelFact("Lasting")]
    public async Task ALink_StaysUp_AndComesBackByItself()
    {
        var world = new TunnelWorld(output);
        await DescribeRouterAsync(world);
        await world.TryAsync("A new link", async () =>
        {
            await world.ApplyAsync(await world.PlanNewAsync(GatewaySizes.Basic, hostUsesLink: false, withNames: false));
            await world.WaitForTunnelAsync(isUp: true);
        }, isNeeded: true);
        if (await world.PingAsync(Machine, AzureMachineAddress) == 0) await world.TryAsync("Where the packets get lost", () => ExploreLossAsync(world));
        await world.TryAsync("Machines on both sides reach each other", () => world.AssertTrafficAsync(), isNeeded: true);

        // Azure cannot open the tunnel, so it has to stay usable without traffic.
        await world.TryAsync("Azure reaches the lab after 12 minutes without traffic", async () =>
        {
            var closed = await world.IdleAsync(minutes: 12);
            Assert.Equal(4, await world.PingAsync(AzureMachine, MachineAddress));
            Assert.True(closed < TimeSpan.FromSeconds(30), $"The tunnel had no channel for {closed.TotalSeconds:0} s.");
        });

        await world.TryAsync("The tunnel comes back after a restart of the gateway machine", async () =>
        {
            await world.RestartAsync(Router);
            await world.WaitForTunnelAsync(isUp: true, minutes: 10);
            await world.AssertTrafficAsync();
            Assert.True(await world.IdleAsync(minutes: 7) < TimeSpan.FromSeconds(30), "The tunnel does not stay open after the restart.");
        });

        await world.TryAsync("The tunnel comes back after some minutes without a connection", async () =>
        {
            await AskHostAsync("Get-VMNetworkAdapter -VMName azgw | Where-Object { $_.SwitchName -eq 'wan' } | Disconnect-VMNetworkAdapter");
            await world.WatchTunnelAsync(minutes: 12);
            await AskHostAsync("Get-VMNetworkAdapter -VMName azgw | Where-Object { -not $_.SwitchName } | Connect-VMNetworkAdapter -SwitchName wan");
            await world.WaitForTrafficAsync(minutes: 10);
            await world.AssertTrafficAsync();
        });

        world.AssertAllWorked();
    }

    /// <summary>Temporary, for whoever looks for the cause: on a router of AutomatedLab without a desktop, small packets from the tunnel vanish in it.</summary>
    private static async Task ExploreLossAsync(TunnelWorld world)
    {
        // What is the same in two machines drops out of the comparison, so ids and addresses are left out.
        const string list = """
            Get-NetNat -ErrorAction SilentlyContinue | ForEach-Object { "nat $($_.Name) $($_.InternalIPInterfaceAddressPrefix) $($_.ExternalIPInterfaceAddressPrefix)" }
            Get-CimInstance Win32_SystemDriver | Where-Object { $_.Name -match 'nat|filt|fw|ipsec|agile|rras|ndiswan' } | ForEach-Object { "driver $($_.Name) $($_.State) $($_.StartMode)" }
            Get-Service | Where-Object { $_.Name -match 'RemoteAccess|RasMan|SharedAccess|WinNat|IKEEXT|RaMgmt|GatewayService|hns|SstpSvc|iphlpsvc|W3SVC|MSSQL' } | ForEach-Object { "service $($_.Name) $($_.Status) $($_.StartType)" }
            Get-NetIPsecRule -PolicyStore ActiveStore -ErrorAction SilentlyContinue | ForEach-Object { "security rule $($_.DisplayName) $($_.Enabled)" }
            Get-NetFirewallRule -Enabled True -ErrorAction SilentlyContinue | ForEach-Object { "firewall rule $($_.DisplayName) $($_.Direction) $($_.Action)" }
            netsh.exe wfp show filters file=C:\filters.xml | Out-Null
            $filters = New-Object Xml.XmlDocument; $filters.Load('C:\filters.xml')
            $filters.SelectNodes('//item[filterKey]') | ForEach-Object { "filter $($_.displayData.name) | $($_.layerKey) | $($_.SelectSingleNode('action/type').InnerText)" } | Group-Object | ForEach-Object { "$($_.Name) x$($_.Count)" }
            reg.exe query HKLM\SYSTEM\CurrentControlSet\Services\RemoteAccess /s | ForEach-Object { if ($_ -match '^HKEY') { $key = $_ -replace '.*RemoteAccess' } elseif ($_.Trim()) { "registry $key $($_.Trim() -replace '\s+', ' ')" } } | ForEach-Object { $_.Substring(0, [Math]::Min(230, $_.Length)) }
            """;
        const string drops = """
            pktmon.exe stop | Out-Null; pktmon.exe filter remove | Out-Null
            pktmon.exe start --capture --type drop --file-name C:\loss.etl
            "own ping: $(@(ping.exe -n 6 -w 1500 10.0.1.4 | Where-Object { $_ -match 'TTL=' }).Count) of 6, large: $(@(ping.exe -n 2 -l 6000 -w 1500 10.0.1.4 | Where-Object { $_ -match 'TTL=' }).Count) of 2"
            pktmon.exe counters --type drop --drop-reason --include-hidden
            pktmon.exe stop | Out-Null
            pktmon.exe etl2txt C:\loss.etl --out C:\loss.txt | Out-Null
            Get-Content C:\loss.txt | Where-Object { $_ -match 'DropReason|ICMP|10\.0\.1\.4' } | Select-Object -Last 30 | ForEach-Object { "pkt $($_.Substring(0, [Math]::Min(330, $_.Length)))" }
            """;

        async Task CompareAsync(string when)
        {
            var (bad, good) = (await world.LinesAsync(Router, list), await world.LinesAsync(AzureGateway, list));
            world.Log($"---- {when}: only in {Router}\n{string.Join('\n', bad.Except(good).Take(120))}\n---- {when}: only in {AzureGateway}\n{string.Join('\n', good.Except(bad).Take(120))}");
        }

        async Task<bool> IsLostAsync(string when)
        {
            var (small, large) = (await world.PingAsync(Machine, AzureMachineAddress), await world.PingAsync(Machine, AzureMachineAddress, size: 6000));
            world.Log($"---- {when}: {small} of 4 small packets, {large} of 4 large ones");
            return small == 0;
        }

        if (!await IsLostAsync("Before anything is tried")) return;
        world.Log($"---- What gets dropped\n{string.Join('\n', await world.LinesAsync(Router, drops))}");
        await CompareAsync("As it is");

        // The same again, now that nothing of AutomatedLab is left.
        await world.DoAsync(Router, "try { Uninstall-RemoteAccess -Force } catch { }; for ($i = 0; $i -lt 150 -and (Get-Service RemoteAccess).Status -ne 'Stopped'; $i++) { Start-Sleep -Seconds 2 }");
        await world.ApplyAsync(await world.Service.PlanRepairAsync(await world.FindLinkAsync(), LinkAspects.Link | LinkAspects.Key, KeySource.Generated, null, default));
        await world.WaitForTunnelAsync(isUp: true, minutes: 10);
        if (await IsLostAsync("After a second setup")) await CompareAsync("After a second setup");
    }

    // ---- repairs ----

    /// <param name="Cause">The check that has to name it.</param>
    /// <param name="Break">What somebody does to the link. The app knows nothing about it.</param>
    /// <param name="ByHand">What the user does, where the app can only say what is wrong. Null: the plan for the repair does it.</param>
    /// <param name="Says">A part of what the check says about it, or of its advice.</param>
    private sealed record Breakage(string What, string Cause, Func<TunnelWorld, Task> Break, Func<TunnelWorld, Task>? ByHand = null, string Says = "");

    /// <summary>Ends the tunnel from Azure's side. The gateway machine then has to dial again, with what it has by now.</summary>
    private const string HangUp = "Disconnect-VpnS2SInterface -Name lab -Force -ErrorAction SilentlyContinue";

    /// <summary>
    /// The packets do not get from the gateway machine into the switch, so the NAT of this host does not see them. A rule of
    /// Windows' firewall in the machine cannot do that: its own key exchange gets through.
    /// </summary>
    private static Breakage BlockedOnThisHost(int port) => new($"something on this host drops UDP {port}", "ports", async world =>
    {
        await AskHostAsync($"Get-VMNetworkAdapter -VMName {Router} | Add-VMNetworkAdapterExtendedAcl -Action Deny -Direction Outbound -RemotePort {port} -Protocol UDP -Weight 10");
        await world.DoAsync(AzureGateway, HangUp);
        await Task.Delay(ForgottenByNat);
    }, UnblockAsync, port == 500 ? "the packets do not even leave this host" : $"something in '{Router}' or on this host drops UDP 4500");

    /// <summary>The NAT then no longer lists the packets from before.</summary>
    private static readonly TimeSpan ForgottenByNat = TimeSpan.FromMinutes(2.5);

    /// <summary>The switch in front of azgw drops the packets, so this host has sent them.</summary>
    private static Breakage BlockedOnTheWay(int port) => new($"something in front of Azure drops UDP {port}", "ports", async world =>
    {
        await AskHostAsync($"Get-VMNetworkAdapter -VMName azgw | Where-Object {{ $_.SwitchName -eq 'wan' }} | Add-VMNetworkAdapterExtendedAcl -Action Deny -Direction Inbound -LocalPort {port} -Protocol UDP -Weight 10");
        await world.DoAsync(AzureGateway, HangUp);
        await Task.Delay(ForgottenByNat);
    }, UnblockAsync, "Something between this host and Azure drops the packets.");

    private static Task UnblockAsync(TunnelWorld world) =>
        AskHostAsync($"Get-VMNetworkAdapter -VMName azgw, {Router} | Get-VMNetworkAdapterExtendedAcl | Remove-VMNetworkAdapterExtendedAcl");

    private static Func<TunnelWorld, Task> OnRouter(string script, bool hangUp = false) => async world =>
    {
        await world.DoAsync(Router, $"$i = @(Get-VpnS2SInterface -ErrorAction SilentlyContinue)[0]\n{script}");
        if (hangUp) await world.DoAsync(AzureGateway, HangUp);
    };

    private static readonly Breakage[] Breakages =
    [
        new("somebody changed the shared key in Azure", "shared-key", world => { world.Arm.Keys[world.ConnectionId] = SharedKeys.Generate(); return Task.CompletedTask; }),
        new("somebody changed the encryption of the VPN interface", "encryption", OnRouter(
            "Set-VpnS2SInterface -Name $i.Name -CustomPolicy -EncryptionMethod AES128 -IntegrityCheckMethod SHA1 -DHGroup Group14 -CipherTransformConstants AES128 -AuthenticationTransformConstants SHA196 -PfsGroup PFS2048 -Force", hangUp: true)),
        BlockedOnThisHost(500), BlockedOnThisHost(4500), BlockedOnTheWay(500), BlockedOnTheWay(4500),
        new("the VPN service is stopped and turned off", "vpn-service", OnRouter("Stop-Service RemoteAccess -Force; Set-Service RemoteAccess -StartupType Disabled")),
        new("the VPN interface is gone", "interface", OnRouter("Disconnect-VpnS2SInterface -Name $i.Name -Force; Remove-VpnS2SInterface -Name $i.Name -Force")),
        new("the VPN interface leads to another address", "interface", OnRouter("Set-VpnS2SInterface -Name $i.Name -Destination 203.0.113.99 -Force", hangUp: true)),
        new("the NAT of this host is gone", "way-out", _ => AskHostAsync("Get-NetNat | Remove-NetNat -Confirm:$false")),
        new("this host has another public address", "public-address", _ => AskHostAsync("""
            New-NetIPAddress -InterfaceAlias 'vEthernet (wan)' -IPAddress 203.0.113.7 -PrefixLength 24 | Out-Null
            Remove-NetIPAddress -InterfaceAlias 'vEthernet (wan)' -IPAddress 203.0.113.1 -Confirm:$false
            """)),
        new("a machine of the lab has lost its route", "lab-routes", world => world.DoAsync(Machine, $"Remove-NetRoute -DestinationPrefix {AzureRange} -Confirm:$false")),
        new("the VPN interface has no route to Azure", "ranges", OnRouter("Set-VpnS2SInterface -Name $i.Name -IPv4Subnet '10.99.0.0/16:100' -Force")),
        new("Azure does not know the range of the lab", "ranges", world =>
        {
            world.LocalGateway["localNetworkAddressSpace"]!["addressPrefixes"] = new System.Text.Json.Nodes.JsonArray("192.168.99.0/24");
            return Task.CompletedTask;
        }),
        new("the gateway machine is turned off", "machine", _ => AskHostAsync($"Stop-VM -Name {Router} -TurnOff"), _ => AskHostAsync($"Start-VM -Name {Router}")),
    ];

    [TunnelFact("Repairs")]
    public async Task ABrokenLink_IsDiagnosedAndRepaired_WhateverBrokeIt()
    {
        var world = new TunnelWorld(output);
        await LinkAsync(world, "A new link", GatewaySizes.Basic);

        foreach (var broken in Breakages)
        {
            var failures = world.Failures;
            await world.TryAsync($"Found and repaired: {broken.What}", () => BreakAndRepairAsync(world, broken));
            if (world.Failures > failures) await world.TryAsync("The link works again for what comes next", () => HealAsync(world), isNeeded: true);
        }

        world.AssertAllWorked();
    }

    private static async Task BreakAndRepairAsync(TunnelWorld world, Breakage broken)
    {
        await broken.Break(world);
        await world.TellGatewayAsync();
        await world.WaitForSilenceAsync();

        var report = await world.DiagnoseAsync();
        Assert.Equal([broken.Cause], report.Diagnosis.Problems.Select(p => p.Id).Where(id => id != LinkDiagnosis.TunnelId));
        Assert.Contains(broken.Says, $"{report.Diagnosis.Cause!.Text} {report.Diagnosis.Cause.Advice}");

        if (broken.ByHand is { } solve) await solve(world);
        else await world.ApplyAsync(await world.Service.PlanRepairAsync(await world.FindLinkAsync(), null, KeySource.Generated, null, default));

        await world.WaitForTunnelAsync(isUp: true, minutes: 10);
        await world.AssertTrafficAsync();
        Assert.Empty((await world.DiagnoseAsync()).Diagnosis.Problems.Select(p => p.Text));
    }

    /// <summary>Undoes by hand what a repair may have left, and sets up the rest again.</summary>
    private static async Task HealAsync(TunnelWorld world)
    {
        await AskHostAsync($"if ((Get-VM -Name {Router}).State -ne 'Running') {{ Start-VM -Name {Router}; Start-Sleep -Seconds 60 }}");
        await AskHostAsync("if (-not (Get-NetNat)) { New-NetNat -Name again -InternalIPInterfaceAddressPrefix 192.168.100.0/24 | Out-Null }");
        await UnblockAsync(world);
        await world.DoAsync(Router, "Set-Service RemoteAccess -StartupType Automatic; Start-Service RemoteAccess");
        await world.ApplyAsync(await world.Service.PlanRepairAsync(await world.FindLinkAsync(), LinkAspects.Link | LinkAspects.Key, KeySource.Generated, null, default));
        await world.WaitForTunnelAsync(isUp: true);
    }

    // ---- the router of the lab ----

    [TunnelFact("Router")]
    public async Task ALink_WithTheRouterOfTheLab_LeavesTheLabItsInternetAndTakesAnotherLab()
    {
        var world = new TunnelWorld(output);
        await world.TryAsync("The lab reaches the internet through its router", () => AssertInternetAsync(world), isNeeded: true);
        await DescribeRouterAsync(world);
        var before = await world.ReadTracesAsync();

        await LinkAsync(world, "A new link with a gateway of the size VpnGw1AZ, on the router of the lab", GatewaySizes.VpnGw1AZ);
        await world.TryAsync("The lab still reaches the internet", () => AssertInternetAsync(world));
        await world.TryAsync("A file gets to the other side, both ways", () => AssertFilesAsync(world));
        await world.TryAsync("Both ends say that all is well", () => AssertIsHealthyAsync(world));

        await world.TryAsync("The internet and the tunnel come back after a restart of the router", async () =>
        {
            await world.RestartAsync(Router);
            await world.WaitForTunnelAsync(isUp: true, minutes: 10);
            await world.AssertTrafficAsync();
            await AssertInternetAsync(world);
        });

        await world.TryAsync("Found and repaired: somebody changed the encryption in Azure", () => BreakAndRepairAsync(world, new("", "encryption", _ =>
        {
            var policy = world.Arm[world.ConnectionId]!["properties"]!["ipsecPolicies"]![0]!;
            (policy["ikeEncryption"], policy["ikeIntegrity"], policy["dhGroup"], policy["pfsGroup"]) = ("AES256", "SHA384", "ECP384", "ECP384");
            return Task.CompletedTask;
        })));

        await world.TryAsync("A new shared key that the user has entered", async () =>
        {
            var key = SharedKeys.Generate();
            await world.ApplyAsync(await world.Service.PlanRepairAsync(await world.FindLinkAsync(), LinkAspects.Key, KeySource.Entered, null, default), key);
            Assert.Equal(key, world.Arm.Keys[world.ConnectionId]);
            await world.WaitForTunnelAsync(isUp: true);
            await world.AssertTrafficAsync();
        });

        await world.TryAsync("A second lab joins the link", async () =>
        {
            await world.ApplyAsync(await world.PlanLabsAsync("lab1", "lab2"));
            await world.WaitForTunnelAsync(isUp: true);
            await world.AssertTrafficAsync();
            await world.AssertTrafficAsync(SecondMachine, SecondMachineAddress);
            await AssertInternetAsync(world);
        });

        await world.TryAsync("The first lab goes on when the second one leaves", async () =>
        {
            await world.ApplyAsync(await world.PlanLabsAsync("lab1"));
            await world.WaitForTunnelAsync(isUp: true);
            await world.AssertTrafficAsync();
            Assert.Equal(0, await world.PingAsync(AzureMachine, SecondMachineAddress));
        });

        await world.TryAsync("Removing the link takes away what it has made", async () =>
        {
            var plan = await world.Service.PlanRemovalAsync(await world.FindLinkAsync(), null, default);
            Assert.DoesNotContain(plan.Warnings, w => w.Contains("the internet"));
            await world.ApplyAsync(plan);
            await AssertIsAsBeforeAsync(world, before, Stays);
            await AssertInternetAsync(world);
        });

        await world.TryAsync("No log has a secret", world.AssertNoSecretInLogsAsync);
        world.AssertAllWorked();
    }

    /// <summary>The names of the internet are not set up in this lab, so it takes an address that has answered for years.</summary>
    private static async Task AssertInternetAsync(TunnelWorld world)
    {
        foreach (var address in (string[])["1.1.1.1", AzureAddress])
            Assert.True((await world.AskAsync(Machine, "Write-Result @{ open = (New-Object Net.Sockets.TcpClient).ConnectAsync($Params.to, 443).Wait(10000) }", ("to", address))).GetProperty("open").GetBoolean(), $"{Machine} does not reach {address}.");
    }

    // ---- what more than one of them needs ----

    /// <summary>For the log: what AutomatedLab's role Routing has made of the machine.</summary>
    private static async Task DescribeRouterAsync(TunnelWorld world) =>
        world.Log($"---- {Router}, as AutomatedLab leaves it\n{string.Join('\n', await world.LinesAsync(Router, DescribeService))}");

    private static async Task LinkAsync(TunnelWorld world, string what, string gatewaySize, bool hostUsesLink = false, bool withNames = false)
    {
        await world.TryAsync(what, async () =>
        {
            await world.ApplyAsync(await world.PlanNewAsync(gatewaySize, hostUsesLink, withNames));
            await world.WaitForTunnelAsync(isUp: true);
        }, isNeeded: true);
        await world.TryAsync("Machines on both sides reach each other", () => world.AssertTrafficAsync(), isNeeded: true);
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

    private static async Task AssertNamesAsync(TunnelWorld world)
    {
        Assert.Equal(AzureMachineAddress, await world.ResolveAsync(Machine, $"server.{AzureZone}", MachineAddress));
        Assert.Equal(MachineAddress, await world.ResolveAsync(AzureMachine, $"server.{LabZone}", AzureMachineAddress));
        Assert.Contains(AzureMachineAddress, await AskHostAsync($"Clear-DnsClientCache; (Resolve-DnsName server.{AzureZone} -Type A -DnsOnly).IPAddress"));
    }

    /// <summary>For the documentation: Azure drops packets in pieces, and this tells which ones fit.</summary>
    private static async Task MeasurePacketsAsync(TunnelWorld world)
    {
        foreach (var size in (int[])[1300, 1332, 1360, 1372, 1400, 1472])
            world.Log($"  {size} bytes in one piece: {await world.PingAsync(Machine, AzureMachineAddress, size, inOnePiece: true)} of 4 from the lab, {await world.PingAsync(AzureMachine, MachineAddress, size, inOnePiece: true)} of 4 from Azure");
    }

    /// <summary>Routing and Remote Access, which stays in the machine.</summary>
    private static readonly string[] Stays = [$"{Router} feature ", $"{Router} service RemoteAccess", $"{Router} site-to-site"];

    /// <param name="stays">How the lines begin that may have changed.</param>
    private static async Task AssertIsAsBeforeAsync(TunnelWorld world, IReadOnlyList<string> before, IReadOnlyList<string> stays)
    {
        var after = await world.ReadTracesAsync();
        var (more, less) = (after.Except(before).ToList(), before.Except(after).ToList());
        foreach (var line in more) world.Log($"  New: {line}");
        foreach (var line in less) world.Log($"  Gone: {line}");
        Assert.DoesNotContain(more.Concat(less), l => !stays.Any(l.StartsWith));
    }
}
