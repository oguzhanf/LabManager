using System.Globalization;
using System.Text;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid;

/// <summary>
/// Writes down what a router needs to end the tunnel, for users who do that on a device of their own. The shared key is
/// not in it, because such a file gets mailed around.
/// </summary>
public static class LinkExport
{
    public static string Write(LinkDefinition link, LinkFacts facts, DateTimeOffset now)
    {
        var network = facts.Network.Value;
        var encryption = facts.Connection.Value is { } connection ? connection.Encryption : link.Encryption;
        var settings = encryption ?? EncryptionSettings.AzureDefault;
        var ranges = network?.LinkedRanges.Except(network.PublicRanges.Select(p => p.Range));
        var text = new StringBuilder();

        string List<T>(IEnumerable<T>? values) => values is null || !values.Any() ? "not known" : string.Join(", ", values);
        void Row(string name, string value) => text.Append("| ").Append(name).Append(" | ").Append(value.Replace("|", "\\|")).AppendLine(" |");

        text.AppendLine(CultureInfo.InvariantCulture, $"# VPN settings for '{link.Name}'").AppendLine()
            .AppendLine(CultureInfo.InvariantCulture, $"Exported by Lab Manager on {now:yyyy-MM-dd}. The shared key is not in this file. Copy it on the page of the link.").AppendLine()
            .AppendLine("| Setting | Value |").AppendLine("|---|---|");

        Row("Address of the gateway in Azure", facts.Gateway.Value?.PublicAddress ?? "not known yet");
        Row("Address Azure expects your router at", link.HyperV.PublicEndpoint.ToString());
        Row("Networks in Azure", List(ranges));
        Row("Networks behind your router", List(link.HyperV.Networks));
        Row("Type", "Route-based, IKEv2, shared key");
        Row("Traffic selectors", "0.0.0.0/0 on both ends");
        Row("IKE (phase 1)", $"{settings.IkeEncryption}, {settings.IkeIntegrity}, {settings.DhGroup}, lifetime 28800 seconds");
        Row("IPsec (phase 2)", $"{settings.IpsecEncryption}, {settings.IpsecIntegrity}, PFS {settings.PfsGroup}, lifetime {settings.LifetimeSeconds} seconds or {settings.LifetimeKilobytes} KB");
        Row("Dead peer detection", "On");
        Row("NAT traversal", "On (UDP 4500)");
        Row("TCP MSS", "1360 bytes or less");

        text.AppendLine().AppendLine(encryption is null
            ? "Azure's default settings apply. Azure also accepts other combinations, listed in \"About VPN devices\" in the Azure documentation."
            : "These encryption settings are set on the connection, and Azure accepts no others.");
        text.AppendLine().AppendLine("Allow UDP 500 and 4500 to and from the gateway. If your router is behind NAT, it has to start the tunnel. The tunnel does not carry fragmented packets.");
        text.AppendLine().AppendLine($"Send {List(ranges)} into the tunnel, and let machines in the lab use your router for these networks.");
        foreach (var range in network?.PublicRanges ?? [])
            text.AppendLine().AppendLine($"{range} Send it into the tunnel only when you know what it is for: machines in the lab then no longer reach the owners of these addresses on the internet.");
        return text.ToString();
    }
}
