using LabManager.Core.Graph;
using LabManager.Core.Models;

namespace LabManager.App.SampleData;

/// <summary>
/// A map with everything a feature can add to it: Azure groups, machines, networks and gateways, in a group and in
/// none, and connections in every state, from a gateway, a machine and a network. A feature supplies the same with
/// <see cref="Features.FeatureModule.CreateGraphContributors"/>.
/// </summary>
internal static class SampleMap
{
    public static LabGraph Hybrid { get; } = new()
    {
        Nodes =
        [
            Group("lab:lab1", "lab1", GraphPlatform.HyperV, LabHealth.Healthy),
            Machine("machine:dc1", "lab1-DC1", "lab1", "10.10.1.10", VmState.Running, "lab1-net", "RootDC"),
            Machine("machine:srv1", "lab1-SRV1", "lab1", "10.10.1.21", VmState.Running, "lab1-net", "WebServer"),
            Machine("machine:srv2", "lab1-SRV2", "lab1", null, VmState.Saved, "lab1-net", "FileServer"),
            Gateway("hybrid:gw-lab1", "lab1-gateway", "lab1", "198.51.100.20", GraphPlatform.HyperV, "lab1-net"),
            Network("switch:lab1-net", "lab1-net", "10.10.1.0/24", GraphPlatform.HyperV),

            Group("lab:lab2", "lab2", GraphPlatform.HyperV, LabHealth.Healthy),
            Machine("machine:cl1", "lab2-CL1", "lab2", null, VmState.Off, "lab2-net"),
            Machine("machine:rt1", "lab2-RT1", "lab2", "10.10.2.4", VmState.Running, "lab2-net", "Routing"),
            Network("switch:lab2-net", "lab2-net", "10.10.2.0/24", GraphPlatform.HyperV),

            Machine("machine:agent", "build-agent", LabGraphBuilder.UnmanagedCluster, "172.20.4.17", VmState.Running, "Default Switch"),
            Network("switch:Default Switch", "Default Switch", "", GraphPlatform.HyperV),
            Network("switch:isolated", "isolated", "", GraphPlatform.HyperV),

            // Two ways out of this computer, in no group. One serves several labs, and both lead to the same network.
            Gateway("network:nat", "LabManager-NAT", "", "10.10.0.0/16", GraphPlatform.HyperV),
            Gateway("network:default", "NAT of Windows", "", null, GraphPlatform.HyperV),
            Network("network:host", "Network of this host", "192.168.1.0/24", GraphPlatform.HyperV),

            Group("azure:rg-hub", "rg-hub", GraphPlatform.Azure),
            Gateway("azure:vpngw-hub", "vpngw-hub", "azure:rg-hub", "203.0.113.10", GraphPlatform.Azure, "vnet-hub"),
            Network("azure:vnet-hub", "vnet-hub", "10.20.0.0/16", GraphPlatform.Azure),

            Group("azure:rg-lab3", "rg-lab3", GraphPlatform.Azure),
            Machine("azure:lab3-DC1", "lab3-DC1", "azure:rg-lab3", "10.30.1.4", VmState.Running, "vnet-lab3", "RootDC"),
            Machine("azure:lab3-SQL1", "lab3-SQL1", "azure:rg-lab3", "10.30.1.5", VmState.Running, "vnet-lab3", "SQLServer2022"),
            Machine("azure:lab3-WEB1", "lab3-WEB1", "azure:rg-lab3", "10.30.1.6", VmState.Off, "vnet-lab3", "WebServer"),
            Network("azure:vnet-lab3", "vnet-lab3", "10.30.0.0/16", GraphPlatform.Azure),

            Gateway("azure:vpngw-branch", "vpngw-branch", "", "203.0.113.24", GraphPlatform.Azure),
            Network("azure:vnet-branch", "vnet-branch", "10.40.0.0/16", GraphPlatform.Azure),
        ],
        Edges =
        [
            Tunnel("hybrid:gw-lab1", "azure:vpngw-hub", "cn-lab1", GraphLinkState.Up),
            Tunnel("machine:rt1", "azure:vpngw-branch", "cn-lab2", GraphLinkState.Down),
            Tunnel("azure:vnet-hub", "azure:vnet-lab3", "peer-lab3", GraphLinkState.Unknown),
            Link("switch:lab1-net", "network:nat"),
            Link("switch:lab2-net", "network:nat"),
            Link("network:nat", "network:host"),
            Link("switch:Default Switch", "network:default"),
            Link("network:default", "network:host"),
            Link("azure:vnet-branch", "azure:vpngw-branch"),
        ],
    };

    private static GraphNode Group(string id, string name, GraphPlatform platform, LabHealth? health = null) => new()
    {
        Id = id, Kind = GraphNodeKind.Lab, Label = name, Platform = platform, Health = health,
        Cluster = platform == GraphPlatform.Azure ? id : name,
    };

    private static GraphNode Machine(
        string id, string name, string cluster, string? address, VmState state, string network, params string[] roles) => new()
    {
        Id = id, Kind = GraphNodeKind.Machine, Label = name, Cluster = cluster, IpAddress = address, State = state, Roles = roles,
        Platform = id.StartsWith("azure:", StringComparison.Ordinal) ? GraphPlatform.Azure : GraphPlatform.HyperV,
        Switches = [new GraphSwitchRef(network, [])],
    };

    private static GraphNode Gateway(string id, string name, string cluster, string? address, GraphPlatform platform, params string[] networks) => new()
    {
        Id = id, Kind = GraphNodeKind.Gateway, Label = name, Cluster = cluster, IpAddress = address, Platform = platform,
        Switches = networks.Select(n => new GraphSwitchRef(n, [])).ToList(),
    };

    private static GraphNode Network(string id, string name, string range, GraphPlatform platform) => new()
    {
        Id = id, Kind = GraphNodeKind.Switch, Label = name, Platform = platform, Subnets = range.Length > 0 ? [range] : [],
    };

    private static GraphEdge Link(string from, string to) => new() { FromId = from, ToId = to };

    private static GraphEdge Tunnel(string from, string to, string name, GraphLinkState state) =>
        new() { FromId = from, ToId = to, Kind = GraphEdgeKind.Tunnel, Label = name, State = state };
}
