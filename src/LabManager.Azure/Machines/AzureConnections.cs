using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Azure.Networking;
using LabManager.Core.Models;

namespace LabManager.Azure.Machines;

public enum AzureConnectionKind
{
    /// <summary>A public address and port, of the machine or of a load balancer in front of it.</summary>
    Internet,

    /// <summary>The address in the virtual network, from a network that is linked to it.</summary>
    Private,

    /// <summary>Azure Bastion, in the Azure portal.</summary>
    Bastion,
}

/// <summary>One way to reach the desktop or the shell of a machine.</summary>
public sealed record AzureConnection
{
    public required AzureConnectionKind Kind { get; init; }

    /// <summary>What to connect to. Empty for Bastion.</summary>
    public string Address { get; init; } = "";
    public int Port { get; init; }

    /// <summary>True for SSH, false for Remote Desktop.</summary>
    public bool IsSsh { get; init; }

    /// <summary>The page in the Azure portal that connects. Only for Bastion.</summary>
    public Uri? Page { get; init; }

    /// <summary>
    /// The addresses that may connect, for a connection over the internet. "*" is everyone. Nothing means that no
    /// rule lets anyone in, so it cannot work before one does.
    /// </summary>
    public IReadOnlyList<string> AllowedFrom { get; init; } = [];

    /// <summary>What it needs to work, in one sentence.</summary>
    public required string Note { get; init; }

    public bool IsClosed => Kind == AzureConnectionKind.Internet && AllowedFrom.Count == 0;
}

/// <summary>Finds the ways to connect to a machine that the network around it offers.</summary>
public static class AzureConnections
{
    /// <returns>What works from here first. Empty when the machine can only be reached from its own network.</returns>
    public static IReadOnlyList<AzureConnection> Find(AzureMachine machine, AzureInventory inventory, string tenantId)
    {
        var connections = new List<AzureConnection>();
        var port = machine.IsWindows ? 3389 : 22;
        var network = inventory.NetworkOfSubnet(machine.SubnetId);
        var peers = network?.Peerings.Where(p => p.PeeringState == "Connected").ToList() ?? [];

        var allowed = SecurityRules.WhoCanReach(inventory.SecurityGroupsOf(machine), port);
        foreach (var endpoint in machine.Endpoints.Where(e => e.MachinePort == port))
            connections.Add(new AzureConnection
            {
                Kind = AzureConnectionKind.Internet,
                Address = endpoint.Address,
                Port = endpoint.Port,
                IsSsh = !machine.IsWindows,
                AllowedFrom = allowed,
                Note = allowed.Count == 0 ? $"No security rule lets anyone in on port {port}."
                    : allowed.Contains("*") ? $"Every address on the internet can reach port {port}. Limit the rule to your own."
                    : $"Works from {string.Join(", ", allowed)}.",
            });

        if (machine.PrivateAddress is { } address && (network?.HasGateway == true || peers.Any(p => p.UsesRemoteGateway)))
            connections.Add(new AzureConnection
            {
                Kind = AzureConnectionKind.Private, Address = address, Port = port, IsSsh = !machine.IsWindows,
                Note = "Works from a network that has a VPN link to this one.",
            });

        // The free tier only serves the network it was made for. The others also serve networks that are peered with it.
        if (inventory.BastionHosts.FirstOrDefault(b => ArmId.Same(b.NetworkId, network?.Id)
                || (b.Sku != "Developer" && peers.Any(p => ArmId.Same(p.RemoteNetworkId, b.NetworkId)))) is { } bastion)
            connections.Add(new AzureConnection
            {
                Kind = AzureConnectionKind.Bastion, IsSsh = !machine.IsWindows,
                Page = new Uri($"https://portal.azure.com/#@{tenantId}/resource{machine.Id}/bastionHost"),
                Note = $"Opens the Azure portal, which connects through '{bastion.Name}'. No port has to be open.",
            });

        return [.. connections.OrderBy(c => c.IsClosed)];
    }
}
