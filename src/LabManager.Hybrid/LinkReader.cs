using System.Net;
using System.Net.Sockets;
using LabManager.Azure;
using LabManager.Core.Capabilities;
using LabManager.Core.LabStore;
using LabManager.Core.Models;
using LabManager.Core.Networking;
using LabManager.HyperV;
using LabManager.HyperV.Guest;
using LabManager.Hybrid.Cloud;
using LabManager.Hybrid.Machines;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid;

/// <summary>What to look at. Everything except <see cref="Basics"/> takes longer or needs more than reading.</summary>
[Flags]
public enum LinkParts
{
    /// <summary>The network, gateway, connection and local network gateway in Azure, and the settings of this host.</summary>
    Basics = 0,

    /// <summary>The gateway machine from the inside. Needs Guest access at Manage.</summary>
    Machine = 1 << 0,

    /// <summary>The routes and DNS servers of the other lab machines. Needs Guest access at Manage.</summary>
    LabMachines = 1 << 1,

    /// <summary>Asks an address service on the internet, from the gateway machine.</summary>
    PublicAddress = 1 << 2,

    /// <summary>Route tables, security groups and network adapters in Azure.</summary>
    AzureAccess = 1 << 3,

    /// <summary>What the account may do, and whether the key is AutomatedLab's.</summary>
    AzureRights = 1 << 4,

    /// <summary>With <see cref="Machine"/>: the result of an attempt to connect that is still running. This can take a minute.</summary>
    Attempt = 1 << 5,

    Everything = Machine | LabMachines | PublicAddress | AzureAccess | AzureRights,
}

/// <summary>What the reader works with. Tests and sample data replace the parts.</summary>
public sealed record LinkSources
{
    public required IAzureSession Azure { get; init; }
    public required IAccessPolicy Access { get; init; }
    public required ILabStore Labs { get; init; }
    public required IHyperVInventory Machines { get; init; }
    public required IHostNetworkReader HostNetwork { get; init; }
    public required IHostProbe Host { get; init; }
    public required IGuestRunner Guests { get; init; }
    public PublicAddressService PublicAddress { get; init; } = new();
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
}

/// <summary>
/// Reads both ends of a link into one set of facts. A part that cannot be read does not stop the others: it says
/// why, and whoever uses the facts can tell "not there" from "not known".
/// </summary>
public sealed class LinkReader(LinkSources sources)
{
    /// <summary>With the open connections of this host: a route or an address must not cut them off.</summary>
    private const HostNetworkParts HostParts = HostNetworkParts.Picture | HostNetworkParts.Machines;

    /// <summary>Windows gives up after about a minute, and each look takes some seconds of its own.</summary>
    private const int LooksAtAttempt = 10;

    private readonly LinkMachines _machines = new(sources.Guests);

    /// <param name="report">Says what is being looked at, for a page that waits.</param>
    /// <param name="known">
    /// What Lab Manager wrote down about the link. What belongs to it is looked at too, also when the link in its new form
    /// no longer uses it.
    /// </param>
    public async Task<LinkFacts> ReadAsync(LinkDefinition link, LinkParts parts, Action<string>? report, CancellationToken ct, LinkRecord? known = null)
    {
        sources.Access.RequireView(CapabilityArea.Hybrid, "Reading a link");

        report?.Invoke("Reading Azure and the network of this host");
        var owned = known?.Owned ?? [];
        var azureTask = ReadAzureAsync(link, parts,
            servers: [.. link.Names.Azure.Select(f => f.MachineId).Concat(owned.Where(o => o.Kind == OwnedKind.AzureForwarder).Select(o => o.Id)).Distinct(StringComparer.OrdinalIgnoreCase)],
            publicIps: [.. owned.Where(o => o.Kind == OwnedKind.AzureResource && o.Id.Contains("/publicIPAddresses/", StringComparison.OrdinalIgnoreCase)).Select(o => o.Id)], ct);
        var hostTask = Reading.TryAsync(async () => (HostNetwork?)await ReadHostNetworkAsync(ct));
        var labs = LabDefinitions.Read(sources.Labs);

        var facts = await azureTask;
        var network = await hostTask;
        var gatewayAddress = Ipv4Address.TryParse(facts.Gateway.Value?.PublicAddress, out var address) ? address : (Ipv4Address?)null;

        facts = facts with
        {
            LabNetworks = LabDefinitions.NetworksOf(labs.Usable),
            LabProblems = labs.Problems,
            Host = network.Value is null
                ? Reading.Unknown<HostFacts>(network.Problem ?? "The network of this host could not be read.")
                : await Reading.TryAsync(async () => (HostFacts?)await ReadHostAsync(network.Value, gatewayAddress, ct)),
        };

        if (link.HyperV.Gateway is not { } gateway)
        {
            // The user's own router ends the tunnel. This host is probably behind it, so its address is a suggestion.
            facts = facts with { Machine = Reading.Of<GatewayMachineFacts>(null) };
        }
        else if ((parts & LinkParts.Machine) != 0)
        {
            report?.Invoke($"Looking into '{gateway.Name}'");
            facts = facts with { Machine = await ReadGatewayMachineAsync(gateway, network.Value, facts.Gateway.Value?.PublicAddress, ct) };

            for (var look = 0; look < LooksAtAttempt && (parts & LinkParts.Attempt) != 0 && facts.Machine.Value?.FindInterface(link.HyperV.InterfaceName) is { IsTrying: true }; look++)
            {
                report?.Invoke("Windows is still trying to connect the tunnel. Waiting for the result, which can take a minute");
                await sources.Delay(TimeSpan.FromSeconds(5), ct);
                facts = facts with { Machine = await ReadGatewayMachineAsync(gateway, network.Value, facts.Gateway.Value?.PublicAddress, ct) };
                if (facts.Host.Value is { NatPorts: not null } host) facts = facts with { Host = Reading.Of(host with { NatPorts = sources.Host.GetNatPorts(gatewayAddress!.Value) }) };
            }
        }

        if ((parts & LinkParts.PublicAddress) != 0)
        {
            report?.Invoke("Finding out the public address");
            facts = facts with { PublicAddress = await ReadPublicAddressAsync(facts.Machine, ct) };
        }

        if ((parts & LinkParts.LabMachines) != 0)
        {
            report?.Invoke("Looking into the machines of the lab");
            string[] names = [.. link.Labs, .. known?.Link.Labs ?? [], .. owned.Select(o => o.Machine?.Lab).OfType<string>()];
            facts = facts with { LabMachines = await ReadLabMachinesAsync(link, names, labs.Usable, network, ct) };
        }

        return facts;
    }

    // --- Azure -------------------------------------------------------------------------

    private async Task<LinkFacts> ReadAzureAsync(LinkDefinition link, LinkParts parts, IReadOnlyList<string> servers, IReadOnlyList<string> publicIps, CancellationToken ct)
    {
        var facts = new LinkFacts { ReadAt = DateTimeOffset.Now };
        AzureReader reader;

        try
        {
            sources.Access.RequireView(CapabilityArea.Azure, "Reading the Azure end of a link");
            reader = await AzureReader.OpenAsync(sources.Azure, ct);
        }
        catch (Exception ex) when (ex is AccessDeniedException or AzureNotSignedInException)
        {
            return facts with
            {
                Network = Reading.Unknown<NetworkFacts>(ex.Message),
                Gateway = Reading.Unknown<GatewayFacts>(ex.Message),
                LocalGateway = Reading.Unknown<LocalGatewayFacts>(ex.Message),
                Connection = Reading.Unknown<ConnectionFacts>(ex.Message),
                PublicIp = Reading.Unknown<PublicIpFacts>(ex.Message),
                Access = Reading.Unknown<AccessFacts>(ex.Message),
                Permissions = Reading.Unknown<PermissionFacts>(ex.Message),
            };
        }

        var withRights = (parts & LinkParts.AzureRights) != 0;
        var networkTask = Reading.TryAsync(() => reader.GetNetworkAsync(link.Azure.VirtualNetworkId, ct));
        var connectionTask = Reading.TryAsync(() => reader.GetConnectionAsync(link.Azure.ConnectionId, ct, withKey: withRights));
        var localGatewayTask = Reading.TryAsync(() => reader.GetLocalGatewayAsync(link.Azure.LocalGatewayId, ct));

        var network = await networkTask;
        var gateway = await Reading.TryAsync(async () =>
        {
            if (network.Value is { } known && await reader.FindGatewayAsync(known, ct) is { } found) return found;

            // While Azure is creating it, the gateway is not in the subnet yet.
            return await reader.GetGatewayAsync(link.Azure.GatewayId, ct);
        });

        facts = facts with
        {
            Network = network,
            Gateway = gateway,
            Connection = await connectionTask,
            LocalGateway = await localGatewayTask,
            PublicIp = await Reading.TryAsync(() => reader.GetPublicIpAsync(gateway.Value?.PublicIpId ?? link.Azure.PublicIpId, ct)),
        };

        if (servers.Count > 0)
        {
            var found = new Dictionary<string, Reading<AzureServerFacts>>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in servers) found[id] = await Reading.TryAsync(() => reader.GetServerAsync(id, ct));
            facts = facts with { AzureServers = found };
        }

        // The gateway can use another public IP by now, and one that nothing uses still costs money.
        var others = new List<Reading<PublicIpFacts>>();
        foreach (var id in publicIps.Append(link.Azure.PublicIpId).Where(i => i.Length > 0 && !ResourceIds.Same(i, gateway.Value?.PublicIpId ?? link.Azure.PublicIpId)).Distinct(StringComparer.OrdinalIgnoreCase))
            if (await Reading.TryAsync(() => reader.GetPublicIpAsync(id, ct)) is { IsAbsent: false } other) others.Add(other);
        facts = facts with { OtherPublicIps = others };

        if (gateway.Value is { } existing)
        {
            var links = await Reading.TryAsync(async () => (OtherLinks?)new(await reader.ListOtherLinksAsync(existing.Id, link.Azure.ConnectionId, ct)));
            facts = facts with { OtherLinks = links.Value?.Links ?? [], OtherLinksProblem = links.Problem };
        }

        if ((parts & LinkParts.AzureAccess) != 0)
            facts = facts with
            {
                Access = network.Value is null
                    ? Reading.Unknown<AccessFacts>(network.Problem ?? "The virtual network does not exist.")
                    : await Reading.TryAsync(async () => (AccessFacts?)await reader.GetAccessAsync(network.Value, ct)),
            };

        if (withRights)
            facts = facts with
            {
                Permissions = await Reading.TryAsync(async () => (PermissionFacts?)await reader.GetPermissionsAsync(
                    ResourceIds.SubscriptionOf(link.Azure.VirtualNetworkId), ResourceIds.GroupOf(link.Azure.GatewayId), ct)),
            };

        return link.HyperV.PublicEndpoint.DnsName is { } name ? facts with { DnsNameAddress = await ResolveAsync(name, ct) } : facts;
    }

    private sealed record OtherLinks(IReadOnlyList<OtherLinkFacts> Links);

    private static Task<Reading<PublicAddressFacts>> ResolveAsync(string name, CancellationToken ct) =>
        Reading.TryAsync(async () =>
        {
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(name, AddressFamily.InterNetwork, ct);
                return new PublicAddressFacts
                {
                    Addresses = addresses.Select(a => Ipv4Address.Parse(a.ToString())).ToList(), Source = PublicAddressSource.Entered,
                };
            }
            catch (SocketException)
            {
                return null;
            }
        });

    // --- This host ----------------------------------------------------------------------

    /// <summary>This host and its way to the internet, without a link.</summary>
    internal async Task<HostFacts> ReadHostAsync(CancellationToken ct) => await ReadHostAsync(await ReadHostNetworkAsync(ct), null, ct);

    private async Task<HostNetwork> ReadHostNetworkAsync(CancellationToken ct)
    {
        var network = await sources.HostNetwork.ReadAsync(HostParts, ct);

        // The quick list of machines has no addresses, and those tell whether a router is a machine.
        var addresses = await Task.Run(() =>
        {
            try { return sources.Machines.GetGuestIpAddresses(); }
            catch (Exception) { return null; }
        }, ct);

        return addresses is null ? network : network with
        {
            Machines = network.Machines
                .Select(m => addresses.TryGetValue(m.Id, out var found) ? m with { GuestIpAddresses = found } : m).ToList(),
        };
    }

    private async Task<HostFacts> ReadHostAsync(HostNetwork network, Ipv4Address? azureGateway, CancellationToken ct)
    {
        var host = new HostFacts
        {
            Network = network,
            IsInAzure = sources.Host.IsInAzure(),
            NatPorts = azureGateway is { } outside ? sources.Host.GetNatPorts(outside) : null,
        };
        if (!host.IsInAzure) return host;

        if (await sources.Host.GetAzureIdAsync(ct) is not { } id)
            return host with { Azure = new AzureHostFacts { MachineId = "", NotRead = "Azure did not tell which machine this host is." } };

        try
        {
            return host with { Azure = await (await AzureReader.OpenAsync(sources.Azure, ct)).GetHostAsync(id, azureGateway, ct) };
        }
        catch (AzureNotSignedInException ex)
        {
            return host with { Azure = new AzureHostFacts { MachineId = id, NotRead = ex.Message } };
        }
    }

    // --- Machines --------------------------------------------------------------------------

    private async Task<Reading<GatewayMachineFacts>> ReadGatewayMachineAsync(
        MachineRef gateway, HostNetwork? network, string? azureGateway, CancellationToken ct)
    {
        var machine = FindMachine(network, gateway);
        if (network?.Knows(HostNetworkParts.Machines) == true && machine is null)
            return Reading.Unknown<GatewayMachineFacts>($"'{gateway.Name}' does not exist on this host.");
        if (machine is { IsRunning: false })
            return Reading.Unknown<GatewayMachineFacts>($"'{gateway.Name}' is not running ({machine.State}).");

        return await Reading.TryAsync(async () =>
        {
            GatewayMachineFacts facts;
            try
            {
                facts = await _machines.ReadGatewayAsync(gateway, azureGateway, ct);
            }
            catch (GuestException ex) when (ex.Code == GuestErrorCode.ScriptFailed)
            {
                // When Windows crashes, this only tells that the session has ended. The next look tells that the machine starts.
                await sources.Delay(TimeSpan.FromSeconds(10), ct);
                facts = await _machines.ReadGatewayAsync(gateway, azureGateway, ct);
            }

            // Windows knows its adapters by MAC address, Hyper-V knows which switch each is on.
            return (GatewayMachineFacts?)(facts with
            {
                Adapters = facts.Adapters.Select(a => a with
                {
                    SwitchId = machine?.NetworkAdapters
                        .FirstOrDefault(h => h.MacAddress.Equals(a.MacAddress, StringComparison.OrdinalIgnoreCase))?.SwitchId is { Length: > 0 } id ? id : null,
                }).ToList(),
            });
        });
    }

    /// <summary>
    /// Asks from the gateway machine. When it cannot get out or cannot be asked, this host asks: its NAT traffic
    /// leaves with the same address. The source in the result tells which of them it was.
    /// </summary>
    private Task<Reading<PublicAddressFacts>> ReadPublicAddressAsync(Reading<GatewayMachineFacts> machine, CancellationToken ct) =>
        Reading.TryAsync(async () =>
        {
            var (seen, problem) = machine.Value is { } known ? await _machines.FindPublicAddressAsync(known.Machine, sources.PublicAddress, ct) : default;
            return seen ?? (await sources.PublicAddress.AskFromHostAsync(ct) is { } fromHost ? fromHost with { MachineProblem = problem } : null);
        });

    private async Task<IReadOnlyList<LabMachineFacts>> ReadLabMachinesAsync(
        LinkDefinition link, IReadOnlyList<string> names, IReadOnlyList<Lab> labs, Reading<HostNetwork> network, CancellationToken ct)
    {
        // The gateway machine is looked at on its own. Its forwarders are only needed when it is also a DNS server of the link.
        var left = link.Names.Lab.Any(f => f.Server.Id == link.HyperV.Gateway?.Id) ? null : link.HyperV.Gateway;
        var defined = labs.Where(l => names.Contains(l.Name, StringComparer.OrdinalIgnoreCase)).SelectMany(LabDefinitions.MachinesOf, (lab, machine) => (Lab: lab, Definition: machine)).ToList();

        // Without the list of machines, a lab must not look as if it had none.
        if (network.Value is not { } host || !host.Knows(HostNetworkParts.Machines))
        {
            var why = network.Problem ?? network.Value?.FindProblem(HostNetworkParts.Machines);
            return [.. defined.Where(x => !x.Definition.Name.Equals(left?.Name, StringComparison.OrdinalIgnoreCase))
                .Select(x => new LabMachineFacts { Machine = new MachineRef(Guid.Empty, x.Definition.Name, x.Lab.Name), NotRead = $"The machines of this host could not be read. {why}".Trim() })];
        }

        var machines = defined
            .Select(x => (x.Lab, x.Definition, Host: host.Machines.FirstOrDefault(m => m.Name.Equals(x.Definition.Name, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Host is not null && Guid.TryParse(x.Host.Id, out var id) && id != left?.Id)
            .DistinctBy(x => x.Host!.Id)
            .ToList();

        using var slots = new SemaphoreSlim(4);
        return await Task.WhenAll(machines.Select(async x =>
        {
            var machine = new MachineRef(Guid.Parse(x.Host!.Id), x.Host.Name, x.Lab.Name);
            LabMachineFacts NotRead(string why) => new() { Machine = machine, NotRead = why };

            if (!x.Host.IsRunning) return NotRead("It is not running.");
            if (IsLinux(x.Definition, x.Host)) return NotRead("It runs Linux, where Lab Manager does not set routes.");

            await slots.WaitAsync(ct);
            try
            {
                return await _machines.ReadMachineAsync(machine, ct, [.. link.Names.Lab.Where(f => f.Server.Id == machine.Id).Select(f => f.Zone)]);
            }
            catch (Exception ex) when (ex is GuestException or AccessDeniedException)
            {
                return NotRead(ex.Message);
            }
            finally
            {
                slots.Release();
            }
        }));
    }

    private static bool IsLinux(LabMachine definition, HostVirtualMachine host)
    {
        var os = host.GuestOperatingSystem.Length > 0 ? host.GuestOperatingSystem : definition.OperatingSystem?.OperatingSystemName ?? "";
        return os.Length > 0 && !os.Contains("Windows", StringComparison.OrdinalIgnoreCase);
    }

    private static HostVirtualMachine? FindMachine(HostNetwork? network, MachineRef machine) =>
        network?.Machines.FirstOrDefault(m => Guid.TryParse(m.Id, out var id) && id == machine.Id);
}
