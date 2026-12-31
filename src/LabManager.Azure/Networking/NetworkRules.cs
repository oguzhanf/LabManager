using System.Text.RegularExpressions;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Core.Networking;

namespace LabManager.Azure.Networking;

/// <summary>
/// What Azure takes as the values of network resources. The forms ask while the user types, and the plans ask again,
/// so both give the same answer. Each method returns what is wrong, ready to show, or nothing.
/// </summary>
public static partial class NetworkRules
{
    /// <summary>Azure keeps five addresses of each subnet: the first four and the last.</summary>
    public const int ReservedAddresses = 5;

    /// <summary>The address at which machines in Azure reach its DNS. Nothing outside Azure does.</summary>
    public const string AzureDns = "168.63.129.16";

    private const int SmallestNetwork = 29, LargestNetwork = 8;

    /// <summary>Addresses that Azure does not allow in a virtual network.</summary>
    private static readonly (Ipv4Prefix Range, string Meaning)[] Forbidden =
    [
        (Ipv4Prefix.Parse("127.0.0.0/8"), "a computer's own addresses"), (Ipv4Prefix.Parse("169.254.0.0/16"), "addresses for the local network only"),
        (Ipv4Prefix.Parse("168.63.129.16/32"), "Azure's DNS"), (Ipv4Prefix.Parse("224.0.0.0/3"), "multicast and reserved addresses"),
    ];

    /// <summary>The private ranges, and the one that internet providers use behind their own address translation.</summary>
    private static readonly Ipv4Prefix[] NotPublic = [.. Ipv4Space.Private, Ipv4Prefix.Parse("100.64.0.0/10")];

    /// <summary>The smallest subnets that Azure's own services take.</summary>
    private static readonly Dictionary<string, (int Length, string For)> Smallest = new(StringComparer.OrdinalIgnoreCase)
    {
        [AzureSubnet.Gateway] = (27, "a VPN gateway"), [AzureSubnet.Bastion] = (26, "a Bastion host"), ["AzureFirewallSubnet"] = (26, "a firewall"),
    };

    /// <summary>What Azure does not support on the subnets of its own services.</summary>
    private static readonly Dictionary<string, string[]> NotOn = new(StringComparer.OrdinalIgnoreCase)
    {
        [AzureSubnet.Gateway] = [ArmTypes.SecurityGroups, ArmTypes.NatGateways],
        [AzureSubnet.Bastion] = [ArmTypes.RouteTables, ArmTypes.NatGateways],
        ["AzureFirewallSubnet"] = [ArmTypes.SecurityGroups],
        ["AzureFirewallManagementSubnet"] = [ArmTypes.SecurityGroups, ArmTypes.RouteTables, ArmTypes.NatGateways],
        ["RouteServerSubnet"] = [ArmTypes.SecurityGroups, ArmTypes.RouteTables, ArmTypes.NatGateways],
    };

    /// <param name="type">A security group, a route table or a NAT gateway.</param>
    public static string? CheckPart(string subnet, string type) =>
        NotOn.TryGetValue(subnet, out var types) && types.Contains(type) ? $"Azure does not support a {ArmTypes.NameInText(type)} on the subnet '{subnet}'." : null;

    public static int UsableAddresses(Ipv4Prefix subnet) => (int)Math.Max(0, subnet.AddressCount - ReservedAddresses);

    // ---- Names ----

    /// <param name="type">See <see cref="ArmTypes"/>.</param>
    public static string? CheckName(string type, string name)
    {
        var what = ArmTypes.NameInText(type);
        if (name.Length == 0) return $"Enter a name for the {what}.";

        if (type == ArmTypes.ResourceGroups)
            return GroupName().IsMatch(name) && !name.EndsWith('.') ? null
                : $"'{name}' cannot be the name of a resource group. It takes up to 90 letters, digits, hyphens, underscores, dots and round brackets, and no dot at the end.";

        var longest = type == ArmTypes.VirtualNetworks ? 64 : 80;
        return PlainName().IsMatch(name) && name.Length <= longest && (type != ArmTypes.VirtualNetworks || name.Length >= 2) ? null
            : $"'{name}' cannot be the name of a {what}. It takes up to {longest} letters, digits, dots, hyphens and underscores, starts with a letter or digit, and ends with one or an underscore.";
    }

    [GeneratedRegex(@"^[\p{L}\p{N}_().-]{1,90}$")]
    private static partial Regex GroupName();

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9_.-]*[A-Za-z0-9_])?$")]
    private static partial Regex PlainName();

    // ---- Addresses ----

    public static IReadOnlyList<string> CheckAddressSpace(IReadOnlyList<string> ranges)
    {
        if (ranges.Count == 0) return ["Enter at least one address range."];

        var (problems, read) = (new List<string>(), new List<Ipv4Prefix>());
        foreach (var text in ranges)
        {
            if (!Ipv4Prefix.TryParse(text, out var range, out var problem)) problems.Add(problem);
            else if (range.Length > SmallestNetwork) problems.Add($"{range} is too small. Azure takes a /{SmallestNetwork} or larger.");
            else if (range.Length < LargestNetwork) problems.Add($"{range} is too large. Use a /{LargestNetwork} or smaller.");
            else if (Forbidden.FirstOrDefault(f => f.Range.Overlaps(range)) is { Meaning: { } meaning } no) problems.Add($"{range} holds addresses that Azure does not allow: {no.Range}, {meaning}.");
            else if (read.Where(r => r.Overlaps(range)).Select(r => (Ipv4Prefix?)r).FirstOrDefault() is { } other) problems.Add($"{range} and {other} overlap.");
            else read.Add(range);
        }

        return problems;
    }

    /// <summary>True for addresses that belong to somebody on the internet. Machines in the network could not reach the owner.</summary>
    public static bool IsPublic(Ipv4Prefix range) => !NotPublic.Any(p => p.Contains(range));

    /// <param name="space">The address ranges of the network.</param>
    /// <param name="others">The other subnets of the network.</param>
    public static IReadOnlyList<string> CheckSubnet(string name, string prefix, IReadOnlyList<string> space, IEnumerable<(string Name, string Prefix)> others)
    {
        var problems = new List<string>();
        if (CheckName(ArmTypes.Subnets, name) is { } badName) problems.Add(badName);
        if (!Ipv4Prefix.TryParse(prefix, out var range, out var badRange)) return [.. problems, badRange];

        if (range.Length > SmallestNetwork) problems.Add($"{range} is too small. Azure keeps {ReservedAddresses} addresses of each subnet, so it takes a /{SmallestNetwork} or larger.");
        else if (Smallest.TryGetValue(name, out var needed) && range.Length > needed.Length) problems.Add($"{range} is too small for {needed.For}. It takes a /{needed.Length} or larger.");

        if (!space.Any(s => Ipv4Prefix.TryParse(s, out var outer) && outer.Contains(range))) problems.Add($"{range} is not in the address range of the network ({string.Join(", ", space)}).");

        foreach (var other in others)
        {
            if (other.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) problems.Add($"There is already a subnet '{other.Name}'.");
            else if (Ipv4Prefix.TryParse(other.Prefix, out var taken) && taken.Overlaps(range)) problems.Add($"{range} overlaps the subnet '{other.Name}' ({taken}).");
        }

        return problems;
    }

    public static IReadOnlyList<string> CheckDnsServers(IReadOnlyList<string> servers) =>
        [.. servers.Where(s => !Ipv4Address.TryParse(s, out _)).Select(s => $"'{s}' is not an IPv4 address. A DNS server is named by its address.")];

    // ---- Security rules ----

    public static IReadOnlyList<string> CheckRule(RuleDraft rule, IEnumerable<AzureSecurityRule> others)
    {
        var problems = new List<string>();
        if (CheckName(ArmTypes.SecurityRules, rule.Name) is { } name) problems.Add(name);
        if (rule.Priority is < 100 or > 4096) problems.Add("The priority is a number from 100 to 4096. The rule with the lowest number wins.");

        foreach (var other in others)
        {
            if (other.Name.Equals(rule.Name, StringComparison.OrdinalIgnoreCase)) problems.Add($"There is already a rule '{other.Name}'.");
            else if (other.Priority == rule.Priority && other.IsInbound == rule.IsInbound) problems.Add($"The rule '{other.Name}' already has the priority {rule.Priority}.");
        }

        if (rule.Ports.Count == 0) problems.Add("Enter at least one port, or * for all.");
        problems.AddRange(rule.Ports.Where(p => !IsPort(p)).Select(p => $"'{p}' is not a port. Use a number, a range such as 5985-5986, or * for all."));
        if (rule.Protocol.Equals("Icmp", StringComparison.OrdinalIgnoreCase) && rule.Ports is not ["*"]) problems.Add("ICMP has no ports. Use * there.");

        foreach (var (list, what) in new[] { (rule.Sources, "source"), (rule.Destinations, "destination") })
        {
            if (list.Count == 0) problems.Add($"Enter at least one {what}, or * for all addresses.");
            problems.AddRange(list.Where(a => !IsAddressOrTag(a)).Select(a => $"'{a}' is not an address, a range or a service tag of Azure such as VirtualNetwork."));
            if (list.Count > 1 && list.Any(a => a == "*" || IsTag(a))) problems.Add($"A list of {what}s only takes addresses and ranges. Use a rule of its own for {list.First(a => a == "*" || IsTag(a))}.");
        }

        return problems;
    }

    /// <summary>
    /// What is wrong when a rule by itself lets everyone reach a port that gives control over machines. The plan looks at
    /// the whole group.
    /// </summary>
    public static string? CheckExposure(RuleDraft rule) => SecurityRules.OpenToEveryone(rule.ToRule()) is { Count: > 0 } open
        ? $"Port {string.Join(", ", open.Select(p => $"{p} ({SecurityRules.ManagementPorts[p]})"))} must not be open to everyone. Name the addresses that need it, or connect through Bastion." : null;

    private static bool IsPort(string text)
    {
        if (text == "*") return true;
        var parts = text.Split('-');
        return parts.Length is 1 or 2 && parts.All(p => p.Length is > 0 and <= 5 && p.All(char.IsAsciiDigit) && int.Parse(p) <= 65535)
            && (parts.Length == 1 || int.Parse(parts[0]) <= int.Parse(parts[1]));
    }

    private static bool IsAddressOrTag(string text) => text == "*" || IsTag(text) || SecurityRules.TryRead(text, out _) || (text.Contains(':') && System.Net.IPAddress.TryParse(text.Split('/')[0], out _));

    /// <summary>"Internet", "VirtualNetwork", "Storage.WestEurope": a list of addresses that Azure keeps.</summary>
    private static bool IsTag(string text) => ServiceTag().IsMatch(text);

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]*(?:\.[A-Za-z0-9]+)?$")]
    private static partial Regex ServiceTag();

    // ---- Routes ----

    /// <summary>Where a route can lead, with the words for it.</summary>
    public static IReadOnlyDictionary<string, string> NextHops { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["VirtualAppliance"] = "A machine that routes", ["VirtualNetworkGateway"] = "The VPN gateway", ["VnetLocal"] = "The virtual network itself",
        ["Internet"] = "The internet", ["None"] = "Nowhere: the traffic is dropped",
    };

    public static IReadOnlyList<string> CheckRoute(RouteDraft route, IEnumerable<AzureRoute> others)
    {
        var problems = new List<string>();
        if (CheckName(ArmTypes.Routes, route.Name) is { } name) problems.Add(name);
        if (!Ipv4Prefix.TryParse(route.Prefix, out var range, out var problem)) problems.Add(problem);
        if (!NextHops.ContainsKey(route.NextHop)) problems.Add("Choose where the route leads.");

        var isMachine = route.NextHop.Equals("VirtualAppliance", StringComparison.OrdinalIgnoreCase);
        if (isMachine && !Ipv4Address.TryParse(route.NextHopAddress, out _)) problems.Add("Enter the IPv4 address of the machine that routes.");

        foreach (var other in others)
        {
            if (other.Name.Equals(route.Name, StringComparison.OrdinalIgnoreCase)) problems.Add($"There is already a route '{other.Name}'.");
            else if (problem is null && Ipv4Prefix.TryParse(other.Prefix, out var taken) && taken == range) problems.Add($"The route '{other.Name}' already leads to {range}.");
        }

        return problems;
    }

    // ---- DNS ----

    public static IReadOnlyList<string> RecordTypes { get; } = ["A", "AAAA", "CNAME", "MX", "PTR", "SRV", "TXT"];

    public static string? CheckZone(string name)
    {
        var labels = name.Split('.');
        return labels.Length >= 2 && name.Length <= 253 && labels.All(l => DnsLabel().IsMatch(l)) ? null
            : $"'{name}' cannot be the name of a private DNS zone. It takes a name with at least two parts, such as cloud.contoso.com.";
    }

    /// <summary>Whether Azure can keep the records of a network's machines in this zone. It does that in one zone for each network.</summary>
    /// <param name="zone">The name of the zone.</param>
    public static string? CheckRegistration(AzureInventory azure, string networkId, string zone) =>
        azure.PrivateZones.FirstOrDefault(z => !ArmId.Same(z.Name, zone) && z.Links.Any(l => l.RegistersMachines && ArmId.Same(l.NetworkId, networkId))) is { } other
            ? $"Machines of '{ArmId.NameOf(networkId)}' already register in '{other.Name}', and a network can only do that in one zone." : null;

    public static IReadOnlyList<string> CheckRecord(RecordDraft record)
    {
        var problems = new List<string>();
        var type = record.Type.ToUpperInvariant();
        if (!RecordTypes.Contains(type)) problems.Add($"'{record.Type}' is not a kind of record the app knows. It knows {string.Join(", ", RecordTypes)}.");

        if (record.Name != "@" && !record.Name.Split('.').Select((label, i) => (label, i)).All(l => DnsLabel().IsMatch(l.label) || (l is { label: "*", i: 0 })))
            problems.Add($"'{record.Name}' cannot be the name of a record. Use a name such as files, * for all names that have no record, or @ for the zone itself.");
        if (type == "CNAME" && record.Name == "@") problems.Add("The zone itself cannot have a CNAME record.");
        if (record.TimeToLiveSeconds < 1) problems.Add("The time to live is a number of seconds, at least 1.");

        if (record.Values.Count == 0) problems.Add("Enter at least one value.");
        if (type == "CNAME" && record.Values.Count > 1) problems.Add("A CNAME record has one value only.");
        problems.AddRange(record.Values.Where(v => !IsValue(type, v)).Select(v => $"'{v}' is not a value for {type}. {ExampleOf(type)}"));
        return problems;
    }

    private static bool IsValue(string type, string value)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool IsHost(string name) => name.TrimEnd('.').Split('.').All(l => DnsLabel().IsMatch(l));
        bool AreNumbers(int count) => parts.Take(count).All(p => ushort.TryParse(p, out _));
        return type switch
        {
            "A" => Ipv4Address.TryParse(value, out _),
            "AAAA" => value.Contains(':') && System.Net.IPAddress.TryParse(value, out _),
            "CNAME" or "PTR" => IsHost(value),
            "MX" => parts.Length == 2 && AreNumbers(1) && IsHost(parts[1]),
            "SRV" => parts.Length == 4 && AreNumbers(3) && IsHost(parts[3]),
            _ => value.Length is > 0 and <= 1024,
        };
    }

    /// <summary>What a value of this type looks like.</summary>
    public static string ExampleOf(string type) => type.ToUpperInvariant() switch
    {
        "A" => "It is an address such as 10.20.1.10.",
        "AAAA" => "It is an address such as fd00::10.",
        "CNAME" => "It is another name, such as files.cloud.contoso.com.",
        "PTR" => "It is the name of the machine, such as files.cloud.contoso.com.",
        "MX" => "It is a preference and a mail server, such as 10 mail.contoso.com.",
        "SRV" => "It is a priority, a weight, a port and a server, such as 0 100 389 dc1.contoso.com.",
        _ => "It is text.",
    };

    [GeneratedRegex("^[A-Za-z0-9_](?:[A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?$")]
    private static partial Regex DnsLabel();
}
