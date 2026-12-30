using LabManager.Azure.Inventory;
using LabManager.Core.Networking;

namespace LabManager.Azure.Networking;

/// <summary>What rules of network security groups let in.</summary>
public static class SecurityRules
{
    /// <summary>
    /// Ports that give control over a machine to whoever has a password for it. Nothing in the app opens one to
    /// every address.
    /// </summary>
    public static IReadOnlyDictionary<int, string> ManagementPorts { get; } = new SortedDictionary<int, string>
    {
        [22] = "SSH", [135] = "RPC", [445] = "file sharing", [3389] = "Remote Desktop", [5985] = "PowerShell remoting", [5986] = "PowerShell remoting",
    };

    /// <summary>True when the rule is about TCP connections from outside to this port, whether it allows or denies them.</summary>
    public static bool Covers(AzureSecurityRule rule, int port) =>
        rule.IsInbound && (rule.Protocol is "" or "*" || rule.Protocol.Equals("Tcp", StringComparison.OrdinalIgnoreCase))
        && rule.Ports.Any(p => Includes(p, port));

    /// <summary>
    /// True for a source that is no limit: anybody can have such an address. That includes the ranges of Azure
    /// itself, where anybody can rent a machine, and ranges so large that they are a part of the internet.
    /// </summary>
    public static bool IsEveryone(string source)
    {
        source = source.Trim();
        if (source.Equals("*") || source.Equals("Any", StringComparison.OrdinalIgnoreCase) || source.Equals("Internet", StringComparison.OrdinalIgnoreCase)
            || source.StartsWith("AzureCloud", StringComparison.OrdinalIgnoreCase)) return true;

        const int largestNetwork = 8; // 10.0.0.0/8
        var slash = source.IndexOf('/');
        return slash > 0 && int.TryParse(source[(slash + 1)..], out var length) && length < (source.Contains(':') ? 16 : largestNetwork);
    }

    /// <summary>The management ports the rule opens to every address. Empty for a rule that is fine.</summary>
    public static IReadOnlyList<int> OpenToEveryone(AzureSecurityRule rule) =>
        rule.Allows && rule.Sources.Any(IsEveryone) ? [.. ManagementPorts.Keys.Where(p => Covers(rule, p))] : [];

    /// <summary>
    /// The addresses outside the virtual network that can reach a port of a machine. All groups in the way have to
    /// let them in: the one of the subnet and the one of the network adapter.
    /// </summary>
    /// <returns>Addresses and ranges, "*" for everyone, or nothing. Azure lets nobody in without a rule.</returns>
    public static IReadOnlyList<string> WhoCanReach(IReadOnlyCollection<AzureSecurityGroup> groups, int port)
    {
        IReadOnlyList<string>? reach = null;
        foreach (var group in groups)
        {
            var allowed = AllowedBy(group, port);
            reach = reach is null || reach.Contains("*") ? allowed
                : allowed.Contains("*") ? reach
                : [.. reach.Where(source => allowed.Any(a => Contains(a, source))), .. allowed.Where(source => reach.Any(r => r != source && Contains(r, source)))];
        }

        return reach ?? [];
    }

    private static IReadOnlyList<string> AllowedBy(AzureSecurityGroup group, int port)
    {
        var allowed = new List<string>();
        foreach (var rule in group.Rules.Where(r => Covers(r, port)).OrderBy(r => r.Priority))
        {
            if (rule.Allows) allowed.AddRange(rule.Sources.Where(s => !s.Equals("VirtualNetwork", StringComparison.OrdinalIgnoreCase)));
            else if (rule.Sources.Any(IsEveryone)) break;
        }

        return allowed.Any(IsEveryone) ? ["*"] : [.. allowed.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static bool Contains(string range, string source) =>
        range.Equals(source, StringComparison.OrdinalIgnoreCase) || (TryRead(range, out var outer) && TryRead(source, out var inner) && outer.Contains(inner));

    /// <summary>Reads a source of a rule. A single address has no length there.</summary>
    public static bool TryRead(string source, out Ipv4Prefix prefix)
    {
        if (Ipv4Prefix.TryParseHost(source, out _, out prefix)) return true;
        if (!Ipv4Address.TryParse(source, out var address)) return false;
        prefix = Ipv4Prefix.Containing(address, 32);
        return true;
    }

    /// <param name="ports">"443", "5985-5986" or "*".</param>
    private static bool Includes(string ports, int port)
    {
        if (ports == "*") return true;
        var parts = ports.Split('-', 2, StringSplitOptions.TrimEntries);
        return int.TryParse(parts[0], out var first) && (parts.Length == 1 ? first == port : int.TryParse(parts[1], out var last) && first <= port && port <= last);
    }
}
