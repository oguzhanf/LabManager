using LabManager.Core.Capabilities;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Tests;

/// <summary>
/// Regression tests for the 2026-12 review: backup labs, absent machines shared by
/// several labs, Hyper-V failure, boundaries in the graph payload, and layout.
/// The reference host has lab1 plus lab1-backup-* copies that define the same VMs.
/// </summary>
public class ReviewFixTests
{
    private static IReadOnlyList<Lab> Fixtures() =>
        new LabStoreReader(Path.Combine(AppContext.BaseDirectory, "Fixtures")).ReadAllLabs();

    private static Lab Lab1() => Fixtures().Single(l => l.Name == "lab1");

    /// <summary>A copy of a lab under another name, as a backup directory is.</summary>
    private static Lab CopyOf(Lab lab, string name) => new()
    {
        Name = name,
        DirectoryPath = lab.DirectoryPath + "-" + name,
        Machines = lab.Machines,
        Networks = lab.Networks,
    };

    private static HostVirtualMachine Vm(string name, string id = "", string? switchName = null) => new()
    {
        Id = id.Length > 0 ? id : "vm-" + name,
        Name = name,
        State = VmState.Running,
        NetworkAdapters = switchName is null
            ? []
            : [new HostNetworkAdapter { Name = "Network Adapter", SwitchName = switchName }],
    };

    private static IReadOnlyList<HostVirtualMachine> HostFor(Lab lab) =>
        lab.Machines.Select(m => Vm(m.Name)).ToList();

    // ---- Duplicate / backup health ----

    [Fact]
    public void Backup_IsFlaggedAsDuplicateAndTheOriginalIsNot()
    {
        var lab1 = Lab1();
        var labs = new[] { lab1, CopyOf(lab1, "lab1-backup-20260301") };

        var overview = LabInventoryBuilder.Build(labs, HostFor(lab1));

        var original = overview.Labs.Single(l => l.Name == "lab1");
        var backup = overview.Labs.Single(l => l.Name == "lab1-backup-20260301");

        Assert.Equal(LabHealth.Healthy, original.Health);
        Assert.False(original.IsDuplicateOfAnotherLab);

        Assert.Equal(LabHealth.DuplicateOfAnotherLab, backup.Health);
        Assert.True(backup.IsDuplicateOfAnotherLab);
        Assert.Equal(["lab1"], backup.DuplicateOf);
        Assert.Contains("every machine is also defined by 'lab1'", backup.HealthDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("backup copy", backup.HealthDetail);
    }

    [Fact]
    public void Backup_IsFlaggedEvenWhenListedBeforeTheOriginal()
    {
        var lab1 = Lab1();
        var labs = new[] { CopyOf(lab1, "lab1-backup-20260301"), lab1 };

        var overview = LabInventoryBuilder.Build(labs, HostFor(lab1));

        Assert.Equal(LabHealth.DuplicateOfAnotherLab, overview.Labs.Single(l => l.Name == "lab1-backup-20260301").Health);
        Assert.Equal(LabHealth.Healthy, overview.Labs.Single(l => l.Name == "lab1").Health);
    }

    [Fact]
    public void TwoIdenticalLabs_DoNotBothCountAsDuplicates()
    {
        var lab1 = Lab1();
        var labs = new[] { CopyOf(lab1, "alpha"), CopyOf(lab1, "beta") };

        var overview = LabInventoryBuilder.Build(labs, HostFor(lab1));

        // Exactly one is the original, so the user can tell which to keep.
        Assert.Single(overview.Labs, l => !l.IsDuplicateOfAnotherLab);
    }

    [Fact]
    public void AnExtensionLabWithMachinesOfItsOwnIsNotADuplicate()
    {
        var lab1 = Lab1();
        var extension = new Lab
        {
            Name = "lab1-extension",
            DirectoryPath = "x",
            Machines = [lab1.Machines[0], new LabMachine { Name = "ext-only" }],
        };

        var overview = LabInventoryBuilder.Build([lab1, extension], HostFor(lab1));

        Assert.All(overview.Labs, l => Assert.False(l.IsDuplicateOfAnotherLab));
    }

    [Fact]
    public void DistinctMachines_PutsASharedMachineInTheOriginalLabNotTheBackup()
    {
        var lab1 = Lab1();
        var labs = new[] { CopyOf(lab1, "lab1-backup-1"), lab1 };

        var overview = LabInventoryBuilder.Build(labs, HostFor(lab1));
        var machine = overview.DistinctMachines.Single(m => m.Name == "lab1-DC01");

        Assert.Equal("lab1", machine.LabName);
    }

    // ---- Absent machine shared by several labs ----

    [Fact]
    public void MissingMachineDefinedByThreeLabs_IsOneNodeKeyedByName()
    {
        var lab1 = Lab1();
        var labs = new[] { lab1, CopyOf(lab1, "lab1-backup-1"), CopyOf(lab1, "lab1-backup-2") };

        // lab1-clvn109 is defined in all three lab directories but not on the host.
        var host = lab1.Machines.Where(m => m.Name != "lab1-clvn109").Select(m => Vm(m.Name)).ToList();

        var overview = LabInventoryBuilder.Build(labs, host);

        var copies = overview.Labs.SelectMany(l => l.Machines).Where(m => m.Name == "lab1-clvn109").ToList();
        Assert.Equal(3, copies.Count);
        Assert.Single(copies.Select(m => m.IdentityKey).Distinct());
        Assert.Equal("defined:lab1-clvn109", copies[0].IdentityKey);

        Assert.Single(overview.DistinctMachines, m => m.Name == "lab1-clvn109");

        var graph = LabGraphBuilder.Build(overview);
        var node = Assert.Single(graph.Nodes, n => n.Kind == GraphNodeKind.Machine && n.Label == "lab1-clvn109");
        Assert.True(node.IsMissing);
        Assert.Equal(["lab1", "lab1-backup-1", "lab1-backup-2"], node.Labs);
        Assert.Equal("lab1", node.Cluster);

        // One edge per lab that defines it, so each lab still reaches the machine.
        Assert.Equal(3, graph.Edges.Count(e => e.ToId == node.Id && e.FromId.StartsWith("lab:")));
    }

    [Fact]
    public void AMachineFoundOnTheHostByIdStillCollapsesAcrossLabs()
    {
        var lab1 = Lab1();
        var labs = new[] { lab1, CopyOf(lab1, "lab1-backup-1") };

        var overview = LabInventoryBuilder.Build(labs, HostFor(lab1));
        var graph = LabGraphBuilder.Build(overview);

        Assert.Single(graph.Nodes, n => n.Label == "lab1-DC01");
    }

    // ---- Duplicate VM names on the host ----

    [Fact]
    public void DuplicateHostNames_AreAllKeptAndFlagged()
    {
        var lab = Fixtures().Single(l => l.Name == "lab2");
        var host = new[]
        {
            Vm("lab2-dc01", id: "b-second"),
            Vm("lab2-dc01", id: "a-first"),
        };

        var overview = LabInventoryBuilder.Build([lab], host);

        var bound = overview.Labs.Single().Machines.Single(m => m.Name == "lab2-dc01");
        Assert.Equal("a-first", bound.Host!.Id);
        Assert.True(bound.HostNameCollision);

        // The other VM of that name is not silently dropped.
        var extra = Assert.Single(overview.UnmanagedMachines);
        Assert.Equal("b-second", extra.Host!.Id);
        Assert.True(extra.HostNameCollision);
    }

    // ---- Hyper-V failure ----

    [Fact]
    public void WhenHyperVFailed_LabsAndMachinesAreUnknownNeverMissing()
    {
        var overview = LabInventoryBuilder.Build(Fixtures(), [], hostStateKnown: false);

        Assert.False(overview.HostStateKnown);

        var withMachines = overview.Labs.Where(l => l.Machines.Count > 0).ToList();
        Assert.NotEmpty(withMachines);

        Assert.All(withMachines, l =>
        {
            Assert.Equal(LabHealth.Unknown, l.Health);
            Assert.DoesNotContain("missing from this host", l.HealthDetail);
            Assert.All(l.Machines, m =>
            {
                Assert.False(m.IsMissing);
                Assert.False(m.IsDeployed);
                Assert.Equal(VmState.Unknown, m.State);
            });
        });

        var graph = LabGraphBuilder.Build(overview);
        Assert.DoesNotContain(graph.Nodes, n => n.IsMissing);
    }

    [Fact]
    public void WhenHyperVFailed_AnyVmsPassedInAreIgnored()
    {
        var lab = Fixtures().Single(l => l.Name == "lab2");

        var overview = LabInventoryBuilder.Build([lab], [Vm("lab2-dc01"), Vm("stray")], hostStateKnown: false);

        Assert.Empty(overview.UnmanagedMachines);
    }

    [Fact]
    public void Lab3_ReadFromDiskKeepsItsNoMachinesVerdictEvenWithoutHyperV()
    {
        // Real reader over the real network-only directory: nothing to be unknown about.
        var lab3 = Fixtures().Single(l => l.Name == "lab3");

        var overview = LabInventoryBuilder.Build([lab3], [], hostStateKnown: false);
        var lab = Assert.Single(overview.Labs);

        Assert.Equal(LabHealth.NoMachinesDefined, lab.Health);
        Assert.True(lab3.IsAbandonedCreation);
        Assert.Contains("lab folder can be deleted", lab.HealthDetail);
    }

    // ---- Adapter: labs[], switches[], subnets ----

    [Fact]
    public void Adapter_CarriesLabsSwitchesAndSubnetsOnMachineNodes()
    {
        var lab = new Lab
        {
            Name = "alpha",
            DirectoryPath = "x",
            Networks = [new VirtualNetworkDefinition { Name = "corp", Subnets = ["10.1.0.0/24"] }],
            Machines =
            [
                new LabMachine
                {
                    Name = "alpha-dc",
                    NetworkAdapters =
                    [
                        new LabNetworkAdapter { SwitchName = "corp", Ipv4Address = "10.1.0.5", Ipv4PrefixLength = 24 },
                        new LabNetworkAdapter { SwitchName = "mgmt", Ipv4Address = "172.16.9.7", Ipv4PrefixLength = 20 },
                    ],
                },
            ],
        };
        var backup = new Lab { Name = "alpha-backup", DirectoryPath = "y", Machines = lab.Machines };

        var overview = LabInventoryBuilder.Build([lab, backup], []);
        var data = MorphoGraphAdapter.Build(LabGraphBuilder.Build(overview));

        var machine = Assert.Single(data.Nodes, n => n.Kind == "machine");
        Assert.Equal(["alpha", "alpha-backup"], machine.Labs);
        Assert.Equal("alpha", machine.Cluster);

        var corp = Assert.Single(machine.Switches, s => s.Name == "corp");
        Assert.Equal(["10.1.0.0/24"], corp.Subnets);

        // No subnet in the definition: derived from the planned address and prefix.
        var mgmt = Assert.Single(machine.Switches, s => s.Name == "mgmt");
        Assert.Equal(["172.16.0.0/20"], mgmt.Subnets);

        var corpSwitch = Assert.Single(data.Nodes, n => n.Kind == "switch" && n.Label == "corp");
        Assert.Equal(["10.1.0.0/24"], corpSwitch.Subnets);

        var backupNode = Assert.Single(data.Nodes, n => n.Kind == "lab" && n.Label == "alpha-backup");
        Assert.Equal("DuplicateOfAnotherLab", backupNode.Health);
    }

    [Fact]
    public void Adapter_ParentIsThePrimaryLabNotAnArbitraryFirstOne()
    {
        var lab1 = Lab1();
        var labs = new[] { CopyOf(lab1, "lab1-backup-1"), lab1 };

        var graph = LabGraphBuilder.Build(LabInventoryBuilder.Build(labs, HostFor(lab1)));
        var data = MorphoGraphAdapter.Build(graph);

        var machineIndex = graph.Nodes.ToList().FindIndex(n => n.Label == "lab1-DC01");
        var parent = data.CellParent[machineIndex];

        Assert.Equal("lab:lab1", graph.Nodes[parent].Id);
    }

    [Fact]
    public void Adapter_JsonUsesTheFieldNamesTheRendererReads()
    {
        var overview = LabInventoryBuilder.Build(Fixtures(), []);
        var json = MorphoGraphAdapter.ToJson(LabGraphBuilder.Build(overview));

        Assert.Contains("\"labs\":", json);
        Assert.Contains("\"switches\":", json);
        Assert.Contains("\"subnets\":", json);
    }

    [Theory]
    [InlineData("10.10.99.3", 24, "10.10.99.0/24")]
    [InlineData("192.168.1.130", 25, "192.168.1.128/25")]
    [InlineData("10.0.0.1", 8, "10.0.0.0/8")]
    [InlineData("", 24, "")]
    [InlineData("not-an-ip", 24, "")]
    [InlineData("10.0.0.1", 0, "")]
    public void NetworkOf_ComputesTheContainingNetwork(string address, int prefix, string expected) =>
        Assert.Equal(expected, LabGraphBuilder.NetworkOf(address, prefix));

    // ---- Packing and layout ----

    [Fact]
    public void ShelfPacker_NeverOverlapsAndRespectsTheWidthLimit()
    {
        var items = Enumerable.Range(0, 25)
            .Select(i => new PackItem($"lab{i}", 200 + (i * 37 % 300), 120 + (i * 53 % 400)))
            .ToList();

        var width = ShelfPacker.SuggestWidth(items, 40);
        var placed = ShelfPacker.Pack(items, width, 40);

        Assert.Equal(items.Count, placed.Count);

        foreach (var a in placed)
        {
            Assert.True(a.X + a.Width <= width + a.Width, "item starts within the limit");
            foreach (var b in placed.Where(b => b.Id != a.Id))
            {
                var overlap = a.X < b.X + b.Width && b.X < a.X + a.Width
                           && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
                Assert.False(overlap, $"{a.Id} overlaps {b.Id}");
            }
        }

        Assert.Equal(placed, ShelfPacker.Pack(items, width, 40)); // deterministic
        Assert.All(placed.Where(p => p.X > 0), p => Assert.True(p.X + p.Width <= width));
    }

    [Fact]
    public void LabGraphLayout_GivesEveryLabItsOwnNonOverlappingRegionContainingItsMachines()
    {
        var lab1 = Lab1();
        var forest = Fixtures().Single(l => l.Name == "lab2");
        var labs = new[] { lab1, CopyOf(lab1, "lab1-backup-1"), forest };

        var host = HostFor(lab1).Concat(HostFor(forest))
            .Select(v => Vm(v.Name, switchName: "externalswitch")).ToList();

        var graph = LabGraphBuilder.Build(LabInventoryBuilder.Build(labs, host));
        var layout = LabGraphLayout.Compute(graph);

        Assert.Equal(graph.Nodes.Count, layout.Positions.Count);
        Assert.Equal(3, layout.Regions.Count);

        foreach (var a in layout.Regions)
            foreach (var b in layout.Regions.Where(b => b.LabId != a.LabId))
            {
                var overlap = a.X < b.X + b.Width && b.X < a.X + a.Width
                           && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
                Assert.False(overlap, $"{a.Name} overlaps {b.Name}");
            }

        var byId = layout.Positions.ToDictionary(p => p.Id);

        foreach (var machine in graph.Nodes.Where(n => n.Kind == GraphNodeKind.Machine))
        {
            var region = layout.Regions.Single(r => r.LabId == "lab:" + machine.Cluster);
            var p = byId[machine.Id];

            Assert.InRange(p.X - LabGraphLayout.CardWidth / 2, region.X, region.X + region.Width);
            Assert.InRange(p.X + LabGraphLayout.CardWidth / 2, region.X, region.X + region.Width);
            Assert.InRange(p.Y - LabGraphLayout.CardHeight / 2, region.Y, region.Y + region.Height);
            Assert.InRange(p.Y + LabGraphLayout.CardHeight / 2, region.Y, region.Y + region.Height);
        }
    }

    [Fact]
    public void LabGraphLayout_PlacesWhatAFeatureAdds_AGatewayInItsGroup_AndAMachineWithoutOne()
    {
        static GraphNode Node(string id, GraphNodeKind kind, string cluster = "") =>
            new() { Id = id, Kind = kind, Label = id, Cluster = cluster, Platform = GraphPlatform.Azure };

        var layout = LabGraphLayout.Compute(new LabGraph
        {
            Nodes =
            [
                Node("group", GraphNodeKind.Lab, "azure:rg"),
                Node("vm", GraphNodeKind.Machine, "azure:rg"),
                Node("gateway", GraphNodeKind.Gateway, "azure:rg"),
                Node("lone-vm", GraphNodeKind.Machine, "azure:other"),
                Node("lone-gateway", GraphNodeKind.Gateway),
            ],
        });

        var region = Assert.Single(layout.Regions);
        bool IsInside(string id) => layout.Positions.Single(p => p.Id == id) is var p
            && p.X > region.X && p.X < region.X + region.Width && p.Y > region.Y && p.Y < region.Y + region.Height;

        Assert.True(IsInside("vm"));
        Assert.True(IsInside("gateway"));
        Assert.False(IsInside("lone-vm"));
        Assert.False(IsInside("lone-gateway"));
    }

    /// <summary>
    /// Three lab networks behind one NAT, the switch of Windows behind another, both to one network outside, and a VPN
    /// gateway with its network. Many other networks fill the narrow rows.
    /// </summary>
    private static LabGraph WaysOut()
    {
        static GraphNode Node(string id, GraphNodeKind kind, string cluster = "", params string[] networks) => new()
        {
            Id = id, Kind = kind, Label = id, Cluster = cluster, Switches = networks.Select(n => new GraphSwitchRef(n, [])).ToList(),
        };
        static GraphEdge Link(string from, string to) => new() { FromId = from, ToId = to };

        return new LabGraph
        {
            Nodes =
            [
                Node("lab", GraphNodeKind.Lab, "lab"),
                Node("vm", GraphNodeKind.Machine, "lab", "net1", "net2", "net3", "default"),
                Node("gateway-in-lab", GraphNodeKind.Gateway, "lab", "net1"),
                .. Enumerable.Range(1, 7).Select(i => Node($"unused{i}", GraphNodeKind.Switch)),
                Node("outside", GraphNodeKind.Switch), Node("default", GraphNodeKind.Switch), Node("net1", GraphNodeKind.Switch),
                Node("net2", GraphNodeKind.Switch), Node("net3", GraphNodeKind.Switch), Node("vnet", GraphNodeKind.Switch),
                Node("nat", GraphNodeKind.Gateway), Node("windows-nat", GraphNodeKind.Gateway), Node("vpn", GraphNodeKind.Gateway),
            ],
            Edges =
            [
                Link("lab", "vm"), Link("vm", "net1"), Link("gateway-in-lab", "net1"),
                Link("net1", "nat"), Link("net2", "nat"), Link("net3", "nat"), Link("nat", "outside"),
                Link("default", "windows-nat"), Link("windows-nat", "outside"), Link("vnet", "vpn"),
                new GraphEdge { FromId = "net1", ToId = "vpn", Kind = GraphEdgeKind.Tunnel, Label = "link1" },
            ],
        };
    }

    [Fact]
    public void OnlyLinksToAGatewayInNoGroup_AreDrawn()
    {
        var graph = WaysOut();
        string[] expected = ["net1-nat", "net2-nat", "net3-nat", "outside-nat", "default-windows-nat", "outside-windows-nat", "vnet-vpn"];

        Assert.Equal(expected.Order(), graph.FindGatewayLines().Select(l => $"{l.NetworkId}-{l.GatewayId}").Order());

        var data = MorphoGraphAdapter.Build(graph);
        Assert.Equal(expected.Order(), data.Relations.Where(r => r.Kind == "gateway").Select(r => $"{data.Nodes[r.From].Id}-{data.Nodes[r.To].Id}").Order());
        Assert.Single(data.Relations, r => r.Kind != "gateway");
    }

    [Fact]
    public void LabGraphLayout_NeverRunsALineBehindAnotherCard()
    {
        var layout = LabGraphLayout.Compute(WaysOut());
        var cards = layout.Positions.Where(p => p.Id is not "lab" and not "vm" and not "gateway-in-lab").ToList();

        Assert.Equal(7, layout.Lines.Count);

        foreach (var a in cards)
            foreach (var b in cards.Where(b => b.Id != a.Id))
                Assert.False(Math.Abs(a.X - b.X) < LabGraphLayout.CardWidth && Math.Abs(a.Y - b.Y) < LabGraphLayout.PillHeight, $"{a.Id} overlaps {b.Id}");

        foreach (var line in layout.Lines)
            for (var t = 0.02; t < 1; t += 0.02)
            {
                var (x, y) = (line.X1 + t * (line.X2 - line.X1), line.Y1 + t * (line.Y2 - line.Y1));
                Assert.DoesNotContain(cards, c => Math.Abs(c.X - x) < LabGraphLayout.CardWidth / 2 && Math.Abs(c.Y - y) < LabGraphLayout.PillHeight / 2);
            }
    }

    [Fact]
    public void LabGraphLayout_IsDeterministic()
    {
        var lab1 = Lab1();
        var graph = LabGraphBuilder.Build(LabInventoryBuilder.Build([lab1], HostFor(lab1)));

        Assert.Equal(LabGraphLayout.Compute(graph).Positions, LabGraphLayout.Compute(graph).Positions);
    }

    [Fact]
    public void LabGraphLayout_HandlesAnEmptyGraph()
    {
        var layout = LabGraphLayout.Compute(new LabGraph());

        Assert.Empty(layout.Positions);
        Assert.Empty(layout.Regions);
    }

    // ---- Delete definition only ----

    [Fact]
    public void LabDefinitionDeleter_RefusesPathsOutsideTheStore()
    {
        var root = Path.Combine(Path.GetTempPath(), "labstore-" + Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(Path.GetTempPath(), "outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);

        try
        {
            Assert.Throws<InvalidOperationException>(() => LabDefinitionDeleter.Delete(outside, root, MemoryAccessStore.Policy()));
            Assert.Throws<InvalidOperationException>(() => LabDefinitionDeleter.Delete(root, root, MemoryAccessStore.Policy()));
            Assert.Throws<InvalidOperationException>(() =>
                LabDefinitionDeleter.Delete(Path.Combine(root, "..", Path.GetFileName(outside)), root, MemoryAccessStore.Policy()));

            Assert.True(Directory.Exists(outside));
            Assert.True(Directory.Exists(root));
        }
        finally
        {
            Directory.Delete(root, true);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void LabDefinitionDeleter_RejectsASiblingSharingTheRootsNamePrefix()
    {
        Assert.False(LabDefinitionDeleter.IsInsideStore(@"C:\ProgramData\AutomatedLab\Labs2\x", @"C:\ProgramData\AutomatedLab\Labs"));
        Assert.False(LabDefinitionDeleter.IsInsideStore(@"C:\ProgramData\AutomatedLab\Labs", @"C:\ProgramData\AutomatedLab\Labs"));
        Assert.True(LabDefinitionDeleter.IsInsideStore(@"C:\ProgramData\AutomatedLab\Labs\lab1-backup", @"C:\ProgramData\AutomatedLab\Labs\"));
    }

    [Fact]
    public void LabDefinitionDeleter_DeletesOnlyTheNamedLabFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "labstore-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(root, "lab1-backup-1");
        var other = Path.Combine(root, "lab1");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(target, "Lab.xml"), "<x/>");
        File.WriteAllText(Path.Combine(other, "Lab.xml"), "<x/>");

        try
        {
            Assert.Throws<AccessDeniedException>(() =>
                LabDefinitionDeleter.Delete(target, root, MemoryAccessStore.Policy((CapabilityArea.Labs, AccessLevel.View))));
            Assert.True(Directory.Exists(target));

            LabDefinitionDeleter.Delete(target, root, MemoryAccessStore.Policy());

            Assert.False(Directory.Exists(target));
            Assert.True(File.Exists(Path.Combine(other, "Lab.xml")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
