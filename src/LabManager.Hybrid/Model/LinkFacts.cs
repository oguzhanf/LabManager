using LabManager.Core.Networking;

namespace LabManager.Hybrid.Model;

/// <summary>
/// Everything known about both ends of a link at one moment. It is read once and then only looked at, so a
/// diagnosis or a plan always describes one consistent state.
/// </summary>
public sealed record LinkFacts
{
    public required DateTimeOffset ReadAt { get; init; }

    // --- Azure ---------------------------------------------------------------

    public Reading<NetworkFacts> Network { get; init; } = NotAsked<NetworkFacts>();

    /// <summary>The gateway of the virtual network. Absent when it has none.</summary>
    public Reading<GatewayFacts> Gateway { get; init; } = NotAsked<GatewayFacts>();

    /// <summary>The public IP of the gateway. It costs money without a gateway too.</summary>
    public Reading<PublicIpFacts> PublicIp { get; init; } = NotAsked<PublicIpFacts>();

    /// <summary>Other public IPs that were written down for the link and are still there, or could not be read.</summary>
    public IReadOnlyList<Reading<PublicIpFacts>> OtherPublicIps { get; init; } = [];

    public Reading<LocalGatewayFacts> LocalGateway { get; init; } = NotAsked<LocalGatewayFacts>();

    public Reading<ConnectionFacts> Connection { get; init; } = NotAsked<ConnectionFacts>();

    /// <summary>The other links of the same gateway.</summary>
    public IReadOnlyList<OtherLinkFacts> OtherLinks { get; init; } = [];

    /// <summary>Why the other links could not be read, or null.</summary>
    public string? OtherLinksProblem { get; init; }

    public Reading<AccessFacts> Access { get; init; } = NotAsked<AccessFacts>();

    public Reading<PermissionFacts> Permissions { get; init; } = NotAsked<PermissionFacts>();

    /// <summary>The DNS servers in Azure that ask the lab for names, by the id of the machine.</summary>
    public IReadOnlyDictionary<string, Reading<AzureServerFacts>> AzureServers { get; init; } = new Dictionary<string, Reading<AzureServerFacts>>();

    // --- This host -----------------------------------------------------------

    public Reading<HostFacts> Host { get; init; } = NotAsked<HostFacts>();

    /// <summary>The gateway machine. Absent when the user's own router ends the tunnel.</summary>
    public Reading<GatewayMachineFacts> Machine { get; init; } = NotAsked<GatewayMachineFacts>();

    /// <summary>Where the tunnel leaves to the internet. Absent when the machine cannot get out.</summary>
    public Reading<PublicAddressFacts> PublicAddress { get; init; } = NotAsked<PublicAddressFacts>();

    /// <summary>The other machines of the linked labs, also those that could not be looked at.</summary>
    public IReadOnlyList<LabMachineFacts> LabMachines { get; init; } = [];

    /// <summary>The networks of all labs on this host.</summary>
    public IReadOnlyList<LabNetworkFacts> LabNetworks { get; init; } = [];

    /// <summary>
    /// Why the definition of a lab is not used, by the name of the lab. The networks and machines of such a lab are
    /// missing here.
    /// </summary>
    public IReadOnlyDictionary<string, string> LabProblems { get; init; } = new Dictionary<string, string>();

    public IReadOnlyList<string> FindLabProblems(IEnumerable<string> labs) =>
        [.. labs.Distinct(StringComparer.OrdinalIgnoreCase).Select(l => LabProblems.GetValueOrDefault(l)).OfType<string>()];

    /// <summary>The address the DNS name of the local network gateway leads to now. Null when it has none.</summary>
    public Reading<PublicAddressFacts>? DnsNameAddress { get; init; }

    /// <summary>What this host itself reaches through the tunnel, also by routes that the link did not make.</summary>
    public IReadOnlyList<Ipv4Prefix> ReachedFromHost =>
        Host.Value is { } host && Machine.Value is { } machine && Network.Value is { } network
            ? [.. host.Network.Routes.Where(r => machine.Addresses.Any(a => a.Address == r.NextHop) && network.LinkedRanges.Any(r.Destination.Overlaps)).Select(r => r.Destination)]
            : [];

    private static Reading<T> NotAsked<T>() where T : class => Reading.Unknown<T>("It was not looked at.");
}
