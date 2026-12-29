using System.Net;
using LabManager.App.SampleData;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Azure.Tests;

/// <summary>Reading a subscription with a lab as AutomatedLab creates one.</summary>
public class AzureReaderTests
{
    private readonly InMemoryArm _azure = SampleAzure.Create();
    private readonly FakeAzureSession _session;

    public AzureReaderTests() => _session = new FakeAzureSession(_azure);

    private Task<AzureInventory> ReadAsync() => AzureReader.ReadAsync(new ArmApi(_session.GetArmClient()), _session.Current);

    [Fact]
    public async Task ALabMachine_ShowsWhereAndHowItCanBeReached()
    {
        var machine = (await ReadAsync()).Machines.Single(m => m.Name == "azlab1-DC1");

        Assert.Equal((VmState.Running, "Standard_D2s_v5", "westeurope", "10.20.1.10"), (machine.State, machine.Size, machine.Location, machine.PrivateAddress));
        Assert.True(machine.IsWindows);
        Assert.Equal("WindowsServer 2022-datacenter-g2", machine.Image);
        Assert.Null(machine.PublicAddress);
        Assert.Contains(new AzureEndpoint("198.51.100.20", 5000, 3389), machine.Endpoints);
        Assert.EndsWith("/subnets/servers", machine.SubnetId);
        Assert.Equal((127, "Standard_LRS", true, false), machine.Disks.Select(d => (d.SizeGb, d.Sku, d.IsSystem, d.IsDeletedWithMachine)).Single());
        Assert.Equal((true, new TimeOnly(2, 0), "W. Europe Standard Time"), (machine.Shutdown!.IsEnabled, machine.Shutdown.Time, machine.Shutdown.TimeZoneId));
    }

    [Fact]
    public async Task AMachineShutDownFromInside_IsOff_AndStillBilled()
    {
        var id = InMemoryArm.Id("azlab1", ArmTypes.VirtualMachines, "azlab1-WEB1");
        _azure.Add(id, _azure.Get(id)!.ToJsonString(), power: "stopped");

        var machines = (await ReadAsync()).Machines;

        Assert.Equal((VmState.Off, true), machines.Where(m => m.Name == "azlab1-WEB1").Select(m => (m.State, m.IsBilledWhileOff)).Single());
        Assert.Equal((VmState.Off, false), machines.Where(m => m.Name == "azlab1-CL1").Select(m => (m.State, m.IsBilledWhileOff)).Single());
    }

    [Fact]
    public async Task Networks_ShowTheirPartsAndWhatUsesThem()
    {
        var azure = await ReadAsync();
        var hub = azure.Networks.Single(n => n.Name == "hub");

        Assert.Equal(["10.10.0.0/16"], hub.AddressSpace);
        Assert.True(hub.HasGateway);
        Assert.Equal([false, true, true], hub.Subnets.Select(s => s.IsReserved));

        var shared = hub.Subnets[0];
        Assert.Equal(["10.10.1.0/24"], shared.Prefixes);
        Assert.False(shared.DefaultOutboundAccess);
        Assert.Equal(azure.NatGateways.Single().Id, shared.NatGatewayId);
        Assert.Equal(azure.RouteTables.Single().Id, shared.RouteTableId);

        var lab = azure.Networks.Single(n => n.Name == "azlab1");
        Assert.Null(lab.Subnets[0].DefaultOutboundAccess);
        Assert.Equal(2, lab.Subnets[0].UsedBy.Count);
        var peering = Assert.Single(lab.Peerings);
        Assert.Equal((hub.Id, "Connected", true, true), (peering.RemoteNetworkId, peering.PeeringState, peering.UsesRemoteGateway, peering.IsInSync));

        Assert.Equal(hub.Id, azure.BastionHosts.Single().NetworkId);
        Assert.Equal(1, azure.LoadBalancers.Single().BilledRules);

        var rules = azure.SecurityGroups.Single(g => g.Name == "nsg-shared").Rules;
        Assert.Equal(["Internet"], rules[0].Sources);
        Assert.Equal(["203.0.113.0/28"], rules[1].Sources);
        Assert.Equal(["3389"], rules[1].Ports);

        var zone = azure.PrivateZones.Single();
        Assert.True(Assert.Single(zone.Links).RegistersMachines);
        var records = await AzureReader.ReadRecordsAsync(new ArmApi(_session.GetArmClient()), zone.Id);
        Assert.Equal([("A", "10.10.1.20"), ("CNAME", "files.cloud.contoso.com")], records.Select(r => (r.Type, r.Values.Single())));
    }

    [Fact]
    public async Task APartThatCannotBeRead_IsNamed_AndTheRestIsShown()
    {
        _azure.Intercept = (_, path) => path.EndsWith("/Microsoft.Compute/virtualMachines")
            ? InMemoryArm.Refuse(HttpStatusCode.Forbidden, "AuthorizationFailed", "No access.") : path.EndsWith("/Microsoft.DevTestLab/schedules")
            ? InMemoryArm.Refuse(HttpStatusCode.Conflict, "MissingSubscriptionRegistration", "Not registered.") : null;

        var azure = await ReadAsync();

        Assert.Contains("Virtual machines could not be read. No access.", azure.Problems);
        Assert.DoesNotContain(azure.Problems, p => p.Contains("shutdown"));
        Assert.NotEmpty(azure.Networks);
        Assert.Null(azure.ToMachineView()); // nobody may conclude that the machines are gone
    }

    // ---- Together with the labs of this host ----

    private static Lab LabDefinition() =>
        new LabStoreReader(Path.Combine(AppContext.BaseDirectory, "AzureFixtures")).ReadAllLabs().Single();

    [Fact]
    public async Task ALabInAzure_IsJudgedByWhatAzureHas()
    {
        var lab = LabInventoryBuilder.Build([LabDefinition()], [], azure: (await ReadAsync()).ToMachineView()).Labs.Single();

        Assert.Equal(LabHealth.Healthy, lab.Health);
        Assert.Equal((2, 2), (lab.DeployedCount, lab.RunningCount));
        var machine = lab.Machines.Single(m => m.Name == "azlab1-DC1");
        Assert.Equal("azure:" + machine.Azure!.Id.ToLowerInvariant(), machine.IdentityKey);

        _azure.Remove(InMemoryArm.Id("azlab1", ArmTypes.VirtualMachines, "azlab1-WEB1"));
        lab = LabInventoryBuilder.Build([LabDefinition()], [], azure: (await ReadAsync()).ToMachineView()).Labs.Single();
        Assert.Equal(LabHealth.PartiallyDeployed, lab.Health);
        Assert.Contains("missing from Azure: azlab1-WEB1", lab.HealthDetail);
    }

    [Fact]
    public async Task ALabInAnotherSubscription_StaysUnknown()
    {
        var other = (await ReadAsync()).ToMachineView()! with { SubscriptionId = "88888888-8888-8888-8888-888888888888" };

        var lab = LabInventoryBuilder.Build([LabDefinition()], [], azure: other).Labs.Single();

        Assert.Equal(LabHealth.Unknown, lab.Health);
        Assert.Contains("'Contoso labs', and another one is selected", lab.HealthDetail);
    }

    // ---- The shared snapshot ----

    [Fact]
    public async Task TheSnapshot_IsDroppedForAnotherSubscription_AndKeptWhenAReadFails()
    {
        using var service = new AzureInventoryService(_session);
        var updates = 0;
        service.Updated += () => Interlocked.Increment(ref updates);

        Assert.NotNull(await service.RefreshAsync());
        Assert.Equal(1, updates);

        _azure.Intercept = (_, _) => InMemoryArm.Refuse(HttpStatusCode.ServiceUnavailable, "ServerBusy", "Try later.");
        await service.RefreshAsync();
        Assert.Equal("Try later.", service.Error);
        Assert.NotNull(service.Current);

        _session.Set(_session.Current with { State = AzureSessionState.Expired });
        Assert.NotNull(service.Current);

        _session.Set(FakeAzureSession.SignedInInfo with { Subscription = new AzureSubscription("88888888-8888-8888-8888-888888888888", "Other") });
        Assert.Null(service.Current);
    }

    [Fact]
    public async Task ARequestDuringARead_GetsAReadThatStartedLater()
    {
        using var service = new AzureInventoryService(_session);
        Task<AzureInventory?>? second = null;
        _azure.Intercept = (_, path) =>
        {
            if (second is null && path.EndsWith("/virtualNetworks"))
            {
                second = service.RefreshAsync();
                _azure.AddGroup("rg-new");
            }
            return null;
        };

        var first = await service.RefreshAsync();

        Assert.Contains(first!.Groups, g => g.Name == "rg-new");
        Assert.Same(first, await second!);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task AFailedRead_DoesNotStartTheNext_AlthoughEveryoneIsToldAboutIt()
    {
        var clock = new TestClock();
        using var service = new AzureInventoryService(_session, clock);
        var minute = TimeSpan.FromMinutes(1);
        var updates = 0;
        var updated = new TaskCompletionSource();
        _azure.Intercept = (_, _) => InMemoryArm.Refuse(HttpStatusCode.ServiceUnavailable, "ServerBusy", "Try later.");

        // An open map answers every update by asking again.
        service.Updated += () =>
        {
            Interlocked.Increment(ref updates);
            service.RefreshIfOlderThan(minute);
            updated.TrySetResult();
        };

        service.RefreshIfOlderThan(minute);
        await updated.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("Try later.", (await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetAsync(minute))).Message);
        Assert.Equal(1, updates);

        // A minute later it is worth another attempt.
        _azure.Intercept = null;
        clock.Now += minute;
        Assert.NotEmpty((await service.GetAsync(minute)).Networks);
        Assert.Equal(2, updates);
    }

    [Fact]
    public async Task ASharedRead_IsNotRepeated_UntilItIsOldOrSomebodySignsInAgain()
    {
        var clock = new TestClock();
        using var service = new AzureInventoryService(_session, clock);
        var hour = TimeSpan.FromHours(1);

        var first = await service.GetAsync(hour);
        Assert.Same(first, await service.GetAsync(hour));

        _session.Set(_session.Current with { State = AzureSessionState.Expired });
        await Assert.ThrowsAsync<AzureNotSignedInException>(() => service.GetAsync(hour));
        service.RefreshIfOlderThan(TimeSpan.Zero);
        Assert.Same(first, service.Current);

        _session.Set(FakeAzureSession.SignedInInfo);
        Assert.NotSame(first, await service.GetAsync(hour));
    }
}
