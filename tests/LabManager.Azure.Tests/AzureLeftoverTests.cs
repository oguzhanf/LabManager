using System.Text.Json.Nodes;
using System.Xml.Linq;
using LabManager.App.SampleData;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Labs;
using LabManager.Azure.Limits;
using LabManager.Azure.Machines;
using LabManager.Azure.Prices;
using LabManager.Core.Capabilities;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.Core.Plans;

namespace LabManager.Azure.Tests;

/// <summary>
/// Whose a resource is decides whether it can be removed. In the sample subscription, this computer deployed "azlab1" and
/// "azlab-old" and has written that down, and only has the definition of the first. "team-lab" is somebody else's.
/// </summary>
public sealed class AzureLeftoverTests : IDisposable
{
    private readonly InMemoryArm _azure = SampleAzure.Create();
    private readonly FakeAzureSession _session;
    private readonly TestLabStore _store = new();
    private readonly MemoryFile _file = new();
    private readonly DeployedLabs _deployed;

    public AzureLeftoverTests()
    {
        _session = new FakeAzureSession(_azure);
        _deployed = new DeployedLabs(_file);
        foreach (var (id, group) in new[] { (SampleAzure.LabId, "azlab1"), (SampleAzure.OldLabId, "azlab-old") }) _deployed.AddAsync(Job(id, group)).GetAwaiter().GetResult();
    }

    public void Dispose() => _store.Dispose();

    private static AzureLabJob Job(string labId, string group, string command = "DeployAzureLab") => new(command,
        new Dictionary<string, object?> { ["labId"] = labId, ["subscriptionId"] = InMemoryArm.Subscription, ["resourceGroup"] = group }, null!);

    private AzureLeftovers Leftovers(ILabStore? labs = null, string hostId = SampleAzure.HostId)
    {
        var (limits, prices) = (new AzureLimits(_session), new AzurePrices(new SamplePrices()));
        return new AzureLeftovers(_session, limits, prices, new AzureMachinePlans(_session, limits, prices), labs ?? _store.Reader, _deployed, () => Task.FromResult(hostId));
    }

    private async Task<IReadOnlyList<AzureLeftover>> FindAsync(ILabStore? labs = null, string hostId = SampleAzure.HostId) =>
        await Leftovers(labs, hostId).FindAsync(await AzureReader.ReadAsync(new ArmApi(_session.GetArmClient()), _session.Current));

    private Task<ChangePlan> PlanAsync(string group, ILabStore? labs = null, string hostId = SampleAzure.HostId) =>
        Leftovers(labs, hostId).RemoveAsync(InMemoryArm.Group(group));

    private Task<PlanResult> ApplyAsync(ChangePlan plan) => new PlanRunner(new FixedAccess()).RunAsync(
        plan, new PlanApproval(plan.Id, plan.ConfirmationName), new ArmPlanExecutor(_session, client => new ArmApi(client, (_, _) => Task.CompletedTask)));

    /// <summary>Everything in the subscription.</summary>
    private string[] Ids() => [.. _azure.Children($"/subscriptions/{InMemoryArm.Subscription}").Select(r => (string)r["id"]!)];

    private void AddDisk(string group, string name, string? lab, string? machine = null)
    {
        var disk = new JsonObject { ["location"] = "westeurope", ["sku"] = new JsonObject { ["name"] = "Standard_LRS" }, ["properties"] = new JsonObject { ["diskSizeGB"] = 32 } };
        if (lab is not null) disk["tags"] = new JsonObject { [AzureTags.AutomatedLab] = lab };
        if (machine is not null) disk["managedBy"] = machine;
        _azure.Add(InMemoryArm.Id(group, ArmTypes.ManagedDisks, name), disk.ToJsonString());
    }

    private sealed class BrokenStore : ILabStore
    {
        public string StorePath => "";
        public IReadOnlyList<Lab> ReadAllLabs() => throw new IOException("The disk does not answer.");
    }

    // ---- Finding ----

    [Fact]
    public async Task OnlyWhatThisComputerDeployed_CanBeRemoved()
    {
        var found = await FindAsync();

        Assert.Equal([("azlab-old", LeftoverKind.Lab, true), ("azlab1", LeftoverKind.Parts, true), ("team-lab", LeftoverKind.Lab, false)],
            found.Select(l => (l.Lab, l.Kind, l.CanBeRemoved)).Order());

        var old = found.Single(l => l.Lab == "azlab-old");
        Assert.Equal(["Disk 'data1'", "Public IP address 'lbip0'"], old.Items.Select(i => i.Title));
        Assert.Equal(2, old.Cost!.Lines.Count);
        Assert.True(old.Cost.IsComplete);
        Assert.Contains("somebody else", found.Single(l => l.Lab == "team-lab").Kept);
    }

    [Fact]
    public async Task WithoutTheDefinition_AWholeLabIsLeft_AndItsMachinesAreInTheCost()
    {
        _store.Delete();

        var lab = (await FindAsync()).Single(l => l.Lab == "azlab1");

        Assert.Equal(LeftoverKind.Lab, lab.Kind);
        Assert.True(lab.CanBeRemoved);

        // Two machines run, the third is off. The disks of all three are billed, and so are the address and the load balancer.
        Assert.Equal(2 + 3 + 2, lab.Cost!.Lines.Count);
    }

    [Theory]
    [InlineData("unreadable", "cannot be read")]
    [InlineData("damaged", "cannot be used")]
    [InlineData("computer", "from another computer")]
    public async Task WhenItIsNotCertainThatALabIsGone_ItStays(string reason, string expected)
    {
        ILabStore? labs = null;
        if (reason == "unreadable") labs = new BrokenStore();
        if (reason == "damaged") File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_store.Root, "azlab-old")).FullName, "Lab.xml"), "<Lab>");
        var hostId = reason == "computer" ? "88888888-8888-8888-8888-888888888888" : SampleAzure.HostId;

        Assert.Contains(expected, (await FindAsync(labs, hostId)).Single(l => l.Lab == "azlab-old").Kept);

        var plan = await PlanAsync("azlab-old", labs, hostId);
        Assert.Contains(expected, Assert.Single(plan.Blockers));
        Assert.Empty(plan.Steps);
    }

    [Fact]
    public async Task ADefinitionThatNamesTheGroup_KeepsIt_WhateverItsId()
    {
        _store.ForgetId();

        var found = await FindAsync();

        Assert.DoesNotContain(found, l => l.Lab == "azlab1" && l.Kind == LeftoverKind.Lab);
        Assert.False(found.Single(l => l.Lab == "azlab1").CanBeRemoved);
    }

    [Fact]
    public async Task ALabStillUsesWhatItNeedsForAMissingMachine()
    {
        _store.Edit("Machines.xml", d => d.Descendants("Machine").First(m => (string?)m.Element("Name") == "azlab1-WEB1")
            .Add(XElement.Parse("<Disks><Disk><Name>web-data</Name><DiskSize>32</DiskSize></Disk></Disks>")));
        AddDisk("azlab1", "web-data", "azlab1"); // finishing the lab uses it again
        AddDisk("azlab1", "old-data", "azlab1");
        AddDisk("azlab1", "unknown", null);
        _azure.Remove(InMemoryArm.Id("azlab1", ArmTypes.VirtualMachines, "azlab1-WEB1"));

        var items = (await FindAsync()).Single(l => l.Lab == "azlab1").Items;

        Assert.Equal([("Disk 'old-data'", true), ("Disk 'unknown'", false), ("Virtual machine 'azlab1-CL1'", true)],
            items.Where(i => !i.Title.Contains("OsDisk")).Select(i => (i.Title, i.Kept is null)).Order());
        Assert.Contains("no tag", items.Single(i => i.Title == "Disk 'unknown'").Kept);
    }

    [Fact]
    public async Task TheStorageForLabSources_IsMentionedWhenNoLabIsLeft_AndNeverRemoved()
    {
        _store.Delete();
        foreach (var lab in new[] { "azlab1", "azlab-old", "team-lab" }) _azure.Remove(InMemoryArm.Group(lab));

        var sources = Assert.Single(await FindAsync());

        Assert.Equal((LeftoverKind.Sources, false), (sources.Kind, sources.CanBeRemoved));
        Assert.Contains(sources.Kept!, Assert.Single((await PlanAsync("AutomatedLabSources")).Blockers));
    }

    // ---- What this computer has written down ----

    /// <summary>Whoever may set tags can copy those of a lab. The group of somebody else would then look like one of ours.</summary>
    [Theory]
    [InlineData(SampleAzure.OldLabId, "azlab-old", "has not written down that it deployed the lab")]
    [InlineData(SampleAzure.LabId, "azlab1", "Nothing on this computer says that Lab Manager deployed this lab")]
    public async Task CopiedTags_AreNoProof(string labId, string lab, string expected)
    {
        _azure.AddGroup("team-data", SampleAzure.Region, (AzureTags.AutomatedLab, lab), (AzureTags.Lab, labId), (AzureTags.Host, SampleAzure.HostId));
        AddDisk("team-data", "documents", lab);

        var found = (await FindAsync()).Single(l => l.Group == "team-data");

        Assert.False(found.CanBeRemoved);
        Assert.Contains(expected, found.Kept ?? Assert.Single(found.Items).Kept);
        Assert.Empty((await PlanAsync("team-data")).Steps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AListThatCannotBeUsed_ProvesNothing(bool isDamaged)
    {
        if (isDamaged) _file.Content = [1, 2, 3];
        else _file.Problem = new InvalidOperationException("It is not owned by Administrators.");

        Assert.Contains("nothing proves that this is one of them", (await FindAsync()).Single(l => l.Lab == "azlab-old").Kept);
        Assert.Empty((await PlanAsync("azlab-old")).Steps);

        if (!isDamaged) await Assert.ThrowsAsync<InvalidOperationException>(() => _deployed.AddAsync(Job(SampleAzure.OldLabId, "azlab-old"))); // so the job does not start
        else await _deployed.AddAsync(Job(SampleAzure.OldLabId, "azlab-old"));
        Assert.Equal(isDamaged, (await FindAsync()).Single(l => l.Lab == "azlab-old").CanBeRemoved);
    }

    [Fact]
    public async Task AGroupThatIsGone_IsForgotten_BeforeSomebodyElseHasItsName()
    {
        var clock = new ManualClock { Now = DateTimeOffset.UtcNow.AddDays(-1) };
        var deployed = new DeployedLabs(_file, clock);
        async Task<string[]> KnownAsync() => [.. (await deployed.GetAsync(await AzureReader.ReadAsync(new ArmApi(_session.GetArmClient()), _session.Current))).Select(l => l.ResourceGroup)];

        await deployed.AddAsync(Job(SampleAzure.OldLabId, "azlab-old", "InstallAzureLab")); // again, and only once in the list
        await deployed.AddAsync(Job("88888888-8888-8888-8888-888888888888", "azlab-gone"));
        await deployed.AddAsync(Job("66666666-6666-6666-6666-666666666666", "azlab-new", "ModifyAzureLab")); // creates no group
        clock.Now = DateTimeOffset.UtcNow;
        await deployed.AddAsync(Job("55555555-5555-5555-5555-555555555555", "azlab-next")); // its job has not come that far

        Assert.Equal(["azlab1", "azlab-old", "azlab-next"], await KnownAsync());

        // The name is taken by a lab of somebody else now.
        _azure.AddGroup("azlab-old", SampleAzure.Region, (AzureTags.AutomatedLab, "azlab-old"), (AzureTags.Lab, "99999999-9999-9999-9999-999999999999"));
        Assert.Equal(["azlab1", "azlab-next"], await KnownAsync());
        Assert.Equal(["azlab1", "azlab-next"], await KnownAsync());
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // ---- Removing ----

    [Fact]
    public async Task AWholeLab_IsDeletedWithItsGroup_AndNothingElse()
    {
        var before = Ids();
        var plan = await PlanAsync("azlab-old");

        Assert.Empty(plan.Blockers);
        Assert.Equal([CapabilityArea.Azure, CapabilityArea.Cleanup], plan.Areas);
        Assert.Equal("azlab-old", plan.ConfirmationName);
        var step = Assert.Single(plan.Steps);
        Assert.Equal("Delete the resource group 'azlab-old' with everything in it", step.Title);
        Assert.Equal(["data1", "lbip0"], step.Changes.Select(c => c.Before).Order());

        Assert.True((await ApplyAsync(plan)).Succeeded);

        Assert.Equal(before.Where(id => !id.StartsWith(InMemoryArm.Group("azlab-old"), StringComparison.OrdinalIgnoreCase)), Ids());
        Assert.Equal(StepStatus.AlreadyApplied, Assert.Single((await ApplyAsync(plan)).Steps).Status);
    }

    [Fact]
    public async Task WhatCameLater_IsNotDeletedWithTheGroup()
    {
        var plan = await PlanAsync("azlab-old");
        AddDisk("azlab-old", "somebodys", null);

        var result = await ApplyAsync(plan);

        Assert.False(result.Succeeded);
        Assert.Contains("'somebodys' came into the resource group 'azlab-old' after you reviewed the plan", result.Error);
        Assert.NotNull(_azure.Get(InMemoryArm.Id("azlab-old", ArmTypes.ManagedDisks, "data1")));
    }

    [Fact]
    public async Task AGroupThatHoldsMoreThanTheLab_Stays()
    {
        _azure.Add(InMemoryArm.Id("azlab-old", ArmTypes.VpnGateways, "vpngw"), """{"location":"westeurope","tags":{"lab-manager-link":"lab1"}}""");
        AddDisk("azlab-old", "somebodys", null);

        var plan = await PlanAsync("azlab-old");

        Assert.Equal(2, plan.Blockers.Count);
        Assert.Contains("A hybrid link uses the resource group", plan.Blockers[0]);
        Assert.Contains("Disk 'somebodys'", plan.Blockers[1]);
    }

    [Fact]
    public async Task ALockOnOneResource_StopsTheDeletionOfItsGroup()
    {
        var disk = InMemoryArm.Id("azlab-old", ArmTypes.ManagedDisks, "data1");
        _azure.Answer("/resourceGroups/azlab-old/providers/Microsoft.Authorization/locks$",
            $$$"""{"value":[{"id":"{{{disk}}}/providers/Microsoft.Authorization/locks/keep","name":"keep","properties":{"level":"CanNotDelete"}}]}""");

        Assert.Contains("The lock 'keep' on 'data1'", Assert.Single((await PlanAsync("azlab-old")).Blockers));
    }

    [Fact]
    public async Task UnusedParts_AreDeleted_UnlessSomethingUsesThemByThen()
    {
        AddDisk("azlab1", "old-data", "azlab1");
        AddDisk("azlab1", "unknown", null);
        var plan = await PlanAsync("azlab1");

        Assert.Equal("azlab1", plan.ConfirmationName);
        Assert.Contains(plan.Warnings, w => w.Contains("Left alone") && w.Contains("Disk 'unknown'"));
        Assert.Contains(plan.Steps, s => s.Resource is { Kind: "Virtual machine", Name: "azlab1-CL1" });
        Assert.DoesNotContain(plan.Steps, s => s.Resource.Name is "unknown" or "azlab1-DC1" or "azlab1-WEB1");

        AddDisk("azlab1", "old-data", "azlab1", InMemoryArm.Id("azlab1", ArmTypes.VirtualMachines, "azlab1-DC1"));
        var result = await ApplyAsync(plan);

        Assert.False(result.Succeeded);
        Assert.NotNull(_azure.Get(InMemoryArm.Id("azlab1", ArmTypes.ManagedDisks, "old-data")));
        Assert.Null(_azure.Get(InMemoryArm.Id("azlab1", ArmTypes.VirtualMachines, "azlab1-CL1"))); // an earlier step
    }

    [Fact]
    public async Task AShutdownOfAMachineThatIsGone_DoesNotKeepTheGroup()
    {
        _azure.Add(InMemoryArm.Id("azlab-old", ArmTypes.Schedules, "shutdown-computevm-azlab-old-DC1"), """{"location":"westeurope","properties":{"status":"Enabled"}}""");
        Assert.Empty((await PlanAsync("azlab-old")).Blockers);

        // The machine is there, and nothing says it is the lab's. Then its schedule is not either.
        _azure.Add(InMemoryArm.Id("azlab-old", ArmTypes.VirtualMachines, "azlab-old-DC1"), """{"location":"westeurope","properties":{}}""");
        Assert.Contains("Shutdown schedule 'shutdown-computevm-azlab-old-DC1'", Assert.Single((await PlanAsync("azlab-old")).Blockers));
    }
}
