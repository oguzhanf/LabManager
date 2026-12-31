using LabManager.App.SampleData;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Limits;
using LabManager.Azure.Machines;
using LabManager.Azure.Networking;
using LabManager.Azure.Prices;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.Azure.Tests;

/// <summary>Turning machines on and off, and the plans that change them, against the sample subscription.</summary>
public class AzureMachineTests
{
    private readonly InMemoryArm _azure = SampleAzure.Create();
    private readonly FakeAzureSession _session;
    private readonly FixedAccess _access = new();
    private readonly AzureMachinePlans _plans;

    public AzureMachineTests()
    {
        _session = new FakeAzureSession(_azure);
        _plans = new AzureMachinePlans(_session, new AzureLimits(_session), new AzurePrices(new SamplePrices()));
    }

    private static string Id(string type, string name) => InMemoryArm.Id("azlab1", type, name);

    private static readonly string Web1 = Id(ArmTypes.VirtualMachines, "azlab1-WEB1");

    private ArmApi Api() => new(_session.GetArmClient(), (_, _) => Task.CompletedTask);

    private Task<AzureInventory> ReadAsync() => AzureReader.ReadAsync(Api(), _session.Current);

    private async Task<AzureMachine> MachineAsync(string name) => (await ReadAsync()).Machines.Single(m => m.Name == name);

    private Task<PlanResult> ApplyAsync(ChangePlan plan, CancellationToken cancel = default) =>
        new PlanRunner(_access).RunAsync(plan, new PlanApproval(plan.Id, plan.ConfirmationName), new ArmPlanExecutor(_session, _ => Api()), cancellationToken: cancel);

    // ---- On and off ----

    [Fact]
    public async Task StoppingAMachine_ReleasesItsHardware_AndNeedsManage()
    {
        var machine = await MachineAsync("azlab1-WEB1");
        var operations = new AzureMachineOperations(_session, _access, Api);

        _access.Level = AccessLevel.View;
        await Assert.ThrowsAsync<AccessDeniedException>(() => operations.StopAsync(machine));
        await Assert.ThrowsAsync<AccessDeniedException>(() => operations.SetPowerAsync([[machine]], start: false));
        Assert.Empty(_azure.Changes);

        _access.Level = AccessLevel.Manage;
        await operations.StopAsync(machine);
        Assert.Equal("deallocated", _azure.PowerOf(Web1));
    }

    [Fact]
    public async Task ALab_StartsWithItsDomainController_AndStopsWithIt()
    {
        var definition = new LabStoreReader(Path.Combine(AppContext.BaseDirectory, "AzureFixtures")).ReadAllLabs().Single();
        async Task<IReadOnlyList<IReadOnlyList<AzureMachine>>> OrderAsync() => AzureMachineOperations.StartOrder(
            LabInventoryBuilder.Build([definition], [], azure: (await ReadAsync()).ToMachineView()).Labs.Single());
        var operations = new AzureMachineOperations(_session, _access, Api);

        await operations.SetPowerAsync(await OrderAsync(), start: false);
        await operations.SetPowerAsync(await OrderAsync(), start: true);

        Assert.Equal(["azlab1-WEB1/deallocate", "azlab1-DC1/deallocate", "azlab1-DC1/start", "azlab1-WEB1/start"],
            _azure.Changes.Select(c => c[(c.IndexOf("/virtualMachines/") + "/virtualMachines/".Length)..]));
    }

    [Fact]
    public async Task ALabThatOthersCanChange_IsNotTurnedOnOrOff()
    {
        var store = new CheckedLabStore(Path.Combine(AppContext.BaseDirectory, "AzureFixtures"), _ => TrustedOpen.Untrusted("it is owned by S-1-5-21-1-2-3-1001"));
        var lab = LabInventoryBuilder.Build(store.ReadAllLabs(), [], azure: (await ReadAsync()).ToMachineView()).Labs.Single();

        Assert.Contains(lab.Machines, m => m.Azure is not null);
        Assert.Contains("because somebody besides administrators can change it", Assert.Throws<InvalidOperationException>(() => AzureMachineOperations.StartOrder(lab)).Message);
    }

    // ---- Size ----

    [Fact]
    public async Task ARunningMachine_IsStoppedForItsNewSize_AndStartedAgain()
    {
        var plan = await _plans.ResizeAsync(await MachineAsync("azlab1-DC1"), "Standard_D4s_v5");

        Assert.Equal(["stop", "update", "start"], plan.Steps.Select(s => s.Id.Split(':')[0]));
        Assert.Equal([("Size", "Standard_D2s_v5", "Standard_D4s_v5"), ("vCPUs", "2", "4"), ("Memory", "8 GB", "16 GB")],
            plan.Steps[1].Changes.Select(c => (c.Name, c.Before!, c.After!)));
        Assert.Empty(plan.Blockers);
        Assert.Contains(plan.Warnings, w => w.Contains("turned off for some minutes"));
        Assert.NotNull(plan.Cost!.Lines.Single().Monthly);
        Assert.Contains("Until now", plan.Cost.Lines.Single().Detail);

        var result = await ApplyAsync(plan);
        Assert.True(result.Succeeded, result.Error);
        var machine = await MachineAsync("azlab1-DC1");
        Assert.Equal((VmState.Running, "Standard_D4s_v5"), (machine.State, machine.Size));

        // Applying it again must not turn the machine off once more.
        var changes = _azure.Changes.Count;
        Assert.All((await ApplyAsync(plan)).Steps, s => Assert.Equal(StepStatus.AlreadyApplied, s.Status));
        Assert.Equal(changes, _azure.Changes.Count);
    }

    [Fact]
    public async Task AnInterruptedResize_OnlyDoesWhatIsMissing()
    {
        var plan = await _plans.ResizeAsync(await MachineAsync("azlab1-DC1"), "Standard_D4s_v5");
        using var cancel = new CancellationTokenSource();
        _azure.Intercept = (method, _) => { if (method == HttpMethod.Patch) cancel.Cancel(); return null; }; // Azure still makes the change
        Assert.Equal(PlanOutcome.Cancelled, (await ApplyAsync(plan, cancel.Token)).Outcome);
        Assert.Equal("deallocated", _azure.PowerOf(Id(ArmTypes.VirtualMachines, "azlab1-DC1")));

        _azure.Intercept = null;
        Assert.True((await ApplyAsync(plan)).Succeeded);

        Assert.Equal(["deallocate", "start"], _azure.Changes.Where(c => c.StartsWith("POST")).Select(c => c[(c.LastIndexOf('/') + 1)..]));
        Assert.Equal("running", _azure.PowerOf(Id(ArmTypes.VirtualMachines, "azlab1-DC1")));
    }

    [Fact]
    public async Task AMachineThatIsOff_StaysOff()
    {
        var plan = await _plans.ResizeAsync(await MachineAsync("azlab1-CL1"), "Standard_D4s_v5");

        Assert.Equal("update", Assert.Single(plan.Steps).Id.Split(':')[0]);
        Assert.Empty(plan.Warnings);
    }

    [Theory]
    [InlineData("azlab1-WEB1", "Standard_D2s_v5", "no temporary disk")] // B2ms has one
    [InlineData("azlab1-DC1", "Standard_M8ms", "cannot use the size")]
    [InlineData("azlab1-DC1", "Standard_E4s_v5", null)]
    public async Task ASizeThatAzureWouldRefuse_IsABlocker(string name, string size, string? blocker)
    {
        var plan = await _plans.ResizeAsync(await MachineAsync(name), size);

        if (blocker is null) Assert.Empty(plan.Blockers);
        else Assert.Contains(plan.Blockers, b => b.Contains(blocker));
    }

    [Fact]
    public void ASizeHasToTakeTheDisksAndTheGenerationOfTheMachine()
    {
        var machine = new AzureMachine
        {
            Id = Web1, Name = "web1", ResourceGroup = "azlab1", SubscriptionId = InMemoryArm.Subscription, Location = "westeurope", Generation = 2,
            Disks = [new("os", "os", true, 127, "Premium_LRS", false), new("d1", "d1", false, 32, "Standard_LRS", false), new("d2", "d2", false, 32, "Standard_LRS", false)],
        };
        var size = new AzureMachineSize { Name = "A", Family = "f", MaxDataDisks = 4, SupportsPremiumDisks = true, SupportsGeneration2 = true };

        Assert.Null(AzureMachinePlans.FindConflict(machine, size, size));
        Assert.Contains("2 data disks", AzureMachinePlans.FindConflict(machine, size, size with { MaxDataDisks = 1 }));
        Assert.Contains("premium disk", AzureMachinePlans.FindConflict(machine, size, size with { SupportsPremiumDisks = false }));
        Assert.Contains("generation 2", AzureMachinePlans.FindConflict(machine, size, size with { SupportsGeneration2 = false }));
    }

    // ---- Deleting ----

    [Fact]
    public async Task ADeletedMachine_TakesWhatOnlyItUses_AndNothingWithASimilarName()
    {
        // The name of this one starts with the name of the machine that goes.
        var other = Id(ArmTypes.NetworkInterfaces, "azlab1-WEB10nic0");
        _azure.Add(other, """{"location":"westeurope","properties":{"ipConfigurations":[]}}""");
        var before = _azure.Children(InMemoryArm.Group("azlab1")).Count;

        var plan = await _plans.DeleteAsync(await MachineAsync("azlab1-WEB1"));

        Assert.Equal("azlab1-WEB1", plan.ConfirmationName);
        Assert.Equal(["Virtual machine", "Network adapter", "Port rule", "Disk", "Shutdown schedule"], plan.Steps.Select(s => s.Resource.Kind).Distinct());
        Assert.All(plan.Steps, s => Assert.True(s.IsDestructive));
        Assert.Equal(["Virtual machine", "Disk"], plan.Steps.Where(s => !s.IsReversible).Select(s => s.Resource.Kind)); // The rest can be made again.

        var result = await ApplyAsync(plan);
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(before - 4, _azure.Children(InMemoryArm.Group("azlab1")).Count);
        Assert.NotNull(_azure.Get(other));
        Assert.Null(_azure.Get(Web1));
    }

    [Fact]
    public async Task ADiskThatOthersMayUse_Stays_AndSnapshotsAreMentioned()
    {
        var disk = (await MachineAsync("azlab1-WEB1")).Disks.Single().Id;
        _azure.Add(Id(ArmTypes.Snapshots, "before-update"), $$$$"""{"location":"westeurope","properties":{"creationData":{"sourceResourceId":"{{{{disk}}}}"}}}""");
        Assert.Contains("before-update", Assert.Single((await _plans.DeleteAsync(await MachineAsync("azlab1-WEB1"))).Warnings));

        var shared = _azure.Get(disk)!;
        shared["properties"]!["maxShares"] = 2;
        _azure.Add(disk, shared.ToJsonString());
        var plan = await _plans.DeleteAsync(await MachineAsync("azlab1-WEB1"));

        Assert.DoesNotContain(plan.Steps, s => s.Resource.Kind == "Disk");
        Assert.Contains("so it stays", Assert.Single(plan.Warnings));
    }

    [Fact]
    public async Task AMachineThatWasMadeAgain_IsNotTheOneOnThePage()
    {
        var shown = await MachineAsync("azlab1-WEB1");
        var again = _azure.Get(Web1)!;
        again["properties"]!["vmId"] = "55555555-5555-5555-5555-555555555555";
        _azure.Add(Web1, again.ToJsonString(), "running");

        Assert.Contains("created again", (await Assert.ThrowsAsync<ArmException>(() => _plans.DeleteAsync(shown))).Message);
    }

    [Theory]
    [InlineData("CanNotDelete", true, false)]
    [InlineData("ReadOnly", true, true)]
    public async Task ALock_StopsThePlanBeforeItStarts(string level, bool blocksDeleting, bool blocksResizing)
    {
        _azure.Answer("/Microsoft.Authorization/locks$", $$$"""
            {"value":[{"id":"{{{InMemoryArm.Group("azlab1")}}}/providers/Microsoft.Authorization/locks/keep","name":"keep","properties":{"level":"{{{level}}}"}},
                      {"id":"{{{Id(ArmTypes.VirtualMachines, "azlab1-DC1")}}}/providers/Microsoft.Authorization/locks/other","name":"other","properties":{"level":"ReadOnly"}}]}
            """);
        var machine = await MachineAsync("azlab1-WEB1");

        Assert.Equal(blocksDeleting ? 1 : 0, (await _plans.DeleteAsync(machine)).Blockers.Count(b => b.Contains("The lock 'keep' on 'azlab1'")));
        var resize = await _plans.ResizeAsync(machine, "Standard_B4ms");
        Assert.Equal(blocksResizing ? 1 : 0, resize.Blockers.Count);
        Assert.DoesNotContain(resize.Blockers, b => b.Contains("other"));
    }

    // ---- Automatic shutdown ----

    [Fact]
    public async Task AutomaticShutdown_IsCreatedChangedAndTurnedOff()
    {
        _azure.Providers[AzureProviders.Shutdown] = "NotRegistered";
        var first = await _plans.SetShutdownAsync([await MachineAsync("azlab1-CL1")], new TimeOnly(2, 0), "Arabian Standard Time");
        Assert.Equal(["register", "create"], first.Steps.Select(s => s.Id.Split(':')[0]));
        Assert.True((await ApplyAsync(first)).Succeeded);
        Assert.Equal((true, new TimeOnly(2, 0), "Arabian Standard Time"), Shutdown(await MachineAsync("azlab1-CL1")));

        var later = await _plans.SetShutdownAsync([await MachineAsync("azlab1-CL1"), await MachineAsync("azlab1-DC1")], new TimeOnly(19, 30), "Arabian Standard Time");
        Assert.Equal("02:00, Arabian Standard Time", later.Steps[0].Changes.Single().Before);
        Assert.False(later.IsDestructive);
        Assert.True((await ApplyAsync(later)).Succeeded);
        Assert.Equal((true, new TimeOnly(19, 30), "Arabian Standard Time"), Shutdown(await MachineAsync("azlab1-DC1")));

        Assert.True((await ApplyAsync(await _plans.SetShutdownAsync([await MachineAsync("azlab1-DC1")], null))).Succeeded);
        Assert.False((await MachineAsync("azlab1-DC1")).Shutdown!.IsEnabled);

        static (bool, TimeOnly, string) Shutdown(AzureMachine m) => (m.Shutdown!.IsEnabled, m.Shutdown.Time, m.Shutdown.TimeZoneId);
    }

    [Fact]
    public async Task ARegionWithoutAutomaticShutdown_IsABlocker()
    {
        _azure.Answer("/providers/Microsoft.DevTestLab$", """{"registrationState":"Registered","resourceTypes":[{"resourceType":"schedules","locations":["East US","North Europe"]}]}""");

        Assert.Contains("in West Europe", Assert.Single((await _plans.SetShutdownAsync([await MachineAsync("azlab1-CL1")], new TimeOnly(2, 0))).Blockers));
    }

    // ---- Connecting ----

    [Fact]
    public async Task AMachine_NamesEveryWayToReachIt()
    {
        var azure = await ReadAsync();

        var ways = AzureConnections.Find(azure.Machines.Single(m => m.Name == "azlab1-WEB1"), azure, InMemoryArm.Tenant);

        Assert.Equal([AzureConnectionKind.Internet, AzureConnectionKind.Private, AzureConnectionKind.Bastion], ways.Select(w => w.Kind));
        Assert.Equal(("198.51.100.20", 5004, false), (ways[0].Address, ways[0].Port, ways[0].IsSsh));
        Assert.Equal(["203.0.113.10"], ways[0].AllowedFrom);
        Assert.Equal(("10.20.1.20", 3389), (ways[1].Address, ways[1].Port)); // the lab uses the gateway of the hub
        Assert.StartsWith($"https://portal.azure.com/#@{InMemoryArm.Tenant}/resource/subscriptions/", ways[2].Page!.AbsoluteUri);

        // Without the rule, the way over the internet is closed and comes last. A Bastion of the free tier only serves its own network.
        ways = AzureConnections.Find(azure.Machines.Single(m => m.Name == "azlab1-WEB1"), azure with
        {
            SecurityGroups = [], BastionHosts = [.. azure.BastionHosts.Select(b => b with { Sku = "Developer" })],
        }, InMemoryArm.Tenant);
        Assert.Equal([AzureConnectionKind.Private, AzureConnectionKind.Internet], ways.Select(w => w.Kind));
        Assert.True(ways[1].IsClosed);
    }

    // ---- What rules let in ----

    [Theory]
    [InlineData("*", true)]
    [InlineData("Internet", true)]
    [InlineData("0.0.0.0/0", true)]
    [InlineData("128.0.0.0/1", true)] // half of the internet
    [InlineData("::/0", true)]
    [InlineData("AzureCloud.westeurope", true)] // anybody can rent a machine there
    [InlineData("10.0.0.0/8", false)]
    [InlineData("203.0.113.10", false)]
    [InlineData("VirtualNetwork", false)]
    public void ASourceThatIsNoLimit_IsEveryone(string source, bool everyone) => Assert.Equal(everyone, SecurityRules.IsEveryone(source));

    private static AzureSecurityRule Rule(int priority, bool allows, string source, params string[] ports) =>
        new() { Priority = priority, IsInbound = true, Allows = allows, Protocol = "Tcp", Sources = [source], Ports = ports };

    [Fact]
    public void ManagementPorts_AreFoundInRangesToo()
    {
        Assert.Equal([3389], SecurityRules.OpenToEveryone(Rule(100, true, "Internet", "3000-4000")));
        Assert.Equal(SecurityRules.ManagementPorts.Keys, SecurityRules.OpenToEveryone(Rule(100, true, "*", "*")));
        Assert.Empty(SecurityRules.OpenToEveryone(Rule(100, true, "*", "443")));
        Assert.Empty(SecurityRules.OpenToEveryone(Rule(100, true, "203.0.113.10", "3389")));
        Assert.Empty(SecurityRules.OpenToEveryone(Rule(100, false, "*", "3389")));
        Assert.Empty(SecurityRules.OpenToEveryone(Rule(100, true, "*", "3389") with { IsInbound = false }));
    }

    [Fact]
    public void AConnection_HasToPassEveryGroupInItsWay()
    {
        AzureSecurityGroup Group(params AzureSecurityRule[] rules) => new() { Rules = rules };
        var office = Group(Rule(100, true, "203.0.113.0/28", "3389"));

        Assert.Empty(SecurityRules.WhoCanReach([], 3389)); // Azure lets nobody in without a rule
        Assert.Equal(["203.0.113.0/28"], SecurityRules.WhoCanReach([office], 3389));
        Assert.Empty(SecurityRules.WhoCanReach([office], 22));
        Assert.Equal(["203.0.113.0/28"], SecurityRules.WhoCanReach([office, Group(Rule(100, true, "*", "*"))], 3389));
        Assert.Equal(["203.0.113.10"], SecurityRules.WhoCanReach([office, Group(Rule(100, true, "203.0.113.10", "3389"))], 3389));
        Assert.Empty(SecurityRules.WhoCanReach([office, Group()], 3389));

        // A rule that denies everyone hides what comes after it.
        Assert.Empty(SecurityRules.WhoCanReach([Group(Rule(200, true, "203.0.113.10", "3389"), Rule(100, false, "*", "3389"))], 3389));
    }
}
