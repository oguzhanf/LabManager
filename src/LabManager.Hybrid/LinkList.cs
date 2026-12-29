using System.Security.Cryptography;
using System.Text;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid;

public enum LinkOrigin
{
    /// <summary>Made with this app, or taken over by it.</summary>
    LabManager,

    /// <summary>Made with AutomatedLab's Connect-Lab.</summary>
    AutomatedLab,

    Other,
}

/// <summary>A link in the list.</summary>
public sealed record LinkEntry
{
    public required LinkDefinition Link { get; init; }
    public required LinkOrigin Origin { get; init; }

    /// <summary>What Lab Manager wrote down, or null for a link that something else made.</summary>
    public LinkRecord? Record { get; init; }

    /// <summary>The connection as Azure shows it. Null when there is none, or when it is not known.</summary>
    public ConnectionFacts? Connection { get; init; }

    /// <summary>The gateway in Azure. Null when there is none, or when it is not known.</summary>
    public GatewayFacts? Gateway { get; init; }

    /// <summary>Why Azure's side is not known, or null.</summary>
    public string? Problem { get; init; }

    /// <summary>
    /// The VPN interface as the gateway machine sees it. Null until the machine was asked, and always for a link that no
    /// machine of this host ends.
    /// </summary>
    public Reading<VpnInterfaceFacts>? Tunnel { get; init; }

    public DateTimeOffset TunnelReadAt { get; init; }

    /// <summary>The same link with what its machine says. For a link that is not written down, that also tells the name of the interface.</summary>
    internal LinkEntry WithTunnel(Reading<VpnInterfaceFacts> tunnel, DateTimeOffset at) => this with
    {
        Tunnel = tunnel, TunnelReadAt = at,
        Link = Record is null && tunnel.Value is { } found ? Link with { HyperV = Link.HyperV with { InterfaceName = found.Name } } : Link,
    };

    /// <summary>True when a plan for the link stopped before its end, or when someone deleted its connection in Azure.</summary>
    public bool IsUnfinished => !IsLeaving && (Record is { IsUnfinished: true } || HasNoConnection);

    /// <summary>True when a plan began to remove the link and stopped before its end.</summary>
    public bool IsLeaving => Record is { IsLeaving: true };

    private bool HasNoConnection => Record is not null && Problem is null && Connection is null;

    /// <summary>
    /// True for a link that ends at this host for certain: Lab Manager made it or took it over, or a machine here has a VPN
    /// interface to its gateway. Equal ranges or names prove nothing, because labs on other hosts often have the same. Any
    /// other link is only shown.
    /// </summary>
    public bool IsOurs => Record is not null || Tunnel?.Value is not null;

    /// <summary>For a link that is only shown although it could end here: why that is not certain. Null for any other.</summary>
    public string? Doubt => IsOurs || Link.HyperV.Gateway is not { } machine ? null
        : Tunnel?.Problem is { } problem ? $"It is not known whether it ends at '{machine.Name}'. {problem}"
        : $"'{machine.Name}' has no VPN interface to this gateway, so it seems to end somewhere else.";

    /// <summary>
    /// Whether the tunnel is up. The gateway machine knows at once, and Azure only after minutes, so the machine's word
    /// counts more. Null when neither end can be asked.
    /// </summary>
    public bool? IsUp => HasNoConnection ? false : Tunnel?.Value is { } tunnel ? tunnel.IsConnected : Problem is not null ? null : Connection?.IsConnected == true;

    /// <summary>What Windows says about the last attempt to connect, as a sentence. Null when the tunnel is up or nothing failed.</summary>
    public string? LastError => Tunnel?.Value is { IsConnected: false, LastError: > 0 and var error } ? VpnErrors.Explain(error) : null;

    /// <summary>For one line: "Connected", "Not connected", "Not finished".</summary>
    public string StatusText => this switch
    {
        { IsLeaving: true } => "Partly removed",
        { IsUp: true } => "Connected",
        { IsUnfinished: true } => Gateway is { State: "Updating" } ? "Azure is creating the gateway" : "Not finished",
        { IsUp: null } => "Not known",
        _ => string.Equals(Tunnel?.Value?.State ?? Connection?.Status, "Connecting", StringComparison.OrdinalIgnoreCase) ? "Connecting" : "Not connected",
    };
}

public sealed record LinkList
{
    public static LinkList Empty { get; } = new() { ReadAt = default, Links = [] };

    public required DateTimeOffset ReadAt { get; init; }
    public required IReadOnlyList<LinkEntry> Links { get; init; }

    /// <summary>What could not be read, ready to show.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    public LinkEntry? Find(Guid linkId) => Links.FirstOrDefault(l => l.Link.Id == linkId);
}

/// <summary>Works out what a connection in Azure is that is not in Lab Manager's list.</summary>
internal static class ForeignLinks
{
    /// <summary>Lab Manager on another host can have made it, or the one on this host before its list was lost.</summary>
    public static LinkOrigin OriginOf(ConnectionFacts connection) =>
        connection.Tags.ContainsKey(LinkTags.Name) ? LinkOrigin.LabManager
        : AutomatedLabLinks.IsItsName(connection.Name) || AutomatedLabLinks.IsItsName(ResourceIds.NameOf(connection.GatewayId)) ? LinkOrigin.AutomatedLab : LinkOrigin.Other;

    /// <summary>
    /// Describes such a connection as a link. Its networks tell which labs it can be for, and AutomatedLab's Routing role
    /// which machine can end it. Whether it really does, only that machine can tell: see <see cref="FindInterface"/>.
    /// </summary>
    public static LinkDefinition Define(
        ConnectionFacts connection, GatewayFacts? gateway, LocalGatewayFacts? localGateway, IReadOnlyList<Lab> labs, IReadOnlyList<HostVirtualMachine> machines)
    {
        // A larger range, such as that of an office, contains many labs without being theirs.
        var networks = localGateway?.Networks ?? [];
        var linked = labs.Where(l => !LabDefinitions.IsInAzure(l) && LabDefinitions.NetworksOf([l]).Any(n => networks.Contains(n.Range))).ToList();
        var origin = OriginOf(connection);

        var router = linked.SelectMany(l => l.Machines.Where(LabDefinitions.IsRouter), (lab, m) => (Lab: lab.Name, Host: machines.FirstOrDefault(h => h.Name.Equals(m.Name, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Host is not null && Guid.TryParse(x.Host.Id, out _))
            .Select(x => new MachineRef(Guid.Parse(x.Host!.Id), x.Host.Name, x.Lab)).FirstOrDefault();

        // Every link of Connect-Lab has the same name, so the labs tell them apart.
        var networkId = gateway?.VirtualNetworkId ?? "";
        var name = connection.Tags.GetValueOrDefault(LinkTags.Name) is { Length: > 0 } tag ? tag
            : origin == LinkOrigin.AutomatedLab && linked.Count > 0 && networkId.Length > 0 ? $"{string.Join(", ", linked.Select(l => l.Name))} to {ResourceIds.NameOf(networkId)}"
            : connection.Name;

        return new LinkDefinition
        {
            Id = IdOf(connection.Id),
            Name = name,
            Labs = [.. linked.Select(l => l.Name)],
            Encryption = connection.Encryption,
            HyperV = new HyperVEnd
            {
                Gateway = router,
                InterfaceName = router is null ? "" : AutomatedLabLinks.InterfaceNames[0],
                PublicEndpoint = localGateway?.DnsName is { } dnsName ? new PublicEndpoint { DnsName = dnsName }
                    : new PublicEndpoint
                    {
                        Address = Ipv4Address.TryParse(localGateway?.Address, out var address) ? address : null,
                        // Connect-Lab looks it up by itself. Nobody knows that of any other.
                        Source = origin == LinkOrigin.AutomatedLab ? PublicAddressSource.Machine : PublicAddressSource.Entered,
                    },
                Networks = networks,
            },
            Azure = new AzureEnd
            {
                VirtualNetworkId = networkId, Location = connection.Location, GatewayId = connection.GatewayId, GatewaySize = gateway?.Size ?? "",
                PublicIpId = gateway?.PublicIpId ?? "", LocalGatewayId = connection.LocalGatewayId, ConnectionId = connection.Id,
            },
        };
    }

    /// <summary>
    /// The interface of a machine that connects to this gateway, whatever its name. It is the proof that a link ends there.
    /// While the VPN service does not run, only the phone book has it, and the tunnel is down.
    /// </summary>
    public static VpnInterfaceFacts? FindInterface(GatewayMachineFacts machine, string? gatewayAddress) =>
        machine.FindInterfaceTo(gatewayAddress) is not { } name ? null
        : machine.FindInterface(name) ?? new VpnInterfaceFacts { Name = name, Destinations = [gatewayAddress!], State = "Disconnected" };

    /// <summary>The link with the name of its interface, or null when the machine has none to its gateway.</summary>
    public static LinkDefinition? WithInterface(LinkDefinition link, LinkFacts facts) =>
        facts.Machine.Value is { } machine && FindInterface(machine, facts.Gateway.Value?.PublicAddress) is { } found
            ? link with { HyperV = link.HyperV with { InterfaceName = found.Name } } : null;

    /// <summary>The same id for the same connection each time it is read, so a page can come back to it.</summary>
    public static Guid IdOf(string connectionId) => new(SHA256.HashData(Encoding.UTF8.GetBytes(connectionId.ToLowerInvariant()))[..16]);
}
