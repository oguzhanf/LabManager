using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LabManager.Core.Capabilities;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Core.Tests;
using LabManager.HyperV.Networking;
using static LabManager.Core.Tests.SampleNetwork;

namespace LabManager.HyperV.Tests;

public class NetworkStepExecutorTests
{
    private static readonly HostNetwork Lab1 = Host.WithSwitch("lab1", "192.168.100.1/24");

    /// <summary>A host in memory: it is read like the real one, and the scripts change it through their parameters.</summary>
    private sealed class FakeHost(HostNetwork start) : IHostNetworkReader, IHyperVProcessRunner
    {
        public HostNetwork Now { get; set; } = start;
        public List<string> Operations { get; } = [];
        public string LastParameters { get; private set; } = "";

        /// <summary>An operation that reports success and changes nothing.</summary>
        public string? Ignores { get; init; }

        /// <summary>How many scripts report a failure, after they changed the host.</summary>
        public int Failures { get; set; }

        /// <summary>When Windows notices that the remote user is gone, counted from the change.</summary>
        public TimeSpan? RemoteUserIsLostAfter { get; init; }

        public bool RemoteUserIsLost => _changedAt + RemoteUserIsLostAfter <= DateTime.UtcNow;

        private DateTime? _changedAt;

        public Task<HostNetwork> ReadAsync(HostNetworkParts parts, CancellationToken cancellationToken = default) =>
            Task.FromResult(Now with
            {
                Parts = parts,
                Peers = RemoteUserIsLost ? Now.Peers.Where(p => !p.IsRemoteDesktop).ToList() : Now.Peers,
            });

        public Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken cancellationToken)
        {
            Assert.False(cancellationToken.CanBeCanceled, "A change that has started must not be stopped half way.");
            Operations.Add(invocation.Operation);
            _changedAt ??= DateTime.UtcNow;

            LastParameters = invocation.ParametersJson;
            using var json = JsonDocument.Parse(invocation.ParametersJson);
            if (invocation.Operation != Ignores) Apply(invocation.Operation, json.RootElement);

            var answer = Failures-- > 0 ? """{"ok":false,"error":"The parameter is incorrect."}""" : """{"ok":true}""";
            return Task.FromResult(new HyperVProcessOutput(0, "@@LM@@" + answer, "", false));
        }

        private void Apply(string operation, JsonElement p)
        {
            static string Text(JsonElement e, string name) => e.GetProperty(name).GetString()!;
            static bool Has(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Object;

            PortMapping ToMapping(JsonElement m) => new()
            {
                NatName = Text(p, "NatName"), ExternalPort = m.GetProperty("ExternalPort").GetInt32(),
                InternalAddress = A(Text(m, "InternalAddress")), InternalPort = m.GetProperty("InternalPort").GetInt32(),
            };

            HostRoute ToRoute(JsonElement r) => new()
            {
                Destination = P(Text(r, "Destination")), NextHop = A(Text(r, "NextHop")), Metric = r.GetProperty("Metric").GetInt32(), IsSaved = true,
                InterfaceId = Now.Interfaces.Single(i => i.Index == r.GetProperty("InterfaceIndex").GetInt32()).Id,
            };

            switch (operation)
            {
                case "SetNat":
                    var removed = p.GetProperty("Remove").EnumerateArray().Select(n => n.GetString()).ToHashSet();
                    Now = Now with
                    {
                        NatNetworks = Now.NatNetworks.Where(n => !removed.Contains(n.Name)).ToList(),
                        PortMappings = Now.PortMappings.Where(m => !removed.Contains(m.NatName)).ToList(),
                        LeftoverMappings = Now.LeftoverMappings.Where(m => p.GetProperty("Names").EnumerateArray().All(n => n.GetString() != m.NatName)).ToList(),
                    };
                    if (Has(p, "Create")) Now = Now.WithNat(Text(p.GetProperty("Create"), "Name"), Text(p.GetProperty("Create"), "Range"));
                    Now = Now with { PortMappings = [.. Now.PortMappings, .. p.GetProperty("Mappings").EnumerateArray().Select(ToMapping)] };
                    break;

                case "RemoveLeftoverMappings":
                    Now = Now with { LeftoverMappings = Now.LeftoverMappings.Where(m => p.GetProperty("NatNames").EnumerateArray().All(n => n.GetString() != m.NatName)).ToList() };
                    break;

                case "SetRoute":
                    foreach (var route in p.GetProperty("Remove").EnumerateArray().Select(ToRoute))
                        Now = Now with { Routes = Now.Routes.Where(r => (r.Destination, r.NextHop, r.InterfaceId) != (route.Destination, route.NextHop, route.InterfaceId)).ToList() };
                    if (Has(p, "Add")) Now = Now with { Routes = [.. Now.Routes, ToRoute(p.GetProperty("Add"))] };
                    break;

                case "SetNameRule":
                    var ids = p.GetProperty("Remove").EnumerateArray().Select(n => n.GetString()).ToHashSet();
                    Now = Now with { NameRules = Now.NameRules.Where(r => !ids.Contains(r.Id)).ToList() };
                    if (Has(p, "Add"))
                        Now = Now with
                        {
                            NameRules =
                            [
                                .. Now.NameRules,
                                new NameRule
                                {
                                    Id = "{new}", Comment = Text(p.GetProperty("Add"), "Comment"),
                                    Namespaces = p.GetProperty("Add").GetProperty("Namespaces").EnumerateArray().Select(n => n.GetString()!).ToList(),
                                    Servers = p.GetProperty("Add").GetProperty("Servers").EnumerateArray().Select(n => n.GetString()!).ToList(),
                                },
                            ],
                        };
                    break;

                case "CreateSwitch":
                    Now = Text(p, "SwitchType") == "External"
                        ? Now.WithExternalSwitch(Text(p, "Name"), Text(p, "AdapterDescription"))
                        : Now.WithSwitch(Text(p, "Name"), null);
                    break;

                case "ModifySwitch":
                    Now = Now with { Switches = Now.Switches.Select(s => IsId(s.Id, p, "SwitchId") ? s with { Name = Text(p, "NewName") } : s).ToList() };
                    break;

                case "RemoveSwitch":
                    var gone = Now.Switches.Single(s => IsId(s.Id, p, "SwitchId"));
                    var onSwitch = Now.AdaptersOn(gone).Single();
                    Now = Now with
                    {
                        Switches = Now.Switches.Where(s => s != gone).ToList(),
                        // The physical adapter gets the address of the host back.
                        Interfaces = Now.Interfaces.Where(i => i != onSwitch).Select(i => gone.Uplinks.Any(u => u.InterfaceId == i.Id)
                            ? i with { HasIpv4 = true, UsesDhcp = onSwitch.UsesDhcp, Addresses = onSwitch.Addresses, DnsServers = onSwitch.DnsServers } : i).ToList(),
                        Routes = gone.Uplinks is [var uplink]
                            ? Now.Routes.Select(r => r.InterfaceId == onSwitch.Id ? r with { InterfaceId = uplink.InterfaceId } : r).ToList()
                            : Now.Routes.Where(r => r.InterfaceId != onSwitch.Id).ToList(),
                    };
                    break;

                case "SetHostAdapter":
                    var name = Text(p, "Name");
                    var vlan = p.GetProperty("VlanId") is { ValueKind: JsonValueKind.Number } number ? number.GetInt32() : 0;
                    if (p.GetProperty("Create").GetBoolean())
                        Now = Now with { Interfaces = [.. Now.Interfaces, Adapter($"vEthernet ({name})", null, HostInterfaceKind.Switch, 40) with { SwitchId = Text(p, "SwitchId"), PortName = name }] };
                    Now = Now with
                    {
                        Interfaces = Now.Interfaces.Where(i => i.PortName != name || !p.GetProperty("Remove").GetBoolean())
                            .Select(i => i.PortName == name ? i with { VlanId = vlan, VlanMode = vlan > 0 ? VlanMode.Access : VlanMode.Untagged } : i).ToList(),
                    };
                    break;

                case "SetDnsClient":
                    ChangeAdapter(i => i with
                    {
                        HasOwnDnsServers = true, DnsSuffix = Text(p, "Suffix"),
                        DnsServers = p.GetProperty("Servers").EnumerateArray().Select(s => A(s.GetString()!)).ToList(),
                    });
                    break;

                case "EnableAdapter":
                    ChangeAdapter(i => i with { IsEnabled = true });
                    break;

                case "StartService":
                    Now = Now with { Services = Now.Services.Select(s => s.Name == Text(p, "Name") ? s with { State = HostServiceState.Running } : s).ToList() };
                    break;

                case "SetDhcpServer":
                    Now = Now with
                    {
                        Services = [.. Now.Services, new HostService(HostService.DhcpServer, HostServiceState.Running)],
                        DhcpAdapters = p.GetProperty("Adapters").EnumerateArray().Select(a => a.GetString()!).ToList(),
                    };
                    break;

                case "SetDhcpScope":
                    var scope = p.GetProperty("After");
                    Now = Now with
                    {
                        DhcpScopes = [new DhcpScope
                        {
                            Network = P($"{Text(p, "ScopeId")}/24"), Name = Text(scope, "Name"), First = A(Text(scope, "First")), Last = A(Text(scope, "Last")), IsActive = scope.GetProperty("IsActive").GetBoolean(),
                        }],
                    };
                    break;

                case "SetNicVlan":
                    Now = Now with
                    {
                        Machines = Now.Machines.Select(m => m with
                        {
                            NetworkAdapters = m.NetworkAdapters.Select(a => a.Id != Text(p, "NicId") ? a
                                : new HostNetworkAdapter { Id = a.Id, Name = a.Name, SwitchId = a.SwitchId, VlanMode = VlanMode.Access, VlanId = p.GetProperty("VlanId").GetInt32() }).ToList(),
                        }).ToList(),
                    };
                    break;

                case "SetIpv4":
                    var after = p.GetProperty("After");
                    ChangeAdapter(i => i with
                    {
                        UsesDhcp = after.GetProperty("UseDhcp").GetBoolean(),
                        Addresses = after.GetProperty("Addresses").EnumerateArray()
                            .Select(a => new InterfaceAddress(Ipv4HostAddress.Parse(a.GetString()!), AddressOrigin.Manual)).ToList(),
                    });
                    break;

                default:
                    throw new InvalidOperationException(operation);
            }

            static bool IsId(string id, JsonElement e, string name) => string.Equals(id, Text(e, name), StringComparison.OrdinalIgnoreCase);

            void ChangeAdapter(Func<HostInterface, HostInterface> change)
            {
                var index = p.GetProperty("InterfaceIndex").GetInt32();
                Now = Now with { Interfaces = Now.Interfaces.Select(i => i.Index == index ? change(i) : i).ToList() };
            }
        }
    }

    private sealed class FreeLock(Action? whileWaiting = null) : IHostNetworkLock, IDisposable
    {
        public Task<IDisposable> AcquireAsync(Action? onWait = null, CancellationToken cancellationToken = default)
        {
            whileWaiting?.Invoke();
            return Task.FromResult<IDisposable>(this);
        }

        public void Dispose() { }
    }

    /// <summary>
    /// The router answers until the first change. After it, each test gives the next result, and then the last one
    /// again. Without results the router answers all the time.
    /// </summary>
    private sealed class FakeConnection(FakeHost host, params bool[] afterwards) : IHostConnection
    {
        private int _next;

        public bool IsDown { get; init; }

        /// <summary>The computers that answer a test.</summary>
        public Func<HostPeer, bool> Answers { get; init; } = _ => false;

        /// <summary>Whether the user of the app is connected. Null for someone at this host.</summary>
        public Func<bool?> RemoteUser { get; init; } = () => null;

        /// <summary>Whether a computer has the address. Only then Windows uses it as a router.</summary>
        public Func<Ipv4Address, bool> IsThere { get; init; } = _ => true;

        public Task<bool> IsThereAsync(Ipv4Address address, int interfaceIndex, CancellationToken cancellationToken = default) => Task.FromResult(IsThere(address));

        public bool? HasRemoteUser() => RemoteUser();

        public Task<ConnectionTest> TestAsync(HostNetwork now, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConnectionTest(!IsDown && RouterAnswers(), Dns: false));

        public Task<bool> AnswersAsync(HostPeer peer, CancellationToken cancellationToken = default) => Task.FromResult(Answers(peer));

        private bool RouterAnswers() =>
            host.Operations.Count == 0 || afterwards.Length == 0 || afterwards[Math.Min(_next++, afterwards.Length - 1)];
    }

    private static NetworkStepServices Services(FakeHost host, IHostNetworkLock? hostLock = null, IHostConnection? connection = null) => new()
    {
        Reader = host,
        Runner = host,
        HyperV = new HyperVOperations(new FixedAccess(AccessLevel.Manage), host),
        Lock = hostLock ?? new FreeLock(),
        Connection = connection ?? new FakeConnection(host),
        SettleTime = TimeSpan.FromMilliseconds(50),
        ConnectionTime = TimeSpan.FromMilliseconds(80),
        PollInterval = TimeSpan.FromMilliseconds(5),
    };

    private static async Task<(PlanResult Result, List<PlanEvent> Events)> RunAsync(ChangePlan plan, IPlanExecutor executor)
    {
        var events = new List<PlanEvent>();
        var result = await new PlanRunner(new FixedAccess(AccessLevel.Manage)).RunAsync(
            plan, new PlanApproval(plan.Id, plan.ConfirmationName), executor, onEvent: events.Add);
        return (result, events);
    }

    private static Task<(PlanResult Result, List<PlanEvent> Events)> RunAsync(NetworkPlanPart part, NetworkStepServices services) =>
        RunAsync(HostNetworkPlan.Create("Test", part), new HostNetworkPlanExecutor(services));

    // ---- applying ----

    [Fact]
    public async Task ASharedNatNetwork_ReplacesTheOneOfTheLab_AndASecondRunChangesNothing()
    {
        var host = new FakeHost(Lab1.WithNat("lab1", "192.168.100.0/24", Port(8080, "192.168.100.40", 80)) with
        {
            LeftoverMappings = [Port(8081, "192.168.100.41", 80) with { NatName = "lab1" }],
        });
        var part = HostNetworkPlanner.ShareNat(host.Now, P("192.168.101.0/24"));

        var (first, _) = await RunAsync(part, Services(host));

        Assert.True(first.Succeeded, first.Error);
        Assert.Equal([new NatNetwork { Name = NatChange.SharedName, Range = P("192.168.100.0/23") }], host.Now.NatNetworks);
        Assert.Equal(8080, Assert.Single(host.Now.PortMappings).ExternalPort);
        Assert.Empty(host.Now.LeftoverMappings);

        var (second, _) = await RunAsync(part, Services(host));

        Assert.Equal(StepStatus.AlreadyApplied, Assert.Single(second.Steps).Status);
        Assert.Equal(["SetNat"], host.Operations);
    }

    [Fact]
    public async Task AnInterruptedReplacement_IsFinished_WithoutMakingAnythingTwice()
    {
        var before = Lab1.WithNat("lab1", "192.168.100.0/24", Port(8080, "192.168.100.40", 80), Port(443, "192.168.100.41", 443));
        var part = HostNetworkPlanner.ShareNat(before, P("192.168.101.0/24"));

        // The job was killed after the new network and its first port mapping were made.
        var host = new FakeHost(Lab1.WithNat(NatChange.SharedName, "192.168.100.0/23", Port(8080, "192.168.100.40", 80)));
        var (result, _) = await RunAsync(part, Services(host));

        Assert.True(result.Succeeded, result.Error);
        Assert.Single(host.Now.NatNetworks);
        Assert.Equal([443, 8080], host.Now.PortMappings.Select(m => m.ExternalPort).Order());
    }

    [Fact]
    public async Task ARouteThatWasAddedForThisSessionOnly_IsReplacedByASavedOne()
    {
        var host = new FakeHost(Lab1 with
        {
            Routes = [.. Lab1.Routes, new HostRoute { Destination = P("10.1.0.0/16"), NextHop = A("192.168.100.4"), InterfaceId = IdOf("vEthernet (lab1)"), Metric = 5 }],
        });

        var (result, _) = await RunAsync(NetworkPlanPart.For(new RouteChange
        {
            After = new RouteSettings { Destination = P("10.1.0.0/16"), NextHop = A("192.168.100.4"), Interface = new InterfaceRef { Id = IdOf("vEthernet (lab1)"), Name = "lab1" } },
        }), Services(host));

        Assert.True(result.Succeeded, result.Error);
        var route = Assert.Single(host.Now.Routes, r => r.Destination == P("10.1.0.0/16"));
        Assert.True(route is { IsSaved: true, Metric: 256 });
    }

    [Fact]
    public async Task TheHostGetsItsAddressOnALabSwitch()
    {
        var host = new FakeHost(Lab1);

        var (result, _) = await RunAsync(HostNetworkPlanner.SetHostAddress(Lab1, "lab1", Ipv4HostAddress.Parse("192.168.110.1/24")), Services(host));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["192.168.100.1/24", "192.168.110.1/24"],
            host.Now.Interfaces.Single(i => i.PortName == "lab1").Addresses.Select(a => a.Address.ToString()));
    }

    private static readonly Lab LabWithDc = Lab("lab1", "192.168.100.0/24", ("DC1", "192.168.100.10"));

    /// <summary>The host with its lab. The machines come from the host view, as in the app.</summary>
    private static NetworkOverview View(HostNetwork network) => new(network with { Parts = HostNetworkParts.Picture }, Deployed(LabWithDc));

    private static readonly string Lab1Adapter = IdOf("vEthernet (lab1)");

    private static readonly SwitchSettings Office = new() { Name = "office", Type = SwitchType.External, Device = "Contoso Ethernet", HostHasAccess = true };

    [Fact]
    public async Task ANewNetwork_IsMadeInOnePlan_AndASecondRunChangesNothing()
    {
        var host = new FakeHost(Lab1);
        var part = HostNetworkPlanner.CreateNetwork(View(Lab1), new NewNetwork { Name = "lab2", Range = P("192.168.101.0/24") });

        var (first, _) = await RunAsync(part, Services(host));

        Assert.True(first.Succeeded, first.Error);
        Assert.Equal(["CreateSwitch", "SetIpv4", "SetNat"], host.Operations);
        Assert.Equal("192.168.101.1/24", Assert.Single(host.Now.Interfaces.Single(i => i.PortName == "lab2").Addresses).Address.ToString());

        var (second, _) = await RunAsync(part, Services(host));

        Assert.All(second.Steps, s => Assert.Equal(StepStatus.AlreadyApplied, s.Status));
        Assert.Equal(3, host.Operations.Count);
    }

    [Theory]
    [InlineData("delete switch", "SetNat, RemoveSwitch")]
    [InlineData("add adapter", "SetHostAdapter")]
    [InlineData("set vlan", "SetHostAdapter")]
    [InlineData("delete adapter", "SetHostAdapter")]
    [InlineData("set dns", "SetDnsClient")]
    [InlineData("enable adapter", "EnableAdapter")]
    [InlineData("start service", "StartService")]
    [InlineData("set machine vlan", "SetNicVlan")]
    [InlineData("give out addresses", "SetDhcpServer, SetDhcpScope")]
    [InlineData("delete old ports", "RemoveLeftoverMappings")]
    public async Task EachChange_IsMade_AndSeenAfterwards(string request, string operations)
    {
        var start = View(Lab1.WithNat("lab1", "192.168.100.0/24")).Network with
        {
            Platform = new HostPlatform { IsServer = true },
            Services = [new HostService(HostService.WinNat, HostServiceState.Stopped)],
            Interfaces = request == "enable adapter" ? Lab1.Interfaces.Select(i => i.Id == Lab1Adapter ? i with { IsEnabled = false } : i).ToList() : Lab1.Interfaces,
            LeftoverMappings = [Port(8080, "192.168.100.40", 80) with { NatName = "lab0" }],
        };
        var view = View(start);
        var dc1 = view.Host.DistinctMachines.Single();

        var part = request switch
        {
            "delete switch" => HostNetworkPlanner.DeleteSwitch(view, IdOf("switch lab1")),
            "add adapter" => HostNetworkPlanner.AddHostAdapter(view, IdOf("switch lab1"), new HostAdapterSettings { Name = "backup", VlanId = 20 }),
            "set vlan" => HostNetworkPlanner.SetHostAdapterVlan(view, Lab1Adapter, 20),
            "delete adapter" => HostNetworkPlanner.DeleteHostAdapter(view, Lab1Adapter),
            "set dns" => HostNetworkPlanner.SetDnsClient(view, Lab1Adapter, new DnsClientSettings { Servers = [A("192.168.100.10")], Suffix = "contoso.com" }),
            "enable adapter" => HostNetworkPlanner.EnableAdapter(view, Lab1Adapter),
            "start service" => HostNetworkPlanner.StartService(view, HostService.WinNat),
            "delete old ports" => HostNetworkPlanner.DeleteLeftoverMappings(view.Network),
            "give out addresses" => HostNetworkPlanner.SetDhcpScope(view, IdOf("switch lab1"),
                new DhcpScope { Network = P("192.168.100.0/24"), First = A("192.168.100.100"), Last = A("192.168.100.199") }),
            _ => HostNetworkPlanner.SetMachineVlan(view, dc1, dc1.Host!.NetworkAdapters[0], 20),
        };
        Assert.Empty(part.Blockers);

        var host = new FakeHost(view.Network);
        var (result, _) = await RunAsync(part, Services(host));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(operations, string.Join(", ", host.Operations));
    }

    [Fact]
    public async Task ARenamedSwitch_KeepsItsAdapterAlone_BecauseSettingItAgainWouldInterruptTheNetwork()
    {
        var start = Lab1.WithExternalSwitch();
        var host = new FakeHost(start);

        var (result, _) = await RunAsync(HostNetworkPlanner.ChangeSwitch(View(start), IdOf("switch office"), Office with { Name = "building" }), Services(host));

        Assert.True(result.Succeeded, result.Error);
        Assert.Contains("\"NewName\":\"building\"", host.LastParameters);
        Assert.Contains("\"AdapterDescription\":null", host.LastParameters);
        Assert.Contains("\"AllowManagementOs\":null", host.LastParameters);
        Assert.Contains("\"SwitchType\":null", host.LastParameters);
    }

    // ---- two plans at the same time ----

    [Fact]
    public async Task WhenAnotherPlanMadeTheSameChangeMeanwhile_NothingIsChangedAgain()
    {
        var host = new FakeHost(Lab1);
        var part = HostNetworkPlanner.ShareNat(Lab1, P("192.168.100.0/24"));
        var other = new FreeLock(whileWaiting: () => host.Now = Lab1.WithNat(NatChange.SharedName, "192.168.100.0/24"));

        var (result, _) = await RunAsync(part, Services(host, other));

        Assert.True(result.Succeeded, result.Error);
        Assert.Empty(host.Operations);
    }

    [Fact]
    public async Task WhenAnotherPlanMadeADifferentChangeMeanwhile_ThePlanStops_AndAsksForANewReview()
    {
        var host = new FakeHost(Lab1);
        var part = HostNetworkPlanner.ShareNat(Lab1, P("192.168.100.0/24"));
        var other = new FreeLock(whileWaiting: () => host.Now = Lab1.WithNat(NatChange.SharedName, "192.168.110.0/24"));

        var (result, _) = await RunAsync(part, Services(host, other));

        Assert.True(result.NeedsNewPlan);
        Assert.Empty(host.Operations);
    }

    [Fact]
    public async Task OneChangeWaitsForAnother_AlsoInAnotherProcess()
    {
        var name = $@"Local\LabManager.Test.{Guid.NewGuid():N}";
        MachineWideLock Lock(int seconds = 30) => new(name, TimeSpan.FromSeconds(seconds));

        var waited = new TaskCompletionSource();
        var first = await Lock().AcquireAsync();
        var second = Lock().AcquireAsync(waited.SetResult);

        await waited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(second.IsCompleted);

        await Assert.ThrowsAsync<TimeoutException>(() => Lock(seconds: 0).AcquireAsync());
        using (var cancel = new CancellationTokenSource(50))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Lock().AcquireAsync(cancellationToken: cancel.Token));

        first.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(10))).Dispose();
    }

    [Fact]
    public async Task ALockWhoseProcessWasKilled_DoesNotBlockTheNextChange()
    {
        var name = $@"Local\LabManager.Test.{Guid.NewGuid():N}";
        using var mutex = new Mutex(false, name);

        // A thread that ends while it owns the mutex leaves it like a killed process does.
        var killed = new Thread(() => mutex.WaitOne());
        killed.Start();
        killed.Join();

        (await new MachineWideLock(name, TimeSpan.FromSeconds(10)).AcquireAsync()).Dispose();
    }

    // ---- the connection of the host ----

    /// <summary>A second default route, which takes the host's traffic to a lab machine.</summary>
    private static NetworkPlanPart RiskyRoute() => HostNetworkPlanner.SetRoute(Lab1, P("0.0.0.0/0"), A("192.168.100.4"), metric: 1);

    [Fact]
    public async Task WhenTheHostIsCutOff_TheChangeIsUndone()
    {
        var host = new FakeHost(Lab1);

        var (result, _) = await RunAsync(RiskyRoute(), Services(host, connection: new FakeConnection(host, false)));

        Assert.Equal(PlanOutcome.Failed, result.Outcome);
        Assert.StartsWith("The network connection of this host did not come back", result.Error);
        Assert.EndsWith("so the change was undone.", result.Error);
        Assert.Equal(Lab1.Routes, host.Now.Routes);
        Assert.Equal(["SetRoute", "SetRoute"], host.Operations);
    }

    [Theory]
    [InlineData(null, "so the change was undone.")]
    [InlineData("RemoveSwitch", "undoing the change failed: Windows does not show the earlier settings.")]
    public async Task AnExternalSwitchThatCutsTheHostOff_IsRemovedAgain_AndTheMessageSaysWhetherThatWorked(string? ignores, string ending)
    {
        var host = new FakeHost(Lab1) { Ignores = ignores };

        var (result, _) = await RunAsync(HostNetworkPlanner.CreateSwitch(View(Lab1), Office), Services(host, connection: new FakeConnection(host, false)));

        Assert.EndsWith(ending, result.Error);
        Assert.Equal(["CreateSwitch", "RemoveSwitch"], host.Operations);
        Assert.Equal(ignores is null, host.Now.Switches.All(s => s.Name != "office"));
        if (ignores is null) Assert.Equal(Lab1.Routes, host.Now.Routes);
    }

    [Fact]
    public async Task WhenTheConnectionComesBackInTime_TheChangeStays()
    {
        var host = new FakeHost(Lab1);

        var (result, _) = await RunAsync(RiskyRoute(), Services(host, connection: new FakeConnection(host, false, false, true)) with { ConnectionTime = TimeSpan.FromSeconds(30) });

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["SetRoute"], host.Operations);
    }

    [Theory]
    [InlineData(1, "so the change was undone.")]
    [InlineData(2, "and undoing the change failed: The parameter is incorrect.")]
    public async Task AFailedChangeThatCutTheHostOff_IsUndoneToo_AndTheMessageGivesEveryReason(int failures, string ending)
    {
        var host = new FakeHost(Lab1) { Failures = failures };

        var (result, _) = await RunAsync(RiskyRoute(), Services(host, connection: new FakeConnection(host, false)));

        Assert.StartsWith("The parameter is incorrect. The network connection of this host did not come back", result.Error);
        Assert.EndsWith(ending, result.Error);
        Assert.Equal(Lab1.Routes, host.Now.Routes);
    }

    [Fact]
    public async Task WhenAPromisedUndoCouldNotWork_ThePlanStopsBeforeItsFirstStep()
    {
        var host = new FakeHost(Lab1);
        var part = HostNetworkPlanner.ShareNat(Lab1, P("192.168.100.0/24")).Then(RiskyRoute());

        var (result, _) = await RunAsync(part, Services(host, connection: new FakeConnection(host) { IsDown = true }));

        Assert.Equal(PlanOutcome.Failed, result.Outcome);
        Assert.StartsWith("Neither the router nor a DNS server of this host answers a test.", result.Error);
        Assert.Empty(host.Operations);
    }

    [Fact]
    public async Task WhenTheConnectionFailsBeforeTheRiskyStep_ThatStepIsNotMade()
    {
        var host = new FakeHost(Lab1);
        var part = HostNetworkPlanner.ShareNat(Lab1, P("192.168.100.0/24")).Then(RiskyRoute());

        var (result, _) = await RunAsync(part, Services(host, connection: new FakeConnection(host, false)));

        Assert.EndsWith("It was not made.", result.Error);
        Assert.Equal(["SetNat"], host.Operations);
    }

    [Fact]
    public async Task WhenTheReviewSaidThatNothingIsUndone_TheChangeIsMadeWithoutAWorkingTest()
    {
        var host = new FakeHost(Lab1);
        var part = HostNetworkPlanner.SetRoute(Lab1 with { Connection = new ConnectionTest(false, false) }, P("0.0.0.0/0"), A("192.168.100.4"), metric: 1);

        var (result, _) = await RunAsync(part, Services(host, connection: new FakeConnection(host) { IsDown = true }));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["SetRoute"], host.Operations);
    }

    [Fact]
    public async Task ARiskThatTheReviewDidNotName_NeedsANewReview()
    {
        // The user connected after the plan was made.
        var part = HostNetworkPlanner.SetRoute(Lab1, P("10.0.0.0/8"), A("192.168.100.4"));
        var host = new FakeHost(Lab1.WithPeer("10.7.0.21", remoteDesktop: true));

        var (result, _) = await RunAsync(part, Services(host));

        Assert.True(result.NeedsNewPlan);
        Assert.Empty(host.Operations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARemoteUserWhoseSessionEnds_GetsTheChangeUndone_AlthoughTheRouterStillAnswers(bool sessionEnds)
    {
        // Windows lists the dead connection for a while. The PC of the user answers no test, as most do not.
        var now = Lab1.WithPeer("10.7.0.21", remoteDesktop: true);
        var host = new FakeHost(now) { RemoteUserIsLostAfter = sessionEnds ? TimeSpan.FromMilliseconds(40) : null };

        var (result, _) = await RunAsync(HostNetworkPlanner.SetRoute(now, P("10.0.0.0/8"), A("192.168.100.4")), Services(host));

        Assert.Equal(!sessionEnds, result.Succeeded);
        Assert.Equal(sessionEnds ? 2 : 1, host.Operations.Count);
        Assert.Equal(!sessionEnds, host.Now.Routes.Any(r => r.Destination == P("10.0.0.0/8")));
        if (sessionEnds) Assert.StartsWith("The Remote Desktop session from 10.7.0.21 did not come back", result.Error);
    }

    /// <summary>This host in the cloud: nothing on it tells from where its user comes.</summary>
    private static readonly HostNetwork CloudPc = Lab1 with
    {
        Platform = new HostPlatform { IsRemoteSession = true }, KnowsRemoteUser = false, Connection = new ConnectionTest(false, false),
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AUserWhoseAddressIsUnknown_GetsTheChangeUndone_WhenTheirSessionEnds(bool sessionEnds)
    {
        // Windows takes a while to notice. Neither the router nor a DNS server answers at any time.
        var host = new FakeHost(CloudPc) { RemoteUserIsLostAfter = sessionEnds ? TimeSpan.FromMilliseconds(40) : null };
        var connection = new FakeConnection(host) { IsDown = true, RemoteUser = () => !host.RemoteUserIsLost };

        var (result, _) = await RunAsync(HostNetworkPlanner.SetRoute(CloudPc, P("10.0.0.0/8"), A("192.168.100.4")), Services(host, connection: connection));

        Assert.Equal(!sessionEnds, result.Succeeded);
        Assert.Equal(!sessionEnds, host.Now.Routes.Any(r => r.Destination == P("10.0.0.0/8")));
        if (sessionEnds) Assert.StartsWith("Your remote session did not come back within", result.Error);
    }

    [Fact]
    public async Task AUserWhoLeftBeforeTheRiskyStep_FindsItNotMade()
    {
        // They closed their session while an earlier step ran.
        var host = new FakeHost(CloudPc);
        var part = HostNetworkPlanner.ShareNat(CloudPc, P("192.168.100.0/24")).Then(HostNetworkPlanner.SetRoute(CloudPc, P("10.0.0.0/8"), A("192.168.100.4")));

        var (result, _) = await RunAsync(part, Services(host, connection: new FakeConnection(host) { RemoteUser = () => host.Operations.Count == 0 }));

        Assert.StartsWith("Nobody is connected to the session", result.Error);
        Assert.Equal(["SetNat"], host.Operations);
    }

    [Theory]
    [InlineData(false, false, 0, "It was not made.")] // it does not answer before the change
    [InlineData(true, false, 2, "so the change was undone.")] // the lab router leads nowhere
    [InlineData(true, true, 1, null)] // the lab router passes the packets on
    public async Task AServerThatTheRouteCovers_HasToAnswerBeforeAndAfterTheChange(bool before, bool after, int operations, string? error)
    {
        var now = Lab1.WithPeer("10.8.0.5", port: 445).WithPeer("10.9.0.9");
        var host = new FakeHost(now);
        var connection = new FakeConnection(host)
        {
            Answers = p => p.IsServer && (host.Now.FindRouteTo(p.Address)!.Destination.Length == 0 ? before : after),
        };

        var (result, _) = await RunAsync(HostNetworkPlanner.SetRoute(now, P("10.0.0.0/8"), A("192.168.100.4")), Services(host, connection: connection));

        Assert.Equal(operations, host.Operations.Count);
        Assert.Equal(error is null, result.Succeeded);
        if (error is not null)
        {
            Assert.Contains("The connection with 10.8.0.5".ToLowerInvariant(), result.Error!.ToLowerInvariant());
            Assert.EndsWith(error, result.Error);
        }
    }

    [Theory]
    [InlineData("10.8.0.5", 445, "The connection with 10.8.0.5 did not come back", 2)]
    [InlineData("10.7.0.21", null, "The Remote Desktop user at 10.7.0.21 is not connected any more.", 0)]
    public async Task AConnectionThatEndedAfterTheReview_IsStillUnderItsPromise(string address, int? port, string error, int operations)
    {
        var part = HostNetworkPlanner.SetRoute(Lab1.WithPeer(address, port, remoteDesktop: port is null), P("10.0.0.0/8"), A("192.168.100.4"));

        // Closed by the other side, or dropped for a moment. Nothing on the host shows it now.
        var host = new FakeHost(Lab1);
        var connection = new FakeConnection(host) { Answers = p => host.Now.FindRouteTo(p.Address)!.IsDefault };

        var (result, _) = await RunAsync(part, Services(host, connection: connection));

        Assert.StartsWith(error, result.Error);
        Assert.Equal(operations, host.Operations.Count);
        Assert.Equal(Lab1.Routes, host.Now.Routes);
    }

    [Fact]
    public async Task ARouterThatIsOff_StopsTheChange_BecauseTheLossWouldComeWhenItStarts()
    {
        var now = Lab1.WithPeer("10.7.0.21", remoteDesktop: true);
        var route = HostNetworkPlanner.SetRoute(now, P("10.0.0.0/8"), A("192.168.100.4"));
        Assert.EndsWith("192.168.100.4 has to answer for that. If it does not, the change is not made.", route.Warnings[^1]);

        var host = new FakeHost(now);
        var (result, _) = await RunAsync(route, Services(host, connection: new FakeConnection(host) { IsThere = _ => false }));

        Assert.StartsWith("192.168.100.4 does not answer.", result.Error);
        Assert.Empty(host.Operations);

        // An earlier step of the plan can start it.
        host = new FakeHost(now);
        (result, _) = await RunAsync(HostNetworkPlanner.ShareNat(now, P("192.168.100.0/24")).Then(route),
            Services(host, connection: new FakeConnection(host) { IsThere = _ => host.Operations.Count > 0 }));

        Assert.True(result.Succeeded, result.Error);
    }

    [Theory]
    [InlineData(1, false)] // Windows prefers it, and will use it when it starts
    [InlineData(500, true)]
    public async Task ANewDefaultRouterThatIsOff_CountsAsALoss_WhenWindowsPrefersIt(int metric, bool stays)
    {
        var now = Lab1 with { Routes = Lab1.Routes.Select(r => r.IsDefault ? r with { Metric = 100 } : r).ToList() };
        var host = new FakeHost(now);

        var (result, _) = await RunAsync(HostNetworkPlanner.SetRoute(now, P("0.0.0.0/0"), A("192.168.100.4"), metric: metric),
            Services(host, connection: new FakeConnection(host) { IsThere = a => a == A("192.168.1.1") }));

        Assert.Equal(stays, result.Succeeded);
        Assert.Equal(stays, host.Now.Routes.Count(r => r.IsDefault) == 2);
        if (!stays) Assert.StartsWith("The connection with the router 192.168.100.4 did not come back", result.Error);
    }

    [Theory]
    [InlineData(true, false, true, false, true)]
    [InlineData(true, true, true, false, false)] // the router answers, but names no longer resolve
    [InlineData(false, true, true, true, true)]
    [InlineData(true, false, false, true, false)]
    public void AConnectionIsAsGoodAsBefore_WhenEverythingThatAnsweredStillDoes(bool gatewayBefore, bool dnsBefore, bool gateway, bool dns, bool expected) =>
        Assert.Equal(expected, new ConnectionTest(gateway, dns).IsAsGoodAs(new ConnectionTest(gatewayBefore, dnsBefore)));

    [Fact]
    public async Task ADnsServerThatRefusesTheQuery_StillShowsThatTheConnectionWorks()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var answering = Task.Run(async () =>
        {
            var query = await server.ReceiveAsync();
            byte[] refused = [query.Buffer[0], query.Buffer[1], 0x81, 0x05, .. query.Buffer[4..]];
            await server.SendAsync(refused, query.RemoteEndPoint);
        });

        Assert.True(await HostConnection.AnswersDnsAsync((IPEndPoint)server.Client.LocalEndPoint!, CancellationToken.None));
        await answering;

        // The same server, now silent.
        Assert.False(await HostConnection.AnswersDnsAsync((IPEndPoint)server.Client.LocalEndPoint!, CancellationToken.None));
    }

    // ---- in the plan of another feature ----

    /// <summary>How the executor of another feature uses the network steps.</summary>
    private sealed class LinkExecutor(NetworkStepServices services) : IPlanExecutor
    {
        private NetworkStepExecutor? _network;
        private bool _gatewayExists;

        public sealed record Payload(string Link, IReadOnlyDictionary<string, NetworkChange> Network);

        public Task PrepareAsync(PlanContext context, CancellationToken cancellationToken)
        {
            _network = new NetworkStepExecutor(context.GetPayload<Payload>().Network, services);
            return _network.PrepareAsync(cancellationToken);
        }

        public Task<StepCheck> CheckAsync(ChangeStep step, PlanContext context, CancellationToken cancellationToken) =>
            _network!.Handles(step) ? _network.CheckAsync(step, cancellationToken)
            : Task.FromResult(_gatewayExists ? StepCheck.Applied() : StepCheck.NotApplied());

        public Task ApplyAsync(ChangeStep step, StepCheck check, PlanContext context, CancellationToken cancellationToken)
        {
            if (_network!.Handles(step)) return _network.ApplyAsync(step, context, cancellationToken);
            _gatewayExists = true;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AnotherFeature_RunsNatRouteAndNameRuleAsStepsOfItsOwnPlan()
    {
        var host = new FakeHost(Lab1);
        var network = HostNetworkPlanner.ShareNat(host.Now, P("192.168.100.0/24"))
            .Then(HostNetworkPlanner.SetRoute(host.Now, P("10.1.0.0/16"), A("192.168.100.4")))
            .Then(HostNetworkPlanner.SetNameRule(host.Now, "contoso.com", [A("192.168.100.10")]));

        var plan = HostNetworkPlan.Create("Link lab1", network) with
        {
            Kind = "hybrid.link",
            Scope = "hybrid:lab1",
            Areas = [CapabilityArea.Hybrid, CapabilityArea.Network],
            Steps =
            [
                new ChangeStep
                {
                    Id = "gateway", Action = ChangeAction.Create, Resource = new PlanResource("VPN gateway", "gw"), Title = "Create the gateway",
                    IsDestructive = false, IsReversible = true,
                },
                .. network.Steps,
            ],
            Payload = PlanJson.ToElement(new LinkExecutor.Payload("lab1", network.Changes)),
        };

        // As the job reads it: from the request file.
        plan = PlanJson.FromElement<ChangePlan>(PlanJson.ToElement(plan));
        var (result, _) = await RunAsync(plan, new LinkExecutor(Services(host)));

        Assert.True(result.Succeeded, result.Error);
        Assert.All(result.Steps, s => Assert.Equal(StepStatus.Applied, s.Status));
        Assert.Equal(["SetNat", "SetRoute", "SetNameRule"], host.Operations);
        Assert.True(Assert.Single(host.Now.NameRules).IsOurs);
    }
}
