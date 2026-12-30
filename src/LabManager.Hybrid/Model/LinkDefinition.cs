using LabManager.Azure;
using LabManager.Core.Networking;

namespace LabManager.Hybrid.Model;

/// <summary>
/// A link as it should be. It is plain data without the shared key, so it can be kept in a file and in a plan.
/// </summary>
public sealed record LinkDefinition
{
    public required Guid Id { get; init; }

    /// <summary>What the user calls it. It is also typed to confirm that the link is removed.</summary>
    public required string Name { get; init; }

    /// <summary>The labs whose machines use this link.</summary>
    public IReadOnlyList<string> Labs { get; init; } = [];

    public required HyperVEnd HyperV { get; init; }

    public required AzureEnd Azure { get; init; }

    /// <summary>The connection's encryption settings, or null to leave them to Azure.</summary>
    public EncryptionSettings? Encryption { get; init; }

    public NameResolution Names { get; init; } = new();

    /// <summary>Whether this host itself reaches Azure through the link, not only the lab machines.</summary>
    public bool HostUsesLink { get; init; }
}

/// <summary>A machine on this host. The id decides which one it is; a name can be given to another machine later.</summary>
public sealed record MachineRef(Guid Id, string Name, string? Lab = null);

/// <summary>The end of the tunnel on this host, or at the user's own router.</summary>
public sealed record HyperVEnd
{
    /// <summary>The machine that ends the tunnel, or null when the user's own router does.</summary>
    public MachineRef? Gateway { get; init; }

    /// <summary>The name of the VPN interface in that machine.</summary>
    public string InterfaceName { get; init; } = "";

    /// <summary>Where Azure sees this end.</summary>
    public required PublicEndpoint PublicEndpoint { get; init; }

    /// <summary>The networks Azure reaches through the link.</summary>
    public required IReadOnlyList<Ipv4Prefix> Networks { get; init; }
}

public enum PublicAddressSource
{
    /// <summary>The user typed it.</summary>
    Entered,

    /// <summary>Seen from the gateway machine.</summary>
    Machine,

    /// <summary>Seen from this host, because the gateway machine had no way out yet.</summary>
    Host,
}

/// <summary>A public address or a DNS name. A local network gateway takes one of the two.</summary>
public sealed record PublicEndpoint
{
    public Ipv4Address? Address { get; init; }

    /// <summary>Azure looks it up again when the tunnel is down, so it suits an address that changes.</summary>
    public string? DnsName { get; init; }

    public PublicAddressSource Source { get; init; }

    public override string ToString() => DnsName ?? Address?.ToString() ?? "";
}

/// <summary>The end of the tunnel in Azure. Every id is a full resource id, also for what does not exist yet.</summary>
public sealed record AzureEnd
{
    public required string VirtualNetworkId { get; init; }

    /// <summary>The region, as Azure names it: "westeurope".</summary>
    public required string Location { get; init; }

    public required string GatewayId { get; init; }

    /// <summary>The size of the gateway: "Basic", "VpnGw1AZ".</summary>
    public required string GatewaySize { get; init; }

    public required string PublicIpId { get; init; }
    public required string LocalGatewayId { get; init; }
    public required string ConnectionId { get; init; }

    /// <summary>The ranges of the virtual network when the last plan was made, for when Azure cannot be asked. Every plan looks again.</summary>
    public IReadOnlyList<Ipv4Prefix> Networks { get; init; } = [];
}

/// <summary>Who asks whom for names on the other side of the link. Empty lists change nothing.</summary>
public sealed record NameResolution
{
    /// <summary>DNS servers in the lab that forward Azure's names.</summary>
    public IReadOnlyList<LabForwarder> Lab { get; init; } = [];

    /// <summary>DNS server machines in Azure that forward the lab's names.</summary>
    public IReadOnlyList<AzureForwarder> Azure { get; init; } = [];

    /// <summary>Network adapters in Azure that ask the lab's DNS servers for everything.</summary>
    public IReadOnlyList<AzureAdapterDns> AzureAdapters { get; init; } = [];
}

/// <summary>A conditional forwarder on a DNS server in the lab.</summary>
/// <param name="Zone">The names it is for: "azure.contoso.com".</param>
/// <param name="Servers">The DNS servers in Azure that know them.</param>
public sealed record LabForwarder(MachineRef Server, string Zone, IReadOnlyList<Ipv4Address> Servers);

/// <summary>A conditional forwarder on a DNS server that runs in an Azure machine.</summary>
/// <param name="MachineId">The resource id of the Azure machine.</param>
public sealed record AzureForwarder(string MachineId, string Zone, IReadOnlyList<Ipv4Address> Servers);

/// <summary>The DNS servers of one network adapter in Azure.</summary>
public sealed record AzureAdapterDns(string AdapterId, IReadOnlyList<Ipv4Address> Servers);

/// <summary>The tag on every Azure resource of a link.</summary>
public static class LinkTags
{
    /// <summary>
    /// Its value is the name of the link. Cleaning up a lab in Azure looks for it, because deleting the lab's resource
    /// group would tear down the link with it.
    /// </summary>
    public const string Name = AzureTags.Link;
}

/// <summary>Works with Azure resource ids as text. Azure ignores the case in them.</summary>
public static class ResourceIds
{
    public static bool Same(string? one, string? other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    /// <summary>The last part: "vpngw-lab1".</summary>
    public static string NameOf(string id) => id[(id.TrimEnd('/').LastIndexOf('/') + 1)..].TrimEnd('/');

    /// <summary>The resource group, or an empty text when the id has none.</summary>
    public static string GroupOf(string id) => Part(id, "resourceGroups");

    /// <summary>The id of the resource group.</summary>
    public static string GroupIdOf(string id) => $"/subscriptions/{SubscriptionOf(id)}/resourceGroups/{GroupOf(id)}";

    public static string SubscriptionOf(string id) => Part(id, "subscriptions");

    /// <summary>The id of another network resource in the same subscription.</summary>
    /// <param name="type">"virtualNetworkGateways", "publicIPAddresses", ...</param>
    public static string Network(string subscription, string group, string type, string name) =>
        $"/subscriptions/{subscription}/resourceGroups/{group}/providers/Microsoft.Network/{type}/{name}";

    /// <summary>For a review: the resource group and the region.</summary>
    public static string LocationText(string id, string region) => $"{GroupOf(id)}, {region}";

    private static string Part(string id, string after)
    {
        var parts = id.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var at = Array.FindIndex(parts, p => p.Equals(after, StringComparison.OrdinalIgnoreCase));
        return at >= 0 && at + 1 < parts.Length ? parts[at + 1] : "";
    }
}
