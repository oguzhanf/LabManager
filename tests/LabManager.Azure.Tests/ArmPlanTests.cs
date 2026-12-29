using System.Net;
using System.Text.Json.Nodes;
using LabManager.App.SampleData;
using LabManager.Azure.Arm;
using LabManager.Core.Capabilities;
using LabManager.Core.Plans;

namespace LabManager.Azure.Tests;

/// <summary>Plans against an Azure that keeps state: what is applied, what stays, and when a plan stops.</summary>
public class ArmPlanTests
{
    private static readonly string Network = InMemoryArm.Id("rg-lab1", ArmTypes.VirtualNetworks, "hub");

    private readonly InMemoryArm _azure = new InMemoryArm()
        .AddGroup("rg-lab1")
        .Add(Network, """
            {"location":"westeurope","tags":{"owner":"Ops"},"properties":{
              "addressSpace":{"addressPrefixes":["10.20.0.0/16"]},
              "dhcpOptions":{"dnsServers":["10.20.1.10"]},
              "subnets":[{"name":"servers","properties":{"addressPrefix":"10.20.1.0/24"}}],
              "virtualNetworkPeerings":[{"name":"to-spoke","properties":{"remoteVirtualNetwork":{"id":"/subscriptions/x/resourceGroups/y/providers/Microsoft.Network/virtualNetworks/spoke"}}}]}}
            """);

    private readonly FakeAzureSession _session;
    private int _waits;

    public ArmPlanTests() => _session = new FakeAzureSession(_azure);

    private ArmApi Api() => new(_session.GetArmClient(), (_, _) => { _waits++; return Task.CompletedTask; });

    private ArmPlanBuilder Plan(string title = "Change the network") => new(_session.Current, title, "azure:hub");

    private Task<PlanResult> ApplyAsync(ChangePlan plan, CancellationToken cancel = default, IAzureSession? session = null) =>
        new PlanRunner(new Allowed()).RunAsync(plan, new PlanApproval(plan.Id, plan.ConfirmationName),
            new ArmPlanExecutor(session ?? _session, _ => Api()), cancellationToken: cancel);

    private async Task<ChangePlan> DnsPlanAsync(params string[] servers)
    {
        var live = (await Api().GetAsync(Network))!;
        return Plan().Update(Network, live,
            new JsonObject { ["properties"] = new JsonObject { ["dhcpOptions"] = new JsonObject { ["dnsServers"] = new JsonArray([.. servers.Select(s => (JsonNode)s)]) } } },
            [new PropertyChange("DNS servers", "10.20.1.10", string.Join(", ", servers))]).Build();
    }

    private sealed class Allowed : IAccessPolicy
    {
        public event EventHandler<AccessLevelChangedEventArgs>? Changed { add { } remove { } }
        public AccessLevel GetLevel(CapabilityArea area) => AccessLevel.Manage;
        public void Set(CapabilityArea area, AccessLevel level) { }
    }

    // ---- Creating ----

    [Fact]
    public async Task ACreatedResource_IsThere_AndASecondRunChangesNothing()
    {
        var id = InMemoryArm.Id("rg-lab1", ArmTypes.SecurityGroups, "nsg1");
        var plan = Plan().Create(id, new JsonObject { ["location"] = "westeurope" }, new PropertyChange("Region", null, "West Europe")).Build();

        Assert.True((await ApplyAsync(plan)).Succeeded);
        Assert.NotNull(_azure.Get(id));

        var changes = _azure.Changes.Count;
        var again = await ApplyAsync(plan);
        Assert.Equal(StepStatus.AlreadyApplied, Assert.Single(again.Steps).Status);
        Assert.Equal(changes, _azure.Changes.Count);
    }

    [Fact]
    public async Task ANameThatWasTakenSinceTheReview_StopsThePlan()
    {
        var id = InMemoryArm.Id("rg-lab1", ArmTypes.SecurityGroups, "nsg1");
        var plan = Plan().Create(id, new JsonObject { ["location"] = "westeurope" }).Build();
        _azure.Add(id, """{"location":"northeurope","properties":{}}""");

        var result = await ApplyAsync(plan);

        Assert.True(result.NeedsNewPlan);
        Assert.Contains("exists by now, with another location", result.Error);
        Assert.Empty(_azure.Changes);
    }

    [Fact]
    public async Task ASlowCreation_ReportsProgress_AndIsPickedUpAfterAnInterruption()
    {
        _azure.Polls = 3;
        var id = InMemoryArm.Id("rg-lab1", ArmTypes.BastionHosts, "bastion1");
        var plan = Plan().Create(id, new JsonObject { ["location"] = "westeurope" }).Build();

        // The job dies right after Azure accepted the request.
        using var cancel = new CancellationTokenSource();
        _azure.Intercept = (_, path) => { if (path.Contains("/operations/")) cancel.Cancel(); return null; };
        Assert.Equal(PlanOutcome.Cancelled, (await ApplyAsync(plan, cancel.Token)).Outcome);
        Assert.Equal("Updating", _azure.Get(id)!["properties"]!["provisioningState"]!.GetValue<string>());

        // Azure finishes on its own while the next run watches.
        var reads = 0;
        _azure.Intercept = (method, path) =>
        {
            if (method == HttpMethod.Get && path == id && ++reads == 3) _azure.Add(id, """{"location":"westeurope","properties":{}}""");
            return null;
        };
        var result = await ApplyAsync(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Single(_azure.Changes, c => c.StartsWith("PUT"));
    }

    // ---- Changing ----

    [Fact]
    public async Task AnUpdate_ChangesOnlyWhatThePlanSays()
    {
        var plan = await DnsPlanAsync("10.20.1.10", "168.63.129.16");
        var result = await ApplyAsync(plan);

        Assert.True(result.Succeeded, result.Error);
        var live = _azure.Get(Network)!;
        Assert.Equal(["10.20.1.10", "168.63.129.16"], live.Texts("properties.dhcpOptions.dnsServers"));
        Assert.Equal(["10.20.0.0/16"], live.Texts("properties.addressSpace.addressPrefixes"));
        Assert.Equal("servers", Assert.Single(live.Items("properties.subnets")).Name());
        Assert.Equal("to-spoke", Assert.Single(live.Items("properties.virtualNetworkPeerings")).Name());
        Assert.Equal("Ops", live.Tags()["owner"]);
    }

    /// <summary>Hybrid links adds a GatewaySubnet to networks that this feature manages.</summary>
    [Fact]
    public async Task ASubnetAddedAfterTheReview_Survives()
    {
        var plan = await DnsPlanAsync("168.63.129.16");
        _azure.Add($"{Network}/subnets/GatewaySubnet", """{"properties":{"addressPrefix":"10.20.255.0/27"}}""");

        Assert.True((await ApplyAsync(plan)).Succeeded);

        Assert.Equal(["servers", "GatewaySubnet"], _azure.Get(Network)!.Items("properties.subnets").Select(s => s.Name()));
    }

    [Fact]
    public async Task AValueThatWasChangedSinceTheReview_IsNotOverwritten()
    {
        var plan = await DnsPlanAsync("168.63.129.16");
        var changed = _azure.Get(Network)!;
        changed["properties"]!["dhcpOptions"]!["dnsServers"] = new JsonArray("10.20.1.99");
        _azure.Add(Network, changed.ToJsonString());

        var result = await ApplyAsync(plan);

        Assert.True(result.NeedsNewPlan);
        Assert.Contains("dhcp options dns servers of 'hub' was changed after you reviewed", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_azure.Changes);
    }

    [Fact]
    public async Task AChangeAtTheSameMoment_IsKept_AndOursIsTriedAgain()
    {
        var plan = await DnsPlanAsync("168.63.129.16");
        var once = true;
        _azure.Intercept = (method, path) =>
        {
            if (method == HttpMethod.Put && path == Network && once)
            {
                once = false;
                var other = _azure.Get(Network)!;
                other["tags"]!["owner"] = "Somebody else";
                _azure.Add(Network, other.ToJsonString()); // gives it a new ETag
            }
            return null;
        };

        var result = await ApplyAsync(plan);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, _azure.Changes.Count);
        Assert.Equal("Somebody else", _azure.Get(Network)!.Tags()["owner"]);
    }

    [Fact]
    public async Task ABusyResource_IsWaitedFor()
    {
        var plan = await DnsPlanAsync("168.63.129.16");
        var refusals = 2;
        _azure.Intercept = (method, _) => method == HttpMethod.Put && refusals-- > 0
            ? InMemoryArm.Refuse(HttpStatusCode.Conflict, "AnotherOperationInProgress", "Another operation is in progress.") : null;

        Assert.True((await ApplyAsync(plan)).Succeeded);
        Assert.Equal(2, _waits);
    }

    [Fact]
    public void AnUpdateThatChangesNothing_IsNoStep() =>
        Assert.Empty(Plan().Update(Network, _azure.Get(Network)!, new JsonObject { ["tags"] = new JsonObject { ["owner"] = "Ops" } }, []).Steps);

    [Fact]
    public async Task WhatAzureRefuses_ReachesTheUserInAzuresWords()
    {
        var plan = await DnsPlanAsync("168.63.129.16");
        _azure.Intercept = (method, _) => method == HttpMethod.Put ? InMemoryArm.Refuse(HttpStatusCode.Forbidden, "AuthorizationFailed",
            "The client 'admin@contoso.com' does not have authorization to perform action 'Microsoft.Network/virtualNetworks/write'.") : null;

        var result = await ApplyAsync(plan);

        Assert.StartsWith("The client 'admin@contoso.com' does not have authorization", result.Error);
        Assert.False(result.NeedsNewPlan);
    }

    // ---- Deleting ----

    [Fact]
    public async Task ADelete_NeedsTheTypedName_AndRemovesOnlyTheReviewedResource()
    {
        var id = InMemoryArm.Id("rg-lab1", ArmTypes.VirtualMachines, "web1");
        _azure.Add(id, """{"location":"westeurope","properties":{"vmId":"first"}}""");
        var plan = Plan("Delete web1").Delete(id, _azure.Get(id)!, "The machine and its data are lost.", "properties.vmId").Build();

        Assert.True(plan.IsDestructive);
        Assert.Equal("web1", plan.ConfirmationName);

        _azure.Add(id, """{"location":"westeurope","properties":{"vmId":"second"}}""");
        var other = await ApplyAsync(plan);
        Assert.True(other.NeedsNewPlan);
        Assert.NotNull(_azure.Get(id));

        _azure.Add(id, """{"location":"westeurope","properties":{"vmId":"first"}}""");
        Assert.True((await ApplyAsync(plan)).Succeeded);
        Assert.Null(_azure.Get(id));
        Assert.True((await ApplyAsync(plan)).Succeeded);
    }

    [Fact]
    public async Task ASlowDelete_IsDoneOnlyWhenTheResourceIsGone()
    {
        _azure.Polls = 2;
        var id = InMemoryArm.Id("rg-lab1", ArmTypes.NatGateways, "nat1");
        _azure.Add(id, """{"location":"westeurope","properties":{}}""");

        var plan = Plan().Delete(id, _azure.Get(id)!, "Machines lose their way out.").Build();

        Assert.True((await ApplyAsync(plan)).Succeeded);
        Assert.Null(_azure.Get(id));
    }

    // ---- Power ----

    [Fact]
    public async Task StoppingAndStarting_CheckThePowerState()
    {
        var id = InMemoryArm.Id("rg-lab1", ArmTypes.VirtualMachines, "web1");
        _azure.Add(id, """{"location":"westeurope","properties":{}}""", power: "running");

        Assert.True((await ApplyAsync(Plan().Power(id, start: false, "westeurope").Build())).Succeeded);
        Assert.Equal("deallocated", _azure.PowerOf(id));

        var both = await ApplyAsync(Plan().Power(id, start: false, "westeurope").Power(id, start: true, "westeurope").Build());
        Assert.Equal([StepStatus.AlreadyApplied, StepStatus.Applied], both.Steps.Select(s => s.Status));
    }

    // ---- The sign-in ----

    [Fact]
    public async Task APlanFromAnotherDirectory_ChangesNothing()
    {
        var plan = await DnsPlanAsync("168.63.129.16");
        var elsewhere = new FakeAzureSession(_azure, FakeAzureSession.SignedInInfo with { Tenant = new AzureTenant("other", "Fabrikam", "") });

        var result = await ApplyAsync(plan, session: elsewhere);

        Assert.Contains("for the directory Contoso, and you are signed in to Fabrikam", result.Error);
        Assert.Empty(_azure.Changes);
    }

    [Fact]
    public async Task AJobWithoutASignIn_SaysSo()
    {
        var plan = await DnsPlanAsync("168.63.129.16");

        var result = await ApplyAsync(plan, session: new FakeAzureSession(_azure, AzureSessionInfo.SignedOut));
        Assert.StartsWith("Sign in to Azure first.", result.Error);

        var restorable = new FakeAzureSession(_azure, AzureSessionInfo.SignedOut) { Restorable = FakeAzureSession.SignedInInfo };
        Assert.True((await ApplyAsync(plan, session: restorable)).Succeeded);
    }

    // ---- Requests ----

    [Fact]
    public async Task ALongList_IsReadToItsEnd_ButNeverFromAnotherServer()
    {
        var pages = 0;
        _azure.Answer("/providers/Microsoft.Network/routeTables$", () => ++pages == 1
            ? """{"value":[{"name":"a"}],"nextLink":"https://management.azure.com/subscriptions/22222222-2222-2222-2222-222222222222/providers/Microsoft.Network/routeTables?api-version=2024-07-01&$skiptoken=1"}"""
            : """{"value":[{"name":"b"}],"nextLink":"https://example.com/subscriptions?api-version=1"}""");
        var requests = _azure.Requests.Count;

        var ex = await Assert.ThrowsAsync<ArmException>(() => Api().ListAsync(InMemoryArm.Subscription, ArmTypes.Get(ArmTypes.RouteTables)));

        Assert.Contains("outside management.azure.com", ex.Message);
        Assert.Equal(requests + 2, _azure.Requests.Count);
    }

    [Fact]
    public async Task AnUnknownType_IsAskedForItsNewestStableVersion()
    {
        var id = InMemoryArm.Id("rg-lab1", "Microsoft.Sample/things", "one");
        _azure.Add(id, """{"location":"westeurope","properties":{}}""");

        await Api().DeleteAsync(id);

        Assert.Null(_azure.Get(id));
        Assert.Contains(_azure.Requests, r => r.EndsWith("/providers/Microsoft.Sample"));
    }
}

public class ArmJsonTests
{
    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    [Theory]
    [InlineData("""{"location":"West Europe"}""", """{"location":"westeurope","id":"/x"}""", null)]
    [InlineData("""{"properties":{"mode":"Static"}}""", """{"properties":{"mode":"static","more":1}}""", null)]
    [InlineData("""{"tags":{"a":"Lab"}}""", """{"tags":{"a":"lab"}}""", "tags.a")]
    [InlineData("""{"list":["a","b"]}""", """{"list":["b","a"]}""", "list[0]")]
    [InlineData("""{"list":["a"]}""", """{"list":["a","b"]}""", "list")]
    [InlineData("""{"list":[{"name":"x","v":1},{"name":"y","v":2}]}""", """{"list":[{"name":"y","v":2},{"name":"x","v":1}]}""", null)]
    [InlineData("""{"list":[{"name":"x","v":1}]}""", """{"list":[{"name":"z","v":1}]}""", "list[0].name")]
    [InlineData("""{"nsg":null}""", """{"nsg":{"id":"/a"}}""", "nsg")]
    [InlineData("""{"nsg":null,"list":[]}""", "{}", null)]
    [InlineData("""{"on":true,"n":5}""", """{"on":true,"n":6}""", "n")]
    public void Difference_IsFoundTheWayAzureMeansIt(string wanted, string live, string? expected) =>
        Assert.Equal(expected, ArmJson.FindDifference(Json(wanted), Json(live)));

    [Fact]
    public void AMergePatch_KeepsWhatItDoesNotMention_AndNullRemoves()
    {
        var merged = ArmJson.Merge(
            Json("""{"properties":{"nsg":{"id":"/a"},"prefix":"10.0.0.0/24","list":[1,2]}}"""),
            Json("""{"properties":{"nsg":null,"list":[3],"nat":{"id":"/n"}}}"""));

        Assert.Equal("""{"properties":{"prefix":"10.0.0.0/24","list":[3],"nat":{"id":"/n"}}}""", merged.ToJsonString());
    }

    [Fact]
    public void AConflict_IsAValueThatIsNeitherOldNorNew()
    {
        var patch = Json("""{"properties":{"a":2,"nsg":null}}""");
        var atReview = ArmJson.ValuesFor(patch, Json("""{"properties":{"a":1,"nsg":{"id":"/a"},"other":1}}"""));
        Assert.Equal("""{"properties":{"a":1,"nsg":{"id":"/a"}}}""", atReview.ToJsonString());

        Assert.Null(ArmJson.FindConflict(patch, atReview, Json("""{"properties":{"a":1,"nsg":{"id":"/a"},"other":5}}""")));
        Assert.Null(ArmJson.FindConflict(patch, atReview, Json("""{"properties":{"a":2}}""")));
        Assert.Equal("properties.a", ArmJson.FindConflict(patch, atReview, Json("""{"properties":{"a":3}}""")));
        Assert.Equal("properties.nsg", ArmJson.FindConflict(patch, atReview, Json("""{"properties":{"a":1,"nsg":{"id":"/b"}}}""")));
    }
}
