using System.Text.Json;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.LabStore;
using LabManager.Core.Models;

namespace LabManager.Core.Tests;

/// <summary>
/// Verifies the lab graph maps correctly onto morpho's circuit model. morpho
/// derives its links as (net.driverCell, pin.cell), so an error here produces a
/// silently wrong picture rather than a crash.
/// </summary>
public class MorphoGraphAdapterTests
{
    private static IReadOnlyList<Lab> Fixtures() =>
        new LabStoreReader(Path.Combine(AppContext.BaseDirectory, "Fixtures")).ReadAllLabs();

    private static HostVirtualMachine Vm(string name, string? switchName = "externalswitch") =>
        new()
        {
            Id = "vm-" + name,
            Name = name,
            State = VmState.Running,
            GuestIpAddresses = ["10.10.99.3"],
            NetworkAdapters = switchName is null
                ? []
                : [new HostNetworkAdapter { Name = "Network Adapter", SwitchName = switchName }],
        };

    private static LabGraph ForestTwoGraph(params HostVirtualMachine[] host) =>
        LabGraphBuilder.Build(LabInventoryBuilder.Build(
            Fixtures().Where(l => l.Name == "lab2").ToList(),
            host,
            [new HostVirtualSwitch { Id = "s1", Name = "externalswitch", SwitchType = SwitchType.External }]));

    /// <summary>Reproduces morpho's own link derivation from force_layout.js.</summary>
    private static HashSet<(int, int)> DeriveLinks(MorphoGraphData data)
    {
        var links = new HashSet<(int, int)>();

        for (var p = 0; p < data.PinNet.Length; p++)
        {
            var net = data.PinNet[p];
            if (net == -1) continue;

            var source = data.NetDriverCell[net];
            var target = data.PinCell[p];
            if (source == -1 || target == -1) continue;
            if (data.CellActive[source] == 0 || data.CellActive[target] == 0) continue;

            links.Add(source < target ? (source, target) : (target, source));
        }

        return links;
    }

    [Fact]
    public void Build_CreatesOneCellPerNode()
    {
        var graph = ForestTwoGraph(Vm("lab2-dc01"));
        var data = MorphoGraphAdapter.Build(graph);

        Assert.Equal(graph.Nodes.Count, data.CellCount);
        Assert.Equal(graph.Nodes.Count, data.CellParent.Length);
        Assert.Equal(graph.Nodes.Count, data.CellActive.Length);
        Assert.Equal(graph.Nodes.Count, data.Nodes.Count);
        Assert.True(data.CellCapacity >= data.CellCount);
    }

    [Fact]
    public void Build_MarksEveryCellActive()
    {
        var data = MorphoGraphAdapter.Build(ForestTwoGraph(Vm("lab2-dc01")));

        // An inactive cell is skipped by the layout entirely and would vanish.
        Assert.All(data.CellActive, a => Assert.Equal(1, a));
    }

    [Fact]
    public void Build_PreservesNodeOrderSoIndicesMatch()
    {
        var graph = ForestTwoGraph(Vm("lab2-dc01"));
        var data = MorphoGraphAdapter.Build(graph);

        // The renderer looks up presentation data by cell index.
        Assert.Equal(graph.Nodes.Select(n => n.Id), data.Nodes.Select(n => n.Id));
    }

    [Fact]
    public void Build_ProducesOneLinkPerEdge()
    {
        var graph = ForestTwoGraph(Vm("lab2-dc01"), Vm("lab2-dc02"));
        var data = MorphoGraphAdapter.Build(graph);

        Assert.Equal(graph.Edges.Count, data.PinNet.Length);
        Assert.Equal(graph.Edges.Count, data.PinCell.Length);
        Assert.Equal(graph.Edges.Count, data.NetDriverCell.Length);
    }

    [Fact]
    public void DerivedLinks_MatchTheOriginalEdges()
    {
        var graph = ForestTwoGraph(Vm("lab2-dc01"), Vm("lab2-dc02"));
        var data = MorphoGraphAdapter.Build(graph);

        var index = graph.Nodes
            .Select((n, i) => (n.Id, i))
            .ToDictionary(e => e.Id, e => e.i, StringComparer.Ordinal);

        var expected = graph.Edges
            .Select(e => (From: index[e.FromId], To: index[e.ToId]))
            .Select(e => e.From < e.To ? (e.From, e.To) : (e.To, e.From))
            .ToHashSet();

        Assert.Equal(expected, DeriveLinks(data));
    }

    [Fact]
    public void Build_SetsAMachinesParentToItsLabCell()
    {
        var graph = ForestTwoGraph(Vm("lab2-dc01"));
        var data = MorphoGraphAdapter.Build(graph);

        var labIndex = graph.Nodes
            .Select((n, i) => (n, i))
            .Single(e => e.n.Kind == GraphNodeKind.Lab).i;

        var machineIndices = graph.Nodes
            .Select((n, i) => (n, i))
            .Where(e => e.n.Kind == GraphNodeKind.Machine)
            .Select(e => e.i);

        // morpho seeds a child beside its parent, which is what keeps labs together.
        Assert.All(machineIndices, i => Assert.Equal(labIndex, data.CellParent[i]));
    }

    [Fact]
    public void Build_LabsAndSwitchesAreRoots()
    {
        var graph = ForestTwoGraph(Vm("lab2-dc01"));
        var data = MorphoGraphAdapter.Build(graph);

        var roots = graph.Nodes
            .Select((n, i) => (n, i))
            .Where(e => e.n.Kind is GraphNodeKind.Lab or GraphNodeKind.Switch)
            .Select(e => e.i);

        Assert.All(roots, i => Assert.Equal(-1, data.CellParent[i]));
    }

    [Fact]
    public void Build_UnmanagedMachineHasNoParent()
    {
        var graph = LabGraphBuilder.Build(LabInventoryBuilder.Build([], [Vm("stray", switchName: null)]));
        var data = MorphoGraphAdapter.Build(graph);

        var machine = graph.Nodes
            .Select((n, i) => (n, i))
            .Single(e => e.n.Kind == GraphNodeKind.Machine).i;

        // Its cluster is a label, not a real lab cell, so there is nothing to parent to.
        Assert.Equal(-1, data.CellParent[machine]);
    }

    [Fact]
    public void Build_CarriesPresentationDataForTheRenderer()
    {
        var graph = ForestTwoGraph(Vm("lab2-dc01"));
        var data = MorphoGraphAdapter.Build(graph);

        var dc = data.Nodes.Single(n => n.Label == "lab2-dc01");

        Assert.Equal("machine", dc.Kind);
        Assert.Equal("lab2", dc.Cluster);
        Assert.Equal("10.10.99.3", dc.Ip);
        Assert.Equal(["RootDC"], dc.Roles);
        Assert.Equal("Running", dc.State);
        Assert.False(dc.Missing);
    }

    [Fact]
    public void Build_MarksMachinesMissingFromTheHost()
    {
        var data = MorphoGraphAdapter.Build(ForestTwoGraph(Vm("lab2-dc01")));

        Assert.Contains(data.Nodes, n => n.Missing);
        Assert.DoesNotContain(data.Nodes, n => n.Label == "lab2-dc01" && n.Missing);
    }

    [Fact]
    public void Build_EmptyGraphIsStillValidForTheEngine()
    {
        var data = MorphoGraphAdapter.Build(new LabGraph());

        Assert.Equal(0, data.CellCount);
        Assert.Empty(data.PinNet);

        // morpho allocates against capacity and zero would be rejected.
        Assert.True(data.CellCapacity >= 1);
    }

    [Fact]
    public void ToJson_EmitsTheFieldNamesTheEngineExpects()
    {
        var json = MorphoGraphAdapter.ToJson(ForestTwoGraph(Vm("lab2-dc01")));

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        foreach (var field in new[]
                 {
                     "cellCapacity", "cellCount", "cellParent", "cellActive",
                     "pinNet", "pinCell", "netDriverCell", "nodes",
                 })
        {
            Assert.True(root.TryGetProperty(field, out _), $"missing field '{field}'");
        }

        Assert.Equal(JsonValueKind.Array, root.GetProperty("cellParent").ValueKind);
    }

    [Fact]
    public void ToJson_EmitsCellActiveAsAnArrayOfNumbers()
    {
        // A byte[] here would serialise as a Base64 string. The page would build a
        // Uint8Array of zeros, every cell would read as inactive, morpho's relax()
        // would return immediately, and the graph would silently never move.
        var json = MorphoGraphAdapter.ToJson(ForestTwoGraph(Vm("lab2-dc01")));

        using var document = JsonDocument.Parse(json);
        var active = document.RootElement.GetProperty("cellActive");

        Assert.Equal(JsonValueKind.Array, active.ValueKind);
        Assert.NotEmpty(active.EnumerateArray().ToList());
        Assert.All(active.EnumerateArray(), value =>
        {
            Assert.Equal(JsonValueKind.Number, value.ValueKind);
            Assert.Equal(1, value.GetInt32());
        });
    }

    [Fact]
    public void ToJson_EmitsEveryIndexArrayAsNumbers()
    {
        var json = MorphoGraphAdapter.ToJson(ForestTwoGraph(Vm("lab2-dc01")));

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        foreach (var field in new[] { "cellParent", "cellActive", "pinNet", "pinCell", "netDriverCell" })
        {
            var element = root.GetProperty(field);
            Assert.Equal(JsonValueKind.Array, element.ValueKind);
            Assert.All(element.EnumerateArray(),
                v => Assert.Equal(JsonValueKind.Number, v.ValueKind));
        }
    }

    [Fact]
    public void Build_HandlesTheRealHostScaleWithoutDanglingIndices()
    {
        var graph = LabGraphBuilder.Build(LabInventoryBuilder.Build(
            Fixtures().ToList(), [Vm("lab1-DC01"), Vm("lab2-dc01")]));

        var data = MorphoGraphAdapter.Build(graph);

        // Every index the engine dereferences must be in range, or the WASM layout
        // reads outside its buffers.
        Assert.All(data.CellParent, p => Assert.InRange(p, -1, data.CellCount - 1));
        Assert.All(data.PinCell, c => Assert.InRange(c, 0, data.CellCount - 1));
        Assert.All(data.NetDriverCell, c => Assert.InRange(c, 0, data.CellCount - 1));
        Assert.All(data.PinNet, n => Assert.InRange(n, 0, data.NetDriverCell.Length - 1));
    }

    [Fact]
    public void Build_ParentChainNeverCycles()
    {
        var data = MorphoGraphAdapter.Build(LabGraphBuilder.Build(
            LabInventoryBuilder.Build(Fixtures().ToList(), [Vm("lab1-DC01")])));

        for (var i = 0; i < data.CellCount; i++)
        {
            var seen = new HashSet<int>();
            var current = data.CellParent[i];

            while (current != -1)
            {
                Assert.True(seen.Add(current), $"cell {i} has a cyclic parent chain");
                current = data.CellParent[current];
            }
        }
    }
}
