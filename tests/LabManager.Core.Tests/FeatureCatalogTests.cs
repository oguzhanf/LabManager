using LabManager.Core.Capabilities;
using LabManager.Core.Features;
using LabManager.Core.Graph;
using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.Core.Tests;

public class FeatureCatalogTests
{
    private static FeaturePage Page(
        string tag, NavigationSection section, CapabilityArea? area = null, int order = 0, string? openedFrom = null) => new()
    {
        Tag = tag, Title = tag, PageType = typeof(object), Section = section, Area = area, Order = order, OpenedFrom = openedFrom,
    };

    private static readonly FeaturePage[] Pages =
    [
        Page("Cleanup", NavigationSection.Operations, CapabilityArea.Cleanup, order: 2),
        Page("Jobs", NavigationSection.Operations, order: 1),
        Page("Labs", NavigationSection.Labs, CapabilityArea.Labs),
        Page("LabDetail", NavigationSection.Labs, CapabilityArea.Labs, openedFrom: "Labs"),
        Page("Azure", NavigationSection.Azure, CapabilityArea.Azure),
    ];

    private static IEnumerable<string> Menu(FeatureCatalog catalog, IAccessPolicy access) =>
        catalog.GetMenu(access).Select(g => $"{g.Section.Section}: {string.Join(", ", g.Pages.Select(p => p.Tag))}");

    [Fact]
    public void TheMenu_FollowsTheSections_AndLeavesOutPagesOfAreasThatAreOff()
    {
        var catalog = new FeatureCatalog(Pages);

        Assert.Equal(["Labs: Labs", "Azure: Azure", "Operations: Jobs, Cleanup"], Menu(catalog, MemoryAccessStore.Policy()));

        Assert.Equal(["Labs: Labs", "Operations: Jobs"], Menu(catalog, MemoryAccessStore.Policy(
            (CapabilityArea.Azure, AccessLevel.Off), (CapabilityArea.Cleanup, AccessLevel.Off))));
    }

    [Fact]
    public void APageWithoutAMenuItem_KeepsTheItemOfThePageItWasOpenedFrom()
    {
        var catalog = new FeatureCatalog(Pages);

        Assert.Equal("Labs", catalog.MenuPageFor("LabDetail")!.Tag);
        Assert.Equal("Jobs", catalog.MenuPageFor("Jobs")!.Tag);
        Assert.Null(catalog.MenuPageFor("Nowhere"));
    }

    [Fact]
    public void ClashingTags_AndPagesOpenedFromNowhere_AreRefused()
    {
        Assert.Throws<ArgumentException>(() => new FeatureCatalog([.. Pages, Page("Labs", NavigationSection.Home)]));
        Assert.Throws<ArgumentException>(() => new FeatureCatalog([Page("Child", NavigationSection.Labs, openedFrom: "Missing")]));
    }
}

public class GraphComposerTests
{
    private sealed class Contributor(CapabilityArea area, Func<GraphContribution> contribute) : IGraphContributor
    {
        public CapabilityArea Area => area;

        public Task<GraphContribution> ContributeAsync(HostOverview overview, CancellationToken cancellationToken) =>
            Task.FromResult(contribute());
    }

    private static readonly HostOverview Host = new()
    {
        Switches = [new HostVirtualSwitch { Id = "s1", Name = "lab1", SwitchType = SwitchType.Internal }],
    };

    private static GraphNode Node(string id, GraphNodeKind kind, string cluster = "") =>
        new() { Id = id, Kind = kind, Label = id, Cluster = cluster, Platform = GraphPlatform.Azure };

    private static readonly GraphContribution Azure = new()
    {
        Nodes = [Node("azure:rg", GraphNodeKind.Lab, "rg"), Node("azure:vm", GraphNodeKind.Machine, "rg"), Node("azure:gw", GraphNodeKind.Gateway)],
    };

    private static readonly GraphContribution Link = new()
    {
        Edges =
        [
            new GraphEdge
            {
                FromId = LabGraphBuilder.SwitchIdPrefix + "lab1", ToId = "azure:gw",
                Kind = GraphEdgeKind.Tunnel, Label = "link1", State = GraphLinkState.Down,
            },
        ],
    };

    /// <summary>These tests are about what is on the map, and not about how fast a busy computer answers.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(1);

    private static Task<ComposedGraph> ComposeAsync(IAccessPolicy access, params IGraphContributor[] contributors) =>
        new GraphComposer(contributors, access, Patience).ComposeAsync(Host);

    [Fact]
    public async Task OneFeatureCanLinkTheHostToAnotherFeaturesNodes()
    {
        var map = await ComposeAsync(MemoryAccessStore.Policy(),
            new Contributor(CapabilityArea.Azure, () => Azure), new Contributor(CapabilityArea.Hybrid, () => Link));

        Assert.Empty(map.Problems);

        var data = MorphoGraphAdapter.Build(map.Graph);
        var index = data.Nodes.Select((n, i) => (n.Id, i)).ToDictionary(n => n.Id, n => n.i);

        var tunnel = Assert.Single(data.Relations);
        Assert.Equal((index["switch:lab1"], index["azure:gw"], "tunnel", "Down"), (tunnel.From, tunnel.To, tunnel.Kind, tunnel.State));
        Assert.Equal(index["azure:rg"], data.CellParent[index["azure:vm"]]);
        Assert.Equal(("gateway", "azure"), (data.Nodes[index["azure:gw"]].Kind, data.Nodes[index["azure:gw"]].Platform));
    }

    [Fact]
    public async Task AFailingContributor_LosesOnlyItsOwnPart_AndDanglingEdgesAreDropped()
    {
        var map = await ComposeAsync(MemoryAccessStore.Policy(),
            new Contributor(CapabilityArea.Azure, () => throw new InvalidOperationException("signed out")),
            new Contributor(CapabilityArea.Hybrid, () => Link));

        Assert.Equal("lab1", Assert.Single(map.Graph.Nodes).Label);
        Assert.Empty(map.Graph.Edges); // its gateway is not there, and a renderer would read past its data
        Assert.Equal(2, map.Problems.Count);
        Assert.Contains("signed out", map.Problems[0]);
    }

    [Fact]
    public async Task TheMapOfALab_HasOfTheFeatures_OnlyWhatBelongsToTheLab()
    {
        static Lab Lab(string name) => new()
        {
            Name = name, DirectoryPath = name, DefaultVirtualizationEngine = "Azure", Azure = new AzureLabSettings { SubscriptionId = "s", ResourceGroup = name },
            Machines = [new LabMachine { Name = name + "-DC1", Platform = LabPlatform.Azure }, new LabMachine { Name = name + "-WEB1", Platform = LabPlatform.Azure }],
        };
        var overview = LabInventoryBuilder.Build([Lab("azlab1"), Lab("azlab2")], []);
        string IdOf(string machine) => LabGraphBuilder.MachineIdOf(overview.DistinctMachines.Single(m => m.Name == machine));
        static GraphEdge Edge(string from, string to, GraphEdgeKind kind = GraphEdgeKind.Link) => new() { FromId = from, ToId = to, Kind = kind };

        // Both networks have the same name, and are connected with each other. One gateway is in the group of the lab, one in none.
        var azure = new GraphContribution
        {
            Nodes =
            [
                Node("net1", GraphNodeKind.Switch) with { Label = "vnet" }, Node("net2", GraphNodeKind.Switch) with { Label = "vnet" },
                Node("nat1", GraphNodeKind.Gateway, "azlab1"), Node("vpn", GraphNodeKind.Gateway), Node("stranger", GraphNodeKind.Machine, "rg"),
            ],
            Edges =
            [
                Edge(IdOf("azlab1-DC1"), "net1"), Edge("net1", "nat1"), Edge("net1", "vpn"), Edge("stranger", "net1"), Edge("net1", "net2", GraphEdgeKind.Tunnel),
            ],
        };
        var composer = new GraphComposer([new Contributor(CapabilityArea.Azure, () => azure)], MemoryAccessStore.Policy(), Patience);

        var map = await composer.ComposeForLabAsync(overview, "AZLAB1");

        Assert.Empty(map.Problems);
        Assert.Equal(["lab:azlab1", IdOf("azlab1-DC1"), IdOf("azlab1-WEB1"), "net1", "nat1"], map.Graph.Nodes.Select(n => n.Id));
        Assert.Equal(["net1"], map.Graph.FindNetworks()[IdOf("azlab1-DC1")]);
        Assert.DoesNotContain(map.Graph.Edges, e => e.Kind == GraphEdgeKind.Tunnel);

        Assert.Empty((await composer.ComposeForLabAsync(overview, "gone")).Graph.Nodes);
    }

    private sealed class ReadingContributor : IGraphContributor
    {
        public CapabilityArea Area => CapabilityArea.Azure;

        public event Action? Changed;

        public Task<GraphContribution> ContributeAsync(HostOverview overview, CancellationToken cancellationToken) =>
            Task.FromResult(GraphContribution.Empty);

        public void FinishReading() => Changed?.Invoke();
    }

    [Fact]
    public void WhatAContributorReports_ReachesTheMap_UntilTheMapIsClosed()
    {
        // The first one does not know the event, like every contributor written before it existed.
        var reading = new ReadingContributor();
        var composer = new GraphComposer([new Contributor(CapabilityArea.Hybrid, () => Link), reading], MemoryAccessStore.Policy());
        var reports = 0;
        void Count() => reports++;

        composer.Changed += Count;
        reading.FinishReading();
        composer.Changed -= Count;
        reading.FinishReading();

        Assert.Equal(1, reports);
    }

    [Fact]
    public async Task AContributorOfAnAreaThatIsOff_IsNotAsked()
    {
        var map = await ComposeAsync(MemoryAccessStore.Policy((CapabilityArea.Azure, AccessLevel.Off)),
            new Contributor(CapabilityArea.Azure, () => throw new InvalidOperationException("asked")));

        Assert.Empty(map.Problems);
        Assert.Single(map.Graph.Nodes);
    }
}
