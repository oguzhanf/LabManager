using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Tests;

public class LabGraphTests
{
    private static IReadOnlyList<Lab> Fixtures() =>
        new LabStoreReader(Path.Combine(AppContext.BaseDirectory, "Fixtures")).ReadAllLabs();

    private static HostVirtualMachine Vm(string name, string? switchName = "externalswitch") =>
        new()
        {
            Id = "vm-" + name,
            Name = name,
            State = VmState.Running,
            NetworkAdapters = switchName is null
                ? []
                : [new HostNetworkAdapter { Name = "Network Adapter", SwitchName = switchName }],
        };

    private static HostOverview BuildForestTwo(params HostVirtualMachine[] host) =>
        LabInventoryBuilder.Build(
            Fixtures().Where(l => l.Name == "lab2").ToList(),
            host,
            [new HostVirtualSwitch { Id = "s1", Name = "externalswitch", SwitchType = SwitchType.External }]);

    [Fact]
    public void Build_CreatesALabNodeAndAMachineNodePerMachine()
    {
        var graph = LabGraphBuilder.Build(BuildForestTwo(Vm("lab2-dc01"), Vm("lab2-dc02")));

        Assert.Single(graph.Nodes.Where(n => n.Kind == GraphNodeKind.Lab));
        Assert.Equal(4, graph.Nodes.Count(n => n.Kind == GraphNodeKind.Machine));
    }

    [Fact]
    public void Build_LinksEveryMachineToItsLab()
    {
        var graph = LabGraphBuilder.Build(BuildForestTwo(Vm("lab2-dc01")));

        var labId = LabGraphBuilder.LabIdPrefix + "lab2";
        var machineIds = graph.Nodes
            .Where(n => n.Kind == GraphNodeKind.Machine).Select(n => n.Id).ToHashSet();

        var linked = graph.Edges.Where(e => e.FromId == labId).Select(e => e.ToId).ToHashSet();

        Assert.Equal(machineIds, linked);
    }

    [Fact]
    public void Build_LinksMachinesToTheirSwitch()
    {
        var graph = LabGraphBuilder.Build(BuildForestTwo(Vm("lab2-dc01")));

        var switchId = LabGraphBuilder.SwitchIdPrefix + "externalswitch";

        Assert.Contains(graph.Nodes, n => n.Id == switchId && n.Kind == GraphNodeKind.Switch);
        Assert.Contains(graph.Edges, e => e.ToId == switchId);
    }

    [Fact]
    public void Build_CarriesAddressRolesAndStateOntoMachineNodes()
    {
        var graph = LabGraphBuilder.Build(BuildForestTwo(Vm("lab2-dc01")));

        var dc = graph.Nodes.Single(n => n.Label == "lab2-dc01");

        Assert.Equal("10.10.99.3", dc.IpAddress);
        Assert.Equal(["RootDC"], dc.Roles);
        Assert.Equal(VmState.Running, dc.State);
        Assert.NotNull(dc.Machine);
    }

    [Fact]
    public void Build_MarksMachinesMissingFromTheHost()
    {
        var graph = LabGraphBuilder.Build(BuildForestTwo(Vm("lab2-dc01")));

        var missing = graph.Nodes.Where(n => n.Kind == GraphNodeKind.Machine && n.IsMissing).ToList();

        Assert.Equal(3, missing.Count);
        Assert.DoesNotContain(missing, n => n.Label == "lab2-dc01");
    }

    [Fact]
    public void Build_DrawsASharedMachineOnceButLinksItToBothLabs()
    {
        var overview = LabInventoryBuilder.Build(Fixtures().ToList(), [Vm("lab1-DC01")]);
        var graph = LabGraphBuilder.Build(overview);

        var nodes = graph.Nodes.Where(n => n.Label == "lab1-DC01").ToList();
        var node = Assert.Single(nodes);

        var linkingLabs = graph.Edges
            .Where(e => e.ToId == node.Id && e.FromId.StartsWith(LabGraphBuilder.LabIdPrefix))
            .Select(e => e.FromId)
            .ToList();

        Assert.Equal(2, linkingLabs.Count);
        Assert.Contains(LabGraphBuilder.LabIdPrefix + "lab1", linkingLabs);
        Assert.Contains(LabGraphBuilder.LabIdPrefix + "lab1ext", linkingLabs);
    }

    [Fact]
    public void Build_PlacesUnmanagedVmsInTheirOwnCluster()
    {
        var overview = LabInventoryBuilder.Build([], [Vm("stray")]);
        var graph = LabGraphBuilder.Build(overview);

        var node = graph.Nodes.Single(n => n.Kind == GraphNodeKind.Machine);

        Assert.True(node.IsUnmanaged);
        Assert.Equal(LabGraphBuilder.UnmanagedCluster, node.Cluster);
    }

    [Fact]
    public void Build_AddsASwitchNodeForASwitchTheHostNoLongerHas()
    {
        // A lab can reference a switch that has since been deleted.
        var overview = LabInventoryBuilder.Build(
            Fixtures().Where(l => l.Name == "lab2").ToList(), [], switches: []);

        var graph = LabGraphBuilder.Build(overview);

        Assert.Contains(graph.Nodes,
            n => n.Kind == GraphNodeKind.Switch && n.Label == "externalswitch");
    }

    [Fact]
    public void Build_EveryEdgeReferencesRealNodes()
    {
        var overview = LabInventoryBuilder.Build(Fixtures().ToList(), [Vm("lab1-DC01"), Vm("lab2-dc01")]);
        var graph = LabGraphBuilder.Build(overview);

        var ids = graph.Nodes.Select(n => n.Id).ToHashSet();

        Assert.All(graph.Edges, e =>
        {
            Assert.Contains(e.FromId, ids);
            Assert.Contains(e.ToId, ids);
        });
    }

    [Fact]
    public void Build_NodeIdsAreUnique()
    {
        var overview = LabInventoryBuilder.Build(Fixtures().ToList(), [Vm("lab1-DC01")]);
        var graph = LabGraphBuilder.Build(overview);

        Assert.Equal(graph.Nodes.Count, graph.Nodes.Select(n => n.Id).Distinct().Count());
    }
}

public class ForceDirectedLayoutTests
{
    private static LabGraph BuildGraph(int labCount, int machinesPerLab)
    {
        var nodes = new List<GraphNode>();
        var edges = new List<GraphEdge>();

        for (var l = 0; l < labCount; l++)
        {
            var labId = $"lab:{l}";
            nodes.Add(new GraphNode { Id = labId, Kind = GraphNodeKind.Lab, Label = $"lab{l}", Cluster = $"lab{l}" });

            for (var m = 0; m < machinesPerLab; m++)
            {
                var machineId = $"machine:{l}-{m}";
                nodes.Add(new GraphNode
                {
                    Id = machineId, Kind = GraphNodeKind.Machine,
                    Label = $"vm{l}-{m}", Cluster = $"lab{l}",
                });
                edges.Add(new GraphEdge { FromId = labId, ToId = machineId });
            }
        }

        return new LabGraph { Nodes = nodes, Edges = edges };
    }

    [Fact]
    public void Compute_ReturnsAPositionForEveryNode()
    {
        var graph = BuildGraph(3, 5);

        var positions = ForceDirectedLayout.Compute(graph);

        Assert.Equal(graph.Nodes.Count, positions.Count);
        Assert.Equal(
            graph.Nodes.Select(n => n.Id).OrderBy(i => i),
            positions.Select(p => p.Id).OrderBy(i => i));
    }

    [Fact]
    public void Compute_KeepsEveryNodeInsideTheCanvas()
    {
        var options = new LayoutOptions { Width = 1200, Height = 800 };

        var positions = ForceDirectedLayout.Compute(BuildGraph(4, 8), options);

        Assert.All(positions, p =>
        {
            Assert.InRange(p.X, 0, options.Width);
            Assert.InRange(p.Y, 0, options.Height);
        });
    }

    [Fact]
    public void Compute_IsDeterministic()
    {
        // A layout that moved on every refresh would be unreadable.
        var graph = BuildGraph(3, 6);

        var first = ForceDirectedLayout.Compute(graph);
        var second = ForceDirectedLayout.Compute(graph);

        Assert.Equal(first, second);
    }

    [Fact]
    public void Compute_SeparatesNodesRatherThanStackingThem()
    {
        var positions = ForceDirectedLayout.Compute(BuildGraph(3, 6));

        var distinct = positions
            .Select(p => (Math.Round(p.X, 1), Math.Round(p.Y, 1)))
            .Distinct()
            .Count();

        Assert.Equal(positions.Count, distinct);
    }

    [Fact]
    public void Compute_KeepsALabsMachinesCloserToEachOtherThanToAnotherLabs()
    {
        var positions = ForceDirectedLayout.Compute(BuildGraph(3, 6))
            .ToDictionary(p => p.Id);

        double Spread(int lab)
        {
            var members = positions.Where(p => p.Key.EndsWith($":{lab}") || p.Key.Contains($":{lab}-"))
                .Select(p => p.Value).ToList();

            var cx = members.Average(p => p.X);
            var cy = members.Average(p => p.Y);

            return members.Average(p => Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy)));
        }

        double CentreDistance(int a, int b)
        {
            var ma = positions.Where(p => p.Key.Contains($":{a}")).Select(p => p.Value).ToList();
            var mb = positions.Where(p => p.Key.Contains($":{b}")).Select(p => p.Value).ToList();

            var dx = ma.Average(p => p.X) - mb.Average(p => p.X);
            var dy = ma.Average(p => p.Y) - mb.Average(p => p.Y);

            return Math.Sqrt(dx * dx + dy * dy);
        }

        Assert.True(Spread(0) < CentreDistance(0, 1),
            "Labs are not visually separated: a lab's own spread exceeds the distance between labs.");
    }

    [Fact]
    public void Compute_HandlesAnEmptyGraph() =>
        Assert.Empty(ForceDirectedLayout.Compute(new LabGraph()));

    [Fact]
    public void Compute_HandlesASingleNode()
    {
        var graph = new LabGraph
        {
            Nodes = [new GraphNode { Id = "only", Kind = GraphNodeKind.Lab, Label = "only" }],
        };

        var position = Assert.Single(ForceDirectedLayout.Compute(graph));

        Assert.Equal("only", position.Id);
    }

    [Fact]
    public void Compute_HandlesNodesWithNoEdges()
    {
        var graph = new LabGraph
        {
            Nodes =
            [
                new GraphNode { Id = "a", Kind = GraphNodeKind.Switch, Label = "a" },
                new GraphNode { Id = "b", Kind = GraphNodeKind.Switch, Label = "b" },
            ],
        };

        Assert.Equal(2, ForceDirectedLayout.Compute(graph).Count);
    }

    [Fact]
    public void Compute_IgnoresEdgesPointingAtUnknownNodes()
    {
        var graph = new LabGraph
        {
            Nodes = [new GraphNode { Id = "a", Kind = GraphNodeKind.Lab, Label = "a" },
                     new GraphNode { Id = "b", Kind = GraphNodeKind.Machine, Label = "b" }],
            Edges = [new GraphEdge { FromId = "a", ToId = "does-not-exist" }],
        };

        Assert.Equal(2, ForceDirectedLayout.Compute(graph).Count);
    }

    [Fact]
    public void Compute_HandlesTheRealHostScale()
    {
        // 38 machines across 6 labs plus switches, which is this host today.
        var graph = BuildGraph(6, 7);

        var positions = ForceDirectedLayout.Compute(graph);

        Assert.Equal(graph.Nodes.Count, positions.Count);
        Assert.All(positions, p => Assert.False(double.IsNaN(p.X) || double.IsNaN(p.Y)));
    }
}
