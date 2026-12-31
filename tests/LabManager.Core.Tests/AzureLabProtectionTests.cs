using LabManager.Core.Builder;
using LabManager.Core.Capabilities;
using LabManager.Core.Cleanup;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Tests;

/// <summary>
/// AutomatedLab keeps Azure labs next to Hyper-V labs. Nothing on this host may match, judge or delete them by
/// what Hyper-V has.
/// </summary>
public sealed class AzureLabProtectionTests : IDisposable
{
    private const string VmRoot = @"D:\AutomatedLab-VMs";

    private static readonly IAccessPolicy Allowed = MemoryAccessStore.Policy();

    /// <summary>A writable lab store holding the Azure fixture.</summary>
    private readonly string _store = Path.Combine(Path.GetTempPath(), "azurelabs-" + Guid.NewGuid().ToString("N"));

    public AzureLabProtectionTests() => CopyAzureLab("azlab1");

    public void Dispose() => Directory.Delete(_store, recursive: true);

    private string CopyAzureLab(string name)
    {
        var target = Path.Combine(_store, name);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "AzureFixtures", "azlab1")))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        return target;
    }

    private string WriteLab(string name, string labXml, string machinesXml)
    {
        var target = Path.Combine(_store, name);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "Lab.xml"), labXml);
        File.WriteAllText(Path.Combine(target, "Machines.xml"), machinesXml);
        return target;
    }

    private Lab Read(string name) => new LabStoreReader(_store).ReadLab(Path.Combine(_store, name));

    private static HostVirtualMachine Vm(string name) => new()
    {
        Id = "vm-" + name,
        Name = name,
        State = VmState.Running,
        NetworkAdapters = [new HostNetworkAdapter { Name = "Network Adapter", SwitchName = "azlab1" }],
    };

    private static Lab HyperVLab(string name, params string[] machines) => new()
    {
        Name = name,
        DirectoryPath = @"C:\Labs\" + name,
        DefaultVirtualizationEngine = "HyperV",
        Machines = machines.Select(m => new LabMachine { Name = m }).ToList(),
    };

    // ---- Reading ----

    [Fact]
    public void TheDefinition_SaysWhereTheLabIs_AndKeepsStorageKeysOut()
    {
        var lab = Read("azlab1");

        Assert.Equal(LabPlatform.Azure, lab.Platform);
        Assert.False(lab.IsHyperVOnly);
        Assert.Equal("44444444-4444-4444-4444-444444444444", lab.LabManagerId);

        Assert.Equal("22222222-2222-2222-2222-222222222222", lab.Azure!.SubscriptionId);
        Assert.Equal("Contoso labs", lab.Azure.SubscriptionName);
        Assert.Equal("11111111-1111-1111-1111-111111111111", lab.Azure.TenantId);
        Assert.Equal("westeurope", lab.Azure.Location);
        Assert.Equal("azlab1", lab.Azure.ResourceGroup);
        Assert.Equal(
            [new AzureLabResourceGroup("azlab1", "westeurope", "azlab1"), new("rg-shared", "westeurope", "")],
            lab.Azure.ResourceGroups);
        Assert.DoesNotContain("not-a-real-key", lab.Azure.ToString());

        var network = Assert.Single(lab.Networks);
        Assert.Equal(LabPlatform.Azure, network.Platform);
        Assert.Equal("10.20.0.0/16", network.AddressSpace);
        Assert.Equal([new AzureSubnetDefinition("servers", "10.20.1.0/24"), new("clients", "10.20.2.0/24")], network.AzureSubnets);
        Assert.Equal(["10.20.1.0/24", "10.20.2.0/24"], network.Subnets);
        Assert.Equal(["10.20.1.10"], network.DnsServers);

        var machine = lab.Machines.Single(m => m.Name == "azlab1-WEB1");
        Assert.Equal(LabPlatform.Azure, machine.Platform);
        Assert.Equal("Standard_B2ms", machine.AzureProperties["RoleSize"]);
    }

    [Fact]
    public void AMissingPlatform_MeansHyperV_AndAMachineTakesItsLabs()
    {
        WriteLab("old", "<Lab />", "<Machines><Machine><Name>m1</Name></Machine></Machines>");
        WriteLab("az", "<Lab><DefaultVirtualizationEngine>Azure</DefaultVirtualizationEngine></Lab>",
            "<Machines><Machine><Name>m1</Name></Machine></Machines>");
        WriteLab("mixed", "<Lab><DefaultVirtualizationEngine>HyperV</DefaultVirtualizationEngine></Lab>",
            "<Machines><Machine><Name>m1</Name><HostType>Azure</HostType></Machine></Machines>");

        Assert.True(Read("old").IsHyperVOnly);
        Assert.Equal(LabPlatform.Azure, Read("az").Machines[0].Platform);
        Assert.False(Read("mixed").IsHyperVOnly);
    }

    [Fact]
    public void ALabThatIsNotInOnePlace_HasAReasonWhyItIsNotManaged()
    {
        WriteLab("mixed", "<Lab><DefaultVirtualizationEngine>HyperV</DefaultVirtualizationEngine></Lab>",
            "<Machines><Machine><Name>m1</Name></Machine><Machine><Name>m2</Name><HostType>Azure</HostType></Machine></Machines>");
        WriteLab("nowhere", "<Lab><DefaultVirtualizationEngine>Azure</DefaultVirtualizationEngine></Lab>", "<Machines><Machine><Name>m1</Name></Machine></Machines>");
        WriteLab("other", "<Lab><DefaultVirtualizationEngine>VMWare</DefaultVirtualizationEngine></Lab>", "<Machines><Machine><Name>m1</Name></Machine></Machines>");

        Assert.Null(Places.WhyNotManaged(Read("azlab1")));
        Assert.Null(Places.WhyNotManaged(HyperVLab("lab1", "lab1-DC1")));
        Assert.Contains("both this host and Azure", Places.WhyNotManaged(Read("mixed")));
        Assert.Contains("where in Azure", Places.WhyNotManaged(Read("nowhere")));
        Assert.Contains("this platform", Places.WhyNotManaged(Read("other")));
    }

    [Fact]
    public void ADamagedDefinition_IsReported_NotReadAsALabWithoutMachines()
    {
        File.WriteAllText(Path.Combine(_store, "azlab1", "Lab.xml"), "<Lab><Name>azlab1</Na");

        var lab = Read("azlab1");

        Assert.Null(Places.WhyNotManaged(lab)); // that it cannot be read is reason enough
        Assert.Contains("Lab.xml", lab.ParseError);
        Assert.Equal(2, lab.Machines.Count);
        Assert.DoesNotContain(CleanupPlanner.Plan(Inventory([lab])).SelectMany(f => f.Actions), _ => true);
    }

    // ---- Inventory ----

    [Fact]
    public void AnAzureMachine_IsNeverMatchedToAVmOfTheSameName()
    {
        var overview = LabInventoryBuilder.Build([Read("azlab1")], [Vm("azlab1-DC1")]);

        var machine = overview.Labs.Single().Machines.Single(m => m.Name == "azlab1-DC1");
        Assert.False(machine.IsDeployed);
        Assert.Equal("azlab1-DC1", Assert.Single(overview.UnmanagedMachines).Name);
    }

    [Fact]
    public void AnAzureLab_IsUnknown_NeverMissingFromThisHost()
    {
        var lab = LabInventoryBuilder.Build([Read("azlab1")], []).Labs.Single();

        Assert.Equal(LabHealth.Unknown, lab.Health);
        Assert.Contains("Azure", lab.HealthDetail);
        Assert.All(lab.Machines, m => Assert.True(m.HostStateUnknown && !m.IsMissing));
        Assert.Empty(lab.SwitchNames);
    }

    [Fact]
    public void ALabThatNamesNoSubscription_SaysWhereToLookForIt()
    {
        WriteLab("nowhere", "<Lab><DefaultVirtualizationEngine>Azure</DefaultVirtualizationEngine></Lab>", "<Machines><Machine><Name>m1</Name></Machine></Machines>");

        var lab = LabInventoryBuilder.Build([Read("nowhere")], [], azure: new AzureMachineView { SubscriptionId = "sub1", Machines = [], ResourceGroups = [] }).Labs.Single();

        Assert.Equal(LabHealth.Unknown, lab.Health);
        Assert.Contains("does not say which Azure subscription", lab.HealthDetail);
        Assert.Contains("'AutomatedLab: nowhere'", lab.HealthDetail);
    }

    [Fact]
    public void MachinesOfTheSameName_AreSharedOnlyWithinOneResourceGroup()
    {
        CopyAzureLab("azlab1-backup");
        var elsewhere = CopyAzureLab("azlab2");
        var path = Path.Combine(elsewhere, "Lab.xml");
        File.WriteAllText(path, File.ReadAllText(path).Replace(">azlab1<", ">azlab2<"));

        var overview = LabInventoryBuilder.Build(
            [Read("azlab1"), Read("azlab1-backup"), Read("azlab2"), HyperVLab("lab1", "azlab1-DC1", "azlab1-WEB1")], []);
        LabOverview Lab(string name) => overview.Labs.Single(l => l.Name == name);

        Assert.Equal(["azlab1"], Lab("azlab1-backup").DuplicateOf);
        Assert.Equal(["azlab1-backup"], Lab("azlab1").Machines[0].SharedWithLabs);
        Assert.False(Lab("azlab2").IsDuplicateOfAnotherLab);
        Assert.Empty(Lab("lab1").DuplicateOf);
        Assert.Empty(Lab("lab1").Machines[0].SharedWithLabs);

        // Three machines called azlab1-DC1: one in each group, one here.
        Assert.Equal(3, overview.DistinctMachines.Count(m => m.Name == "azlab1-DC1"));
    }

    [Fact]
    public void AVmWithAResourceName_IsFoundByThatName()
    {
        WriteLab("lab1", "<Lab />", "<Machines><Machine><Name>web1</Name><FriendlyName>lab1-web1</FriendlyName></Machine></Machines>");

        var overview = LabInventoryBuilder.Build([Read("lab1")], [Vm("lab1-web1")]);

        Assert.True(overview.Labs.Single().Machines.Single().IsDeployed);
        Assert.Empty(overview.UnmanagedMachines);
    }

    // ---- Map ----

    [Fact]
    public void TheMap_MarksAzureMachines_AndDrawsNoSwitchForTheirNetwork()
    {
        var graph = LabGraphBuilder.Build(LabInventoryBuilder.Build(
            [Read("azlab1")], [], [new HostVirtualSwitch { Id = "s1", Name = "azlab1", SwitchType = SwitchType.Internal }]));

        Assert.All(graph.Nodes.Where(n => n.Kind != GraphNodeKind.Switch), n => Assert.Equal(GraphPlatform.Azure, n.Platform));

        var hostSwitch = Assert.Single(graph.Nodes, n => n.Kind == GraphNodeKind.Switch);
        Assert.Empty(hostSwitch.Subnets);
        Assert.DoesNotContain(graph.Edges, e => e.ToId == hostSwitch.Id);
    }

    // ---- Cleanup ----

    private CleanupInventory Inventory(
        IReadOnlyList<Lab> labs, IReadOnlyList<CleanupHostVm>? vms = null, IReadOnlyList<HostVirtualSwitch>? switches = null) => new()
    {
        Labs = labs,
        HostVms = vms ?? [],
        Switches = switches ?? [],
        AttachedDiskPaths = (vms ?? []).SelectMany(v => v.DiskPaths).ToHashSet(StringComparer.OrdinalIgnoreCase),
        Roots = new CleanupRoots(_store, [VmRoot], @"C:\ProgramData\LabManager"),
    };

    private static CleanupHostVm HostVm(string name, string folder) => new()
    {
        Id = "vm-" + name, Name = name, State = VmState.Off, Path = Path.Combine(folder, name),
        DiskPaths = [Path.Combine(folder, name, name + ".vhdx")],
    };

    [Fact]
    public void Cleanup_LeavesAzureLabsAlone_WhateverHyperVHas()
    {
        CopyAzureLab("azlab1-backup");
        WriteLab("azempty", "<Lab><DefaultVirtualizationEngine>Azure</DefaultVirtualizationEngine></Lab>", "<Machines />");

        var findings = CleanupPlanner.Plan(Inventory(new LabStoreReader(_store).ReadAllLabs()));

        Assert.Empty(findings);
    }

    [Fact]
    public void Cleanup_TellsLocalVmsAndAzureMachinesOfTheSameNameApart()
    {
        var findings = CleanupPlanner.Plan(Inventory([Read("azlab1")],
        [
            HostVm("azlab1-DC1", VmRoot),                  // in AutomatedLab's folder: an orphan, no Hyper-V lab defines it
            HostVm("azlab1-tools", @"C:\Users\Public\VMs"), // only named like the Azure lab: somebody's own VM
        ]));

        var orphan = Assert.Single(findings);
        Assert.Equal((FindingKind.OrphanVm, "azlab1-DC1"), (orphan.Kind, orphan.Target));
    }

    [Fact]
    public void Cleanup_KeepsAHyperVLab_WhoseMachinesAnAzureLabAlsoNames()
    {
        var names = Read("azlab1").Machines.Select(m => m.Name).ToArray();
        var local = HyperVLab("lab1", names);

        var findings = CleanupPlanner.Plan(Inventory([Read("azlab1"), local], names.Select(n => HostVm(n, VmRoot)).ToList()));

        Assert.Empty(findings);
    }

    [Fact]
    public async Task ApplyingCleanup_RefusesAFolderThatTurnedOutToBeAnAzureLab()
    {
        var executor = new CleanupExecutor(
            new CleanupRoots(_store, [VmRoot], Path.Combine(_store, "State")), new UnavailableCleanupHyperV(), _ => null, Allowed);
        var action = new CleanupAction
        {
            Kind = CleanupActionKind.DeleteLabFolder, Target = Path.Combine(_store, "azlab1"), Description = "d", Destructive = true,
        };

        Assert.Contains("Azure", Assert.Single(executor.DryRun([action])).BlockedReason);

        var report = await executor.ExecuteAsync([action], new Dictionary<string, string> { [action.Id] = action.ConfirmationName });

        Assert.False(report.Results.Single().Success);
        Assert.True(File.Exists(Path.Combine(_store, "azlab1", "Lab.xml")));
    }

    // ---- Deleting a definition ----

    [Theory]
    [InlineData("<Lab><DefaultVirtualizationEngine>Azure</DefaultVirtualizationEngine></Lab>", "<Machines />")]
    [InlineData("<Lab />", "<Machines><Machine><HostType>Azure</HostType></Machine></Machines>")]
    [InlineData("<Lab><VirtualNetworks><VirtualNetwork Name=\"n\" HostType=\"Azure\" /></VirtualNetworks></Lab>", "<Machines />")]
    [InlineData("<Lab><AzureSettings /></Lab>", "<Machines />")]
    [InlineData("<Lab><DefaultVirtualizationEngine>Azure</DefaultVirtualizationEngine><Dam", "")] // damaged file
    public void DeletingADefinition_IsRefused_WhenItPointsToAzure(string labXml, string machinesXml)
    {
        var folder = WriteLab("suspect", labXml, machinesXml);

        var ex = Assert.Throws<InvalidOperationException>(() => LabDefinitionDeleter.Delete(folder, _store, Allowed));

        Assert.Contains("Azure", ex.Message);
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void DeletingADefinition_IsRefused_WhenOnlyTheDeploymentTemplateIsLeft()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_store, "rest")).FullName;
        File.WriteAllText(Path.Combine(folder, "armtemplate.json"), "{}");

        Assert.Throws<InvalidOperationException>(() => LabDefinitionDeleter.Delete(folder, _store, Allowed));
    }

    [Theory]
    [InlineData("lab1")]
    [InlineData("lab2")]
    public void ARealHyperVDefinition_HasNoSignOfAzure(string name) =>
        Assert.Null(AzureDefinitionCheck.Find(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)));

    // ---- Modify ----

    [Fact]
    public void ModifyLab_RefusesALabThatIsPartlyInAzure()
    {
        var definition = HyperVLab("lab1", "dc1", "web1");
        var mixed = new Lab
        {
            Name = "lab1", DirectoryPath = definition.DirectoryPath,
            Machines = [.. definition.Machines, new LabMachine { Name = "az1", Platform = LabPlatform.Azure }],
        };
        var lab = LabInventoryBuilder.Build([mixed], [Vm("dc1"), Vm("web1")]).Labs.Single();
        var draft = LabDraftFromDefinition.Create(lab);
        draft.RemoveMachines([draft.Machines[1]]);

        var plan = LabModifyPlanner.Plan(LabDraftFromDefinition.Create(lab), draft, new HostCapacity(), ModifyContext.From(lab));

        Assert.False(plan.CanApply);
        Assert.Contains(plan.Errors, e => e.Message.Contains("neither on this host nor in one resource group in Azure"));
    }
}
