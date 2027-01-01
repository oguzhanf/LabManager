using System.Text.Json.Nodes;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Core.Tests;
using LabManager.HyperV.Guest;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Plans;
using LabManager.Hybrid.Storage;
using static LabManager.Core.Tests.SampleNetwork;
using static LabManager.Hybrid.Tests.SampleLink;

namespace LabManager.Hybrid.Tests;

public class LinkPlanExecutorTests : IDisposable
{
    private readonly SimulatedWorld _world = new();
    private readonly string _routes = $"routes:{Dc.Id:N}";

    public void Dispose() => _world.Dispose();

    private ArmSimulator Arm => _world.Azure.Arm;

    private static IEnumerable<string> StepsWith(PlanResult result, StepStatus status) => result.Steps.Where(s => s.Status == status).Select(s => s.StepId);

    // ---- creating ----

    [Fact]
    public async Task ANewLink_ComesUp_AndThenNothingIsLeftToDo()
    {
        var plan = await _world.PlanAsync(Link);

        var result = await _world.RunAsync(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.All(result.Steps, s => Assert.Equal(StepStatus.Applied, s.Status));

        var facts = await _world.ReadAsync(Link);
        Assert.True(facts.Connection.Value!.IsConnected);
        Assert.True(facts.Machine.Value!.FindInterface("Azure-hub")!.IsConnected);
        Assert.Equal(["10.0.0.0/16:100"], _world.Gateway.Interfaces["Azure-hub"].Routes);
        Assert.Equal("192.168.100.4", _world.Dc.Routes["10.0.0.0/16"]);

        // The same comparison that made the plan now finds both ends as wanted, and what was made is known and marked.
        Assert.False((await _world.PlanAsync(Link)).HasChanges);
        foreach (var id in new[] { Hub.Gateway, Hub.PublicIp, Hub.LocalGateway, Hub.Connection })
        {
            Assert.True(_world.Links[Link.Id].Owns(OwnedKind.AzureResource, id));
            Assert.Equal("lab1 to hub", (string?)Arm[id]!["tags"]![LinkTags.Name]);
        }
    }

    [Fact]
    public async Task TheKey_ReachesBothEndsAndNothingElse()
    {
        Assert.True((await _world.RunAsync(await _world.PlanAsync(Link))).Succeeded);

        var key = Arm.Keys[Hub.Connection];
        Assert.Equal(key, _world.Gateway.Interfaces["Azure-hub"].Key);
        Assert.Null(SharedKeys.FindProblem(key));

        // Not in the plan, the results, the log, or what scripts got as input. In Azure only where it belongs.
        Assert.DoesNotContain(key, _world.Seen.ToString());
        Assert.Equal(Hub.Connection, Assert.Single(Arm.Bodies, b => b.Body.Contains(key)).Path);
    }

    [Fact]
    public async Task AnEnteredKey_IsUsed_AndABadOneStopsThePlanBeforeAnythingChanges()
    {
        var plan = await _world.PlanAsync(Link, key: KeySource.Entered);

        var refused = await _world.RunAsync(plan, "Somepass1");
        Assert.Contains("built-in key", refused.Error);
        Assert.All(refused.Steps, s => Assert.Equal(StepStatus.NotRun, s.Status));
        Assert.Empty(_world.Links);

        Assert.True((await _world.RunAsync(plan, "an!entered$key#of%16")).Succeeded);
        Assert.Equal("an!entered$key#of%16", Arm.Keys[Hub.Connection]);
        Assert.DoesNotContain("an!entered$key#of%16", _world.Seen.ToString());
    }

    [Fact]
    public async Task AWayOutThroughTheHost_IsMade_AndTriedBeforeAzureCostsMoney()
    {
        _world.Network = Host.WithSwitch("lab1", "192.168.100.1/24");
        _world.Gateway.DefaultGateway = null;
        var wanted = Link with { HyperV = Link.HyperV with { PublicEndpoint = Link.HyperV.PublicEndpoint with { Source = PublicAddressSource.Host } } };
        var plan = await _world.PlanAsync(wanted);

        // The machine leaves with another address than this host does.
        _world.PublicAddress = "198.51.100.99";
        var stopped = await _world.RunAsync(plan);
        Assert.True(stopped.NeedsNewPlan);
        Assert.Contains("198.51.100.99", stopped.Error);
        Assert.Empty(Arm.Changes);

        _world.PublicAddress = "198.51.100.7";
        var result = await _world.RunAsync(plan);
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("192.168.100.1", _world.Gateway.DefaultGateway);
        Assert.Contains("host SetNat", _world.Scripts);
    }

    [Fact]
    public async Task AHostWithoutAnAddressInTheLab_BecomesItsRouter()
    {
        _world.Network = Host.WithSwitch("lab1", null);
        _world.Gateway.DefaultGateway = null;
        var wanted = Link with { HostUsesLink = true, HyperV = Link.HyperV with { PublicEndpoint = Link.HyperV.PublicEndpoint with { Source = PublicAddressSource.Host } } };

        var result = await _world.RunAsync(await _world.PlanAsync(wanted));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["host SetIpv4", "host SetNat", "host SetRoute"], _world.Scripts.Where(s => s.StartsWith("host")));
        Assert.Equal("192.168.100.1", _world.Gateway.DefaultGateway);
        Assert.Equal(GatewayMachine, _world.Network.Routes.Single(r => r.Destination == AzureRange).NextHop);
        Assert.False((await _world.PlanAsync(wanted)).HasChanges);
    }

    [Fact]
    public async Task AConnectionThatStandsAgainstTheHostsOwnRoute_LeavesItForLater_AndTheLinkIsUp()
    {
        var wanted = Link with { HostUsesLink = true };
        var plan = await _world.PlanAsync(wanted);

        // While Azure creates the gateway, this host opens a connection to an address that the route would take away.
        var result = await _world.RunAsync(plan, onEvent: e =>
        {
            if (e is PlanEvent.StepStarted { Step.Id: "azure:gateway" }) _world.Network = _world.Network.WithPeer("10.0.9.9", port: 445);
        });

        Assert.True(result.Succeeded, result.Error);
        Assert.StartsWith("Still to do. This change can interrupt a connection", result.Steps.Single(s => s.StepId == "route:10.0.0.0/16").Message);
        Assert.DoesNotContain("host SetRoute", _world.Scripts);

        var diagnosis = LinkDiagnoser.Diagnose(wanted, await _world.ReadAsync(wanted));
        Assert.True(diagnosis.IsConnected);
        Assert.Null(diagnosis.Cause);
        Assert.Equal((CheckResult.Warning, LinkAspects.Host), diagnosis.Checks.Where(c => c.Id == "this-host").Select(c => (c.Result, c.Repair)).Single());

        _world.Network = _world.Network with { Peers = [] };
        Assert.True((await _world.RunAsync(await _world.PlanAsync(wanted, LinkAspects.Host))).Succeeded);
        Assert.Contains("host SetRoute", _world.Scripts);
    }

    [Theory]
    [InlineData("the user leaves while Azure creates the gateway", "Nobody is connected to the session", 0)]
    [InlineData("the host loses its network and gets it back by undoing the route", "so the change was undone", 2)]
    public async Task TheHostsOwnRouteThatCannotStay_IsLeftForLater_WhenTheHostIsAsItWas(string what, string reason, int changes)
    {
        var plan = await PlanWithRiskyRouteAsync();
        _world.RemoteUserIsThere = true;
        _world.BeforeScript = script => { if (changes > 0 && script == "host SetRoute") _world.HostNetworkAnswers = false; };

        var result = await _world.RunAsync(plan, onEvent: e => { if (changes == 0 && e is PlanEvent.StepStarted { Step.Id: "azure:gateway" }) _world.RemoteUserIsThere = false; });

        Assert.True(result.Succeeded, $"{what}: {result.Error}");
        Assert.Contains(reason, result.Steps.Single(s => s.StepId == "route:10.0.0.0/16").Message);
        Assert.Equal(changes, _world.Scripts.Count(s => s == "host SetRoute"));
        Assert.DoesNotContain(_world.Network.Routes, r => r.Destination == AzureRange);
        Assert.True(_world.Gateway.Interfaces["Azure-hub"].IsConnected);
    }

    [Fact]
    public async Task ARouteOfTheHostThatCouldNotBeUndone_FailsTheJob()
    {
        var plan = await PlanWithRiskyRouteAsync();
        _world.BeforeScript = script =>
        {
            if (script != "host SetRoute") return;
            if (!_world.HostNetworkAnswers) throw new InvalidOperationException("Windows did not answer in time.");
            _world.HostNetworkAnswers = false;
        };

        var result = await _world.RunAsync(plan);

        Assert.Contains("undoing the change failed: Windows did not answer in time.", result.Error);
        Assert.Equal(["route:10.0.0.0/16"], StepsWith(result, StepStatus.Failed));
        Assert.Contains(_world.Network.Routes, r => r.Destination == AzureRange);
    }

    /// <summary>The new route takes a connection of this host along, and the review promises to undo it if that is lost.</summary>
    private async Task<ChangePlan> PlanWithRiskyRouteAsync()
    {
        _world.Network = _world.Network.WithPeer("10.0.9.9", port: 445) with { Connection = new ConnectionTest(true, true) };
        var plan = await _world.PlanAsync(Link with { HostUsesLink = true });
        Assert.Contains(plan.Warnings, w => w.Contains("the change is undone"));
        return plan;
    }

    [Fact]
    public async Task APromiseToUndoThatCannotBeKept_StopsThePlanBeforeTheGatewayIsCreated()
    {
        var plan = await PlanWithRiskyRouteAsync();

        _world.HostNetworkAnswers = false;
        var result = await _world.RunAsync(plan);

        Assert.Contains("the change could not be undone. It was not made.", result.Error);
        Assert.Empty(Arm.Changes);
        Assert.Empty(_world.Links);
    }

    [Fact]
    public async Task AMachineThatRestarts_IsWaitedFor()
    {
        _world.Gateway.RoleNeedsRestart = true;
        _world.Gateway.LooksUntilInstalled = 3;
        var isDown = 0;
        _world.BeforeScript = script =>
        {
            if (script == "lab1-GW1 Restart") isDown = 3;
            else if (isDown > 0 && isDown-- > 0) throw new GuestException(GuestErrorCode.VmNotRunning, "It does not answer.");
        };

        var result = await _world.RunAsync(await _world.PlanAsync(Link));

        Assert.True(result.Succeeded, result.Error);
        Assert.Single(_world.Scripts, s => s == "lab1-GW1 Restart");
    }

    [Fact]
    public async Task AnInstallationThatWindowsUndoes_IsMadeAgain()
    {
        (_world.Gateway.RoleNeedsRestart, _world.Gateway.LooksUntilInstalled, _world.Gateway.UndoesInstallation) = (true, 2, true);

        var result = await _world.RunAsync(await _world.PlanAsync(Link));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, _world.Scripts.Count(s => s == "lab1-GW1 Restart"));
    }

    /// <summary>Windows in the gateway machine crashes when it runs this script, and does not answer for a while.</summary>
    private void CrashDuring(string script, int times = 1)
    {
        var silent = 0;
        _world.BeforeScript = now =>
        {
            if (silent > 0 && silent-- > 0) throw new GuestException(GuestErrorCode.JustStarted, "It has just started.");
            if (now != $"lab1-GW1 {script}" || times-- <= 0) return;
            silent = 3;
            throw new GuestException(GuestErrorCode.ScriptFailed, "A remote session might have ended.");
        };
    }

    [Theory]
    [InlineData("TurnOnSiteToSite")]
    [InlineData("SetInterface")]
    [InlineData("ReadGateway")]
    public async Task AMachineThatCrashesDuringAStep_IsWaitedFor_AndTheStepIsDoneAgain(string during)
    {
        var plan = await _world.PlanAsync(Link);
        var warnings = new List<string>();
        CrashDuring(during);

        var result = await _world.RunAsync(plan, onEvent: e => { if (e is PlanEvent.Log { Level: PlanLogLevel.Warning } line) warnings.Add(line.Message); });

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["'lab1-GW1' stopped answering. The plan goes on when it is back."], warnings);
        Assert.True(_world.Gateway.Interfaces["Azure-hub"].IsConnected);
    }

    [Fact]
    public async Task AMachineThatCrashesEachTime_StopsThePlan()
    {
        var plan = await _world.PlanAsync(Link);
        CrashDuring("TurnOnSiteToSite", times: 2);

        Assert.StartsWith("'lab1-GW1' stopped answering twice during this step.", (await _world.RunAsync(plan)).Error);
    }

    [Fact]
    public async Task AMachineThatSomebodyTurnsOffDuringAStep_IsNotWaitedFor()
    {
        var plan = await _world.PlanAsync(Link);
        var isOff = false;
        _world.BeforeScript = script =>
        {
            if (isOff) throw new GuestException(GuestErrorCode.VmNotRunning, "'lab1-GW1' cannot be reached. The VM is Off.");
            if (script != "lab1-GW1 TurnOnSiteToSite") return;
            isOff = true;
            throw new GuestException(GuestErrorCode.ScriptFailed, "A remote session might have ended.");
        };

        Assert.Equal("'lab1-GW1' cannot be reached. The VM is Off.", (await _world.RunAsync(plan)).Error);
    }

    [Fact]
    public async Task ARouterOfAutomatedLab_IsSetUpForTunnelsFirst()
    {
        (_world.Gateway.HasVpnRole, _world.Gateway.HasSiteToSite, _world.Gateway.LacksTunnelPorts) = (true, true, true);
        var plan = await _world.PlanAsync(Link);
        Assert.Contains(plan.Warnings, w => w.Contains("nothing gets through this machine during that time"));

        var result = await _world.RunAsync(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.False((await _world.PlanAsync(Link)).HasChanges);
    }

    [Fact]
    public async Task ASecondLab_JoinsThroughANewAdapterOfTheGatewayMachine()
    {
        await _world.LinkedAsync();
        var client = new SimulatedMachine(new MachineRef(Guid.NewGuid(), "lab2-SRV1", "lab2"), IdOf("switch lab2"), "192.168.110.10/24") { DefaultGateway = "192.168.110.1" };
        _world.Machines.Add(client);
        _world.Network = _world.Network.WithSwitch("lab2", "192.168.110.1/24");
        var wanted = Link with { Labs = ["lab1", "lab2"], HyperV = Link.HyperV with { Networks = [LabRange, P("192.168.110.0/24")] } };

        var result = await _world.RunAsync(await _world.PlanAsync(wanted));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["192.168.110.253/24"], _world.Gateway.Adapters[1].Addresses);
        Assert.Equal("192.168.110.253", client.Routes["10.0.0.0/16"]);
        Assert.Equal([LabRange, P("192.168.110.0/24")], (await _world.ReadAsync(wanted)).LocalGateway.Value!.Networks);
        Assert.False((await _world.PlanAsync(wanted)).HasChanges);
    }

    private const string DnsServer = $"/subscriptions/{SimulatedAzure.SubscriptionId}/resourceGroups/rg-hub/providers/Microsoft.Compute/virtualMachines/dns1";

    /// <summary>The sample link with a forwarder for the lab's names on a DNS server in Azure.</summary>
    private LinkDefinition WithNamesInAzure()
    {
        Arm.Add("Microsoft.Compute/virtualMachines", "dns1", """{ "location": "westeurope", "properties": {} }""");
        return Link with { Names = new NameResolution { Azure = [new AzureForwarder(DnsServer, "lab1.contoso.com", [A("192.168.100.10")])] } };
    }

    [Fact]
    public async Task NamesInBothDirections_AreSetInTheLabAndInAzure()
    {
        Arm.Add("networkInterfaces", "nic-web1", $$"""
            { "location": "westeurope", "properties": { "ipConfigurations": [ { "name": "ipconfig1", "properties": { "privateIPAddress": "10.0.1.4", "subnet": { "id": "{{Hub.Network}}/subnets/machines" } } } ] } }
            """);
        var adapter = SimulatedAzure.Id("networkInterfaces", "nic-web1");
        var wanted = WithNamesInAzure();
        wanted = wanted with { Names = wanted.Names with { Lab = [new LabForwarder(Dc, "azure.contoso.com", [A("10.0.1.5")])], AzureAdapters = [new AzureAdapterDns(adapter, [A("192.168.100.10")])] } };

        var result = await _world.RunAsync(await _world.PlanAsync(wanted));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["10.0.1.5"], _world.Dc.Forwarders["azure.contoso.com"]);
        Assert.Equal(["192.168.100.10"], _world.AzureForwarders["lab1.contoso.com"]);

        // Azure's own DNS stays as the last one, so the machine can still resolve names when the tunnel is down.
        Assert.Equal(["192.168.100.10", "168.63.129.16"], Arm[adapter]!["properties"]!["dnsSettings"]!["dnsServers"]!.AsArray().Select(s => (string)s!));
        Assert.False((await _world.PlanAsync(wanted)).HasChanges);
    }

    [Fact]
    public async Task AForwarderInAzureThatSomethingElseSet_IsNeitherReplacedNorRemoved()
    {
        var wanted = WithNamesInAzure();
        _world.AzureForwarders["lab1.contoso.com"] = ["10.0.1.77"];
        var plan = await _world.PlanAsync(wanted);

        // Only the job can look into the machine, and it does so before a gateway costs money.
        var refused = await _world.RunAsync(plan);
        Assert.Contains("'dns1' in Azure already forwards names in lab1.contoso.com to 10.0.1.77", refused.Error);
        Assert.All(refused.Steps, s => Assert.Equal(StepStatus.NotRun, s.Status));

        // The one that is there does what the link needs. It is not the link's, so it stays when the link goes.
        _world.AzureForwarders["lab1.contoso.com"] = ["192.168.100.10"];
        Assert.True((await _world.RunAsync(plan)).Succeeded);
        Assert.DoesNotContain(_world.Links[Link.Id].Owned, o => o.Kind == OwnedKind.AzureForwarder);
        Assert.True((await _world.RunAsync(await _world.PlanRemovalAsync(Link.Id))).Succeeded);
        Assert.Equal(["192.168.100.10"], _world.AzureForwarders["lab1.contoso.com"]);

        // This time the link makes it, and then someone changes it.
        _world.AzureForwarders.Clear();
        Assert.True((await _world.RunAsync(await _world.PlanAsync(wanted))).Succeeded);
        _world.AzureForwarders["lab1.contoso.com"] = ["10.0.1.77"];
        var removed = await _world.RunAsync(await _world.PlanRemovalAsync(Link.Id));
        Assert.True(removed.Succeeded, removed.Error);
        Assert.Equal(["10.0.1.77"], _world.AzureForwarders["lab1.contoso.com"]);
    }

    [Fact]
    public async Task ARangeThatGrowsOrShrinksInAzure_HasExactlyOneRoute()
    {
        await _world.LinkedAsync();

        // The old route covers only half of the larger range, and later all of the smaller one. But it goes in both cases.
        foreach (var range in new[] { "10.0.0.0/15", "10.0.0.0/16" })
        {
            Arm[Hub.Network]!["properties"]!["addressSpace"]!["addressPrefixes"] = new JsonArray(range);

            var result = await _world.RunAsync(await _world.PlanAsync(Link));

            Assert.True(result.Succeeded, result.Error);
            Assert.Equal(new Dictionary<string, string> { [range] = "192.168.100.4" }, _world.Dc.Routes);
            Assert.Equal([$"{range}:100"], _world.Gateway.Interfaces["Azure-hub"].Routes);
        }
    }

    [Fact]
    public async Task ASubnetOfTheGateway_KeepsARouteTableThatAzureSupports()
    {
        await _world.LinkedAsync();
        Arm.Add("networkSecurityGroups", "nsg-all", """{ "location": "westeurope", "properties": {} }""");
        Arm.Add("routeTables", "rt-gateway", """
            { "location": "westeurope", "properties": { "routes": [ { "name": "to-spoke", "properties": { "addressPrefix": "10.9.0.0/16", "nextHopType": "VirtualAppliance", "nextHopIpAddress": "10.0.0.4" } } ] } }
            """);
        JsonObject Subnet() => Arm[Hub.Network]!["properties"]!["subnets"]!.AsArray().Single(s => (string)s!["name"]! == "GatewaySubnet")!["properties"]!.AsObject();
        Subnet()["networkSecurityGroup"] = new JsonObject { ["id"] = SimulatedAzure.Id("networkSecurityGroups", "nsg-all") };
        Subnet()["routeTable"] = new JsonObject { ["id"] = SimulatedAzure.Id("routeTables", "rt-gateway") };

        var result = await _world.RunAsync(await _world.PlanAsync(Link));

        Assert.True(result.Succeeded, result.Error);
        Assert.Null(Subnet()["networkSecurityGroup"]);
        Assert.NotNull(Subnet()["routeTable"]);
    }

    // ---- interruptions ----

    [Fact]
    public async Task ALinkWhosePlanStoppedBehindTheTunnel_IsStillUnfinished_AndGetsTheRest()
    {
        var plan = await _world.PlanAsync(WithNamesInAzure());
        var stopped = await _world.RunAsync(plan, onEvent: e =>
        {
            if (e is PlanEvent.StepStarted { Step.Id: "dns:dns1:lab1.contoso.com" }) Arm.Refuse["dns1/runCommand"] = (System.Net.HttpStatusCode.Conflict, "Conflict", "Another script is running.");
        });
        Assert.Contains("Another script is running.", stopped.Error);
        Arm.Refuse.Clear();

        // Windows dials by itself. So the tunnel is up, and looking at the link finds nothing wrong with it.
        _world.Redial();
        var entry = Assert.Single((await _world.Service.ListAsync(default)).Links);
        Assert.Equal((true, true, "Connected"), (entry.IsUp, entry.IsUnfinished, entry.StatusText));

        var rest = await _world.Service.PlanRepairAsync(entry, null, KeySource.Generated, null, default);
        Assert.Equal("Finish the link 'lab1 to hub'", rest.Title);
        Assert.Equal(["dns:dns1:lab1.contoso.com", "link:done"], rest.Changing());
        Assert.True((await _world.RunAsync(rest)).Succeeded);
        Assert.Equal(["192.168.100.10"], _world.AzureForwarders["lab1.contoso.com"]);
        Assert.False(Assert.Single((await _world.Service.ListAsync(default)).Links).IsUnfinished);
    }

    [Fact]
    public async Task AnUnfinishedLink_IsFinishedWithThePublicAddressOfToday()
    {
        using var cancel = new CancellationTokenSource();
        await _world.RunAsync(await _world.PlanAsync(Link), ct: cancel.Token, onEvent: e => { if (e is PlanEvent.StepStarted { Step.Id: "azure:local-gateway" }) cancel.Cancel(); });
        _world.PublicAddress = "198.51.100.20";
        var entry = Assert.Single((await _world.Service.ListAsync(default)).Links);

        var plan = await _world.Service.PlanFinishAsync(entry, null, default);
        var result = await _world.RunAsync(plan);

        Assert.Empty(plan.Blockers);
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("198.51.100.20", (string?)Arm[Hub.LocalGateway]!["properties"]!["gatewayIpAddress"]);
    }

    [Fact]
    public async Task ACancelledPlan_WaitsForTheGatewayThatAzureKeepsCreating_AndFinishesTheRest()
    {
        var plan = await _world.PlanAsync(Link);
        using var cancel = new CancellationTokenSource();

        var first = await _world.RunAsync(plan, ct: cancel.Token, onEvent: e =>
        {
            if (e is PlanEvent.StepProgress { Step.Id: "azure:gateway" }) cancel.Cancel();
        });
        Assert.Equal(PlanOutcome.Cancelled, first.Outcome);
        Assert.Equal("Updating", (string?)Arm[Hub.Gateway]!["properties"]!["provisioningState"]);

        var second = await _world.RunAsync(plan);

        Assert.True(second.Succeeded, second.Error);
        Assert.Single(Arm.Changes, c => c == "PUT virtualNetworkGateways/vpngw-hub");
        Assert.Equal(["link", "machine:vpn-role", "machine:vpn-service", "azure:gateway-subnet", "azure:public-ip"], StepsWith(second, StepStatus.AlreadyApplied));
    }

    [Fact]
    public async Task ANewPlanForAnUnfinishedLink_WaitsForTheGateway_AndMakesOnlyWhatIsMissing()
    {
        // Azure stays busy for longer than it takes to read both ends again.
        Arm.Looks = 30;
        using var cancel = new CancellationTokenSource();
        await _world.RunAsync(await _world.PlanAsync(Link), ct: cancel.Token, onEvent: e =>
        {
            if (e is PlanEvent.StepProgress { Step.Id: "azure:gateway" }) cancel.Cancel();
        });
        var entry = Assert.Single((await _world.Service.ListAsync(default)).Links);
        Assert.Equal("Azure is creating the gateway", entry.StatusText);

        var plan = await _world.Service.PlanFinishAsync(entry, null, default);
        var result = await _world.RunAsync(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["azure:gateway", "azure:local-gateway", "azure:connection", "machine:interface", "machine:keep-open", _routes, "link:done", "machine:connect"], plan.Changing());
        Assert.Single(Arm.Changes, c => c == "PUT virtualNetworkGateways/vpngw-hub");
        Assert.True(Assert.Single((await _world.Service.ListAsync(default)).Links).IsUp);
    }

    [Fact]
    public async Task ARunThatStoppedAfterTheConnection_GetsItsKeyFromAzure()
    {
        var plan = await _world.PlanAsync(Link);
        _world.BeforeScript = script => { if (script.EndsWith("NewKeyPair")) throw new GuestException(GuestErrorCode.Timeout, "The machine did not answer in time."); };
        Assert.False((await _world.RunAsync(plan)).Succeeded);
        var key = Arm.Keys[Hub.Connection];
        _world.BeforeScript = null;

        var second = await _world.RunAsync(plan);

        Assert.True(second.Succeeded, second.Error);
        Assert.Equal(key, Arm.Keys[Hub.Connection]);
        Assert.Equal(key, _world.Gateway.Interfaces["Azure-hub"].Key);

        // A third run has nothing to do. The tunnel is up, so nobody has to ask for the key again.
        Assert.All((await _world.RunAsync(plan)).Steps, s => Assert.Equal(StepStatus.AlreadyApplied, s.Status));
    }

    [Fact]
    public async Task AGatewayThatAzureCouldNotCreate_IsTriedAgain()
    {
        var plan = await _world.PlanAsync(Link);
        Arm.FailLater["vpngw-hub"] = "There is no capacity in this zone.";
        var first = await _world.RunAsync(plan);
        Assert.Contains("There is no capacity in this zone.", first.Error);
        Assert.Equal(["azure:gateway"], StepsWith(first, StepStatus.Failed));

        Arm.FailLater.Clear();
        Assert.True((await _world.RunAsync(plan)).Succeeded);
    }

    // ---- what others did in the meantime ----

    [Fact]
    public async Task AResourceOfTheSameNameThatSomethingElseMade_IsNotTakenOver()
    {
        var plan = await _world.PlanAsync(Link);
        Arm.Add("publicIPAddresses", "pip-vpngw-hub", """{ "location": "westeurope", "tags": { "lab-manager-link": "another link" }, "properties": {} }""");

        var result = await _world.RunAsync(plan);

        Assert.True(result.NeedsNewPlan);
        Assert.Contains("something else made it", result.Error);
        Assert.Null(Arm[Hub.Gateway]);
    }

    [Fact]
    public async Task APublicAddressThatChangedSinceTheReview_StopsThePlanBeforeAnythingChanges()
    {
        var plan = await _world.PlanAsync(Link);
        _world.PublicAddress = "198.51.100.20";

        var result = await _world.RunAsync(plan);

        Assert.True(result.NeedsNewPlan);
        Assert.Contains("198.51.100.20", result.Error);
        Assert.Empty(Arm.Changes);
        Assert.Empty(_world.Links);
    }

    [Fact]
    public async Task AMachineThatCannotBeReached_StopsThePlanBeforeTheGatewayIsCreated()
    {
        var plan = await _world.PlanAsync(Link);
        _world.Dc.Unreachable = "No credential is stored.";

        var result = await _world.RunAsync(plan);

        Assert.Contains("'lab1-DC1': No credential is stored.", result.Error);
        Assert.Empty(Arm.Changes);
    }

    [Fact]
    public async Task ALinkThatAnotherPlanChanged_IsNotOverwritten()
    {
        await _world.LinkedAsync();
        var plan = await _world.PlanAsync(Link with { Labs = ["lab1", "lab2"] });
        _world.Links[Link.Id] = _world.Links[Link.Id] with { ChangedAt = Now.AddHours(1) };

        Assert.True((await _world.RunAsync(plan)).NeedsNewPlan);
    }

    // ---- repairing ----

    [Fact]
    public async Task ANewPublicAddress_IsToldToAzure_AndTheTunnelDialsAgain()
    {
        await _world.LinkedAsync();
        _world.PublicAddress = "198.51.100.20";
        _world.Gateway.Interfaces["Azure-hub"].IsConnected = false;
        var wanted = Link with { HyperV = Link.HyperV with { PublicEndpoint = new PublicEndpoint { Address = A("198.51.100.20"), Source = PublicAddressSource.Machine } } };

        var result = await _world.RunAsync(await _world.PlanAsync(wanted));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["PUT localNetworkGateways/lgw-lab1"], Arm.Changes);
        Assert.True(_world.Gateway.Interfaces["Azure-hub"].IsConnected);
    }

    [Fact]
    public async Task ANewKey_IsSetOnBothEnds()
    {
        await _world.LinkedAsync();
        Arm.Keys[Hub.Connection] = _world.Gateway.Interfaces["Azure-hub"].Key = "Somepass1";

        var result = await _world.RunAsync(await _world.PlanAsync(Link, LinkAspects.Key));

        Assert.True(result.Succeeded, result.Error);
        Assert.NotEqual("Somepass1", Arm.Keys[Hub.Connection]);
        Assert.Equal(Arm.Keys[Hub.Connection], _world.Gateway.Interfaces["Azure-hub"].Key);
        Assert.True(_world.Gateway.Interfaces["Azure-hub"].IsConnected);
        Assert.DoesNotContain(Arm.Keys[Hub.Connection], _world.Seen.ToString());
    }

    [Fact]
    public async Task ATunnelThatStaysDown_FailsLastAndSaysWhy()
    {
        var plan = await _world.PlanAsync(Link);
        _world.BeforeScript = script => { if (script.EndsWith(" Connect")) _world.PublicAddress = "198.51.100.99"; };

        var result = await _world.RunAsync(plan);

        Assert.Contains("Azure did not answer on UDP 500 or 4500 (error 809).", result.Error);
        Assert.Equal(["machine:connect"], StepsWith(result, StepStatus.Failed));
        Assert.Contains(_routes, StepsWith(result, StepStatus.Applied));
    }

    [Fact]
    public async Task ARetiredGateway_MovesBeforeItsKeyChanges_AndOnlyWithTheSameAddress()
    {
        var world = await _world.LinkedAsync();
        Arm[Hub.Gateway]!["properties"]!["sku"] = new JsonObject { ["name"] = "VpnGw1", ["tier"] = "VpnGw1" };
        Arm[Hub.PublicIp]!["sku"] = new JsonObject { ["name"] = "Basic" };
        var plan = await world.PlanAsync(Link, LinkAspects.Gateway | LinkAspects.Key);

        // The address is another one after the move, so the last phase must not run.
        Arm.BeforeRequest = r => { if (r.EndsWith("executeMigration")) Arm[Hub.PublicIp]!["properties"]!["ipAddress"] = "203.0.113.200"; };
        var stopped = await world.RunAsync(plan);
        Assert.Contains("was not made final", stopped.Error);
        Assert.DoesNotContain(Arm.Changes, c => c.EndsWith("commitMigration"));

        Arm.BeforeRequest = null;
        Arm[Hub.PublicIp]!["properties"]!["ipAddress"] = "203.0.113.100";
        var result = await world.RunAsync(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["azure:migrate-prepare", "azure:migrate-execute"], StepsWith(result, StepStatus.AlreadyApplied));
        Assert.Equal("VpnGw1AZ", (await world.ReadAsync(Link)).Gateway.Value!.Size);
        Assert.True(world.Gateway.Interfaces["Azure-hub"].IsConnected);
    }

    [Fact]
    public async Task AnErrorThatRepeatsTheKey_IsShownWithoutIt()
    {
        var plan = await _world.PlanAsync(Link);
        _world.BeforeScript = script =>
        {
            if (script.EndsWith("SetInterface")) throw new GuestException(GuestErrorCode.ScriptFailed, $"Cannot bind '{Arm.Keys[Hub.Connection]}'.");
        };

        var result = await _world.RunAsync(plan);

        Assert.Contains("Cannot bind '(hidden)'.", result.Error);
        Assert.DoesNotContain(Arm.Keys[Hub.Connection], _world.Seen.ToString());
    }
}
