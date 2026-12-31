using System.Diagnostics;
using System.Text;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.HyperV.Networking;
using Microsoft.Win32;
using Xunit.Abstractions;

namespace LabManager.HyperV.Tests;

/// <summary>
/// Marks a test that changes the networks of the computer it runs on. It needs a machine of GitHub, which is thrown away
/// afterwards. LABMANAGER_LIVE_TESTS does not turn it on, because those tests also run on a host that someone uses.
/// </summary>
public sealed class ThrowawayHostFactAttribute : FactAttribute
{
    public ThrowawayHostFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("LABMANAGER_LIVE_CHANGES") != "1" || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            Skip = "Changes the networks of this computer, so it only runs on a machine of GitHub.";
    }
}

/// <summary>There is only one host, so these tests run one after the other.</summary>
[CollectionDefinition("Real host", DisableParallelization = true)]
public class RealHostCollection;

/// <summary>The network of this computer: changed the way the app does it, and checked with what Windows PowerShell says.</summary>
internal sealed class RealHost(ITestOutputHelper output)
{
    private static readonly HyperVInventory Inventory = new();
    private static readonly PowerShellProcessRunner Runner = new();

    /// <summary>
    /// What Windows has of everything these tests make. They only use names that start with "net" and addresses that start
    /// with 192.168.15, so something that stays behind shows in the next comparison. Windows keeps addresses and routes
    /// twice: active and saved.
    /// </summary>
    private const string State = """
        function Show-Both($what, $read) {
            $found = foreach ($store in 'Active', 'Persistent') { & $read "$($store)Store" | ForEach-Object { New-Object psobject -Property @{ Text = $_; Store = $store } } }
            $found | Group-Object Text | Sort-Object Name | ForEach-Object { "$what $($_.Name): $(@($_.Group | ForEach-Object { $_.Store }) -join ' and ')" }
        }
        Get-VMSwitch | Where-Object { $_.Name -like 'net*' } | Sort-Object Name | ForEach-Object { "switch $($_.Name): $($_.SwitchType)" }
        Get-VMNetworkAdapter -ManagementOS | Where-Object { $_.SwitchName -like 'net*' -and $_.Name -ne $_.SwitchName } | Sort-Object Name | ForEach-Object {
            $vlan = Get-VMNetworkAdapterVlan -VMNetworkAdapter $_
            "adapter $($_.Name) on $($_.SwitchName): $($vlan.OperationMode) $($vlan.AccessVlanId)"
        }
        Show-Both address { param($store) Get-NetIPAddress -AddressFamily IPv4 -PolicyStore $store -ErrorAction SilentlyContinue |
            Where-Object { $_.IPAddress -like '192.168.15*' } | ForEach-Object { "$($_.IPAddress)/$($_.PrefixLength) on $($_.InterfaceAlias)" } }
        Show-Both route { param($store) Get-NetRoute -AddressFamily IPv4 -PolicyStore $store -ErrorAction SilentlyContinue |
            Where-Object { $_.NextHop -like '192.168.15*' } | ForEach-Object { "$($_.DestinationPrefix) through $($_.NextHop), metric $($_.RouteMetric)" } }
        Get-NetNat | ForEach-Object { "nat $($_.Name): $($_.InternalIPInterfaceAddressPrefix)" }
        Get-NetNatStaticMapping | Sort-Object ExternalPort | ForEach-Object { "port $($_.Protocol) $($_.ExternalIPAddress):$($_.ExternalPort) to $($_.InternalIPAddress):$($_.InternalPort)$(if (-not $_.Active) { ", left behind by $($_.NatName)" })" }
        """;

    private const string Clean = """
        $ErrorActionPreference = 'Continue'
        Get-DnsClientNrptRule | Where-Object { $_.Comment -like 'Created by Lab Manager*' } | ForEach-Object { Remove-DnsClientNrptRule -Name $_.Name -Force }
        foreach ($store in 'ActiveStore', 'PersistentStore') {
            foreach ($route in @(Get-NetRoute -AddressFamily IPv4 -PolicyStore $store -ErrorAction SilentlyContinue | Where-Object { $_.NextHop -like '192.168.15*' })) { Remove-NetRoute -InputObject $route -Confirm:$false }
        }
        foreach ($nat in @(Get-NetNat)) { Remove-NetNat -InputObject $nat -Confirm:$false }
        foreach ($mapping in @(Get-NetNatStaticMapping)) { Remove-NetNatStaticMapping -InputObject $mapping -Confirm:$false }
        if (Test-Path "$env:USERPROFILE\.wslconfig") { wsl.exe --shutdown; Remove-Item "$env:USERPROFILE\.wslconfig" }
        foreach ($line in @(query.exe session)) { if ($line -match '\blab\s+(\d+)\s') { logoff.exe $Matches[1] } }
        Get-VM | Where-Object { $_.Name -like 'net*' } | Remove-VM -Force
        Get-VMSwitch | Where-Object { $_.Name -like 'net*' } | Remove-VMSwitch -Force
        exit 0
        """;

    public HostNetworkReader Reader { get; } = new(Inventory, runner: Runner);

    public async Task<NetworkOverview> ReadAsync(params Lab[] labs) =>
        new(await Reader.ReadAsync(HostNetworkParts.Picture), LabInventoryBuilder.Build(labs, Inventory.GetVirtualMachines()));

    // ---- changes, like the app makes them ----

    /// <summary>The plan as a job gets it: it has been through JSON.</summary>
    public static ChangePlan Plan(NetworkPlanPart part) =>
        PlanJson.FromElement<ChangePlan>(PlanJson.ToElement(HostNetworkPlan.Create("Live check", part)));

    /// <summary>Plans a change for the host as it is now, and applies it.</summary>
    public async Task<ChangePlan> ApplyAsync(Func<NetworkOverview, NetworkPlanPart> request, params Lab[] labs)
    {
        var plan = Plan(request(await ReadAsync(labs)));
        var result = await RunAsync(plan);
        Assert.True(result.Succeeded, result.Error);
        return plan;
    }

    public async Task<PlanResult> RunAsync(ChangePlan plan)
    {
        foreach (var warning in plan.Warnings) output.WriteLine($"  Warning in the review: {warning}");

        var access = new FixedAccess(AccessLevel.Manage);
        var services = new NetworkStepServices { Reader = Reader, Runner = Runner, HyperV = new HyperVOperations(access, Runner) };
        return await new PlanRunner(access).RunAsync(plan, new PlanApproval(plan.Id, plan.ConfirmationName), new HostNetworkPlanExecutor(services), onEvent: Write);
    }

    /// <summary>Takes the changes of a plan back, the last one first, the way the executor does it when a connection is lost.</summary>
    public async Task UndoAsync(ChangePlan plan)
    {
        var changes = PlanJson.FromElement<HostNetworkPayload>(plan.Payload!.Value).Changes;

        foreach (var step in plan.Steps.Reverse().Where(s => changes.ContainsKey(s.Id)))
        {
            var undo = changes[step.Id].Reverse() ?? throw new InvalidOperationException($"Nothing takes this back: {step.Title}");
            var result = await RunAsync(Plan(NetworkPlanPart.For(undo with { Notice = CutOffNotice.WillNotBeUndone })));
            Assert.True(result.Succeeded, result.Error);
        }
    }

    private void Write(PlanEvent e)
    {
        if (e is PlanEvent.StepFinished done) output.WriteLine($"{done.Result.Status} after {done.Result.Duration.TotalSeconds:0.0} s: {done.Step.Title}. {done.Result.Message}");
        if (e is PlanEvent.StepProgress progress) output.WriteLine($"  {progress.Message}");
    }

    // ---- what Windows says ----

    public async Task AssertHasAsync(params string[] lines)
    {
        var found = await AskAsync(State);
        output.WriteLine($"Windows has: {(found.Count == 0 ? "nothing" : string.Join("; ", found))}");
        Assert.Equal(lines, found);
    }

    public Task CleanAsync() => AskAsync(Clean);

    // ---- another computer ----

    /// <summary>Where live.ps1 puts what the other computer needs.</summary>
    private const string OtherFiles = @"D:\OtherComputer";

    /// <summary>
    /// Puts the Linux system that live.ps1 adds on the switch net1 as 192.168.150.4. It answers there and passes nothing
    /// on, like a lab machine that is no router. Its own way out is this host.
    /// </summary>
    public static async Task StartOtherComputerAsync(Ipv4Address dnsServer)
    {
        var settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wslconfig");
        await File.WriteAllTextAsync(settings, "[wsl2]\nnetworkingMode=bridged\nvmSwitch=net1\ndhcp=false\nvmIdleTimeout=-1\n");
        await AskAsync("wsl.exe --shutdown");

        // It would stop again as soon as nothing runs in it.
        StartInOther("sleep", "3600");
        await OnOtherComputerAsync($"""
            ip addr add 192.168.150.4/24 dev eth0
            ip link set eth0 up
            ip route add default via 192.168.150.1
            rm -f /etc/resolv.conf
            echo 'nameserver {dnsServer}' > /etc/resolv.conf
            """);
        await AskAsync("foreach ($i in 1..20) { if (Test-Connection 192.168.150.4 -Count 1 -Quiet) { exit 0 } }; throw 'The other computer does not answer.'");
    }

    private static void StartInOther(params string[] command) =>
        Process.Start(new ProcessStartInfo("wsl.exe", (string[])["-d", "linux", "-u", "root", .. command]) { UseShellExecute = false, CreateNoWindow = true })!.Dispose();

    /// <summary>The lines that a shell script writes on the other computer.</summary>
    public static async Task<IReadOnlyList<string>> OnOtherComputerAsync(string script)
    {
        await File.WriteAllTextAsync(Path.Combine(OtherFiles, "script.sh"), script.Replace("\r\n", "\n") + "\n");
        return await AskAsync("wsl.exe -d linux -u root sh /mnt/d/OtherComputer/script.sh; if ($LASTEXITCODE -ne 0) { throw \"The script ended with code $LASTEXITCODE.\" }");
    }

    /// <summary>"yes" when it gets a page from a web server on the internet. Otherwise the output says what is in the way.</summary>
    public async Task<string> OtherReachesInternetAsync()
    {
        var answer = (await OnOtherComputerAsync("wget -T 5 -q -O /dev/null http://example.com 2>/dev/null && echo yes || echo no")).Single();
        output.WriteLine($"The other computer reaches the internet: {answer}");
        if (answer == "yes") return answer;

        foreach (var line in await OnOtherComputerAsync("""
            ip -4 addr show eth0 | grep inet
            ip route
            grep nameserver /etc/resolv.conf
            nslookup example.com 2>&1 | tail -n 3
            wget -T 5 -O /dev/null http://1.1.1.1 2>&1 | head -n 2
            ip neigh
            """)) output.WriteLine($"  there: {line}");
        foreach (var line in await AskAsync("""
            Get-NetNat | ForEach-Object { "NAT $($_.Name) $($_.InternalIPInterfaceAddressPrefix), active $($_.Active)" }
            Get-NetIPInterface -AddressFamily IPv4 | ForEach-Object { "$($_.InterfaceAlias): forwarding $($_.Forwarding), metric $($_.InterfaceMetric), $($_.ConnectionState)" }
            Get-NetRoute -AddressFamily IPv4 -DestinationPrefix 0.0.0.0/0 | ForEach-Object { "default route through $($_.NextHop) on $($_.InterfaceAlias), metric $($_.RouteMetric)" }
            Get-NetUDPEndpoint -LocalPort 53, 67 -ErrorAction SilentlyContinue | ForEach-Object { "UDP $($_.LocalAddress):$($_.LocalPort) $((Get-Process -Id $_.OwningProcess).ProcessName)" }
            Get-Service WinNat, SharedAccess, hns, DHCPServer, RemoteAccess -ErrorAction SilentlyContinue | ForEach-Object { "$($_.Name) $($_.Status)" }
            Get-NetFirewallProfile | ForEach-Object { "firewall $($_.Name): $($_.Enabled), in $($_.DefaultInboundAction), out $($_.DefaultOutboundAction)" }
            Get-HnsNetwork | ForEach-Object { "network $($_.Name) $($_.Type) $($_.Subnets.AddressPrefix)" }
            """)) output.WriteLine($"  here: {line}");
        return answer;
    }

    /// <summary>
    /// Someone at the other computer signs in to this host. The client runs in a process of its own, because what a
    /// command starts in WSL ends together with it. Returns when the desktop is there.
    /// </summary>
    public static async Task SignInFromOtherComputerAsync()
    {
        StartInOther("sh", "/mnt/d/OtherComputer/sign-in.sh");
        await AskAsync("""
            $end = (Get-Date).AddSeconds(120)
            do {
                Start-Sleep -Seconds 1
                $session = query.exe session | Where-Object { $_ -match '\blab\s+(\d+)\s+Active' } | ForEach-Object { [int]$Matches[1] }
            } until (($session -and (Get-Process explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $session })) -or (Get-Date) -gt $end)
            if (-not $session) { throw "Nobody signed in: $(query.exe session | Out-String)" }
            """);
    }

    // ---- Group Policy ----

    /// <summary>
    /// Sets the policies of this computer, and has Windows apply them. This writes the file that the editor of Group
    /// Policy writes, because Windows does not notice values that something else puts in the registry.
    /// </summary>
    /// <param name="version">Has to grow with every call.</param>
    public static async Task SetPoliciesAsync(int version, params (string Key, string Name, RegistryValueKind Kind, object Value)[] values)
    {
        static byte[] Text(string text) => Encoding.Unicode.GetBytes(text);

        // "PReg" and the version of the format. Then [key;name;type;size;data] for each value.
        List<byte> file = [0x50, 0x52, 0x65, 0x67, 1, 0, 0, 0];
        foreach (var (key, name, kind, value) in values)
        {
            var data = value is int number ? BitConverter.GetBytes(number) : Text(value + (kind == RegistryValueKind.MultiString ? "\0\0" : "\0"));
            file.AddRange([.. Text($"[{key}\0;{name}\0;"), .. BitConverter.GetBytes((int)kind), .. Text(";"), .. BitConverter.GetBytes(data.Length), .. Text(";"), .. data, .. Text("]")]);
        }

        var folder = Path.Combine(Environment.SystemDirectory, "GroupPolicy");
        Directory.CreateDirectory(Path.Combine(folder, "Machine"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "Machine", "Registry.pol"), file.ToArray());

        // The ids of the part of Windows that applies values for the registry, and of the editor.
        await File.WriteAllTextAsync(Path.Combine(folder, "gpt.ini"),
            $"[General]\r\ngPCMachineExtensionNames=[{{35378EAC-683F-11D2-A89A-00C04FBBCFA2}}{{D02B1F72-3407-48AE-BA88-E8213C6761F1}}]\r\nVersion={version}\r\n");
        await AskAsync("$null = gpupdate.exe /target:computer /force; if ($LASTEXITCODE -ne 0) { throw \"gpupdate ended with code $LASTEXITCODE.\" }");
    }

    /// <summary>The lines that a script writes in Windows PowerShell. No code of the app takes part.</summary>
    public static async Task<IReadOnlyList<string>> AskAsync(string script)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };

        // Those of PowerShell 7, which started the tests, do not work here.
        start.Environment.Remove("PSModulePath");

        var text = "$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'\n" + script;
        foreach (var argument in (string[])["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(text))])
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var lines = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return process.ExitCode == 0
            ? (await lines).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : throw new InvalidOperationException($"Windows PowerShell ended with code {process.ExitCode} at '{script}'. {await errors}");
    }
}
