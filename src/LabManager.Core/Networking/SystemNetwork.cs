using System.Text.RegularExpressions;

namespace LabManager.Core.Networking;

/// <summary>A Windows feature that has a network of its own on the host.</summary>
public enum SystemFeature
{
    DefaultSwitch,
    Wsl,

    /// <summary>Containers, Windows Sandbox or another program that uses the Host Network Service.</summary>
    Other,
}

/// <summary>
/// A network that Windows runs for one of its features. Lab Manager shows it and plans around it, but never changes
/// or removes it.
/// </summary>
public sealed record SystemNetwork
{
    private const string DefaultSwitchId = "C08CB7B8-9B3C-408E-8E30-5E16A3AEB444";

    private static readonly string[] WslIds =
        ["B95D0C5E-57D4-412B-B571-18A81A16E005", "790E58B4-7939-4434-9358-89AE7DDBE87E"];

    /// <summary>The id of the network, and usually also of its virtual switch. Without braces.</summary>
    public required string Id { get; init; }

    /// <summary>
    /// The virtual switch it uses. Several networks can share one: Docker puts its own on the Default Switch. Empty when
    /// Windows names none.
    /// </summary>
    public string SwitchId { get; init; } = "";

    public required string Name { get; init; }

    /// <summary>How it reaches other networks, for example "NAT", "ICS" or "Transparent".</summary>
    public string Type { get; init; } = "";

    /// <summary>Windows picks new ranges for the Default Switch and WSL from time to time.</summary>
    public IReadOnlyList<Ipv4Prefix> Ranges { get; init; } = [];

    public SystemFeature Feature =>
        IsId(DefaultSwitchId) || Name.Equals("Default Switch", StringComparison.OrdinalIgnoreCase) ? SystemFeature.DefaultSwitch
        : WslIds.Any(IsId) || Name.StartsWith("WSL", StringComparison.OrdinalIgnoreCase) ? SystemFeature.Wsl
        : SystemFeature.Other;

    /// <summary>The owner as part of a sentence: "belongs to WSL".</summary>
    public string Title => Feature switch
    {
        SystemFeature.DefaultSwitch => "the Default Switch of Windows",
        SystemFeature.Wsl => "WSL",
        _ => $"the container network '{Name}'",
    };

    /// <summary>
    /// The feature a switch id stands for, or null for any other switch. Works when Windows does not tell which
    /// networks belong to its features. A name proves nothing here: anyone can call a switch "WSL".
    /// </summary>
    public static SystemNetwork? FromWellKnownSwitch(string id, string name)
    {
        var network = new SystemNetwork { Id = id, Name = name };
        return network.IsId(DefaultSwitchId) || WslIds.Any(network.IsId) ? network : null;
    }

    private bool IsId(string id) => string.Equals(Id, id, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Decides what belongs to a Windows feature and must be left alone. When that cannot be decided, the answer is to
/// leave it alone too.
/// </summary>
public static partial class NetworkOwnership
{
    [GeneratedRegex("[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}", RegexOptions.IgnoreCase)]
    private static partial Regex GuidPattern();

    /// <summary>The Windows feature a switch belongs to, or null.</summary>
    public static SystemNetwork? FindOwner(this HostNetwork network, HostSwitch hostSwitch) =>
        network.SystemNetworks.FirstOrDefault(n => string.Equals(n.Id, hostSwitch.Id, StringComparison.OrdinalIgnoreCase))
        ?? network.SystemNetworks.FirstOrDefault(n => string.Equals(n.SwitchId, hostSwitch.Id, StringComparison.OrdinalIgnoreCase))
        // Not every version of Windows names the switch. But the host has an address in the range of the network.
        ?? network.SystemNetworks.FirstOrDefault(n => network.AdaptersOn(hostSwitch)
            .Any(i => i.Addresses.Any(a => n.Ranges.Contains(a.Address.Network))));

    /// <summary>The Windows feature that uses a NAT network, or null.</summary>
    public static SystemNetwork? FindOwner(this HostNetwork network, NatNetwork nat) =>
        network.SystemNetworks.FirstOrDefault(n => nat.Name.Contains(n.Id, StringComparison.OrdinalIgnoreCase))
        // Also a NAT network that someone made for containers and machines together.
        ?? network.SystemNetworks.FirstOrDefault(n => n.Type == "NAT" && nat.Range is { } range && n.Ranges.Any(range.Overlaps));

    /// <summary>The Windows feature an adapter of the host belongs to, or null.</summary>
    public static SystemNetwork? FindOwner(this HostNetwork network, HostInterface adapter) =>
        network.FindSwitch(adapter.SwitchId) is { } hostSwitch ? network.FindOwner(hostSwitch) : null;

    /// <summary>Why a switch must not be changed, ready to show, or null when it may be.</summary>
    public static string? FindLock(this HostNetwork network, HostSwitch hostSwitch) =>
        Lock(network, $"The switch '{hostSwitch.Name}'", network.FindOwner(hostSwitch));

    /// <summary>Why a NAT network must not be changed, ready to show, or null when it may be.</summary>
    public static string? FindLock(this HostNetwork network, NatNetwork nat) =>
        network.FindOwner(nat) is null && GuidPattern().IsMatch(nat.Name)
            // No person and no lab tool names a NAT network like this.
            ? $"The NAT network '{nat.Name}' was made by Windows. Lab Manager does not change it."
            : Lock(network, $"The NAT network '{nat.Name}'", network.FindOwner(nat));

    /// <summary>Why an adapter of the host must not be changed, ready to show, or null when it may be.</summary>
    public static string? FindLock(this HostNetwork network, HostInterface adapter) =>
        adapter.Kind == HostInterfaceKind.Other ? $"'{adapter.Name}' is a VPN connection or another software adapter. Lab Manager does not change these."
        : network.FindSwitch(adapter.SwitchId) is { } hostSwitch ? network.FindLock(hostSwitch) : null;

    private static string? Lock(HostNetwork network, string item, SystemNetwork? owner)
    {
        if (owner is not null) return $"{item} belongs to {owner.Title}. Lab Manager does not change it.";

        return network.FindProblem(HostNetworkParts.SystemNetworks) is { } problem
            ? $"{item} is not changed, because it is not known whether it belongs to WSL, containers or another Windows feature. {problem}"
            : null;
    }
}
