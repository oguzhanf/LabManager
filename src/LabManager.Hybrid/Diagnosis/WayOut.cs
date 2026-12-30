using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Diagnosis;

public enum WayOutKind
{
    /// <summary>The machine has no default gateway.</summary>
    None,

    /// <summary>This host passes its traffic on through NAT.</summary>
    HostNat,

    /// <summary>The Default Switch, which has a NAT of its own.</summary>
    DefaultSwitch,

    /// <summary>An external switch puts the machine into the network of the host.</summary>
    ExternalSwitch,

    /// <summary>Another machine or a router, which this app knows nothing about.</summary>
    OtherRouter,
}

/// <summary>How the gateway machine reaches the internet, judged by its settings and those of this host.</summary>
public sealed record WayOut
{
    public required WayOutKind Kind { get; init; }

    /// <summary>Why it leads nowhere, or null when the settings look right. Only an attempt shows whether it works.</summary>
    public string? Problem { get; init; }

    /// <summary>For the review and the diagnosis: "the NAT of this host".</summary>
    public string Title => Kind switch
    {
        WayOutKind.HostNat => "the NAT of this host",
        WayOutKind.DefaultSwitch => "the Default Switch",
        WayOutKind.ExternalSwitch => "an external switch",
        WayOutKind.OtherRouter => "another router",
        _ => "none",
    };

    /// <summary>An external switch in an Azure machine: Azure only passes on packets from the host's own MAC address.</summary>
    public const string NoExternalSwitchInAzure =
        "This host is a virtual machine in Azure, and Azure drops packets from machines on an external switch.";

    public static WayOut Of(GatewayMachineFacts machine, HostFacts host)
    {
        if (machine.DefaultGateway is not { } router) return new() { Kind = WayOutKind.None, Problem = "It has no default gateway." };

        var adapter = machine.Adapters.FirstOrDefault(a => a.Addresses.Any(x => x.Network.Contains(router)));
        if (adapter is null)
            return new() { Kind = WayOutKind.None, Problem = $"Its default gateway {router} is in none of its networks." };

        var network = host.Network;
        if (adapter.SwitchId is null || network.FindSwitch(adapter.SwitchId) is not { } hostSwitch) return new() { Kind = WayOutKind.OtherRouter };

        if (hostSwitch.Type == SwitchType.External)
            return new() { Kind = WayOutKind.ExternalSwitch, Problem = host.IsInAzure ? NoExternalSwitchInAzure : null };

        if (network.FindOwner(hostSwitch)?.Feature == SystemFeature.DefaultSwitch) return new() { Kind = WayOutKind.DefaultSwitch };

        // Another machine on the switch can be the router, for example the lab's own.
        var isHost = network.AdaptersOn(hostSwitch).Any(i => i.Addresses.Any(a => a.Address.Address == router));
        if (!isHost)
        {
            var isHostAddressMissing = !network.Machines.Any(m => m.GuestIpAddresses.Contains(router.ToString()))
                && !network.AdaptersOn(hostSwitch).Any(i => i.Addresses.Any(a => a.Origin != AddressOrigin.LinkLocal));

            return new()
            {
                Kind = WayOutKind.OtherRouter,
                Problem = isHostAddressMissing ? $"Nothing on the switch '{hostSwitch.Name}' has the address of its default gateway, {router}." : null,
            };
        }

        var own = adapter.Addresses.First(x => x.Network.Contains(router)).Address;
        var isCovered = !network.Knows(HostNetworkParts.Nat) || network.NatNetworks.Any(n => n.Range?.Contains(own) == true);

        return new() { Kind = WayOutKind.HostNat, Problem = isCovered ? null : $"This host has no NAT for {own}." };
    }
}
