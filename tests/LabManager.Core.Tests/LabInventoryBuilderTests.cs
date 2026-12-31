using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Tests;

/// <summary>
/// The join between AutomatedLab's definitions and live Hyper-V state. The
/// disagreements between the two are the point: undeployed machines, orphaned VMs
/// and address drift all need to surface rather than be smoothed over.
/// </summary>
public class LabInventoryBuilderTests
{
    private static IReadOnlyList<Lab> Fixtures() =>
        new LabStoreReader(Path.Combine(AppContext.BaseDirectory, "Fixtures")).ReadAllLabs();

    private static HostVirtualMachine Vm(
        string name, VmState state = VmState.Running, string? ip = null, string? switchName = null) =>
        new()
        {
            Id = Guid.NewGuid().ToString(),
            Name = name,
            State = state,
            ProcessorCount = 2,
            MemoryStartupBytes = 2L * 1024 * 1024 * 1024,
            Generation = 2,
            GuestIpAddresses = ip is null ? [] : [ip],
            NetworkAdapters = switchName is null
                ? []
                : [new HostNetworkAdapter { Name = "Network Adapter", SwitchName = switchName }],
        };

    [Fact]
    public void Build_MatchesDefinedMachinesToLiveVmsByName()
    {
        var labs = Fixtures().Where(l => l.Name == "lab2").ToList();
        var host = new[] { Vm("lab2-dc01"), Vm("lab2-dc02"), Vm("lab2-fs01"), Vm("lab2-cl01") };

        var overview = LabInventoryBuilder.Build(labs, host);

        var lab = Assert.Single(overview.Labs);
        Assert.Equal(4, lab.Machines.Count);
        Assert.All(lab.Machines, m => Assert.True(m.IsDeployed));
        Assert.Equal(LabHealth.Healthy, lab.Health);
        Assert.Empty(overview.UnmanagedMachines);
    }

    [Fact]
    public void Build_MatchingIsCaseInsensitive()
    {
        var labs = Fixtures().Where(l => l.Name == "lab2").ToList();
        var host = new[] { Vm("LAB2-DC01") };

        var overview = LabInventoryBuilder.Build(labs, host);

        var dc = overview.Labs.Single().Machines.Single(m => m.Name == "lab2-dc01");
        Assert.True(dc.IsDeployed);
        Assert.Empty(overview.UnmanagedMachines);
    }

    [Fact]
    public void Build_ReportsVmsThatBelongToNoLabAsUnmanaged()
    {
        var labs = Fixtures().Where(l => l.Name == "lab2").ToList();
        var host = new[] { Vm("lab2-dc01"), Vm("some-hand-built-vm") };

        var overview = LabInventoryBuilder.Build(labs, host);

        var unmanaged = Assert.Single(overview.UnmanagedMachines);
        Assert.Equal("some-hand-built-vm", unmanaged.Name);
        Assert.True(unmanaged.IsUnmanaged);
        Assert.False(unmanaged.IsLabManaged);
    }

    [Fact]
    public void Build_FlagsALabWhoseMachinesAreAllAbsent()
    {
        var labs = Fixtures().Where(l => l.Name == "lab2").ToList();

        var overview = LabInventoryBuilder.Build(labs, []);

        var lab = Assert.Single(overview.Labs);
        Assert.Equal(LabHealth.NotDeployed, lab.Health);
        Assert.Contains("missing from this host", lab.HealthDetail);
        Assert.All(lab.Machines, m => Assert.True(m.IsMissing));
    }

    [Fact]
    public void Build_FlagsAPartiallyDeployedLabAndNamesTheMissingMachines()
    {
        var labs = Fixtures().Where(l => l.Name == "lab2").ToList();
        var host = new[] { Vm("lab2-dc01"), Vm("lab2-dc02") };

        var overview = LabInventoryBuilder.Build(labs, host);
        var lab = Assert.Single(overview.Labs);

        Assert.Equal(LabHealth.PartiallyDeployed, lab.Health);
        Assert.Contains("2 of 4", lab.HealthDetail);
        Assert.Contains("lab2-cl01", lab.HealthDetail);
        Assert.Equal(2, lab.DeployedCount);
        Assert.Equal(4, lab.DefinedCount);
    }

    [Fact]
    public void Build_ExplainsAnAbandonedLabCreation()
    {
        // 'lab3' is real: AutomatedLab created the switch and stopped there.
        var labs = Fixtures().Where(l => l.Name == "lab3").ToList();

        var overview = LabInventoryBuilder.Build(labs, []);
        var lab = Assert.Single(overview.Labs);

        Assert.Equal(LabHealth.NoMachinesDefined, lab.Health);
        Assert.Contains("external", lab.HealthDetail);
        Assert.Contains("no machines were ever defined", lab.HealthDetail);
        Assert.Contains("03/18/2026", lab.HealthDetail);
    }

    [Fact]
    public void Machine_PrefersTheGuestReportedAddressOverThePlannedOne()
    {
        var labs = Fixtures().Where(l => l.Name == "lab2").ToList();
        var host = new[] { Vm("lab2-dc01", ip: "10.10.99.3") };

        var overview = LabInventoryBuilder.Build(labs, host);
        var dc = overview.Labs.Single().Machines.Single(m => m.Name == "lab2-dc01");

        Assert.Equal("10.10.99.3", dc.DisplayIpAddress);
        Assert.False(dc.HasAddressDrift);
    }

    [Fact]
    public void Machine_FallsBackToThePlannedAddressWhenTheGuestIsSilent()
    {
        var labs = Fixtures().Where(l => l.Name == "lab2").ToList();
        var host = new[] { Vm("lab2-dc01", state: VmState.Off) };

        var overview = LabInventoryBuilder.Build(labs, host);
        var dc = overview.Labs.Single().Machines.Single(m => m.Name == "lab2-dc01");

        // A stopped machine still shows the address AutomatedLab intends it to have.
        Assert.Equal("10.10.99.3", dc.DisplayIpAddress);
    }

    [Fact]
    public void Machine_ReportsDriftWhenTheLiveAddressDiffersFromThePlan()
    {
        var labs = Fixtures().Where(l => l.Name == "lab2").ToList();
        var host = new[] { Vm("lab2-dc01", ip: "10.10.99.99") };

        var overview = LabInventoryBuilder.Build(labs, host);
        var dc = overview.Labs.Single().Machines.Single(m => m.Name == "lab2-dc01");

        Assert.True(dc.HasAddressDrift);
        Assert.Equal("10.10.99.99", dc.DisplayIpAddress);
    }

    [Fact]
    public void Machine_ExposesRolesFromTheLabDefinition()
    {
        var labs = Fixtures().Where(l => l.Name == "lab2").ToList();

        var overview = LabInventoryBuilder.Build(labs, [Vm("lab2-dc01")]);
        var dc = overview.Labs.Single().Machines.Single(m => m.Name == "lab2-dc01");

        Assert.Equal(["RootDC"], dc.RoleNames);
    }

    [Fact]
    public void Machine_CombinesLiveAndPlannedSwitchNames()
    {
        var labs = Fixtures().Where(l => l.Name == "lab2").ToList();
        var host = new[] { Vm("lab2-dc01", switchName: "externalswitch") };

        var overview = LabInventoryBuilder.Build(labs, host);
        var dc = overview.Labs.Single().Machines.Single(m => m.Name == "lab2-dc01");

        Assert.Equal(["externalswitch"], dc.SwitchNames);
    }

    [Fact]
    public void Build_CountsRunningMachines()
    {
        var labs = Fixtures().Where(l => l.Name == "lab2").ToList();
        var host = new[]
        {
            Vm("lab2-dc01", VmState.Running),
            Vm("lab2-dc02", VmState.Off),
            Vm("lab2-fs01", VmState.Running),
            Vm("lab2-cl01", VmState.Saved),
        };

        var lab = LabInventoryBuilder.Build(labs, host).Labs.Single();

        Assert.Equal(2, lab.RunningCount);
        Assert.Equal(4, lab.DeployedCount);
    }

    [Fact]
    public void Build_ReportsAMachineSharedByAnExtensionLab()
    {
        // Real on the reference host: 'lab1ext' is an extension lab that redefines
        // 'lab1-DC01' and 'lab1-CDC01' from 'lab1'. Both labs legitimately list
        // the machine, and neither is wrong.
        var labs = Fixtures().ToList();

        var overview = LabInventoryBuilder.Build(labs, [Vm("lab1-DC01")]);

        var lab1 = overview.Labs.Single(l => l.Name == "lab1")
            .Machines.Single(m => m.Name == "lab1-DC01");
        var lab1ext = overview.Labs.Single(l => l.Name == "lab1ext")
            .Machines.Single(m => m.Name == "lab1-DC01");

        Assert.True(lab1.IsSharedAcrossLabs);
        Assert.Equal(["lab1ext"], lab1.SharedWithLabs);
        Assert.Equal(["lab1"], lab1ext.SharedWithLabs);

        Assert.Empty(overview.UnmanagedMachines);
    }

    [Fact]
    public void DistinctMachines_DrawsASharedMachineOnlyOnce()
    {
        // The graph must not show one physical VM as two nodes.
        var labs = Fixtures().ToList();

        var overview = LabInventoryBuilder.Build(labs, [Vm("lab1-DC01")]);

        var drawn = overview.DistinctMachines.Count(m => m.Name == "lab1-DC01");
        Assert.Equal(1, drawn);
    }

    [Fact]
    public void Machine_IsNotSharedWhenOnlyOneLabDefinesIt()
    {
        var labs = Fixtures().Where(l => l.Name == "lab2").ToList();

        var overview = LabInventoryBuilder.Build(labs, [Vm("lab2-dc01")]);
        var dc = overview.Labs.Single().Machines.Single(m => m.Name == "lab2-dc01");

        Assert.False(dc.IsSharedAcrossLabs);
        Assert.Empty(dc.SharedWithLabs);
    }

    [Fact]
    public void Build_TotalMachineCountCoversLabAndUnmanagedMachines()
    {
        var labs = Fixtures().Where(l => l.Name == "lab2").ToList();
        var host = new[] { Vm("lab2-dc01"), Vm("stray") };

        var overview = LabInventoryBuilder.Build(labs, host);

        Assert.Equal(5, overview.TotalMachineCount); // 4 defined + 1 unmanaged
    }

    [Fact]
    public void Build_WithNoLabsReportsEveryVmAsUnmanaged()
    {
        var overview = LabInventoryBuilder.Build([], [Vm("a"), Vm("b")]);

        Assert.Empty(overview.Labs);
        Assert.Equal(2, overview.UnmanagedMachines.Count);
    }

    // ---- labs that others can change ----

    private static Lab Lab(string name, params LabMachine[] machines) => new() { Name = name, DirectoryPath = name, Machines = machines };

    private static Lab Distrusted(string name, params LabMachine[] machines) =>
        new() { Name = name, DirectoryPath = name, Machines = machines, TrustProblem = "Lab.xml: it is owned by S-1-5-21-1-2-3-1001" };

    [Theory]
    [InlineData(LabPlatform.HyperV)]
    [InlineData(LabPlatform.Azure)] // one machine here and one in Azure, which has a reason of its own
    public void ALabThatOthersCanChange_SaysWhyNothingUsesIt(LabPlatform second)
    {
        var overview = LabInventoryBuilder.Build([Distrusted("guest", new() { Name = "DC1" }, new() { Name = "SRV1", Platform = second })], [Vm("DC1"), Vm("SRV1")]);
        var lab = Assert.Single(overview.Labs);

        Assert.Equal(LabHealth.NotTrusted, lab.Health);
        Assert.Equal("The definition of lab 'guest' is not used, because somebody besides administrators can change it. Lab.xml: it is owned by S-1-5-21-1-2-3-1001. "
            + "Open Capabilities, 'Lab definitions', to see what can be done.", lab.HealthDetail);
        Assert.Null(Places.WhyNotManaged(lab.Definition));
        Assert.True(lab.Machines[0].IsDeployed);
    }

    [Theory]
    [InlineData(false)] // the same machine in a lab with a shorter name
    [InlineData(true)] // and one more machine
    public void ALabThatOthersCanChange_TakesNoMachineFromAnotherLab(bool hasMore)
    {
        LabMachine[] machines = [new() { Name = "DC1" }, .. hasMore ? [new LabMachine { Name = "SRV1" }] : Array.Empty<LabMachine>()];

        var overview = LabInventoryBuilder.Build([Distrusted("a", machines), Lab("lab1", new LabMachine { Name = "DC1" })], [Vm("DC1"), Vm("SRV1")]);

        Assert.False(overview.Labs.Single(l => l.Name == "lab1").IsDuplicateOfAnotherLab);
        Assert.Equal(!hasMore, overview.Labs.Single(l => l.Name == "a").IsDuplicateOfAnotherLab);
        Assert.Equal("lab1", overview.DistinctMachines.Single(m => m.Name == "DC1").LabName);
    }
}
