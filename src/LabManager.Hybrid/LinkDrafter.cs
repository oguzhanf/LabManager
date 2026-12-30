using System.Text.RegularExpressions;
using LabManager.Core.Networking;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid;

/// <summary>A machine that could end the tunnel.</summary>
/// <param name="Problem">Why it cannot, or null.</param>
public sealed record MachineChoice(MachineRef Machine, string OperatingSystem, bool IsRunning, bool IsRouter, string? Problem);

/// <summary>A DNS server at either end, from the definition of its lab.</summary>
/// <param name="Domain">The domain it knows the names of.</param>
/// <param name="Machine">The machine, for one on this host.</param>
/// <param name="AzureId">The id of the machine, for one in Azure.</param>
public sealed record DnsServerChoice(string Name, string Domain, Ipv4Address Address, MachineRef? Machine = null, string? AzureId = null);

/// <summary>A lab on this host that can be linked.</summary>
public sealed record LabChoice
{
    public required string Name { get; init; }
    public required IReadOnlyList<LabNetworkFacts> Networks { get; init; }

    /// <summary>Why the definition of the lab is not used, or null. The lab has no networks here then, and cannot be linked.</summary>
    public string? Problem { get; init; }

    /// <summary>The best one first.</summary>
    public IReadOnlyList<MachineChoice> Machines { get; init; } = [];

    public IReadOnlyList<DnsServerChoice> DnsServers { get; init; } = [];
}

/// <summary>A virtual network that can be linked, with its gateway if it has one.</summary>
public sealed record NetworkChoice
{
    public required NetworkFacts Network { get; init; }
    public GatewayFacts? Gateway { get; init; }

    /// <summary>The machines in the network, by their adapters.</summary>
    public IReadOnlyList<AzureAdapterFacts> Adapters { get; init; } = [];

    /// <summary>Known when AutomatedLab made the network.</summary>
    public IReadOnlyList<DnsServerChoice> DnsServers { get; init; } = [];
}

/// <summary>What the user chose for a new link.</summary>
public sealed record LinkChoices
{
    /// <summary>Empty for a name made of the two ends.</summary>
    public string Name { get; init; } = "";

    public required NetworkChoice Network { get; init; }
    public required IReadOnlyList<LabChoice> Labs { get; init; }

    /// <summary>Null when the user's own router ends the tunnel.</summary>
    public MachineRef? Gateway { get; init; }

    public required PublicEndpoint PublicEndpoint { get; init; }

    /// <summary>For a new gateway. One that is there keeps its size.</summary>
    public string GatewaySize { get; init; } = GatewaySizes.Basic;

    public NameResolution Names { get; init; } = new();
    public bool HostUsesLink { get; init; }
}

/// <summary>Turns choices into a complete link, with names that are free.</summary>
public static partial class LinkDrafter
{
    /// <param name="existing">The ids of the gateways, public IPs, local network gateways and connections that are there.</param>
    /// <param name="linkNames">The names of the links that are there.</param>
    public static LinkDefinition Draft(LinkChoices choices, IReadOnlyCollection<string> existing, IReadOnlyCollection<string> linkNames)
    {
        var network = choices.Network.Network;
        var gateway = choices.Network.Gateway;
        var subscription = ResourceIds.SubscriptionOf(network.Id);
        var group = ResourceIds.GroupOf(gateway?.Id ?? network.Id);
        var size = gateway?.Size ?? choices.GatewaySize;

        var azure = Clean(network.Name);
        var labs = Clean(string.Join("-", choices.Labs.Select(l => l.Name)));

        string NewId(string type, string name) => Enumerable.Range(1, int.MaxValue)
            .Select(n => ResourceIds.Network(subscription, group, type, n == 1 ? name : $"{name}-{n}"))
            .First(id => !existing.Contains(id, StringComparer.OrdinalIgnoreCase));

        var wantedName = choices.Name.Trim() is { Length: > 0 } entered ? entered : Shorten($"{string.Join(", ", choices.Labs.Select(l => l.Name))} to {network.Name}", 74);

        return new LinkDefinition
        {
            Id = Guid.NewGuid(),
            Name = choices.Name.Trim().Length > 0 ? wantedName
                : Enumerable.Range(1, int.MaxValue).Select(n => n == 1 ? wantedName : $"{wantedName} ({n})").First(n => !linkNames.Contains(n, StringComparer.OrdinalIgnoreCase)),
            Labs = [.. choices.Labs.Select(l => l.Name)],
            HyperV = new HyperVEnd
            {
                Gateway = choices.Gateway,
                InterfaceName = choices.Gateway is null ? "" : $"Azure-{azure}",
                PublicEndpoint = choices.PublicEndpoint,
                Networks = [.. choices.Labs.SelectMany(l => l.Networks).Select(n => n.Range).Distinct()],
            },
            Azure = new AzureEnd
            {
                VirtualNetworkId = network.Id,
                Location = network.Location,
                GatewaySize = size,
                GatewayId = gateway?.Id ?? NewId("virtualNetworkGateways", $"vpngw-{azure}"),
                PublicIpId = gateway?.PublicIpId ?? NewId("publicIPAddresses", $"pip-vpngw-{azure}"),
                LocalGatewayId = NewId("localNetworkGateways", $"lgw-{labs}"),
                ConnectionId = NewId("connections", $"cn-{labs}-to-{azure}"),
            },
            // Azure's default uses a weak key exchange, so everything that can do better gets better settings.
            Encryption = GatewaySizes.Find(size)?.HasCustomEncryption == true ? EncryptionSettings.Strong : null,
            Names = choices.Names,
            HostUsesLink = choices.HostUsesLink,
        };
    }

    /// <summary>
    /// Gives the VPN interface a name that is free in its machine. Links to networks with the same name in two subscriptions
    /// would otherwise share one interface, and the second would take over that of the first.
    /// </summary>
    internal static LinkDefinition WithFreeInterface(LinkDefinition link, LinkFacts facts, IEnumerable<LinkRecord> others)
    {
        if (link.HyperV.Gateway is not { } machine) return link;

        var wanted = link.HyperV.InterfaceName;
        var taken = others.Where(o => o.Link.HyperV.Gateway?.Id == machine.Id).Select(o => o.Link.HyperV.InterfaceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = Enumerable.Range(1, int.MaxValue).Select(n => n == 1 ? wanted : $"{wanted}-{n}").First(n => !taken.Contains(n) && facts.Machine.Value?.HasInterface(n) != true);
        return link with { HyperV = link.HyperV with { InterfaceName = name } };
    }

    /// <summary>
    /// The link with what the user chose differently. What the choices do not cover stays as it is: the names and settings in
    /// Azure, and networks behind the Hyper-V end that belong to no lab.
    /// </summary>
    /// <param name="labs">Every lab on this host, so the networks of one that leaves the link are known.</param>
    public static LinkDefinition Change(LinkDefinition link, LinkChoices choices, IReadOnlyList<LabChoice> labs)
    {
        var wanted = choices.Labs.SelectMany(l => l.Networks).Select(n => n.Range).ToList();
        var left = labs.Where(l => !choices.Labs.Any(c => c.Name == l.Name)).SelectMany(l => l.Networks).Select(n => n.Range).Except(wanted);

        return link with
        {
            Labs = [.. choices.Labs.Select(l => l.Name)],
            HyperV = link.HyperV with
            {
                Gateway = choices.Gateway,
                InterfaceName = choices.Gateway is null ? "" : link.HyperV.InterfaceName is { Length: > 0 } name ? name : $"Azure-{Clean(choices.Network.Network.Name)}",
                PublicEndpoint = choices.PublicEndpoint,
                Networks = [.. link.HyperV.Networks.Except(left).Union(wanted)],
            },
            Names = choices.Names,
            HostUsesLink = choices.HostUsesLink,
        };
    }

    /// <summary>
    /// Forwarders in both directions, for labs whose domains are known. One domain controller of each lab is enough,
    /// because its forest passes the forwarder on.
    /// </summary>
    public static NameResolution SuggestNames(IReadOnlyList<LabChoice> labs, NetworkChoice network)
    {
        static bool Same(string one, string other) => one.Equals(other, StringComparison.OrdinalIgnoreCase);
        var azure = network.DnsServers.GroupBy(s => s.Domain, StringComparer.OrdinalIgnoreCase).ToList();
        var here = labs.SelectMany(l => l.DnsServers).GroupBy(s => s.Domain, StringComparer.OrdinalIgnoreCase).ToList();

        return new NameResolution
        {
            Lab =
            [
                .. from lab in labs
                   let server = lab.DnsServers.FirstOrDefault(s => s.Machine is not null)
                   where server is not null
                   from domain in azure
                   where !lab.DnsServers.Any(s => Same(s.Domain, domain.Key))
                   select new LabForwarder(server.Machine!, domain.Key, [.. domain.Select(s => s.Address)]),
            ],
            Azure =
            [
                .. from server in network.DnsServers.Where(s => s.AzureId is not null).Take(1)
                   from domain in here
                   where !azure.Any(a => Same(a.Key, domain.Key))
                   select new AzureForwarder(server.AzureId!, domain.Key, [.. domain.Select(s => s.Address)]),
            ],
        };
    }

    /// <summary>Azure takes letters, digits and hyphens everywhere, and a name must not get too long with a prefix.</summary>
    private static string Clean(string text) => Shorten(NotAllowed().Replace(text, "-").Trim('-'), 30).Trim('-');

    private static string Shorten(string text, int length) => text.Length <= length ? text : text[..length];

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex NotAllowed();
}
