namespace LabManager.Hybrid.Model;

/// <summary>A size (SKU) of an Azure VPN gateway, with the limits that matter for a link.</summary>
public sealed record GatewaySize
{
    /// <summary>Azure's name for it: "VpnGw1AZ".</summary>
    public required string Name { get; init; }

    /// <summary>True when Azure no longer creates it and refuses changes to gateways that have it.</summary>
    public bool IsRetired { get; init; }

    /// <summary>The size a retired gateway moves to.</summary>
    public string? ReplacedBy { get; init; }

    /// <summary>The number of links one gateway can have.</summary>
    public required int MaxLinks { get; init; }

    /// <summary>For all links of the gateway together.</summary>
    public required string Throughput { get; init; }

    /// <summary>Whether a connection can have encryption settings of its own.</summary>
    public bool HasCustomEncryption { get; init; } = true;

    /// <summary>The longest prefix a GatewaySubnet may have for this size.</summary>
    public int LongestSubnetPrefix { get; init; } = 27;

    /// <summary>The hardware generation to ask for, or null to leave it to Azure.</summary>
    public string? Generation { get; init; }
}

/// <summary>Every size a VPN gateway can have, from the VPN Gateway documentation of 2026-12-16.</summary>
public static class GatewaySizes
{
    public const string Basic = "Basic";
    public const string VpnGw1AZ = "VpnGw1AZ";

    /// <summary>New gateways can have one of these. The cheapest comes first.</summary>
    public static IReadOnlyList<GatewaySize> Current { get; } =
    [
        new() { Name = Basic, MaxLinks = 10, Throughput = "100 Mbps", HasCustomEncryption = false, LongestSubnetPrefix = 29 },
        new() { Name = VpnGw1AZ, MaxLinks = 30, Throughput = "650 Mbps", Generation = "Generation1" },
        new() { Name = "VpnGw2AZ", MaxLinks = 30, Throughput = "1.25 Gbps", Generation = "Generation2" },
        new() { Name = "VpnGw3AZ", MaxLinks = 30, Throughput = "2.5 Gbps", Generation = "Generation2" },
        new() { Name = "VpnGw4AZ", MaxLinks = 100, Throughput = "5 Gbps", Generation = "Generation2" },
        new() { Name = "VpnGw5AZ", MaxLinks = 100, Throughput = "10 Gbps", Generation = "Generation2" },
    ];

    private static readonly IReadOnlyList<GatewaySize> Retired =
    [
        Retire("Standard", VpnGw1AZ, 10, "100 Mbps"),
        Retire("HighPerformance", "VpnGw2AZ", 30, "200 Mbps"),
        Retire("VpnGw1", VpnGw1AZ, 30, "650 Mbps"),
        Retire("VpnGw2", "VpnGw2AZ", 30, "1 Gbps"),
        Retire("VpnGw3", "VpnGw3AZ", 30, "1.25 Gbps"),
        Retire("VpnGw4", "VpnGw4AZ", 100, "5 Gbps"),
        Retire("VpnGw5", "VpnGw5AZ", 100, "10 Gbps"),
    ];

    public static IEnumerable<GatewaySize> All => Current.Concat(Retired);

    /// <summary>The size with this name, or null for one this version does not know.</summary>
    public static GatewaySize? Find(string? name) => All.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    private static GatewaySize Retire(string name, string replacedBy, int links, string throughput) =>
        new() { Name = name, IsRetired = true, ReplacedBy = replacedBy, MaxLinks = links, Throughput = throughput };
}
