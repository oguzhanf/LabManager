using System.Globalization;
using System.Text.Json.Nodes;
using LabManager.Azure.Arm;
using LabManager.Core.Models;

namespace LabManager.Azure.Inventory;

/// <summary>Reads a subscription. It only reads, and one part that cannot be read does not hide the others.</summary>
public static class AzureReader
{
    /// <exception cref="ArmException">Azure could not be reached at all, or the subscription cannot be read.</exception>
    public static async Task<AzureInventory> ReadAsync(ArmApi api, AzureSessionInfo session, CancellationToken cancellationToken = default)
    {
        var subscription = session.Subscription?.SubscriptionId ?? throw new AzureNotSignedInException(session);
        var problems = new List<string>();

        // The groups first and alone: when this fails, so would everything else.
        var groups = await api.ListAsync($"/subscriptions/{subscription}/resourceGroups", ArmTypes.Get(ArmTypes.ResourceGroups).ApiVersion, cancellationToken);

        async Task<IReadOnlyList<JsonObject>> List(string type, string what, string query = "")
        {
            var known = ArmTypes.Get(type);
            try
            {
                return await api.ListAsync($"/subscriptions/{subscription}/providers/{type}", known.ApiVersion, cancellationToken, query);
            }
            catch (ArmException ex) when (IsUnused(ex))
            {
                return []; // nobody ever created one here
            }
            catch (ArmException ex)
            {
                lock (problems) problems.Add($"{what} could not be read. {ex.Message}");
                return [];
            }
        }

        const string machinesText = "Virtual machines", networksText = "Virtual networks";
        var networks = List(ArmTypes.VirtualNetworks, networksText);
        var securityGroups = List(ArmTypes.SecurityGroups, "Network security groups");
        var routeTables = List(ArmTypes.RouteTables, "Route tables");
        var natGateways = List(ArmTypes.NatGateways, "NAT gateways");
        var bastions = List(ArmTypes.BastionHosts, "Bastion hosts");
        var addresses = List(ArmTypes.PublicAddresses, "Public IP addresses");
        var balancers = List(ArmTypes.LoadBalancers, "Load balancers");
        var adapters = List(ArmTypes.NetworkInterfaces, "Network adapters");
        var zones = List(ArmTypes.PrivateZones, "Private DNS zones");
        var machines = List(ArmTypes.VirtualMachines, machinesText);
        var states = List(ArmTypes.VirtualMachines, "The states of the virtual machines", "statusOnly=true");
        var disks = List(ArmTypes.ManagedDisks, "Disks");
        var snapshots = List(ArmTypes.Snapshots, "Snapshots");
        var schedules = List(ArmTypes.Schedules, "Automatic shutdowns");
        await Task.WhenAll(networks, securityGroups, routeTables, natGateways, bastions, addresses, balancers, adapters, zones, machines, states, disks, snapshots, schedules);

        var links = await Task.WhenAll((await zones).Select(async zone => (zone, links: await ListLinksAsync(api, zone.Id(), cancellationToken))));

        return new AzureInventory
        {
            TenantId = session.Tenant?.TenantId ?? "",
            SubscriptionId = subscription,
            ReadAt = DateTimeOffset.Now,
            Groups = Sorted(groups.Select(g => new AzureResourceGroup
            {
                Id = g.Id(), Name = g.Name(), Group = g.Name(), Location = ArmJson.Region(g.Text("location")), Tags = g.Tags(), State = ArmApi.StateOf(g),
            })),
            Networks = Sorted((await networks).Select(ToNetwork)),
            SecurityGroups = Sorted((await securityGroups).Select(ToSecurityGroup)),
            RouteTables = Sorted((await routeTables).Select(ToRouteTable)),
            NatGateways = Sorted((await natGateways).Select(ToNatGateway)),
            BastionHosts = Sorted((await bastions).Select(ToBastion)),
            PublicAddresses = Sorted((await addresses).Select(ToPublicAddress)),
            LoadBalancers = Sorted((await balancers).Select(b => With(b, new AzureLoadBalancer
            {
                BilledRules = b.Items("properties.loadBalancingRules").Count + b.Items("properties.outboundRules").Count,
            }))),
            PrivateZones = Sorted(links.Select(z => With(z.zone, new AzureDnsZone
            {
                RecordCount = z.zone.Number("properties.numberOfRecordSets"), Links = z.links,
            }))),
            Machines = [.. ToMachines(await machines, await states, await adapters, await addresses, await balancers, await disks, await schedules)
                .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)],
            Adapters = Sorted((await adapters).Select(a => With(a, new AzureAdapter { MachineId = OrNull(a.Text("properties.virtualMachine.id")) }))),
            Disks = Sorted((await disks).Select(d => With(d, new AzureDisk
            {
                SizeGb = d.Number("properties.diskSizeGB"), Sku = d.Text("sku.name"), MachineId = OrNull(d.Text("managedBy")),
            }))),
            Snapshots = Sorted((await snapshots).Select(s => With(s, new AzureSnapshot
            {
                SizeGb = s.Number("properties.diskSizeGB"), Sku = s.Text("sku.name"), SourceId = s.Text("properties.creationData.sourceResourceId"),
            }))),
            Problems = problems,
            MachinesKnown = !problems.Any(p => p.StartsWith(machinesText, StringComparison.Ordinal)),
            NetworksKnown = !problems.Any(p => p.StartsWith(networksText, StringComparison.Ordinal)),
        };
    }

    /// <summary>The records of a private zone, without the one that Azure keeps for the zone itself.</summary>
    public static async Task<IReadOnlyList<AzureDnsRecord>> ReadRecordsAsync(ArmApi api, string zoneId, CancellationToken cancellationToken = default) =>
        [.. (await api.ListAsync($"{zoneId}/ALL", ArmTypes.Get(ArmTypes.PrivateZones).ApiVersion, cancellationToken))
            .Select(ToRecord).Where(r => r.Type != "SOA").OrderBy(r => r.Name == "@" ? "" : r.Name, StringComparer.OrdinalIgnoreCase)];

    private static async Task<IReadOnlyList<AzureDnsZoneLink>> ListLinksAsync(ArmApi api, string zoneId, CancellationToken cancellationToken)
    {
        try
        {
            return [.. (await api.ListAsync($"{zoneId}/virtualNetworkLinks", ArmTypes.Get(ArmTypes.PrivateZoneLinks).ApiVersion, cancellationToken))
                .Select(l => With(l, new AzureDnsZoneLink
                {
                    NetworkId = l.Text("properties.virtualNetwork.id"), RegistersMachines = l.Flag("properties.registrationEnabled"),
                }))];
        }
        catch (ArmException)
        {
            return []; // The zone went away in between.
        }
    }

    /// <summary>A provider that was never used in the subscription has nothing to list.</summary>
    private static bool IsUnused(ArmException error) => error.Code is "MissingSubscriptionRegistration" or "SubscriptionNotRegistered" or "InvalidResourceType";

    // ---- From JSON ----

    private static T With<T>(JsonObject json, T resource) where T : AzureResource => resource with
    {
        Id = json.Id(),
        Name = json.Name(),
        Group = ArmId.GroupOf(json.Id()),
        Location = ArmJson.Region(json.Text("location")),
        Tags = json.Tags(),
        State = ArmApi.StateOf(json),
    };

    private static IReadOnlyList<T> Sorted<T>(IEnumerable<T> resources) where T : AzureResource =>
        [.. resources.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Group, StringComparer.OrdinalIgnoreCase)];

    private static string? OrNull(string text) => text.Length > 0 ? text : null;

    /// <summary>Azure keeps a single value and a list in two properties, and fills one of them.</summary>
    private static IReadOnlyList<string> OneOrMany(JsonNode? json, string one, string many) =>
        json.Texts(many) is { Count: > 0 } list ? list : json.Text(one) is { Length: > 0 } single ? [single] : [];

    public static AzureNetwork ToNetwork(JsonObject json) => With(json, new AzureNetwork
    {
        AddressSpace = json.Texts("properties.addressSpace.addressPrefixes"),
        DnsServers = json.Texts("properties.dhcpOptions.dnsServers"),
        Subnets = [.. json.Items("properties.subnets").Select(ToSubnet)],
        Peerings = [.. json.Items("properties.virtualNetworkPeerings").Select(ToPeering)],
    });

    public static AzureSubnet ToSubnet(JsonObject json) => With(json, new AzureSubnet
    {
        Prefixes = OneOrMany(json, "properties.addressPrefix", "properties.addressPrefixes"),
        SecurityGroupId = OrNull(json.Text("properties.networkSecurityGroup.id")),
        RouteTableId = OrNull(json.Text("properties.routeTable.id")),
        NatGatewayId = OrNull(json.Text("properties.natGateway.id")),
        DefaultOutboundAccess = json.At("properties.defaultOutboundAccess") is null ? null : json.Flag("properties.defaultOutboundAccess"),
        UsedBy = [.. new[] { "ipConfigurations", "privateEndpoints", "serviceAssociationLinks", "resourceNavigationLinks" }
            .SelectMany(list => json.Items($"properties.{list}")).Select(i => i.Id()).Where(id => id.Length > 0)],
        Delegations = [.. json.Items("properties.delegations").Select(d => d.Text("properties.serviceName"))],
    });

    private static AzurePeering ToPeering(JsonObject json) => With(json, new AzurePeering
    {
        RemoteNetworkId = json.Text("properties.remoteVirtualNetwork.id"),
        PeeringState = json.Text("properties.peeringState"),
        IsInSync = json.Text("properties.peeringSyncLevel") is "" or "FullyInSync",
        HasOldRanges = ArmPlanExecutor.HasOldRanges(json),
        AllowsForwardedTraffic = json.Flag("properties.allowForwardedTraffic"),
        SharesItsGateway = json.Flag("properties.allowGatewayTransit"),
        UsesRemoteGateway = json.Flag("properties.useRemoteGateways"),
    });

    public static AzureSecurityGroup ToSecurityGroup(JsonObject json) => With(json, new AzureSecurityGroup
    {
        Rules = [.. json.Items("properties.securityRules").Select(ToRule).OrderByDescending(r => r.IsInbound).ThenBy(r => r.Priority)],
    });

    public static AzureSecurityRule ToRule(JsonObject json) => With(json, new AzureSecurityRule
    {
        Priority = json.Number("properties.priority"),
        IsInbound = ArmId.Same(json.Text("properties.direction"), "Inbound"),
        Allows = ArmId.Same(json.Text("properties.access"), "Allow"),
        Protocol = json.Text("properties.protocol"),
        Sources = OneOrMany(json, "properties.sourceAddressPrefix", "properties.sourceAddressPrefixes"),
        Destinations = OneOrMany(json, "properties.destinationAddressPrefix", "properties.destinationAddressPrefixes"),
        Ports = OneOrMany(json, "properties.destinationPortRange", "properties.destinationPortRanges"),
        Description = json.Text("properties.description"),
        UsesApplicationGroups = json.Items("properties.sourceApplicationSecurityGroups").Count + json.Items("properties.destinationApplicationSecurityGroups").Count > 0,
    });

    private static AzureRouteTable ToRouteTable(JsonObject json) => With(json, new AzureRouteTable
    {
        UsesGatewayRoutes = !json.Flag("properties.disableBgpRoutePropagation"),
        Routes = [.. json.Items("properties.routes").Select(r => With(r, new AzureRoute
        {
            Prefix = r.Text("properties.addressPrefix"),
            NextHop = r.Text("properties.nextHopType"),
            NextHopAddress = OrNull(r.Text("properties.nextHopIpAddress")),
        }))],
    });

    private static AzureNatGateway ToNatGateway(JsonObject json) => With(json, new AzureNatGateway
    {
        PublicAddressIds = [.. json.Items("properties.publicIpAddresses").Select(a => a.Id())],
        IdleTimeoutMinutes = json.Number("properties.idleTimeoutInMinutes"),
    });

    private static AzureBastionHost ToBastion(JsonObject json)
    {
        var subnet = json.Items("properties.ipConfigurations").Select(c => c.Text("properties.subnet.id")).FirstOrDefault(s => s.Length > 0);
        return With(json, new AzureBastionHost
        {
            Sku = json.Text("sku.name"),
            NetworkId = subnet is null ? json.Text("properties.virtualNetwork.id") : ArmId.ParentOf(subnet),
            PublicAddressId = json.Items("properties.ipConfigurations").Select(c => OrNull(c.Text("properties.publicIPAddress.id"))).FirstOrDefault(),
            Instances = Math.Max(json.Number("properties.scaleUnits"), 2),
            AllowsNativeClients = json.Flag("properties.enableTunneling"),
        });
    }

    private static AzurePublicAddress ToPublicAddress(JsonObject json) => With(json, new AzurePublicAddress
    {
        Address = OrNull(json.Text("properties.ipAddress")),
        UsedBy = OrNull(json.Text("properties.ipConfiguration.id")) ?? OrNull(json.Text("properties.natGateway.id")),
    });

    private static AzureDnsRecord ToRecord(JsonObject json)
    {
        var type = json.Text("type");
        return With(json, new AzureDnsRecord
        {
            Type = type[(type.LastIndexOf('/') + 1)..].ToUpperInvariant(),
            TimeToLiveSeconds = json.Number("properties.ttl"),
            IsAutomatic = json.Flag("properties.isAutoRegistered"),
            Values =
            [
                .. json.Items("properties.aRecords").Select(r => r.Text("ipv4Address")),
                .. json.Items("properties.aaaaRecords").Select(r => r.Text("ipv6Address")),
                .. OneOrMany(json, "properties.cnameRecord.cname", ""),
                .. json.Items("properties.mxRecords").Select(r => $"{r.Text("preference")} {r.Text("exchange")}"),
                .. json.Items("properties.ptrRecords").Select(r => r.Text("ptrdname")),
                .. json.Items("properties.srvRecords").Select(r => $"{r.Text("priority")} {r.Text("weight")} {r.Text("port")} {r.Text("target")}"),
                .. json.Items("properties.txtRecords").Select(r => string.Concat(r.Texts("value"))),
            ],
        });
    }

    // ---- Machines ----

    private static IEnumerable<AzureMachine> ToMachines(
        IReadOnlyList<JsonObject> machines, IReadOnlyList<JsonObject> states, IReadOnlyList<JsonObject> adapters, IReadOnlyList<JsonObject> addresses,
        IReadOnlyList<JsonObject> balancers, IReadOnlyList<JsonObject> disks, IReadOnlyList<JsonObject> schedules)
    {
        static Dictionary<string, JsonObject> ById(IEnumerable<JsonObject> items, Func<JsonObject, string>? key = null) =>
            items.GroupBy(key ?? (i => i.Id()), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var stateOf = ById(states);
        var adapterOf = ById(adapters);
        var addressOf = ById(addresses);
        var diskOf = ById(disks);
        var scheduleOf = ById(schedules.Where(s => s.Text("properties.taskType").Contains("Shutdown", StringComparison.OrdinalIgnoreCase)),
            s => s.Text("properties.targetResourceId"));
        var forwards = Forwards(balancers, addressOf);

        foreach (var json in machines)
        {
            var id = json.Id();
            var power = ArmPlanExecutor.PowerState(stateOf.GetValueOrDefault(id).At("properties.instanceView"));
            var own = json.Items("properties.networkProfile.networkInterfaces")
                .OrderByDescending(n => n.Flag("properties.primary")).Select(n => n.Id()).ToList();
            var configurations = own.SelectMany(n => adapterOf.GetValueOrDefault(n).Items("properties.ipConfigurations")).ToList();
            var publicAddress = configurations.Select(c => addressOf.GetValueOrDefault(c.Text("properties.publicIPAddress.id")).Text("properties.ipAddress"))
                .FirstOrDefault(a => a.Length > 0);
            var windows = ArmId.Same(json.Text("properties.storageProfile.osDisk.osType"), "Windows");

            yield return new AzureMachine
            {
                Id = id,
                Name = json.Name(),
                ResourceGroup = ArmId.GroupOf(id),
                SubscriptionId = ArmId.SubscriptionOf(id),
                Location = ArmJson.Region(json.Text("location")),
                Size = json.Text("properties.hardwareProfile.vmSize"),
                State = ToState(power),
                IsBilledWhileOff = power == "stopped",
                IsWindows = windows,
                Generation = stateOf.GetValueOrDefault(id).Text("properties.instanceView.hyperVGeneration") switch { "V1" => 1, "V2" => 2, _ => null },
                AdminUser = json.Text("properties.osProfile.adminUsername"),
                Image = ImageOf(json),
                VmId = json.Text("properties.vmId"),
                CreatedAt = DateTimeOffset.TryParse(json.Text("properties.timeCreated"), CultureInfo.InvariantCulture, out var created) ? created : null,
                Tags = json.Tags(),
                PrivateAddress = configurations.Select(c => OrNull(c.Text("properties.privateIPAddress"))).FirstOrDefault(),
                PublicAddress = publicAddress,
                SubnetId = configurations.Select(c => OrNull(c.Text("properties.subnet.id"))).FirstOrDefault(),
                AdapterIds = own,
                SecurityGroupIds = [.. own.Select(n => adapterOf.GetValueOrDefault(n).Text("properties.networkSecurityGroup.id")).Where(g => g.Length > 0)],
                Disks = [.. DisksOf(json, diskOf)],
                Endpoints =
                [
                    .. publicAddress is null ? [] : new[] { new AzureEndpoint(publicAddress, windows ? 3389 : 22, windows ? 3389 : 22) },
                    .. configurations.SelectMany(c => forwards.GetValueOrDefault(c.Id().ToLowerInvariant(), [])),
                ],
                Shutdown = ToShutdown(scheduleOf.GetValueOrDefault(id)),
            };
        }
    }

    private static VmState ToState(string power) => power switch
    {
        "running" => VmState.Running,
        "deallocated" or "stopped" => VmState.Off,
        "starting" => VmState.Starting,
        "stopping" or "deallocating" => VmState.Stopping,
        _ => VmState.Unknown,
    };

    private static string ImageOf(JsonObject machine)
    {
        const string image = "properties.storageProfile.imageReference";
        return machine.Text($"{image}.offer") is { Length: > 0 } offer
            ? $"{offer} {machine.Text($"{image}.sku")}"
            : machine.Text($"{image}.id") is { Length: > 0 } id ? ArmId.NameOf(id) : "";
    }

    private static IEnumerable<AzureMachineDisk> DisksOf(JsonObject machine, Dictionary<string, JsonObject> disks)
    {
        var system = machine.At("properties.storageProfile.osDisk") as JsonObject;
        foreach (var disk in new[] { system }.OfType<JsonObject>().Concat(machine.Items("properties.storageProfile.dataDisks")))
        {
            var id = disk.Text("managedDisk.id");
            if (id.Length == 0) continue;

            var details = disks.GetValueOrDefault(id);
            yield return new AzureMachineDisk(
                id, ArmId.NameOf(id), ReferenceEquals(disk, system),
                details.Number("properties.diskSizeGB") is > 0 and var size ? size : disk.Number("diskSizeGB"),
                details.Text("sku.name") is { Length: > 0 } sku ? sku : disk.Text("managedDisk.storageAccountType"),
                disk.Text("deleteOption") == "Delete");
        }
    }

    /// <summary>
    /// The inbound rules of load balancers, by the address configuration they lead to. AutomatedLab makes its
    /// machines reachable this way: each gets ports of its own on the shared public address.
    /// </summary>
    private static Dictionary<string, List<AzureEndpoint>> Forwards(IReadOnlyList<JsonObject> balancers, Dictionary<string, JsonObject> addresses)
    {
        var forwards = new Dictionary<string, List<AzureEndpoint>>();
        foreach (var balancer in balancers)
        {
            var fronts = balancer.Items("properties.frontendIPConfigurations")
                .ToDictionary(f => f.Id(), f => addresses.GetValueOrDefault(f.Text("properties.publicIPAddress.id")), StringComparer.OrdinalIgnoreCase);

            foreach (var rule in balancer.Items("properties.inboundNatRules"))
            {
                var target = rule.Text("properties.backendIPConfiguration.id").ToLowerInvariant();
                var address = fronts.GetValueOrDefault(rule.Text("properties.frontendIPConfiguration.id")).Text("properties.ipAddress");
                if (target.Length == 0 || address.Length == 0) continue;

                if (!forwards.TryGetValue(target, out var list)) forwards[target] = list = [];
                list.Add(new AzureEndpoint(address, rule.Number("properties.frontendPort"), rule.Number("properties.backendPort")));
            }
        }

        return forwards;
    }

    private static AzureShutdown? ToShutdown(JsonObject? schedule) =>
        schedule is not null && TimeOnly.TryParseExact(schedule.Text("properties.dailyRecurrence.time"), "HHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? new AzureShutdown(schedule.Id(), schedule.Text("properties.status") == "Enabled", time, schedule.Text("properties.timeZoneId"))
            : null;
}
