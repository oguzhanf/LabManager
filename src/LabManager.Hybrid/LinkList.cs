using System.Security.Cryptography;
using System.Text;
using LabManager.Core.Models;
using LabManager.Core.Networking;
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

    /// <summary>True when the link was written down, but Azure has no connection for it: its plan did not finish, or someone deleted it.</summary>
    public bool IsUnfinished => Record is not null && Problem is null && Connection is null;

    /// <summary>
    /// False for a link that ends somewhere else, such as an office. It is shown, because it uses the same gateway, but it
    /// is not this app's to change.
    /// </summary>
    public bool IsOurs => Record is not null || Origin == LinkOrigin.AutomatedLab || Link.Labs.Count > 0;

    /// <summary>
    /// Whether the tunnel is up. The gateway machine knows at once, and Azure only after minutes, so the machine's word
    /// counts more. Null when neither end can be asked.
    /// </summary>
    public bool? IsUp => Tunnel?.Value is { } tunnel ? tunnel.IsConnected : Problem is not null ? null : Connection?.IsConnected == true;

    /// <summary>For one line: "Connected", "Not connected", "Not finished".</summary>
    public string StatusText => this switch
    {
        { IsUnfinished: true } => Gateway is { State: "Updating" } ? "Azure is creating the gateway" : "Not finished",
        { IsUp: null } => "Not known",
        { IsUp: true } => "Connected",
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

/// <summary>Works out what a connection in Azure is that this app did not make.</summary>
internal static class ForeignLinks
{
    public static LinkOrigin OriginOf(ConnectionFacts connection) =>
        AutomatedLabLinks.IsItsName(connection.Name) || AutomatedLabLinks.IsItsName(ResourceIds.NameOf(connection.GatewayId)) ? LinkOrigin.AutomatedLab : LinkOrigin.Other;

    /// <summary>
    /// Describes such a connection as a link. Its networks tell which labs it is for, and AutomatedLab's Routing role
    /// which machine ends it.
    /// </summary>
    public static LinkDefinition Define(
        ConnectionFacts connection, GatewayFacts? gateway, LocalGatewayFacts? localGateway, IReadOnlyList<Lab> labs, IReadOnlyList<HostVirtualMachine> machines)
    {
        var networks = localGateway?.Networks ?? [];
        var linked = labs.Where(l => !LabDefinitions.IsInAzure(l) && LabDefinitions.NetworksOf([l]).Any(n => networks.Any(x => x.Contains(n.Range)))).ToList();
        var isAutomatedLab = OriginOf(connection) == LinkOrigin.AutomatedLab;

        var router = linked.SelectMany(l => l.Machines.Where(LabDefinitions.IsRouter), (lab, m) => (Lab: lab.Name, Host: machines.FirstOrDefault(h => h.Name.Equals(m.Name, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Host is not null && Guid.TryParse(x.Host.Id, out _))
            .Select(x => new MachineRef(Guid.Parse(x.Host!.Id), x.Host.Name, x.Lab)).FirstOrDefault();

        // Every link of Connect-Lab has the same name, so the labs tell them apart.
        var networkId = gateway?.VirtualNetworkId ?? "";
        var name = isAutomatedLab && linked.Count > 0 && networkId.Length > 0
            ? $"{string.Join(", ", linked.Select(l => l.Name))} to {ResourceIds.NameOf(networkId)}" : connection.Name;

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
                    : new PublicEndpoint { Address = Ipv4Address.TryParse(localGateway?.Address, out var address) ? address : null },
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
    /// Finds the VPN interface by the address it connects to, when it does not have the expected name. Only the machine
    /// itself knows that.
    /// </summary>
    public static LinkDefinition WithInterface(LinkDefinition link, LinkFacts facts)
    {
        if (facts.Machine.Value is not { } machine || machine.FindInterface(link.HyperV.InterfaceName) is not null) return link;

        var found = machine.Interfaces.FirstOrDefault(i => facts.Gateway.Value?.PublicAddress is { } address && i.Destinations.Contains(address))
            ?? machine.Interfaces.FirstOrDefault(i => AutomatedLabLinks.InterfaceNames.Contains(i.Name, StringComparer.OrdinalIgnoreCase));
        return found is null ? link : link with { HyperV = link.HyperV with { InterfaceName = found.Name } };
    }

    /// <summary>The same id for the same connection each time it is read, so a page can come back to it.</summary>
    public static Guid IdOf(string connectionId) => new(SHA256.HashData(Encoding.UTF8.GetBytes(connectionId.ToLowerInvariant()))[..16]);
}
