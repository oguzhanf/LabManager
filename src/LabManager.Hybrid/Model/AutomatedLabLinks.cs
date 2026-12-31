namespace LabManager.Hybrid.Model;

/// <summary>What AutomatedLab's Connect-Lab creates, so the app recognises such a link and can take it over.</summary>
public static class AutomatedLabLinks
{
    public const string GatewayName = "s2sgw";
    public const string PublicIpName = "s2sip";
    public const string LocalGatewayName = "onpremgw";
    public const string ConnectionName = "s2sconnection";

    /// <summary>The names of the VPN interface: for a link between two labs, and for a link to an address.</summary>
    public static IReadOnlyList<string> InterfaceNames { get; } = ["AzureS2S", "ALS2S"];

    /// <summary>
    /// The key of every link Connect-Lab makes. It is in AutomatedLab's public source, so it is no secret and
    /// protects nothing.
    /// </summary>
    private const string SharedKey = "Somepass1";

    public static bool IsBuiltInKey(string? key) => string.Equals(key, SharedKey, StringComparison.Ordinal);

    /// <summary>True for a gateway, public IP, local network gateway or connection that Connect-Lab named.</summary>
    public static bool IsItsName(string? resourceName) =>
        resourceName is not null
        && new[] { GatewayName, PublicIpName, LocalGatewayName, ConnectionName }
            .Contains(resourceName, StringComparer.OrdinalIgnoreCase);
}
