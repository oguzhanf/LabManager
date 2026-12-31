using System.Diagnostics;
using System.Text;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.HyperV.Networking;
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
        Get-NetNatStaticMapping | Sort-Object ExternalPort | ForEach-Object { "port $($_.Protocol) $($_.ExternalIPAddress):$($_.ExternalPort) to $($_.InternalIPAddress):$($_.InternalPort)" }
        """;

    private const string Clean = """
        $ErrorActionPreference = 'Continue'
        Get-DnsClientNrptRule | Where-Object { $_.Comment -like 'Created by Lab Manager*' } | ForEach-Object { Remove-DnsClientNrptRule -Name $_.Name -Force }
        foreach ($store in 'ActiveStore', 'PersistentStore') {
            foreach ($route in @(Get-NetRoute -AddressFamily IPv4 -PolicyStore $store -ErrorAction SilentlyContinue | Where-Object { $_.NextHop -like '192.168.15*' })) { Remove-NetRoute -InputObject $route -Confirm:$false }
        }
        foreach ($nat in @(Get-NetNat)) { Remove-NetNat -InputObject $nat -Confirm:$false }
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
            var result = await RunAsync(Plan(NetworkPlanPart.For(undo)));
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
