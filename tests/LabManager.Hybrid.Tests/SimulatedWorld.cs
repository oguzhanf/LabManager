using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LabManager.Core.Capabilities;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.HyperV;
using LabManager.HyperV.Guest;
using LabManager.HyperV.Networking;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;
using static LabManager.Core.Tests.SampleNetwork;

namespace LabManager.Hybrid.Tests;

internal sealed record SimulatedAdapter(string Mac, string SwitchId, List<string> Addresses);

internal sealed class SimulatedInterface
{
    public required string Destination { get; set; }
    public List<string> Routes { get; set; } = [];
    public JsonElement? Encryption { get; set; }
    public string Key { get; set; } = "";
    public bool IsConnected { get; set; }
    public long LastError { get; set; }

    /// <summary>How often somebody can look before an attempt that is running has a result.</summary>
    public int LooksUntilResult { get; set; }
}

/// <summary>A Windows machine on the host. It knows what the scripts read and change, not how they do it.</summary>
internal sealed class SimulatedMachine(MachineRef machine, string? switchId, string address)
{
    public MachineRef Ref { get; } = machine;
    public List<SimulatedAdapter> Adapters { get; } = [new("00155D000001", switchId ?? "", [address])];
    public string? DefaultGateway { get; set; } = "192.168.100.1";
    public bool HasVpnRole { get; set; }
    public bool RoleNeedsRestart { get; set; }
    public bool WaitsForRestart { get; set; }

    /// <summary>How many scripts fail after the restart, before Windows has finished the installation.</summary>
    public int LooksUntilInstalled { get; set; }

    /// <summary>True when Windows undoes the installation at the end, once.</summary>
    public bool UndoesInstallation { get; set; }

    public bool HasSiteToSite { get; set; }

    /// <summary>True for a router of AutomatedLab: its service was started and never set up.</summary>
    public bool LacksTunnelPorts { get; set; }

    /// <summary>The names of the adapters with NAT.</summary>
    public HashSet<string> NatAdapters { get; } = [];

    public bool IsServiceStopped { get; set; }
    public bool IsDnsServer { get; init; }

    /// <summary>Its role in the definition of the lab: "RootDC", "Routing".</summary>
    public string? Role { get; set; }

    /// <summary>Why no script can run in it, or null.</summary>
    public string? Unreachable { get; set; }

    /// <summary>What Hyper-V says. Some time goes by between two looks.</summary>
    public TimeSpan Uptime { get; set; } = TimeSpan.FromHours(5);
    public Dictionary<string, SimulatedInterface> Interfaces { get; } = [];

    /// <summary>What ping.exe gets from scheduled tasks, by the name of the task.</summary>
    public Dictionary<string, string> Pings { get; } = [];

    /// <summary>The addresses of adapters that are gone. Windows does not forget them by itself.</summary>
    public List<string> RememberedAddresses { get; } = [];

    public Dictionary<string, string> Routes { get; } = [];
    public Dictionary<string, List<string>> Forwarders { get; } = [];
    public RSA? KeyPair { get; set; }
}

/// <summary>
/// Both ends of a link in memory: Azure, this host and its machines. The tunnel comes up only when both ends really
/// fit: the key, the address of the gateway, the public address of the host, and a way out for the gateway machine.
/// </summary>
internal sealed class SimulatedWorld : IGuestRunner, IHostNetworkReader, IHyperVProcessRunner, IHyperVInventory, IHostProbe, IHostConnection,
    IHostNetworkLock, ILabStore, ILinkStore, IAccessPolicy, IDisposable
{
    public SimulatedAzure Azure { get; } = new();
    public HostNetwork Network { get; set; } = SampleLink.HostWithNat;
    public List<SimulatedMachine> Machines { get; } =
    [
        new(ScriptSandbox.Machine, IdOf("switch lab1"), "192.168.100.4/24"),
        new(SampleLink.Dc, IdOf("switch lab1"), "192.168.100.10/24") { IsDnsServer = true, Role = "RootDC" },
    ];

    public string PublicAddress { get; set; } = "198.51.100.7";
    public Dictionary<Guid, LinkRecord> Links { get; } = [];
    public AccessLevel Level { get; set; } = AccessLevel.Manage;

    /// <summary>The names of the scripts that ran, with the machine: "lab1-GW1 Connect".</summary>
    public List<string> Scripts { get; } = [];

    /// <summary>Everything that was handed to machines, to this host or to the log. No key may be in it.</summary>
    public StringBuilder Seen { get; } = new();

    /// <summary>Runs before a script and can make it fail.</summary>
    public Action<string>? BeforeScript { get; set; }

    public SimulatedWorld()
    {
        Hub.AddNetwork(Azure.Arm);
        Azure.Arm.RunCommand = RunInAzure;
    }

    public SimulatedMachine Gateway => Machines[0];
    public SimulatedMachine Dc => Machines[1];

    // --- Using it ------------------------------------------------------------------------------

    public LinkPlanServices Services => new()
    {
        Azure = Azure, Links = this, Guests = this, PublicAddress = new SimulatedAddressService(this), Delay = (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; },
        HostNetwork = new NetworkStepServices
        {
            Reader = this, Runner = this, HyperV = new HyperVOperations(this, this), Lock = this, Connection = this,
            SettleTime = TimeSpan.Zero, ConnectionTime = TimeSpan.Zero, PollInterval = TimeSpan.Zero,
        },
    };

    public LinkSources Sources => new()
    {
        Azure = Azure, Access = this, Labs = this, Machines = this, HostNetwork = this, Host = this, Guests = this, PublicAddress = new SimulatedAddressService(this),
        Delay = (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; },
    };

    public LinkService Service => new(Sources, this);

    public Task<LinkFacts> ReadAsync(LinkDefinition link, LinkParts parts = LinkParts.Everything, LinkRecord? known = null) =>
        new LinkReader(Sources).ReadAsync(link, parts, null, default, known);

    /// <summary>Reads both ends and plans what is left to do.</summary>
    public async Task<ChangePlan> PlanAsync(LinkDefinition link, LinkAspects aspects = LinkAspects.Link, KeySource key = KeySource.Generated)
    {
        var known = Links.GetValueOrDefault(link.Id);
        return LinkPlanner.Plan(SampleLink.Request(await ReadAsync(link, known: known), known, link) with { Aspects = aspects, Key = key });
    }

    public async Task<ChangePlan> PlanRemovalAsync(Guid linkId)
    {
        var known = Links[linkId];
        return RemovalPlanner.Plan(new RemovalRequest
        {
            Known = known, Facts = await ReadAsync(known.Link, known: known), OtherLinks = [.. Links.Values.Where(l => l.Link.Id != linkId)], Now = SampleLink.Now,
        });
    }

    public async Task<PlanResult> RunAsync(ChangePlan plan, string? sharedKey = null, Action<PlanEvent>? onEvent = null, CancellationToken ct = default)
    {
        Seen.Append(JsonSerializer.Serialize(plan, PlanJson.Options));
        var secrets = sharedKey is null ? null : new Dictionary<string, string> { [SharedKeys.SecretName] = sharedKey };

        await using IPlanExecutor executor = new LinkPlanExecutor(Services);
        var result = await new PlanRunner(this).RunAsync(plan, new PlanApproval(plan.Id, plan.ConfirmationName), executor, secrets, e =>
        {
            Seen.Append(e);
            onEvent?.Invoke(e);
        }, ct);

        Seen.Append(JsonSerializer.Serialize(result, PlanJson.Options));
        return result;
    }

    /// <summary>Creates the sample link and returns when it is up.</summary>
    public async Task<SimulatedWorld> LinkedAsync()
    {
        var result = await RunAsync(await PlanAsync(SampleLink.Link));
        Assert.True(result.Succeeded, result.Error);
        Azure.Arm.Changes.Clear();
        Scripts.Clear();
        return this;
    }

    // --- Machines ---------------------------------------------------------------------------------

    public Task<JsonElement> RunAsync(MachineRef machine, string script, IReadOnlyDictionary<string, object?> parameters, TimeSpan limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var target = Machines.FirstOrDefault(m => m.Ref.Id == machine.Id) ?? throw new GuestException(GuestErrorCode.VmNotFound, $"'{machine.Name}' does not exist.");
        var p = JsonSerializer.SerializeToElement(parameters);
        Seen.Append(p.GetRawText());

        var name = NameOf(script);
        if (target.Unreachable is { } reason) throw new GuestException(GuestErrorCode.NoCredential, $"'{machine.Name}': {reason}");
        Scripts.Add($"{machine.Name} {name}");
        BeforeScript?.Invoke($"{machine.Name} {name}");
        if (target is { HasVpnRole: true, WaitsForRestart: false, LooksUntilInstalled: > 0 })
        {
            if (--target.LooksUntilInstalled == 0 && target.UndoesInstallation) (target.HasVpnRole, target.UndoesInstallation) = (false, false);
            throw new GuestException(GuestErrorCode.ScriptFailed, "Windows is finishing an installation in this machine. Try it again in a few minutes.");
        }

        return Task.FromResult(JsonSerializer.SerializeToElement(Run(target, script, p)));
    }

    private static string NameOf(string script) =>
        typeof(MachineScripts).GetFields().First(f => f.IsLiteral && (string?)f.GetRawConstantValue() == script).Name;

    private object Run(SimulatedMachine m, string script, JsonElement p)
    {
        string Text(string name) => p.GetProperty(name).GetString()!;
        List<string> Texts(string name) => p.GetProperty(name).EnumerateArray().Select(t => t.GetString()!).ToList();

        switch (script)
        {
            case MachineScripts.Answer:
                return new { ready = true };

            case MachineScripts.ReadGateway:
                return Describe(m);

            case MachineScripts.FindPublicAddress:
                return ReachesInternet(m) ? new { answers = new[] { new { address = PublicAddress, certificates = new[] { "c" } } }, problem = (string?)null }
                    : new { answers = Array.Empty<object>(), problem = "No answer." };

            case MachineScripts.InstallRole:
                m.HasVpnRole = true;
                m.WaitsForRestart = m.RoleNeedsRestart;
                return new { needsRestart = m.WaitsForRestart };

            case MachineScripts.Restart:
                m.Uptime = TimeSpan.Zero;
                m.WaitsForRestart = false;
                return new { restarting = true };

            case MachineScripts.TurnOnSiteToSite:
                if (m.LacksTunnelPorts) m.Interfaces.Clear();
                m.HasSiteToSite = true;
                m.LacksTunnelPorts = false;
                m.IsServiceStopped = false;
                return new { restoredNat = false };

            case MachineScripts.LeaveNat:
                return new { left = m.NatAdapters.Remove(Text("adapter")) };

            case MachineScripts.NewKeyPair:
                m.KeyPair = RSA.Create(2048);
                var key = m.KeyPair.ExportParameters(false);
                return new { modulus = Convert.ToBase64String(key.Modulus!), exponent = Convert.ToBase64String(key.Exponent!), store = "MachineKey" };

            case MachineScripts.SetInterface:
                if (p.GetProperty("replace").GetBoolean()) m.Interfaces.Remove(Text("name"));
                if (!m.Interfaces.TryGetValue(Text("name"), out var set)) m.Interfaces[Text("name")] = set = new SimulatedInterface { Destination = "" };
                set.Destination = Text("destination");
                set.Routes = Texts("routes");
                if (p.GetProperty("encryption") is { ValueKind: JsonValueKind.Object } encryption) set.Encryption = encryption;
                if (p.GetProperty("key").GetString() is { } sealedKey)
                    set.Key = Encoding.UTF8.GetString(m.KeyPair!.Decrypt(Convert.FromBase64String(sealedKey), RSAEncryptionPadding.OaepSHA256));
                return new { created = true };

            case MachineScripts.Connect:
                var tunnel = m.Interfaces[Text("name")];
                if (!tunnel.IsConnected || p.GetProperty("reconnect").GetBoolean()) Dial(m, tunnel);
                return new { state = tunnel.IsConnected ? "Connected" : "Disconnected", lastError = tunnel.LastError, problem = (string?)null };

            case MachineScripts.KeepOpen:
                m.Pings[Text("task")] = Text("arguments");
                return new { set = true };

            case MachineScripts.RemoveInterface:
                m.Pings.Remove(Text("task"));
                return new { removed = m.Interfaces.Remove(Text("name")) };

            case MachineScripts.ClearAddresses:
                m.Adapters.Single(a => a.Mac == Text("mac")).Addresses.Clear();
                return new { cleared = 1 };

            case MachineScripts.SetAddress:
                m.Adapters.Single(a => a.Mac == Text("mac")).Addresses.Add($"{Text("address")}/{p.GetProperty("length").GetInt32()}");
                return new { name = "Ethernet 2" };

            case MachineScripts.ReadMachine:
                return new
                {
                    addresses = m.Adapters.SelectMany(a => a.Addresses), gateway = m.DefaultGateway,
                    routes = m.Routes.Select(r => new { prefix = r.Key, nextHop = r.Value, persistent = true, metric = 256 }),
                    dnsServer = m.IsDnsServer, forwarders = m.Forwarders.Select(f => new { zone = f.Key, servers = f.Value }),
                };

            case MachineScripts.SetRoute:
                // A tunnel that is up has a route of its own to each of its ranges.
                var current = Text("prefix") == "0.0.0.0/0" ? m.DefaultGateway : m.Routes.GetValueOrDefault(Text("prefix"))
                    ?? (m.Interfaces.Values.Any(i => i.IsConnected && i.Routes.Any(r => r.StartsWith($"{Text("prefix")}:"))) ? "0.0.0.0" : null);
                if (current is not null && current != Text("nextHop") && current != p.GetProperty("replaces").GetString())
                    throw new GuestException(GuestErrorCode.ScriptFailed, $"There is another route for {Text("prefix")}, to {current}.");
                if (Text("prefix") == "0.0.0.0/0") m.DefaultGateway = Text("nextHop");
                else m.Routes[Text("prefix")] = Text("nextHop");
                return new { set = true };

            case MachineScripts.RemoveRoute:
                return new { removed = m.Routes.GetValueOrDefault(Text("prefix")) == Text("nextHop") && m.Routes.Remove(Text("prefix")) ? 1 : 0 };

            case MachineScripts.ReadForwarder:
                return new { servers = m.Forwarders.GetValueOrDefault(Text("zone")) ?? [] };

            case MachineScripts.SetForwarder:
                m.Forwarders[Text("zone")] = Texts("servers");
                return new { set = true };

            case MachineScripts.RemoveForwarder:
                return new { removed = RemoveForwarder(m.Forwarders, p) };

            default:
                throw new InvalidOperationException("The simulation does not know this script.");
        }
    }

    /// <summary>Only while it still has the servers that it was given.</summary>
    private static bool RemoveForwarder(Dictionary<string, List<string>> forwarders, JsonElement p)
    {
        var zone = p.GetProperty("zone").GetString()!;
        return forwarders.TryGetValue(zone, out var servers) && servers.ToHashSet().SetEquals(p.GetProperty("servers").EnumerateArray().Select(s => s.GetString()!)) && forwarders.Remove(zone);
    }

    private static object Describe(SimulatedMachine m)
    {
        var runs = m is { HasVpnRole: true, WaitsForRestart: false, HasSiteToSite: true, IsServiceStopped: false };

        return new
        {
            os = "Microsoft Windows Server 2022 Datacenter", build = 20348, isServer = true,
            adapters = m.Adapters.Select((a, i) => new { name = i == 0 ? "Ethernet" : $"Ethernet {i + 1}", index = 5 + i, mac = a.Mac, addresses = a.Addresses, dns = Array.Empty<string>() }),
            gateway = m.DefaultGateway, missing = m.HasVpnRole ? [] : new[] { "DirectAccess-VPN", "Routing" }, needsRestart = m.WaitsForRestart,
            siteToSite = m.HasSiteToSite, tunnelPorts = !m.LacksTunnelPorts, nat = m.NatAdapters, service = m.HasVpnRole ? runs ? "Running" : "Stopped" : null, startType = m.HasVpnRole ? runs ? "Automatic" : "Disabled" : null,
            interfaces = !runs ? [] : m.Interfaces.Select(i => (i.Key, i.Value, IsTrying: i.Value.LooksUntilResult-- > 0)).Select(i => new
            {
                name = i.Key, destinations = new[] { i.Value.Destination }, enabled = true, state = i.IsTrying ? "Connecting" : i.Value.IsConnected ? "Connected" : "Disconnected",
                lastError = i.IsTrying ? 910 : i.Value.LastError,
                routes = i.Value.Routes, protocol = "IKEv2", authentication = "PSKOnly", stays = true, custom = i.Value.Encryption is not null,
                encryptionMethod = Setting(i.Value, "EncryptionMethod"), integrityCheckMethod = Setting(i.Value, "IntegrityCheckMethod"), dhGroup = Setting(i.Value, "DHGroup"),
                cipherTransformConstants = Setting(i.Value, "CipherTransformConstants"), authenticationTransformConstants = Setting(i.Value, "AuthenticationTransformConstants"),
                pfsGroup = Setting(i.Value, "PfsGroup"), lifetimeSeconds = 27000, lifetimeKilobytes = 102400000, bytesIn = 10, bytesOut = 20,
            }).ToArray<object>(),
            saved = m.Interfaces.Select(i => new { name = i.Key, destination = i.Value.Destination }),
            pings = m.Pings.Select(p => new { task = p.Key, arguments = p.Value }),
        };

        static string Setting(SimulatedInterface i, string name) => i.Encryption?.GetProperty(name).GetString() ?? "";
    }

    /// <summary>The host is its router, and the host's NAT has its network.</summary>
    private bool ReachesInternet(SimulatedMachine m) =>
        Network.Interfaces.SelectMany(i => i.Addresses).Any(a => a.Address.Address.ToString() == m.DefaultGateway)
        && m.Adapters.SelectMany(a => a.Addresses).Any(a => Network.NatNetworks.Any(n => n.Range is { } range && range.Contains(Ipv4HostAddress.Parse(a).Address)));

    /// <summary>Every interface dials again, as Windows does when a link was lost.</summary>
    public void Redial()
    {
        foreach (var machine in Machines)
            foreach (var tunnel in machine.Interfaces.Values) Dial(machine, tunnel);
        foreach (var id in Azure.Arm.Ids.Where(i => i.Contains("/connections/")))
            Azure.Arm[id]!["properties"]!["connectionStatus"] = Machines.Any(m => m.Interfaces.Values.Any(i => i.IsConnected)) ? "Connected" : "NotConnected";
    }

    private void Dial(SimulatedMachine m, SimulatedInterface tunnel)
    {
        var arm = Azure.Arm;
        JsonObject? Find(string type, Func<JsonObject, bool> isIt) => arm.Ids.Where(i => i.Contains($"/{type}/")).Select(i => arm[i]!).FirstOrDefault(isIt);

        var publicIp = Find("publicIPAddresses", ip => (string?)ip["properties"]!["ipAddress"] == tunnel.Destination);
        var connection = publicIp?["properties"]!["ipConfiguration"] is null ? null
            : Find("connections", c => ((string)publicIp["properties"]!["ipConfiguration"]!["id"]!).StartsWith((string)c["properties"]!["virtualNetworkGateway1"]!["id"]!));
        var localGateway = connection is null ? null : arm[(string)connection["properties"]!["localNetworkGateway2"]!["id"]!];

        var policy = connection?["properties"]!["ipsecPolicies"] is JsonArray { Count: > 0 } policies ? policies[0] : null;

        tunnel.LastError = m.LacksTunnelPorts ? 633
            : !ReachesInternet(m) || (string?)localGateway?["properties"]!["gatewayIpAddress"] != PublicAddress || IsDown(connection) ? 809
            : (string?)connection!["properties"]!["connectionMode"] == "InitiatorOnly" ? 1225
            : (string?)connection["properties"]!["connectionProtocol"] == "IKEv1" ? 13880
            : ((string?)policy?["dhGroup"] ?? "DHGroup2") != (tunnel.Encryption?.GetProperty("DHGroup").GetString() is "Group14" ? "DHGroup14" : "DHGroup2") ? 13868
            : arm.Keys[(string)connection["id"]!] != tunnel.Key ? 13801 : 0;
        tunnel.IsConnected = tunnel.LastError == 0 && !m.IsServiceStopped;
        if (tunnel.IsConnected) connection!["properties"]!["connectionStatus"] = "Connected";
    }

    /// <summary>A gateway that failed, or whose subnet has a security group, does not answer.</summary>
    private bool IsDown(JsonObject? connection)
    {
        var gateway = Azure.Arm[(string?)connection?["properties"]!["virtualNetworkGateway1"]!["id"] ?? ""];
        var subnet = Azure.Arm[Hub.Network]!["properties"]!["subnets"]!.AsArray().FirstOrDefault(s => (string?)s!["name"] == "GatewaySubnet");
        return (string?)gateway?["properties"]!["provisioningState"] != "Succeeded" || subnet?["properties"]!["networkSecurityGroup"] is not null;
    }

    /// <summary>The conditional forwarders of DNS servers in Azure, by zone.</summary>
    public Dictionary<string, List<string>> AzureForwarders { get; } = [];

    private string RunInAzure(string machine, string script)
    {
        var parameters = JsonDocument.Parse(Convert.FromBase64String(Azure.Arm.LastRunCommandData)).RootElement;
        var zone = parameters.GetProperty("zone").GetString()!;
        object result;

        if (script.EndsWith(MachineScripts.SetForwarder.ReplaceLineEndings("\n"), StringComparison.Ordinal))
        {
            AzureForwarders[zone] = parameters.GetProperty("servers").EnumerateArray().Select(s => s.GetString()!).ToList();
            result = new { set = true };
        }
        else if (script.EndsWith(MachineScripts.RemoveForwarder.ReplaceLineEndings("\n"), StringComparison.Ordinal)) result = new { removed = RemoveForwarder(AzureForwarders, parameters) };
        else if (script.EndsWith(MachineScripts.ReadForwarder.ReplaceLineEndings("\n"), StringComparison.Ordinal)) result = new { servers = AzureForwarders.GetValueOrDefault(zone) ?? [] };
        else throw new InvalidOperationException("The simulation does not know this script.");

        return $"WARNING: something else\n{MachineScripts.ResultMarker}{JsonSerializer.Serialize(result)}\n";
    }

    // --- This host -----------------------------------------------------------------------------------

    /// <summary>Why Hyper-V does not list its machines, or null.</summary>
    public string? MachinesProblem { get; set; }

    public Task<HostNetwork> ReadAsync(HostNetworkParts parts, CancellationToken cancellationToken = default) =>
        Task.FromResult(MachinesProblem is { } problem ? Network with { Parts = parts, Machines = [], Problems = [new HostNetworkProblem(HostNetworkParts.Machines, problem)] }
            : Network with { Parts = parts, Machines = Machines.Select(ToHostMachine).ToList() });

    private static HostVirtualMachine ToHostMachine(SimulatedMachine m) => new()
    {
        Id = m.Ref.Id.ToString("D").ToUpperInvariant(), Name = m.Ref.Name, State = VmState.Running, Generation = 2, Uptime = m.Uptime += TimeSpan.FromSeconds(10),
        NetworkAdapters = m.Adapters.Select((a, i) => new HostNetworkAdapter { Id = $"nic{i}", Name = "Network Adapter", MacAddress = a.Mac, SwitchId = a.SwitchId }).ToList(),
    };

    public Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken cancellationToken)
    {
        Seen.Append(invocation.ParametersJson);
        Scripts.Add($"host {invocation.Operation}");
        BeforeScript?.Invoke($"host {invocation.Operation}");
        var p = JsonDocument.Parse(invocation.ParametersJson).RootElement;
        static string Text(JsonElement e, string name) => e.GetProperty(name).GetString()!;
        SimulatedMachine Target() => Machines.Single(m => m.Ref.Id == Guid.Parse(Text(p, "VmId")));

        switch (invocation.Operation)
        {
            case "SetNat":
                Network = Network with { NatNetworks = [] };
                Network = Network.WithNat(Text(p.GetProperty("Create"), "Name"), Text(p.GetProperty("Create"), "Range"));
                break;
            case "SetIpv4":
                var index = p.GetProperty("InterfaceIndex").GetInt32();
                var addresses = p.GetProperty("After").GetProperty("Addresses").EnumerateArray().Select(a => a.GetString()!).ToList();
                Network = Network with
                {
                    Interfaces = [.. Network.Interfaces.Select(i => i.Index != index ? i : i with { Addresses = [.. addresses.Select(a => new InterfaceAddress(Ipv4HostAddress.Parse(a), AddressOrigin.Manual))] })],
                };
                break;
            case "SetRoute" when p.GetProperty("Add") is { ValueKind: JsonValueKind.Object } r:
                Network = Network with
                {
                    Routes =
                    [
                        .. Network.Routes, new HostRoute
                        {
                            Destination = P(Text(r, "Destination")), NextHop = A(Text(r, "NextHop")), Metric = r.GetProperty("Metric").GetInt32(), IsSaved = true,
                            InterfaceId = Network.Interfaces.Single(i => i.Index == r.GetProperty("InterfaceIndex").GetInt32()).Id,
                        },
                    ],
                };
                break;
            case "SetRoute":
                var gone = p.GetProperty("Remove").EnumerateArray().Select(r => Text(r, "Destination")).ToHashSet();
                Network = Network with { Routes = Network.Routes.Where(r => !gone.Contains(r.Destination.ToString())).ToList() };
                break;
            case "AddNic":
                Target().Adapters.Add(new SimulatedAdapter($"00155D0000{Target().Adapters.Count + 1:00}", Text(p, "SwitchId"), []));
                break;
            case "RemoveNic":
                var adapter = Target().Adapters[int.Parse(Text(p, "NicId")["nic".Length..])];
                Target().Adapters.Remove(adapter);
                Target().RememberedAddresses.AddRange(adapter.Addresses);
                break;
            default:
                throw new InvalidOperationException($"The simulation does not know {invocation.Operation}.");
        }

        return Task.FromResult(new HyperVProcessOutput(0, """@@LM@@{"ok":true}""", "", false));
    }

    /// <summary>Whether the router and the DNS servers of the host answer a test.</summary>
    public bool HostNetworkAnswers { get; set; } = true;

    /// <summary>Whether the user is still connected to the remote session of the app. Null when the app runs in none.</summary>
    public bool? RemoteUserIsThere { get; set; }

    public bool? HasRemoteUser() => RemoteUserIsThere;

    public Task<ConnectionTest> TestAsync(HostNetwork now, CancellationToken cancellationToken = default) => Task.FromResult(new ConnectionTest(HostNetworkAnswers, HostNetworkAnswers));
    public Task<bool> AnswersAsync(HostPeer peer, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<IDisposable> AcquireAsync(Action? onWait = null, CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(this);
    public void Dispose() { }

    public bool IsHostInAzure { get; set; }
    public bool IsInAzure() => IsHostInAzure;
    public Task<string?> GetAzureIdAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    public IReadOnlyList<int>? GetNatPorts(Ipv4Address outside) => null;

    public IReadOnlyList<HostVirtualMachine> GetVirtualMachines() => Machines.Select(ToHostMachine).ToList();
    public IReadOnlyList<HostVirtualSwitch> GetVirtualSwitches() => [];
    public HyperVHostInfo GetHostInfo() => throw new NotSupportedException();
    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetGuestIpAddresses() => new Dictionary<string, IReadOnlyList<string>>();
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> GetGuestIpAddressesByAdapter() => throw new NotSupportedException();

    // --- Labs, links and access ------------------------------------------------------------------------

    public string StorePath => "";

    /// <summary>The network in the definition of 'lab1'.</summary>
    public string LabRange { get; set; } = "192.168.100.0/24";

    /// <summary>Labs that AutomatedLab made in Azure.</summary>
    public List<Lab> AzureLabs { get; } = [];

    /// <summary>Why the definition of a lab cannot be trusted, by the name of the lab.</summary>
    public Dictionary<string, string> Distrusted { get; } = [];

    public IReadOnlyList<Lab> ReadAllLabs() => [Define("lab1", LabRange), Define("lab2", "192.168.110.0/24"), .. AzureLabs];

    private Lab Define(string name, string range) => new()
    {
        Name = name, DirectoryPath = "", DefaultVirtualizationEngine = "HyperV", Networks = [new VirtualNetworkDefinition { Name = name, AddressSpace = range }],
        TrustProblem = Distrusted.GetValueOrDefault(name),
        Machines =
        [
            .. Machines.Where(m => m.Ref.Lab == name).Select(m => new LabMachine
            {
                Name = m.Ref.Name, DomainName = m.Role == "RootDC" ? $"{name}.contoso.com" : "", Roles = m.Role is null ? [] : [new MachineRole { Name = m.Role }],
                OperatingSystem = new OperatingSystemInfo { OperatingSystemName = "Windows Server 2022 Datacenter" },
                NetworkAdapters = [new LabNetworkAdapter { Ipv4Address = m.Adapters[0].Addresses[0].Split('/')[0] }],
            }),
        ],
    };

    public StoredLinks Load() => new([.. Links.Values], []);
    public void Save(LinkRecord record) => Links[record.Link.Id] = record;
    public void Delete(Guid linkId) => Links.Remove(linkId);

    public AccessLevel GetLevel(CapabilityArea area) => Level;
    public event EventHandler<AccessLevelChangedEventArgs>? Changed { add { } remove { } }

    private sealed class SimulatedAddressService(SimulatedWorld world) : PublicAddressService
    {
        public override Task<IReadOnlyList<string>> ResolveAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(["192.0.2.1"]);
        public override Task<PublicAddressFacts?> AskFromHostAsync(CancellationToken ct) =>
            Task.FromResult<PublicAddressFacts?>(new PublicAddressFacts { Addresses = [A(world.PublicAddress)], Source = PublicAddressSource.Host });
        protected override bool IsTrusted(IReadOnlyList<string> certificates) => true;
    }
}
