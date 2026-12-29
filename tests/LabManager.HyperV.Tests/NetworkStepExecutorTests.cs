using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LabManager.Core.Capabilities;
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

        /// <summary>How many scripts report a failure, after they changed the host.</summary>
        public int Failures { get; set; }

        public Task<HostNetwork> ReadAsync(HostNetworkParts parts, CancellationToken cancellationToken = default) =>
            Task.FromResult(Now with { Parts = parts });

        public Task<HyperVProcessOutput> RunAsync(HyperVInvocation invocation, CancellationToken cancellationToken)
        {
            Assert.False(cancellationToken.CanBeCanceled, "A change that has started must not be stopped half way.");
            Operations.Add(invocation.Operation);

            using var json = JsonDocument.Parse(invocation.ParametersJson);
            Apply(invocation.Operation, json.RootElement);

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
                    };
                    if (Has(p, "Create")) Now = Now.WithNat(Text(p.GetProperty("Create"), "Name"), Text(p.GetProperty("Create"), "Range"));
                    Now = Now with { PortMappings = [.. Now.PortMappings, .. p.GetProperty("Mappings").EnumerateArray().Select(ToMapping)] };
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

                default:
                    throw new InvalidOperationException(operation);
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

    /// <summary>Answers each test with the next result, and then with the last one again.</summary>
    private sealed class ScriptedConnection(params bool[] answers) : IHostConnection
    {
        private int _next;

        public Task<ConnectionTest> TestAsync(HostNetwork now, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConnectionTest(answers[Math.Min(_next++, answers.Length - 1)], Dns: false));
    }

    private sealed class FullAccess : IAccessPolicy
    {
        public AccessLevel GetLevel(CapabilityArea area) => AccessLevel.Manage;
        public event EventHandler<AccessLevelChangedEventArgs>? Changed { add { } remove { } }
    }

    private static NetworkStepServices Services(FakeHost host, IHostNetworkLock? hostLock = null, IHostConnection? connection = null) => new()
    {
        Reader = host,
        Runner = host,
        Lock = hostLock ?? new FreeLock(),
        Connection = connection ?? new ScriptedConnection(true),
        SettleTime = TimeSpan.FromMilliseconds(50),
        ConnectionTime = TimeSpan.FromMilliseconds(80),
        PollInterval = TimeSpan.FromMilliseconds(5),
    };

    private static async Task<(PlanResult Result, List<PlanEvent> Events)> RunAsync(ChangePlan plan, IPlanExecutor executor)
    {
        var events = new List<PlanEvent>();
        var result = await new PlanRunner(new FullAccess()).RunAsync(
            plan, new PlanApproval(plan.Id, plan.ConfirmationName), executor, onEvent: events.Add);
        return (result, events);
    }

    private static Task<(PlanResult Result, List<PlanEvent> Events)> RunAsync(NetworkPlanPart part, NetworkStepServices services) =>
        RunAsync(HostNetworkPlan.Create("Test", part), new HostNetworkPlanExecutor(services));

    // ---- applying ----

    [Fact]
    public async Task ASharedNatNetwork_ReplacesTheOneOfTheLab_AndASecondRunChangesNothing()
    {
        var host = new FakeHost(Lab1.WithNat("lab1", "192.168.100.0/24", Port(8080, "192.168.100.40", 80)));
        var part = HostNetworkPlanner.ShareNat(host.Now, P("192.168.101.0/24"));

        var (first, _) = await RunAsync(part, Services(host));

        Assert.True(first.Succeeded, first.Error);
        Assert.Equal([new NatNetwork { Name = NatChange.SharedName, Range = P("192.168.100.0/23") }], host.Now.NatNetworks);
        Assert.Equal(8080, Assert.Single(host.Now.PortMappings).ExternalPort);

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

        var (result, _) = await RunAsync(RiskyRoute(), Services(host, connection: new ScriptedConnection(true, false)));

        Assert.Equal(PlanOutcome.Failed, result.Outcome);
        Assert.Contains("lost its network connection", result.Error);
        Assert.Contains("the change was undone", result.Error);
        Assert.Equal(Lab1.Routes, host.Now.Routes);
        Assert.Equal(["SetRoute", "SetRoute"], host.Operations);
    }

    [Fact]
    public async Task WhenTheConnectionComesBackInTime_TheChangeStays()
    {
        var host = new FakeHost(Lab1);

        var (result, _) = await RunAsync(RiskyRoute(), Services(host, connection: new ScriptedConnection(true, false, false, true)));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["SetRoute"], host.Operations);
    }

    [Theory]
    [InlineData(1, "so the change was undone.")]
    [InlineData(2, "and undoing the change failed: The parameter is incorrect.")]
    public async Task AFailedChangeThatCutTheHostOff_IsUndoneToo_AndTheMessageGivesEveryReason(int failures, string ending)
    {
        var host = new FakeHost(Lab1) { Failures = failures };

        var (result, _) = await RunAsync(RiskyRoute(), Services(host, connection: new ScriptedConnection(true, false)));

        Assert.StartsWith("The parameter is incorrect. This host lost its network connection", result.Error);
        Assert.EndsWith(ending, result.Error);
        Assert.Equal(Lab1.Routes, host.Now.Routes);
    }

    [Fact]
    public async Task WhenNothingAnsweredBefore_ALostConnectionCannotBeSeen_SoTheChangeStaysWithAWarning()
    {
        var host = new FakeHost(Lab1);

        var (result, events) = await RunAsync(RiskyRoute(), Services(host, connection: new ScriptedConnection(false)));

        Assert.True(result.Succeeded, result.Error);
        Assert.Contains("would not be undone", Assert.Single(events.OfType<PlanEvent.Log>(), l => l.Level == PlanLogLevel.Warning).Message);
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
            return Task.CompletedTask;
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
