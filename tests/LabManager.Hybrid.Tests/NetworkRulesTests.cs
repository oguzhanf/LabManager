using LabManager.Core.Networking;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Tests;

public class NetworkRulesTests
{
    private static readonly Ipv4Prefix Lab = Ipv4Prefix.Parse("192.168.100.0/24");
    private static readonly Ipv4Prefix Machines = Ipv4Prefix.Parse("10.0.1.0/24");

    /// <summary>What "VirtualNetwork" means once the link exists.</summary>
    private static readonly Ipv4Prefix[] Linked = [Ipv4Prefix.Parse("10.0.0.0/16"), Lab];

    private static readonly SecurityRuleFacts[] Defaults =
    [
        Rule("AllowVnetInBound", 65000, true, "VirtualNetwork", "VirtualNetwork"),
        Rule("AllowAzureLoadBalancerInBound", 65001, true, "AzureLoadBalancer", "*"),
        Rule("DenyAllInBound", 65500, false, "*", "*"),
    ];

    [Fact]
    public void TheDefaultRules_LetALinkedLabIn() => Assert.Null(FindBlock());

    [Fact]
    public void WithoutTheLink_TheDefaultRulesKeepTheLabOut() =>
        Assert.Equal("DenyAllInBound", NetworkRules.FindBlock(Group(), FromLab(), [Ipv4Prefix.Parse("10.0.0.0/16")])!.Rule.Name);

    [Fact]
    public void ARuleThatDeniesEverything_BlocksTotally()
    {
        var block = FindBlock(Rule("OnlyFromBastion", 4000, false, "*", "*"));

        Assert.Equal(("OnlyFromBastion", true), (block!.Rule.Name, block.IsTotal));

        // One for a single port comes first and must not hide it.
        block = FindBlock(Rule("DenySsh", 300, false, "*", "*") with { DestinationPorts = ["22"] }, Rule("OnlyFromBastion", 4000, false, "*", "*"));
        Assert.Equal(("OnlyFromBastion", true), (block!.Rule.Name, block.IsTotal));
    }

    [Fact]
    public void ADenyWithExceptions_OrForSomePortsOnly_BlocksInPart()
    {
        Assert.False(FindBlock(
            Rule("AllowRdp", 300, true, "192.168.0.0/16", "*") with { DestinationPorts = ["3389"] },
            Rule("DenyRest", 4000, false, "*", "*"))!.IsTotal);

        Assert.False(FindBlock(Rule("DenySsh", 300, false, "*", "*") with { DestinationPorts = ["22"] })!.IsTotal);
        Assert.False(FindBlock(Rule("DenyOneMachine", 300, false, "192.168.100.20", "*"))!.IsTotal);
    }

    [Theory]
    [InlineData("10.0.0.0/8")]
    [InlineData("Internet")]
    [InlineData("Storage")]
    public void ADenyForOthers_DoesNotCount(string source) =>
        Assert.Null(FindBlock(Rule("DenyOthers", 300, false, source, "*")));

    [Theory]
    [InlineData("500", 500, true)]
    [InlineData("4000-5000", 4500, true)]
    [InlineData("4000-5000", 500, false)]
    public void APort_IsComparedWithRanges(string ports, int port, bool isBlocked)
    {
        var rule = Rule("DenyVpn", 300, false, "*", "*") with { DestinationPorts = [ports], Protocol = "Udp" };

        var block = NetworkRules.FindBlock(Group(rule), FromLab() with { Protocol = "Udp", Port = port }, Linked);

        Assert.Equal(isBlocked, block is not null);
    }

    [Fact]
    public void ARuleBeforeAnother_GetsTheNearestFreeNumber()
    {
        var blocking = Rule("Deny", 102, false, "*", "*");

        Assert.Equal(100, NetworkRules.PriorityBefore(Group(blocking, Rule("Other", 101, true, "*", "*")), blocking));
        Assert.Null(NetworkRules.PriorityBefore(Group(blocking, Rule("A", 101, true, "*", "*"), Rule("B", 100, true, "*", "*")), blocking));

        // The default rules have numbers a rule of the user cannot have.
        Assert.Equal(4096, NetworkRules.PriorityBefore(Group(), Defaults[2]));
    }

    [Theory]
    [InlineData("192.168.0.0/16", null)]                // The gateway's own route for the lab is more specific.
    [InlineData("192.168.100.0/24", "to-firewall")]     // At equal length the user's route wins.
    [InlineData("192.168.100.128/25", "to-firewall")]   // It takes half of the lab away.
    [InlineData("192.168.101.0/24", null)]
    [InlineData("0.0.0.0/0", null)]
    public void AUsersRoute_TakesTrafficAwayWhenItWins(string destination, string? expected)
    {
        var table = new RouteTableFacts { Id = "rt", Name = "rt", Routes = [new("to-firewall", Ipv4Prefix.Parse(destination), "VirtualAppliance", "10.0.0.4")] };

        Assert.Equal(expected, NetworkRules.FindRouteProblem(table, Lab)?.Detour?.Name);
    }

    [Fact]
    public void ASubnetThatIgnoresGatewayRoutes_NeedsARouteOfItsOwn()
    {
        var table = new RouteTableFacts { Id = "rt", Name = "rt", IgnoresGatewayRoutes = true };
        Assert.Equal(new RouteProblem(null), NetworkRules.FindRouteProblem(table, Lab));

        var withRoute = table with { Routes = [new("to-lab", Lab, "VirtualNetworkGateway")] };
        Assert.Null(NetworkRules.FindRouteProblem(withRoute, Lab));

        // A wider route of the user no longer loses against the gateway's, because that one is not there.
        var withWider = table with { Routes = [new("all-labs", Ipv4Prefix.Parse("192.168.0.0/16"), "VirtualNetworkGateway"), new("drop", Lab, "None")] };
        Assert.Equal("drop", NetworkRules.FindRouteProblem(withWider, Lab)!.Detour!.Name);
    }

    private static RuleBlock? FindBlock(params SecurityRuleFacts[] rules) => NetworkRules.FindBlock(Group(rules), FromLab(), Linked);

    private static Traffic FromLab() => new(IsInbound: true, Lab, Machines);

    private static SecurityGroupFacts Group(params SecurityRuleFacts[] rules) => new() { Id = "nsg", Name = "nsg", Rules = [.. rules, .. Defaults] };

    private static SecurityRuleFacts Rule(string name, int priority, bool allows, string source, string destination) => new()
    {
        Name = name, Priority = priority, IsInbound = true, Allows = allows, Sources = [source], Destinations = [destination],
        SourcePorts = ["*"], DestinationPorts = ["*"],
    };
}
