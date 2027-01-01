using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using LabManager.Automation;
using LabManager.Core.Capabilities;
using LabManager.Core.Folders;
using LabManager.Core.LabStore;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.HyperV;
using LabManager.HyperV.Folders;
using LabManager.HyperV.Guest;
using LabManager.HyperV.Networking;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;
using Xunit.Abstractions;

namespace LabManager.Hybrid.Tests;

/// <summary>Marks a test that needs the machines which .github/scripts/tunnel.ps1 makes on a machine of GitHub.</summary>
public sealed class TunnelFactAttribute : FactAttribute
{
    /// <param name="scenario">The one that the script was started with.</param>
    public TunnelFactAttribute(string scenario)
    {
        if (Environment.GetEnvironmentVariable("LABMANAGER_TUNNEL") != scenario || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            Skip = "Needs the machines of .github/scripts/tunnel.ps1, which only runs on a machine of GitHub.";
    }
}

/// <summary>
/// A link between real machines. Azure is the simulator of the other tests, and azgw, a Windows Server on the other side of
/// this host's NAT, plays its VPN gateway: what a plan writes into Azure goes to that server, and the state of the tunnel comes
/// back from there. Everything else is what the app uses.
///
/// One thing after the other is tried, and a part that fails does not stop the parts after it: each run takes long.
/// </summary>
internal sealed partial class TunnelWorld : IGuestRunner, IAccessPolicy, IHostProbe, ICredentialVault
{
    public const string Router = "lab1-RT1", Machine = "lab1-M1", SecondMachine = "lab2-M1", AzureGateway = "azgw", AzureMachine = "azm1";

    /// <summary>What the simulator gives to the first public IP, and what the NAT of this host makes of the lab.</summary>
    public const string AzureAddress = "203.0.113.100", OwnAddress = "203.0.113.1";

    /// <summary>The names that the DNS server on each side knows. Both have one for "server", which is the server itself.</summary>
    public const string LabZone = "lab1.contoso.com", AzureZone = "azure.contoso.com";

    public const string MachineAddress = "192.168.100.10", SecondMachineAddress = "192.168.110.10", AzureRange = "10.0.0.0/16", AzureMachineAddress = "10.0.1.4";

    private const string Folder = @"D:\live";

    private static readonly PowerShellProcessRunner Runner = new();

    private readonly ITestOutputHelper _output;
    private readonly string? _logFile = Environment.GetEnvironmentVariable("LABMANAGER_TUNNEL_LOG");
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _gate = new();
    private readonly List<string> _failed = [];

    private readonly GuestCredential _account = new("Administrator", Environment.GetEnvironmentVariable("LABMANAGER_TUNNEL_PASSWORD") ?? "");
    private readonly GuestSession _session = new();
    private readonly PowerShellDirectRunner _guests;
    private readonly HyperVInventory _inventory = new();
    private readonly HostNetworkReader _host;
    private readonly HostProbe _probe = new();
    private readonly WanAddressService _addresses = new();

    /// <summary>What azgw was told last. Null: nothing yet.</summary>
    private string? _told;

    public SimulatedAzure Azure { get; } = new();
    public ArmSimulator Arm => Azure.Arm;
    public ILinkStore Links { get; }
    public LinkService Service { get; }

    /// <summary>Every shared key that was used. None may be in a log of a machine.</summary>
    public HashSet<string> Keys { get; } = [];

    public TunnelWorld(ITestOutputHelper output)
    {
        _output = output;
        _guests = new PowerShellDirectRunner(this, new GuestCredentialStore(vault: this));
        _host = new HostNetworkReader(_inventory, runner: Runner);

        Hub.AddNetwork(Arm);
        Arm.Add("Microsoft.Compute/virtualMachines", AzureMachine, """{ "location": "westeurope", "properties": {} }""");
        Arm.RunCommand = RunInAzure;
        Arm.Looks = 0;

        var state = Path.Combine(Folder, "state");
        SecureStateRoot.Ensure(state);
        Links = new SecureLinkStore(state);
        Service = new LinkService(Sources, Links);
    }

    private static ILabStore CreateLabs()
    {
        var store = Path.Combine(Folder, "AutomatedLab", "Labs");
        new FolderTree(LabFolderKind.Definitions).Create(store);
        Define(store, "lab1", "192.168.100.0", (Router, "192.168.100.4", "Routing"), (Machine, MachineAddress, null));
        Define(store, "lab2", "192.168.110.0", (SecondMachine, SecondMachineAddress, null)); // the machine is not in every setup
        return new CheckedLabStore(store, LabTrustChecker.CreateOpener(store));
    }

    /// <summary>What of a definition of AutomatedLab the app reads.</summary>
    private static void Define(string store, string lab, string network, params (string Name, string Address, string? Role)[] machines)
    {
        var folder = Directory.CreateDirectory(Path.Combine(store, lab)).FullName;
        File.WriteAllText(Path.Combine(folder, "Lab.xml"), $"""
            <Lab><Name>{lab}</Name><DefaultVirtualizationEngine>HyperV</DefaultVirtualizationEngine><VirtualNetworks>
              <VirtualNetwork Name="{lab}" SwitchType="Internal" HostType="HyperV"><AddressSpace SerializationCidr="24"><IpAddress AddressAsString="{network}" /></AddressSpace></VirtualNetwork>
            </VirtualNetworks></Lab>
            """);
        File.WriteAllText(Path.Combine(folder, "Machines.xml"), $"<Machines>{string.Concat(machines.Select(m => $"""
            <Machine><Name>{m.Name}</Name><HostType>HyperV</HostType>
              <Roles>{(m.Role is null ? "" : $"<Role Name='{m.Role}' />")}</Roles>
              <NetworkAdapters><NetworkAdapter><VirtualSwitch Name="{lab}" SwitchType="Internal" />
                <Ipv4Address><IPNetwork SerializationCidr="24"><IpAddress AddressAsString="{m.Address}" /></IPNetwork></Ipv4Address>
              </NetworkAdapter></NetworkAdapters>
            </Machine>
            """))}</Machines>");
    }

    private LinkSources? _sources;

    private LinkSources Sources => _sources ??= new()
    {
        Azure = Azure, Access = this, Labs = CreateLabs(), Machines = _inventory, HostNetwork = _host, Host = this, Guests = this, PublicAddress = _addresses,
    };

    private LinkPlanServices PlanServices => new()
    {
        Azure = Azure, Links = Links, Guests = this, PublicAddress = _addresses,
        HostNetwork = new NetworkStepServices { Reader = _host, Runner = Runner, HyperV = new HyperVOperations(this, Runner) },
    };

    // ---- what is tried ----

    public void Log(string text)
    {
        var line = $"{_clock.Elapsed:h\\:mm\\:ss}  {text}";
        lock (_gate)
        {
            _output.WriteLine(line);
            WriteToFile(line);
        }
    }

    private void WriteToFile(string line)
    {
        if (_logFile is not null) File.AppendAllText(_logFile, line + "\n");
    }

    /// <summary>GitHub shows the log of a job when the job is over, but this at once.</summary>
    private void Announce(string kind, string text)
    {
        lock (_gate) WriteToFile($"::{kind}::{_clock.Elapsed:h\\:mm\\:ss}  {text.Replace("%", "%25").Replace("\r", "").Replace("\n", "%0A")}");
    }

    /// <summary>Tries one thing.</summary>
    /// <param name="isNeeded">Nothing after it can work without it.</param>
    public async Task TryAsync(string what, Func<Task> work, bool isNeeded = false)
    {
        Log($"==== {what}");
        var start = _clock.Elapsed;
        try
        {
            await work();
            var text = $"WORKS after {(_clock.Elapsed - start).TotalSeconds:0} s: {what}";
            Log($"==== {text}");
            Announce("notice", text);
        }
        catch (Exception ex)
        {
            var text = $"FAILED after {(_clock.Elapsed - start).TotalSeconds:0} s: {what}\n{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("Tunnel"))?.Trim()}";
            Log($"==== {text}");
            Announce("error", text);
            _failed.Add($"{what}: {ex.Message}");
            await DescribeAsync();
            if (isNeeded) throw;
        }
    }

    public int Failures => _failed.Count;

    /// <summary>The end of a test. It fails if one of the things that were tried did.</summary>
    public async Task FinishAsync()
    {
        // A plan goes on after a crash of Windows, so nobody would notice it.
        foreach (var machine in (string[])[Router, Machine, AzureGateway, AzureMachine])
            foreach (var crash in await LinesAsync(machine, ReadCrashes)) Announce("notice", $"Windows in {machine} has crashed. {crash}");

        Assert.True(_failed.Count == 0, $"{_failed.Count} failed:\n{string.Join("\n\n", _failed)}");
    }

    /// <summary>Lets Windows crash in a machine, as a driver with an error does: it writes its memory to the disk and restarts.</summary>
    private async Task CrashAsync(string machine)
    {
        Log($"      Windows in {machine} crashes now");
        await AskHostAsync($"Debug-VM -Name {machine} -InjectNonMaskableInterrupt -Force");
    }

    /// <summary>The script of the app during which Windows crashes in its machine, once.</summary>
    public string? CrashesDuring { get; set; }

    public const string ReadCrashes = """
        Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Microsoft-Windows-WER-SystemErrorReporting'; Id = 1001 } -ErrorAction SilentlyContinue |
            ForEach-Object { "$($_.TimeCreated.ToString('HH:mm:ss')) $("$($_.Message)" -replace '\s+', ' ')" }
        """;

    /// <summary>Writes down what both ends say, for somebody who only has the log.</summary>
    public async Task DescribeAsync()
    {
        foreach (var machine in (string[])[Router, AzureGateway])
        {
            try { Log($"---- {machine}\n{string.Join('\n', await LinesAsync(machine, DescribeMachine))}"); }
            catch (Exception ex) { Log($"---- {machine} does not say anything: {ex.Message}"); }
        }

        try { Log($"---- this host\n{string.Join('\n', await AskHostAsync(DescribeHost))}"); }
        catch (Exception ex) { Log($"---- this host does not say anything: {ex.Message}"); }

        try { Log($"---- this host, as the app sees it\n{string.Join('\n', Describe(await _host.ReadAsync(HostNetworkParts.Picture | HostNetworkParts.Machines)))}"); }
        catch (Exception ex) { Log($"---- the app cannot read this host: {ex.Message}"); }
    }

    private static IEnumerable<string> Describe(HostNetwork host) =>
    [
        .. host.Switches.Select(s => $"switch {s.Name} ({s.Id}): {s.Type}, owner {host.FindOwner(s)?.Title ?? "none"}, addresses {string.Join(", ", host.AdaptersOn(s).SelectMany(i => i.Addresses).Select(a => a.Address))}"),
        .. host.Machines.Select(m => $"machine {m.Name}: {string.Join(", ", m.NetworkAdapters.Select(a => $"{a.MacAddress} on {a.SwitchName} ({a.SwitchId})"))}"),
        .. host.SystemNetworks.Select(n => $"network of Windows {n.Name} ({n.Id}): {n.Type} {string.Join(", ", n.Ranges)}"),
        .. host.NatNetworks.Select(n => $"nat {n.Name}: {n.Range}"),
        .. host.Problems.Select(p => $"not read: {p}"),
    ];

    /// <summary>How Routing and Remote Access is set up, by AutomatedLab or by the app.</summary>
    public const string DescribeService = """
        $access = Get-RemoteAccess -ErrorAction SilentlyContinue
        "Remote Access: routing $($access.RoutingStatus), tunnels $($access.VpnS2SStatus), clients $($access.VpnStatus)"
        Get-ItemProperty HKLM:\SYSTEM\CurrentControlSet\Services\RemoteAccess\Parameters -ErrorAction SilentlyContinue | ForEach-Object { "Router type $($_.RouterType), modern stack $($_.ModernStackEnabled)" }
        Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}' -ErrorAction SilentlyContinue | Get-ItemProperty -ErrorAction SilentlyContinue |
            Where-Object { $_.ComponentId -eq 'ms_agilevpnminiport' } | ForEach-Object { "Ports for IKEv2: $($_.WanEndpoints), for clients $($_.EnableForRas), for tunnels $($_.EnableForRouting)" }
        "Services: $(('RemoteAccess', 'RasMan', 'IKEEXT' | ForEach-Object { $s = Get-Service $_ -ErrorAction SilentlyContinue; "$_ $($s.Status) $($s.StartType)" }) -join ', ')"

        """;

    private const string DescribeMachine = DescribeService + """
        if (Get-Command Get-VpnS2SInterface -ErrorAction SilentlyContinue) {
            Get-VpnS2SInterface -ErrorAction SilentlyContinue | Format-List Name, Destination, AdminStatus, ConnectionState, LastError, IPv4Subnet, Persistent, IdleDisconnect*, NumberOfTries, RetryInterval, CustomPolicy, *Method, *Constants, *Group, SA*, UnreachabilityReason | Out-String -Width 200
        }
        Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -ne '127.0.0.1' } | ForEach-Object { "address $($_.IPAddress)/$($_.PrefixLength) on $($_.InterfaceAlias)" }
        Get-NetRoute -AddressFamily IPv4 | Where-Object { $_.DestinationPrefix -notmatch '^(127|224|255)|/32$' } | ForEach-Object { "route $($_.DestinationPrefix) through $($_.NextHop) on $($_.InterfaceAlias), metric $($_.RouteMetric)" }
        Get-NetIPsecMainModeSA -ErrorAction SilentlyContinue | Format-List LocalEndpoint, RemoteEndpoint, LocalFirstId, RemoteFirstId, CipherAlgorithm, HashAlgorithm, GroupId | Out-String -Width 200
        Get-NetIPsecQuickModeSA -ErrorAction SilentlyContinue | Select-Object -First 2 | Format-List LocalEndpoint, RemoteEndpoint, EncapsulationMode, *Algorithm, *Transform* | Out-String -Width 200
        Get-WinEvent -FilterHashtable @{ LogName = 'System'; Id = 41, 1001, 1074, 6008 } -MaxEvents 12 -ErrorAction SilentlyContinue | Where-Object { $_.ProviderName -match 'Kernel-Power|WER-System|User32|EventLog' } |
            ForEach-Object { "restart $($_.TimeCreated.ToString('HH:mm:ss')) $($_.ProviderName) $($_.Id): $(("$($_.Message)" -replace '\s+', ' '))" }
        $start = (Get-Date).AddMinutes(-15)
        foreach ($log in 'System', 'Application') {
            Get-WinEvent -FilterHashtable @{ LogName = $log; StartTime = $start } -MaxEvents 400 -ErrorAction SilentlyContinue | Where-Object { $_.ProviderName -match 'RemoteAccess|RasMan|RasClient|RasSstp|IKE' } |
                Select-Object -First 12 | ForEach-Object { "event $($_.TimeCreated.ToString('HH:mm:ss')) $($_.ProviderName) $($_.Id): $(("$($_.Message)" -replace '\s+', ' '))" }
        }
        # What the key exchange says about itself.
        Get-WinEvent -FilterHashtable @{ LogName = 'Security'; Id = 4650, 4651, 4652, 4653, 4654, 4655, 4979, 4980, 4981, 4982, 4983, 4984; StartTime = $start } -MaxEvents 6 -ErrorAction SilentlyContinue |
            ForEach-Object { "event $($_.TimeCreated.ToString('HH:mm:ss')) $($_.Id): $(("$($_.Message)" -replace '\s+', ' '))" }
        # When a channel for data was made, and when it ended.
        Get-WinEvent -FilterHashtable @{ LogName = 'Security'; Id = 5451, 5452, 5453; StartTime = $start } -MaxEvents 8 -ErrorAction SilentlyContinue |
            ForEach-Object { "event $($_.TimeCreated.ToString('HH:mm:ss.fff')) $($_.Id): $(("$($_.Message)" -replace '\s+', ' '))" }
        """;

    private const string DescribeHost = """
        Get-NetNat | ForEach-Object { "nat $($_.Name): $($_.InternalIPInterfaceAddressPrefix)" }
        Get-NetNatSession | Where-Object { "$($_.ExternalDestinationAddress)" -like '203.0.113.*' } | ForEach-Object { "session $($_.Protocol) $($_.InternalSourceAddress):$($_.InternalSourcePort) as $($_.ExternalSourceAddress):$($_.ExternalSourcePort) to $($_.ExternalDestinationAddress):$($_.ExternalDestinationPort)" }
        Get-NetIPAddress -AddressFamily IPv4 | ForEach-Object { "address $($_.IPAddress)/$($_.PrefixLength) on $($_.InterfaceAlias)" }
        Get-NetRoute -AddressFamily IPv4 | Where-Object { $_.NextHop -ne '0.0.0.0' } | ForEach-Object { "route $($_.DestinationPrefix) through $($_.NextHop)" }
        """;

    // ---- plans ----

    /// <summary>The way of the form for a new link: what there is to choose from, and the first of each.</summary>
    /// <param name="withNames">Each side asks the DNS server of the other one for its names.</param>
    public async Task<ChangePlan> PlanNewAsync(string gatewaySize, bool hostUsesLink, bool withNames)
    {
        var labs = await Service.ReadLabsAsync(default);
        foreach (var lab in labs) Log($"{lab.Name}: {string.Join(", ", lab.Networks.Select(n => n.Range))}; machines {string.Join(", ", lab.Machines.Select(m => $"{m.Machine.Name} ({m.OperatingSystem}{(m.IsRouter ? ", router" : "")}{m.Problem})"))}{lab.Problem}");
        var lab1 = labs.Single(l => l.Name == "lab1");
        var network = await Service.ReadNetworkAsync((await Service.ListNetworksAsync(default)).Single().Id, default);
        var gateway = lab1.Machines[0];
        Assert.Equal((Router, true, (string?)null), (gateway.Machine.Name, gateway.IsRouter, gateway.Problem));

        var address = await Service.FindPublicAddressAsync(gateway.Machine, default);
        Log($"Public address: {address?.Single} ({address?.Source})");
        Assert.Equal(OwnAddress, address?.Single?.ToString());

        return await Service.PlanCreateAsync(new LinkChoices
        {
            Network = network, Labs = [lab1], Gateway = gateway.Machine, PublicEndpoint = new PublicEndpoint { Address = address!.Single, Source = address.Source },
            GatewaySize = gatewaySize, HostUsesLink = hostUsesLink, Names = withNames ? NamesOf(lab1) : new NameResolution(),
        }, KeySource.Generated, null, default);
    }

    private NameResolution NamesOf(LabChoice lab)
    {
        return new NameResolution
        {
            Lab = [new LabForwarder(lab.Machines.Single(m => m.Machine.Name == Machine).Machine, AzureZone, [Ipv4Address.Parse(AzureMachineAddress)])],
            Azure = [new AzureForwarder(Arm.Ids.Single(i => i.EndsWith($"/virtualMachines/{AzureMachine}")), LabZone, [Ipv4Address.Parse(MachineAddress)])],
        };
    }

    /// <summary>Does what Azure's Run Command does in a machine: the script is a file there, and its data is text on the command line.</summary>
    private string RunInAzure(string machine, string script)
    {
        var parameters = new Dictionary<string, object?> { ["script"] = script, ["data"] = Arm.LastRunCommandData };
        var result = _session.RunScriptAsync(machine, _account, """
            Set-Content C:\script0.ps1 $Params.script -Encoding UTF8
            powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Unrestricted -File C:\script0.ps1 -Data $Params.data
            Remove-Item C:\script0.ps1
            """, parameters, null, TimeSpan.FromMinutes(5)).GetAwaiter().GetResult();
        var said = string.Join('\n', result.Lines.Select(l => l.Text));
        Log($"        {machine}, as Azure runs a command: {said}{result.Error?.Message}");
        return said;
    }

    /// <summary>The way of the form for a change: the link as it is, with these labs.</summary>
    public async Task<ChangePlan> PlanLabsAsync(params string[] names)
    {
        var entry = await FindLinkAsync();
        var labs = await Service.ReadLabsAsync(default);
        var network = await Service.ReadNetworkAsync(entry.Link.Azure.VirtualNetworkId, default);
        return await Service.PlanChangeAsync(entry, link => LinkDrafter.Change(link, new LinkChoices
        {
            Network = network, Labs = [.. labs.Where(l => names.Contains(l.Name))], Gateway = link.HyperV.Gateway, PublicEndpoint = link.HyperV.PublicEndpoint,
            Names = link.Names, HostUsesLink = link.HostUsesLink,
        }, labs), null, default);
    }

    /// <summary>The only link there is, as the list on the page has it.</summary>
    public async Task<LinkEntry> FindLinkAsync() => Assert.Single((await Service.ListAsync(default)).Links);

    /// <summary>Applies a plan as a job does: it has been through JSON.</summary>
    /// <param name="key">The shared key that the user has entered.</param>
    public async Task ApplyAsync(ChangePlan plan, string? key = null)
    {
        Log($"Plan: {plan.Title}. {plan.Summary}");
        foreach (var warning in plan.Warnings) Log($"  Warning: {warning}");
        foreach (var blocker in plan.Blockers) Log($"  Blocked: {blocker}");
        Assert.Empty(plan.Blockers);

        await using IPlanExecutor executor = new LinkPlanExecutor(PlanServices);
        var secrets = key is null ? null : new Dictionary<string, string> { [SharedKeys.SecretName] = key };
        var result = await new PlanRunner(this).RunAsync(
            PlanJson.FromElement<ChangePlan>(PlanJson.ToElement(plan)), new PlanApproval(plan.Id, plan.ConfirmationName), executor, secrets, onEvent: Write);
        Remember();
        Assert.True(result.Succeeded, result.Error);
    }

    private void Write(PlanEvent e)
    {
        switch (e)
        {
            case PlanEvent.StepFinished done: Log($"  {done.Number}/{done.Count} {done.Result.Status} after {done.Result.Duration.TotalSeconds:0} s: {done.Step.Title}. {done.Result.Message}"); break;
            case PlanEvent.StepProgress progress: Log($"      {progress.Message}"); break;
            case PlanEvent.Log line: Log($"      {line.Level}: {line.Message}"); break;
        }
    }

    // ---- looking ----

    /// <summary>Diagnoses the link. When Windows in the gateway machine crashes meanwhile, a user does it again later.</summary>
    public async Task<LinkReport> DiagnoseAsync()
    {
        var report = await DiagnoseOnceAsync();
        if (report.Facts.Machine.Value is not null || (await AskHostAsync($"(Get-VM -Name {Router}).State"))[0] != "Running") return report;

        await WaitUntilReadyAsync();
        return await DiagnoseOnceAsync();
    }

    /// <summary>Plans a repair. A crash of Windows blocks the plan, and a user then makes another one.</summary>
    public async Task<ChangePlan> PlanRepairAsync(LinkAspects? aspects = null, KeySource key = KeySource.Generated)
    {
        async Task<ChangePlan> PlanOnceAsync() => await Service.PlanRepairAsync(await FindLinkAsync(), aspects, key, null, default);

        var plan = await PlanOnceAsync();
        if (plan.Blockers.Count == 0) return plan;

        foreach (var blocker in plan.Blockers) Log($"  Blocked: {blocker}");
        await WaitUntilReadyAsync();
        return await PlanOnceAsync();
    }

    /// <summary>Waits until the app can work in the gateway machine, after a crash or a start.</summary>
    public async Task WaitUntilReadyAsync()
    {
        Log($"  Waiting for {Router}");
        for (var i = 0; i < 120; i++)
        {
            // While Windows writes its memory to the disk after a crash, Hyper-V still tells the old uptime.
            var isLongUp = (await AskHostAsync($"(Get-VM -Name {Router}).Uptime.TotalSeconds -gt {GuestPrerequisites.Quiet.TotalSeconds + 10}"))[0] == "True";
            if (isLongUp && (await LinesAsync(Router, "'ready'")).Contains("ready")) return;
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
        throw new TimeoutException($"'{Router}' does not answer.");
    }

    private async Task<LinkReport> DiagnoseOnceAsync()
    {
        await ReadStateIntoAzureAsync();
        var report = await Service.DiagnoseAsync(await FindLinkAsync(), null, default);
        Log($"Diagnosis: {report.Diagnosis.Summary}");
        foreach (var check in report.Diagnosis.Checks.Where(c => c.Result is not CheckResult.Fine))
            Log($"  {check.Result} {check.Id}: {check.Text} {string.Join(" ", check.Evidence)}{(check.Advice is { } advice ? $" Advice: {advice}" : "")}");
        return report;
    }

    /// <summary>Waits until the gateway machine says that its interface is up or down.</summary>
    public async Task WaitForTunnelAsync(bool isUp, int minutes = 6)
    {
        var start = _clock.Elapsed;
        var last = "";
        while (_clock.Elapsed - start < TimeSpan.FromMinutes(minutes))
        {
            string now;
            var isRight = false;
            try
            {
                var tunnel = await AskAsync(Router, ReadTunnel);
                var state = tunnel.GetProperty("state").GetString()!;
                isRight = state == "Connected" == isUp;
                now = $"{state} {tunnel.GetProperty("error").GetInt64()}";
            }
            catch (GuestException ex)
            {
                now = ex.Message;
            }

            if (now != last) Log($"  Tunnel after {(_clock.Elapsed - start).TotalSeconds:0} s: {now}");
            if (isRight) return;
            last = now;
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
        throw new TimeoutException($"The tunnel did not {(isUp ? "come up" : "go down")} within {minutes} minutes: {last}.");
    }

    /// <summary>Writes down what Windows says about the tunnel during these minutes.</summary>
    public async Task WatchTunnelAsync(int minutes)
    {
        var start = _clock.Elapsed;
        var last = "";
        while (_clock.Elapsed - start < TimeSpan.FromMinutes(minutes))
        {
            var tunnel = await AskAsync(Router, ReadTunnel);
            var now = $"{tunnel.GetProperty("state").GetString()} {tunnel.GetProperty("error").GetInt64()}";
            if (now != last) Log($"  Tunnel after {(_clock.Elapsed - start).TotalSeconds:0} s: {now}");
            last = now;
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
    }

    /// <summary>Waits until the lab reaches Azure, whatever Windows says about the tunnel.</summary>
    public async Task WaitForTrafficAsync(int minutes)
    {
        var start = _clock.Elapsed;
        while (await PingAsync(Machine, AzureMachineAddress) == 0)
        {
            if (_clock.Elapsed - start > TimeSpan.FromMinutes(minutes)) throw new TimeoutException($"The lab does not reach Azure after {minutes} minutes.");
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
        Log($"  The lab reaches Azure after {(_clock.Elapsed - start).TotalSeconds:0} s");
    }

    /// <summary>
    /// Leaves the tunnel alone for some minutes, and writes down at each end how many encrypted channels for data are left, what
    /// has gone through them, and when the ping was sent. Nothing of this goes through the tunnel.
    /// </summary>
    /// <returns>How long there was no channel.</returns>
    public async Task<TimeSpan> IdleAsync(int minutes)
    {
        async Task<(int Channels, string Text)> LookAsync(string machine)
        {
            var seen = await AskAsync(machine, """
                $traffic = Get-VpnS2SInterface | Get-VpnS2SInterfaceStatistics
                $task = Get-ScheduledTask -TaskPath '\' -TaskName 'Lab Manager keeps * open' -ErrorAction SilentlyContinue | Get-ScheduledTaskInfo
                Write-Result @{
                    channels = @(Get-NetIPsecQuickModeSA -ErrorAction SilentlyContinue).Count
                    text = "$($traffic.BytesReceived) bytes in, $($traffic.BytesTransmitted) out$(if ($task) { ", last ping $('{0:HH:mm:ss}' -f $task.LastRunTime), result $($task.LastTaskResult), missed $($task.NumberOfMissedRuns)" })"
                }
                """);
            return (seen.GetProperty("channels").GetInt32(), $"{machine} {seen.GetProperty("channels")} channels, {seen.GetProperty("text")}");
        }

        var start = _clock.Elapsed;
        var (last, closed, before) = ("", TimeSpan.Zero, start);
        while (_clock.Elapsed - start < TimeSpan.FromMinutes(minutes))
        {
            var looks = await Task.WhenAll(LookAsync(Router), LookAsync(AzureGateway));
            var now = string.Join("; ", looks.Select(l => l.Text));
            if (now != last) Log($"  Idle for {(_clock.Elapsed - start).TotalSeconds:0} s: {now}");
            if (looks.Any(l => l.Channels == 0)) closed += _clock.Elapsed - before;
            (last, before) = (now, _clock.Elapsed);
            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        foreach (var machine in (string[])[Router, AzureGateway])
            Log($"---- {machine}, its channels\n{string.Join('\n', await LinesAsync(machine, $$"""
                "clock $((Get-Date).ToString('HH:mm:ss.fff'))"
                Get-WinEvent -FilterHashtable @{ LogName = 'Security'; Id = 5451, 5452, 4655; StartTime = (Get-Date).AddMinutes(-{{minutes + 1}}) } -MaxEvents 30 -ErrorAction SilentlyContinue |
                    ForEach-Object { "event $($_.TimeCreated.ToString('HH:mm:ss.fff')) $($_.Id): $("$($_.Message)".Split('.')[0])" }
                """))}");
        return closed;
    }

    /// <summary>Waits until nothing gets from the lab to Azure any more. What Windows says about it by then is a matter of the diagnosis.</summary>
    public async Task WaitForSilenceAsync()
    {
        var start = _clock.Elapsed;
        while (await PingAsync(Machine, AzureMachineAddress) > 0)
        {
            if (_clock.Elapsed - start > TimeSpan.FromMinutes(5)) throw new TimeoutException("The lab still reaches Azure after 5 minutes.");
            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        string now;
        try
        {
            var tunnel = await AskAsync(Router, ReadTunnel);
            now = $"{tunnel.GetProperty("state").GetString()} {tunnel.GetProperty("error").GetInt64()}";
        }
        catch (GuestException ex)
        {
            now = ex.Message;
        }
        Log($"  Silent after {(_clock.Elapsed - start).TotalSeconds:0} s. Tunnel: {now}");
    }

    private const string ReadTunnel = """
        $i = Get-VpnS2SInterface -ErrorAction SilentlyContinue | Select-Object -First 1
        Write-Result @{ state = "$($i.ConnectionState)"; error = [long]$i.LastError }
        """;

    // ---- temporary: does the ping make Windows crash? ----

    private static async Task<double> UptimeAsync() =>
        double.Parse((await AskHostAsync($"(Get-VM -Name {Router}).Uptime.TotalSeconds.ToString([cultureinfo]::InvariantCulture)"))[0], System.Globalization.CultureInfo.InvariantCulture);

    /// <param name="withRestart">The machine starts anew before each round, as it did before the crashes that were seen.</param>
    /// <param name="isCareful">The ping stops first, and the interface has time between its end and its removal.</param>
    public async Task ExploreCrashesAsync(int minutes, bool withRestart, bool isCareful)
    {
        var link = (await FindLinkAsync()).Link;
        var (gateway, name, machines) = (link.HyperV.Gateway!, link.HyperV.InterfaceName, new LinkMachines(this));
        var (key, ping) = (Arm.Keys[ConnectionId], (await machines.ReadGatewayAsync(gateway, null, default)).PingOf(link.HyperV.InterfaceName)!.Value);
        var start = _clock.Elapsed;
        var (rounds, crashes) = (0, 0);

        while (_clock.Elapsed - start < TimeSpan.FromMinutes(minutes))
        {
            rounds++;
            if (withRestart)
            {
                await AskHostAsync($"Restart-VM -Name {Router} -Force");
                await WaitUntilReadyAsync();
            }
            var (before, began, said) = (await UptimeAsync(), _clock.Elapsed, "");
            async Task TryPartAsync(string part, Func<Task> work)
            {
                try { await work(); }
                catch (Exception ex) { said += $"{part}: {ex.Message} "; }
            }

            await TryPartAsync("first connect", () => WaitForTunnelAsync(isUp: true, minutes: 3));
            if (isCareful)
                await TryPartAsync("careful", () => DoAsync(Router, """
                    Get-ScheduledTask -TaskPath '\' -TaskName 'Lab Manager keeps * open' | Disable-ScheduledTask | Stop-ScheduledTask
                    Start-Sleep -Seconds 5
                    Get-VpnS2SInterface | ForEach-Object { Disconnect-VpnS2SInterface -Name $_.Name -Force }
                    Start-Sleep -Seconds 15
                    """));
            await TryPartAsync("remove", () => machines.RemoveInterfaceAsync(gateway, name, default));
            await Task.Delay(TimeSpan.FromSeconds(withRestart ? 40 : 10));
            await TryPartAsync("create", async () =>
            {
                await machines.SetInterfaceAsync(gateway, new VpnInterfaceSettings(name, AzureAddress, [Ipv4Prefix.Parse(AzureRange)], EncryptionSettings.AzureDefault), key, default);
                await machines.KeepOpenAsync(gateway, name, ping, default);
                await machines.ConnectAsync(gateway, name, false, default);
            });
            await TryPartAsync("connect", () => WaitForTunnelAsync(isUp: true, minutes: 3));
            await TryPartAsync("traffic", async () => Assert.Equal(4, await PingAsync(Machine, AzureMachineAddress)));

            if (withRestart)
            {
                await TryPartAsync("other address", () => DoAsync(Router, $"Set-VpnS2SInterface -Name {name} -Destination 203.0.113.99 -Force"));
                await TryPartAsync("hang up", () => DoAsync(AzureGateway, "Disconnect-VpnS2SInterface -Name lab -Force -ErrorAction SilentlyContinue"));
                for (var i = 0; i < 7; i++)
                {
                    await TryPartAsync("look", () => machines.ReadGatewayAsync(gateway, AzureAddress, default));
                    await Task.Delay(5000);
                }
            }

            for (var i = 0; i < 40; i++)
            {
                try { await DoAsync(Router, "Get-VpnS2SInterface -ErrorAction Stop | Out-Null"); break; }
                catch (GuestException) { await Task.Delay(10_000); }
            }
            var isCrash = await UptimeAsync() < before;
            if (isCrash) crashes++;
            Log($"  Round {rounds} after {(_clock.Elapsed - began).TotalSeconds:0} s: {(isCrash ? "CRASH" : "fine")} {said}");
            if (!isCrash) continue;

            await Task.Delay(45_000);
            if (crashes <= 4) await AnalyzeAsync(crashes);
            await WaitUntilReadyAsync();
        }
        Announce("notice", $"restart {withRestart}, careful {isCareful}: {crashes} crashes in {rounds} rounds");
    }

    private async Task AnalyzeAsync(int number)
    {
        try
        {
            var lines = await AskHostAsync($$"""
                $session = New-PSSession -VMName {{Router}} -Credential (New-Object pscredential 'Administrator', (ConvertTo-SecureString $env:LABMANAGER_TUNNEL_PASSWORD -AsPlainText -Force))
                $folder = (New-Item D:\live\dumps\{{number}} -ItemType Directory -Force).FullName
                $small = Invoke-Command -Session $session { (Get-ChildItem C:\Windows\Minidump\*.dmp | Sort-Object LastWriteTime | Select-Object -Last 1).FullName }
                Copy-Item -FromSession $session -Path $small -Destination $folder
                Remove-PSSession $session
                $symbols = 'srv*D:\live\symbols*https://msdl.microsoft.com/download/symbols'
                & 'C:\Program Files (x86)\Windows Kits\10\Debuggers\x64\kd.exe' -z (Get-ChildItem $folder | Select-Object -First 1).FullName -y $symbols -i $symbols -logo "$folder\kd.txt" -c '!analyze -v; q' | Out-Null
                $text = Get-Content "$folder\kd.txt"
                $text | Where-Object { $_ -match '^(BUGCHECK_|PROCESS_NAME|SYMBOL_NAME|IMAGE_NAME|FAILURE_BUCKET_ID)' }
                $from = ($text | Select-String '^STACK_TEXT' | Select-Object -First 1).LineNumber
                $text | Select-Object -Skip $from -First 32 | ForEach-Object { ($_ -split ' : ')[-1] } | Where-Object { $_.Trim() }
                """);
            Log($"---- the crash\n{string.Join('\n', lines)}");
        }
        catch (Exception ex) { Log($"  The crash was not analyzed: {ex.Message}"); }
    }

    // ---- traffic ----

    /// <summary>How many of four pings come back.</summary>
    public async Task<int> PingAsync(string from, string to, int size = 32, bool inOnePiece = false) =>
        (await AskAsync(from, """
            $options = @('-n', 4, '-w', 3000, '-l', $Params.size)
            if ($Params.inOnePiece) { $options += '-f' }
            Write-Result @{ answers = @(ping.exe @options $Params.to | Where-Object { $_ -match 'TTL=' }).Count }
            """, ("to", to), ("size", size), ("inOnePiece", inOnePiece))).GetProperty("answers").GetInt32();

    /// <summary>For whoever looks for the place where packets stop.</summary>
    private const string HowFar = $$"""
        Get-NetIPInterface -AddressFamily IPv4 | Where-Object { $_.InterfaceAlias -notmatch 'Loopback' } | ForEach-Object { "$($_.InterfaceAlias) forwards: $($_.Forwarding)" }
        foreach ($to in '{{AzureMachineAddress}}', '{{MachineAddress}}') { "own ping to ${to}: $(@(ping.exe -n 1 -w 2000 $to | Where-Object { $_ -match 'TTL=' }).Count)" }
        Get-VpnS2SInterface | Get-VpnS2SInterfaceStatistics | ForEach-Object { "$($_.BytesReceived) bytes in, $($_.BytesTransmitted) out" }
        """;

    /// <summary>Each side reaches the other by its own address, also with packets that do not fit into one.</summary>
    public async Task AssertTrafficAsync(string machine = Machine, string address = MachineAddress)
    {
        // The first packets can get lost while a machine finds its way.
        var start = _clock.Elapsed;
        while (await PingAsync(machine, AzureMachineAddress) < 4 && _clock.Elapsed - start < TimeSpan.FromMinutes(5))
            Log($"  Not all of it gets through after {(_clock.Elapsed - start).TotalSeconds:0} s. {Router}: {string.Join(", ", await LinesAsync(Router, HowFar))}");

        (string From, string To)[] ways = [(machine, AzureMachineAddress), (AzureMachine, address)];
        foreach (var way in ways)
        {
            var (small, large) = (await PingAsync(way.From, way.To), await PingAsync(way.From, way.To, size: 6000));
            Log($"  {way.From} to {way.To}: {small} of 4 small packets, {large} of 4 large ones");
            Assert.Equal((4, 4), (small, large));
        }
    }

    /// <summary>The address that a DNS server gives for a name. A new forwarder can take a moment.</summary>
    public async Task<string?> ResolveAsync(string machine, string name, string server) =>
        (await AskAsync(machine, """
            $until = (Get-Date).AddSeconds(60)
            while (-not ($found = Resolve-DnsName $Params.name -Server $Params.server -Type A -DnsOnly -ErrorAction SilentlyContinue) -and (Get-Date) -lt $until) { Start-Sleep -Seconds 3 }
            Write-Result @{ address = "$($found.IPAddress)" }
            """, ("name", name), ("server", server))).GetProperty("address").GetString();

    /// <summary>Sends a file, and returns the address that the receiver saw.</summary>
    public async Task<string> SendFileAsync(string from, string to, string address, int megabytes)
    {
        var receiving = AskAsync(to, """
            $listener = New-Object Net.Sockets.TcpListener ([Net.IPAddress]::Any, 5001)
            $listener.Start()
            try {
                $until = (Get-Date).AddSeconds(90)
                while (-not $listener.Pending()) { if ((Get-Date) -gt $until) { throw 'Nobody connected.' }; Start-Sleep -Milliseconds 100 }
                $client = $listener.AcceptTcpClient()
                $stream = $client.GetStream(); $stream.ReadTimeout = 60000
                $hash = [Security.Cryptography.SHA256]::Create(); $buffer = New-Object byte[] 262144; $total = 0L
                while (($n = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) { [void]$hash.TransformBlock($buffer, 0, $n, $null, 0); $total += $n }
                [void]$hash.TransformFinalBlock($buffer, 0, 0)
                Write-Result @{ from = $client.Client.RemoteEndPoint.Address.ToString(); bytes = $total; hash = [Convert]::ToBase64String($hash.Hash) }
                $client.Close()
            } finally { $listener.Stop() }
            """);

        var sent = await AskAsync(from, """
            $until = (Get-Date).AddSeconds(60)
            while ($true) {
                $client = New-Object Net.Sockets.TcpClient
                try { $client.Connect($Params.address, 5001); break }
                catch { $client.Close(); if ((Get-Date) -gt $until) { throw }; Start-Sleep -Seconds 1 }
            }
            $random = New-Object Random; $block = New-Object byte[] 1048576; $random.NextBytes($block)
            $stream = $client.GetStream(); $stream.WriteTimeout = 60000
            $hash = [Security.Cryptography.SHA256]::Create(); $clock = [Diagnostics.Stopwatch]::StartNew()
            for ($i = 0; $i -lt $Params.megabytes; $i++) {
                $block[$i] = $i % 256
                [void]$hash.TransformBlock($block, 0, $block.Length, $null, 0)
                $stream.Write($block, 0, $block.Length)
            }
            [void]$hash.TransformFinalBlock($block, 0, 0)
            # The receiver closes the connection when it has everything.
            $client.Client.Shutdown('Send'); $stream.ReadTimeout = 60000; [void]$stream.ReadByte()
            $seconds = $clock.Elapsed.TotalSeconds; $client.Close()
            Write-Result @{ hash = [Convert]::ToBase64String($hash.Hash); seconds = $seconds }
            """, ("address", address), ("megabytes", megabytes));

        var received = await receiving;
        Log($"  {megabytes} MB from {from} to {to}: {megabytes * 8 / sent.GetProperty("seconds").GetDouble():0} Mbit/s, seen as {received.GetProperty("from")}");
        Assert.Equal((megabytes * 1048576L, sent.GetProperty("hash").GetString()), (received.GetProperty("bytes").GetInt64(), received.GetProperty("hash").GetString()));
        return received.GetProperty("from").GetString()!;
    }

    // ---- scripts of the tests ----

    private const string Head = """
        $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
        function Write-Result($data) { 'LABMANAGER-RESULT ' + (ConvertTo-Json -InputObject $data -Compress -Depth 6) }

        """;

    /// <summary>Runs a script of the tests in a machine, and returns what it reports.</summary>
    public async Task<JsonElement> AskAsync(string machine, string script, params (string Name, object? Value)[] parameters) =>
        ScriptResult.Read(machine, await _session.RunScriptAsync(machine, _account, Head + script, parameters.ToDictionary(p => p.Name, p => p.Value), null, TimeSpan.FromMinutes(10)));

    /// <summary>Changes something in a machine, without the app.</summary>
    public Task DoAsync(string machine, string script, params (string Name, object? Value)[] parameters) => AskAsync(machine, $"{script}\nWrite-Result @{{ done = $true }}", parameters);

    /// <summary>The lines that a script writes in a machine.</summary>
    public async Task<IReadOnlyList<string>> LinesAsync(string machine, string script)
    {
        var result = await _session.RunScriptAsync(machine, _account, "$ProgressPreference = 'SilentlyContinue'\n" + script, null, null, TimeSpan.FromMinutes(10));
        var lines = result.Lines.SelectMany(l => l.Text.Split('\n')).Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
        if (result.Error is { } error) lines.Add($"{error.Code}: {error.Message}");
        return lines;
    }

    /// <summary>Restarts a machine without the app, and returns when it takes commands again.</summary>
    public async Task RestartAsync(string machine)
    {
        const string readStart = "Write-Result @{ at = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().ToString('o') }";
        async Task<DateTimeOffset> StartOfAsync() => DateTimeOffset.Parse((await AskAsync(machine, readStart)).GetProperty("at").GetString()!, System.Globalization.CultureInfo.InvariantCulture);

        var before = await StartOfAsync();
        await DoAsync(machine, "shutdown.exe /r /t 1 | Out-Null");
        for (var i = 0; i < 90; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(4));
            try
            {
                // Its clock can be corrected, and with it the time at which it started.
                if (await StartOfAsync() > before.AddSeconds(20)) return;
            }
            catch (GuestException) { }
        }
        throw new TimeoutException($"'{machine}' did not come back.");
    }

    /// <summary>The lines that a script writes on this host. No code of the app takes part.</summary>
    public static async Task<IReadOnlyList<string>> AskHostAsync(string script)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe")) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.Environment.Remove("PSModulePath"); // that of PowerShell 7 does not work here
        var text = "$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'\n" + script;
        foreach (var argument in (string[])["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(text))]) start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var (lines, errors) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        await process.WaitForExitAsync();
        return process.ExitCode == 0 ? (await lines).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : throw new InvalidOperationException($"This host: {await errors}");
    }

    // ---- Azure, played by azgw ----

    public string ConnectionId => Arm.Ids.Single(i => i.Contains("/connections/"));
    public JsonObject LocalGateway => Arm[Arm.Ids.Single(i => i.Contains("/localNetworkGateways/"))]!["properties"]!.AsObject();

    private void Remember() => Keys.UnionWith(Arm.Keys.Values.Where(k => k.Length > 0));

    /// <summary>Gives azgw what Azure gives a gateway after a change: the key, the encryption, and what is known about the other end.</summary>
    public async Task TellGatewayAsync(CancellationToken ct = default)
    {
        Remember();
        var connection = Arm.Ids.Where(i => i.Contains("/connections/")).Select(i => Arm[i]!).FirstOrDefault();
        var wanted = connection is null ? null : Describe(connection);
        var text = wanted is null ? "nothing" : JsonSerializer.Serialize(wanted);
        if (text == _told || (_told is null && wanted is null)) return;

        (string, object?)[] parameters = wanted is null ? [] : [.. wanted.Select(w => (w.Key, w.Value))];
        await DoAsync(AzureGateway, """
            Import-Module RemoteAccess
            foreach ($old in @(Get-VpnS2SInterface -ErrorAction SilentlyContinue)) {
                if ("$($old.ConnectionState)" -eq 'Connected') { Disconnect-VpnS2SInterface -Name $old.Name -Force -ErrorAction SilentlyContinue }
                Remove-VpnS2SInterface -Name $old.Name -Force
            }
            if ($Params.peer) {
                $key = [Text.Encoding]::ASCII.GetString([Convert]::FromBase64String($Params.key))
                $settings = @{
                    Name = 'lab'; Protocol = 'IKEv2'; Destination = $Params.peer; IPv4Subnet = [string[]]@($Params.ranges); SharedSecret = $key
                    AuthenticationMethod = 'PSKOnly'; ResponderAuthenticationMethod = 'PSKOnly'; CustomPolicy = $true
                    IdleDisconnectSeconds = 0 # a route-based gateway in Azure does not end a tunnel that nobody uses
                }
                foreach ($p in $Params.encryption.PSObject.Properties) { $settings[$p.Name] = $p.Value }
                Add-VpnS2SInterface @settings
            }
            """, parameters);
        _told = text;
        Log($"      azgw: {(wanted is null ? "no connection any more" : $"connection with {wanted["peer"]}, {string.Join(", ", (IEnumerable<string>)wanted["ranges"]!)}, {JsonSerializer.Serialize(wanted["encryption"])}")}");
    }

    private Dictionary<string, object?> Describe(JsonObject connection)
    {
        var properties = connection["properties"]!;
        var other = Arm[(string)properties["localNetworkGateway2"]!["id"]!]!["properties"]!;
        var policy = properties["ipsecPolicies"] is JsonArray { Count: > 0 } policies ? policies[0] : null;
        string Setting(string name) => (string)policy![name]!;

        var encryption = policy is null ? EncryptionSettings.AzureDefault : new EncryptionSettings
        {
            IkeEncryption = Setting("ikeEncryption"), IkeIntegrity = Setting("ikeIntegrity"), DhGroup = Setting("dhGroup"),
            IpsecEncryption = Setting("ipsecEncryption"), IpsecIntegrity = Setting("ipsecIntegrity"), PfsGroup = Setting("pfsGroup"),
        };
        return new()
        {
            // This host writes down what it hands over, and only what the app does counts.
            ["key"] = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes(Arm.Keys[(string)connection["id"]!])),
            ["peer"] = (string?)other["gatewayIpAddress"], ["encryption"] = Encryption.ToWindows(encryption),
            ["ranges"] = other["localNetworkAddressSpace"]!["addressPrefixes"]!.AsArray().Select(p => $"{(string)p!}:100").ToList(),
        };
    }

    /// <summary>Lets Azure know what its gateway sees.</summary>
    private async Task ReadStateIntoAzureAsync()
    {
        if (Arm.Ids.FirstOrDefault(i => i.Contains("/connections/")) is not { } id) return;

        var seen = await AskAsync(AzureGateway, """
            $i = Get-VpnS2SInterface -Name lab -ErrorAction SilentlyContinue
            $traffic = Get-VpnS2SInterfaceStatistics -Name lab -ErrorAction SilentlyContinue
            Write-Result @{ state = "$($i.ConnectionState)"; in = [long]$traffic.BytesReceived; out = [long]$traffic.BytesTransmitted }
            """);
        var properties = Arm[id]!["properties"]!;
        properties["connectionStatus"] = seen.GetProperty("state").GetString() == "Connected" ? "Connected" : "NotConnected";
        properties["ingressBytesTransferred"] = seen.GetProperty("in").GetInt64();
        properties["egressBytesTransferred"] = seen.GetProperty("out").GetInt64();
    }

    /// <summary>Scripts of the app go to the real machines. Before that, Azure has given its gateway what a plan has changed.</summary>
    public async Task<JsonElement> RunAsync(MachineRef machine, string script, IReadOnlyDictionary<string, object?> parameters, TimeSpan limit, CancellationToken ct)
    {
        await TellGatewayAsync(ct);
        var name = typeof(MachineScripts).GetFields().First(f => f.IsLiteral && (string?)f.GetRawConstantValue() == script).Name;
        var start = _clock.Elapsed;
        var crash = Task.CompletedTask;
        if (name == CrashesDuring) (crash, CrashesDuring) = (CrashAsync(machine.Name), null);
        try
        {
            var result = await _guests.RunAsync(machine, script, parameters, limit, ct);
            var text = result.GetRawText();
            Log($"        {machine.Name} {name}, {(_clock.Elapsed - start).TotalSeconds:0.0} s: {(text.Length > 300 ? text[..300] + "..." : text)}");
            return result;
        }
        catch (GuestException ex)
        {
            Log($"        {machine.Name} {name}, {(_clock.Elapsed - start).TotalSeconds:0.0} s: {ex.Code} {ex.Message}");
            throw;
        }
        finally
        {
            await crash;
        }
    }

    // ---- the rest of the app ----

    public AccessLevel GetLevel(CapabilityArea area) => AccessLevel.Manage;
    public event EventHandler<AccessLevelChangedEventArgs>? Changed { add { } remove { } }

    public bool IsInAzure() => _probe.IsInAzure();

    /// <summary>The simulator does not know the machine of GitHub.</summary>
    public Task<string?> GetAzureIdAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    public IReadOnlyList<int>? GetNatPorts(Ipv4Address outside) => _probe.GetNatPorts(outside);

    GuestCredential? ICredentialVault.Read(string target) => target.Contains(":lab:", StringComparison.Ordinal) ? _account : null;
    void ICredentialVault.Write(string target, GuestCredential credential) => throw new NotSupportedException();
    bool ICredentialVault.Delete(string target) => throw new NotSupportedException();

    /// <summary>azgw also tells the public address, because the real service is not on its side of the NAT.</summary>
    private sealed class WanAddressService : PublicAddressService
    {
        public override Task<IReadOnlyList<string>> ResolveAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([AzureAddress]);

        public override async Task<PublicAddressFacts?> AskFromHostAsync(CancellationToken ct) => new()
        {
            Addresses = [Ipv4Address.Parse((await AskHostAsync("(Get-NetIPAddress -InterfaceAlias 'vEthernet (wan)' -AddressFamily IPv4).IPAddress"))[0])], Source = PublicAddressSource.Host,
        };

        protected override bool IsTrusted(IReadOnlyList<string> certificates) => certificates.Count > 0; // one that it has made itself
    }
}
