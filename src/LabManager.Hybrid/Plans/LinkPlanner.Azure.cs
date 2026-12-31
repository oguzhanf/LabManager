using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;
using LabManager.Hybrid.Storage;

namespace LabManager.Hybrid.Plans;

/// <summary>The steps in Azure.</summary>
public sealed partial class LinkPlanner
{
    // --- The gateway in Azure ----------------------------------------------------------------------

    private GatewayFacts? Gateway => _facts.Gateway.Value;

    private void PlanGateway(NetworkFacts network)
    {
        if (!_facts.Gateway.IsKnown)
        {
            _draft.Block($"The gateway of '{network.Name}' could not be read. {_facts.Gateway.Problem}");
            return;
        }

        if (_facts.Permissions.Value is { Missing.Count: > 0 } rights && Allows(LinkAspects.Gateway | LinkAspects.LocalGateway | LinkAspects.Connection | LinkAspects.Key))
            _draft.Block($"The signed-in account may not do this in the resource group '{ResourceIds.GroupOf(_link.Azure.GatewayId)}': " +
                         $"{string.Join(", ", PermissionFacts.Needed.Where(n => rights.Missing.Contains(n.Operation)).Select(n => $"{n.Purpose} ({n.Operation})"))}.");

        if (Gateway is not { } gateway)
        {
            if (Allows(LinkAspects.Gateway)) PlanNewGateway(network);
            return;
        }

        if (!gateway.IsVpn)
        {
            _draft.Block($"'{network.Name}' has an ExpressRoute gateway. Lab Manager does not set up a VPN gateway next to it.");
            return;
        }

        if (!gateway.IsRouteBased)
        {
            _draft.Block($"The gateway '{gateway.Name}' is policy-based. Windows can only connect to a route-based gateway.");
            return;
        }

        if (IsNew && _facts.OtherLinks.Count >= (GatewaySizes.Find(gateway.Size)?.MaxLinks ?? int.MaxValue))
            _draft.Block($"The gateway '{gateway.Name}' ({gateway.Size}) already has {_facts.OtherLinks.Count} links, and that is all it can have.");

        // Moving a retired gateway gives it another public IP resource. It costs money like the first, so it is written down too.
        if (OwnsGateway && gateway.PublicIpId is { } publicIp && !_owned.Any(o => o.Kind == OwnedKind.AzureResource && ResourceIds.Same(o.Id, publicIp)))
            Own(new OwnedItem(OwnedKind.AzureResource, publicIp, Value: Ownership.TakenOver));

        if (IsNew && _facts.OtherLinks.Count >= LinkPrices.LinksIncluded)
            _draft.AddCost(new CostLine("One more link on the VPN gateway", _request.Prices.MoreLinkPerMonth, $"The price of a gateway covers {LinkPrices.LinksIncluded}"));

        if (IsNew) _draft.Keep("azure:gateway", InAzure("VPN gateway", gateway.Id), $"Use the VPN gateway '{gateway.Name}' that is there ({gateway.Size})");
        if (Allows(LinkAspects.Gateway)) PlanExistingGateway(network, gateway);
    }

    private void PlanExistingGateway(NetworkFacts network, GatewayFacts gateway)
    {
        // For example after a plan was cancelled while Azure created it. Nothing else about it can change until then.
        if (gateway.State.Equals("Updating", StringComparison.OrdinalIgnoreCase))
        {
            _draft.Add("azure:gateway", ChangeAction.Update, InAzure("VPN gateway", gateway.Id), $"Wait until Azure has finished with the VPN gateway '{gateway.Name}'",
                new ResizeGateway(gateway.Id, gateway.Size), [new("State", gateway.State, "Succeeded")], TimeSpan.FromMinutes(45));
            return;
        }

        CleanGatewaySubnet(network);

        var wanted = GatewaySizes.Find(_link.Azure.GatewaySize);
        var current = GatewaySizes.Find(gateway.Size);

        if (gateway.IsRetired)
        {
            MoveRetiredGateway(network, gateway);
        }
        else if (wanted is not null && current is not null && wanted != current && OwnsGateway)
        {
            if (wanted.IsRetired || wanted.Name == GatewaySizes.Basic || current.Name == GatewaySizes.Basic)
            {
                _draft.Block($"Azure cannot change the size of a gateway from {current.Name} to {wanted.Name}. Remove the link with its gateway and create it again.");
                return;
            }

            Resize(gateway, wanted.Name);
        }
        else if (gateway.State.Equals("Failed", StringComparison.OrdinalIgnoreCase))
        {
            // Sending the gateway its own settings again makes Azure finish or repeat what failed.
            _draft.Add("azure:gateway", ChangeAction.Update, InAzure("VPN gateway", gateway.Id), $"Let Azure repair the VPN gateway '{gateway.Name}'",
                new ResizeGateway(gateway.Id, gateway.Size), [new("State", gateway.State, "Succeeded")], TimeSpan.FromMinutes(20));
            _tunnelChanges = true;
        }
    }

    private void Resize(GatewayFacts gateway, string size)
    {
        _draft.Add("azure:gateway", ChangeAction.Update, InAzure("VPN gateway", gateway.Id), $"Change the size of the VPN gateway '{gateway.Name}' to {size}",
            new ResizeGateway(gateway.Id, size), [new("Size", gateway.Size, size)], TimeSpan.FromMinutes(30),
            GatewaySizes.Find(gateway.Size)?.IsRetired == true ? "Azure does not go back to a retired size." : "Change the size back.",
            isReversible: GatewaySizes.Find(gateway.Size)?.IsRetired != true);
        AddGatewayCost(size, $"instead of {gateway.Size}");
    }

    /// <summary>
    /// A retired gateway keeps working, but Azure refuses every change to it and its connections. So it has to move
    /// before anything else about the link can change.
    /// </summary>
    private void MoveRetiredGateway(NetworkFacts network, GatewayFacts gateway)
    {
        var size = GatewaySizes.Find(gateway.Size)!.ReplacedBy!;

        if (gateway.HasBasicPublicIp is not { } isBasic)
        {
            _draft.Block($"The public IP of '{gateway.Name}' could not be read, and it decides how the gateway moves to {size}.");
            return;
        }

        if (!isBasic)
        {
            Resize(gateway, size);
            return;
        }

        if (network.GatewaySubnet?.Prefixes.Min(p => (int?)p.Length) is not { } length || length > 27)
        {
            _draft.Block($"Azure moves '{gateway.Name}' to a new public IP only when the GatewaySubnet is /27 or larger. Add a larger range to it in Azure first.");
            return;
        }

        var resource = InAzure("VPN gateway", gateway.Id);
        var phase = gateway.MigrationPhase ?? "";

        if (!phase.StartsWith("Execute", StringComparison.OrdinalIgnoreCase) && !phase.StartsWith("Commit", StringComparison.OrdinalIgnoreCase))
        {
            if (!phase.Equals("PrepareSucceeded", StringComparison.OrdinalIgnoreCase))
                _draft.Add("azure:migrate-prepare", ChangeAction.Update, resource, $"Prepare moving '{gateway.Name}' to {size} and a Standard public IP",
                    new MigrateGateway(gateway.Id, MigrationPhase.Prepare, gateway.PublicAddress), takes: TimeSpan.FromMinutes(40),
                    undo: "Cancel the migration in the Azure portal.");

            _draft.Add("azure:migrate-execute", ChangeAction.Update, resource, $"Move '{gateway.Name}' to {size} and a Standard public IP",
                new MigrateGateway(gateway.Id, MigrationPhase.Execute, gateway.PublicAddress),
                [new("Size", gateway.Size, size), new("Public IP", "Basic", "Standard"), new("Address", gateway.PublicAddress, gateway.PublicAddress)],
                TimeSpan.FromMinutes(10), "Until the next step has run, the Azure portal can take it back.");
        }

        _draft.Add("azure:migrate-commit", ChangeAction.Update, resource, $"Make the move of '{gateway.Name}' final",
            new MigrateGateway(gateway.Id, MigrationPhase.Commit, gateway.PublicAddress), takes: TimeSpan.FromMinutes(30),
            undo: "Azure deletes the old public IP resource. The address stays the same.", isReversible: false);

        _draft.Warn($"All links of '{gateway.Name}' are down for up to 10 minutes while it moves. Do not change the gateway, its public IP or its connections in Azure until the plan has finished.");
        AddGatewayCost(size, $"instead of {gateway.Size}");
        _tunnelChanges = true;
    }

    private void PlanNewGateway(NetworkFacts network)
    {
        var size = GatewaySizes.Find(_link.Azure.GatewaySize);
        if (size is null || size.IsRetired)
        {
            _draft.Block($"Azure does not create gateways of the size '{_link.Azure.GatewaySize}'.");
            return;
        }

        if (_facts.PublicIp.Value is { } taken && taken.Tags.GetValueOrDefault(LinkTags.Name) != _link.Name)
        {
            _draft.Block($"There is a public IP address '{taken.Name}' in '{ResourceIds.GroupOf(taken.Id)}' that something else made. Rename or delete it in Azure, or remove the link and create it again.");
            return;
        }

        var subnetId = $"{network.Id}/subnets/{NetworkFacts.GatewaySubnetName}";

        if (network.GatewaySubnet is { } subnet)
        {
            CleanGatewaySubnet(network);
            if (subnet.Prefixes.Min(p => (int?)p.Length) is not { } length || length > size.LongestSubnetPrefix)
            {
                _draft.Block($"The GatewaySubnet of '{network.Name}' is too small. A {size.Name} gateway needs /{size.LongestSubnetPrefix} or larger.");
                return;
            }
        }
        else if (!PlanGatewaySubnet(network, size, subnetId))
        {
            return;
        }

        _draft.Add("azure:public-ip", ChangeAction.Create, InAzure("Public IP address", _link.Azure.PublicIpId),
            $"Create the public IP address '{ResourceIds.NameOf(_link.Azure.PublicIpId)}'",
            new CreatePublicIp(_link.Azure.PublicIpId, _link.Azure.Location, _link.Name),
            [new("SKU", null, "Standard"), new("Assignment", null, "Static")], TimeSpan.FromMinutes(1), "Remove the link.");
        Own(new OwnedItem(OwnedKind.AzureResource, _link.Azure.PublicIpId));

        _draft.Add("azure:gateway", ChangeAction.Create, InAzure("VPN gateway", _link.Azure.GatewayId),
            $"Create the VPN gateway '{ResourceIds.NameOf(_link.Azure.GatewayId)}'",
            new CreateGateway(_link.Azure.GatewayId, _link.Azure.Location, size.Name, subnetId, _link.Azure.PublicIpId, _link.Name),
            [new("Size", null, size.Name), new("Type", null, "Route-based"), new("Throughput", null, size.Throughput)],
            TimeSpan.FromMinutes(45), "Remove the link.");
        Own(new OwnedItem(OwnedKind.AzureResource, _link.Azure.GatewayId));

        AddGatewayCost(size.Name, "from its creation until it is removed");
        _draft.AddCost(new CostLine("Public IP address", _request.Prices.PublicIpPerMonth, "Standard"));

        _draft.Warn("Azure often needs 45 minutes or more to create a gateway, and it costs money from then on, used or not. Cancelling the plan does not stop Azure from creating it.");
        if (!size.HasCustomEncryption)
            _draft.Warn("A Basic gateway is meant for development and tests. Its key exchange uses Diffie-Hellman group 2 (1024 bit), which is weak today. The larger sizes use group 14.");
        if (_link.HyperV.Gateway is not null)
            _draft.Warn("Whether UDP 500 and 4500 get from this host to Azure can only be tested when the gateway exists.");
        _tunnelChanges = true;
    }

    /// <summary>Returns false when there is no room.</summary>
    private bool PlanGatewaySubnet(NetworkFacts network, GatewaySize size, string subnetId)
    {
        var used = network.Subnets.SelectMany(s => s.Prefixes).ToList();
        var range = Enumerable.Range(27, size.LongestSubnetPrefix - 27 + 1)
            .Select(length => Ipv4Space.FindFree(length, network.AddressSpace, used)).FirstOrDefault(r => r is not null);

        if (range is null)
        {
            if (network.Peerings.Count > 0)
            {
                _draft.Block($"'{network.Name}' has no room for a GatewaySubnet, and it is peered with {string.Join(", ", network.Peerings.Select(p => $"'{ResourceIds.NameOf(p.RemoteNetworkId)}'"))}. " +
                             "A new range has to be passed on to peered networks, so add one in Azure yourself.");
                return false;
            }

            range = Ipv4Space.FindFree(27, Ipv4Space.Private, RangeCheck.FindUsedRanges(_link, _facts, network));
            if (range is not { } added)
            {
                _draft.Block($"'{network.Name}' has no room for a GatewaySubnet, and no private range is free.");
                return false;
            }

            _networkRanges.Add(added);
            _azureRanges.Add(added);
            _draft.Add("azure:range", ChangeAction.Update, InAzure("Virtual network", network.Id), $"Add the range {added} to the virtual network '{network.Name}'",
                new AddAddressRange(network.Id, added),
                [new("Address ranges", string.Join(", ", network.AddressSpace), string.Join(", ", network.AddressSpace.Append(added)))],
                TimeSpan.FromMinutes(1), "Remove the link.");
            _draft.Warn($"The subnets of '{network.Name}' fill all of it, so it gets one more range for the gateway. Its subnets and machines stay as they are.");
            Own(new OwnedItem(OwnedKind.AzureAddressRange, network.Id, Value: added.ToString()));
        }

        _draft.Add("azure:gateway-subnet", ChangeAction.Create, InAzure("Subnet", subnetId), $"Create the subnet '{NetworkFacts.GatewaySubnetName}'",
            new CreateGatewaySubnet(network.Id, range.Value), [new("Address range", null, range.Value.ToString())], TimeSpan.FromMinutes(1), "Remove the link.");
        Own(new OwnedItem(OwnedKind.AzureSubnet, subnetId, Value: range.Value.ToString()));
        _gatewayRange = range;
        return true;
    }

    private void CleanGatewaySubnet(NetworkFacts network)
    {
        if (AccessCheck.FindGatewaySubnetProblems(network, _facts.Access.Value) is not { } problems) return;
        var subnet = network.GatewaySubnet!;
        var (hasGroup, hasTable) = (problems.HasSecurityGroup, problems.HasBadRouteTable);

        _draft.Add("azure:gateway-subnet-clean", ChangeAction.Update, InAzure("Subnet", subnet.Id),
            $"Take the {(hasGroup && hasTable ? "route table and the security group" : hasGroup ? "security group" : "route table")} off the GatewaySubnet",
            new CleanGatewaySubnet(subnet.Id, hasGroup, hasTable),
            new PropertyChange?[]
            {
                hasGroup ? new("Security group", ResourceIds.NameOf(subnet.SecurityGroupId!), null) : null,
                hasTable ? new("Route table", ResourceIds.NameOf(subnet.RouteTableId!), null) : null,
            }.OfType<PropertyChange>(),
            TimeSpan.FromMinutes(1), "Assign it again. Nothing is deleted.");
        foreach (var problem in problems.Texts) _draft.Warn(problem);

        // Such a route can be there on purpose, for example to send the traffic of the VPN through a firewall.
        if (hasTable && _facts.Access.Value?.FindRouteTable(subnet.RouteTableId) is { } table
            && table.Routes.Where(r => r.Destination?.Length > 0).Select(r => $"'{r.Name}' ({r.Destination})").ToList() is { Count: > 0 } others)
            _draft.Warn($"These routes of '{table.Name}' then no longer apply to the traffic of the gateway: {string.Join(", ", others)}.");
        _tunnelChanges = true;
    }

    private void AddGatewayCost(string size, string detail) =>
        _draft.AddCost(new CostLine($"VPN gateway, {size}", _request.Prices.GatewayPerMonth(size), detail));

    // --- The connection in Azure -----------------------------------------------------------------------

    private void PlanConnection(NetworkFacts network)
    {
        if (!_facts.Connection.IsKnown || !_facts.LocalGateway.IsKnown)
        {
            if (Allows(LinkAspects.LocalGateway | LinkAspects.Connection | LinkAspects.Key))
                _draft.Block($"The connection could not be read. {_facts.Connection.Problem ?? _facts.LocalGateway.Problem}");
            return;
        }

        // The name alone does not tell whose it is: someone else can have made one since the list was saved.
        if (_facts.Connection.Value is { } existing && !IsOurs(existing.Id, existing.Tags))
        {
            if (Allows(LinkAspects.LocalGateway | LinkAspects.Connection | LinkAspects.Key)) BlockForeign("connection", existing.Id, existing.Tags);
            return;
        }

        if (Allows(LinkAspects.LocalGateway)) PlanLocalGateway();
        if (Allows(LinkAspects.Connection)) PlanConnectionSettings();

        if (Allows(LinkAspects.Key) && _facts.Connection.Value is { } connection)
        {
            _draft.Add("azure:key", ChangeAction.Update, InAzure("Connection", connection.Id), $"Replace the shared key of '{connection.Name}'",
                new ReplaceKey(connection.Id, _request.Key), [PropertyChange.Secret("Shared key", existsNow: true)],
                TimeSpan.FromMinutes(1), "The old key is not kept.", isReversible: false);
            _tunnelChanges = true;
        }

        // Azure refuses each of these changes while the gateway has a retired size.
        var changesAzure = _draft.Has<SetLocalGateway>() || _draft.Has<SetConnection>() || _draft.Has<ReplaceKey>();
        if (changesAzure && Gateway is { IsRetired: true } gateway && !Allows(LinkAspects.Gateway))
            _draft.Block($"The gateway '{gateway.Name}' has the retired size {gateway.Size}, and Azure refuses changes to it. Repair that too, in the same plan.");

        MarkResources();
    }

    private void BlockForeign(string kind, string id, IReadOnlyDictionary<string, string> tags) =>
        _draft.Block($"There is a {kind} '{ResourceIds.NameOf(id)}' in '{ResourceIds.GroupOf(id)}' that " +
                     (tags.GetValueOrDefault(LinkTags.Name) is { } other ? $"belongs to the link '{other}'. " : $"does not carry the tag {LinkTags.Name}, so something else made it. ") +
                     $"If it does belong to this link, set that tag to '{_link.Name}' in Azure. Otherwise rename or delete it there, or remove this link and create it again.");

    private void PlanLocalGateway()
    {
        var id = _link.Azure.LocalGatewayId;
        var name = ResourceIds.NameOf(id);
        var endpoint = _link.HyperV.PublicEndpoint;
        var networks = _link.HyperV.Networks;
        var current = _facts.LocalGateway.Value;

        // The one that the link's own connection leads to is the right one, whatever its tag says.
        if (current is not null && !IsOurs(current.Id, current.Tags) && !ResourceIds.Same(_facts.Connection.Value?.LocalGatewayId, current.Id))
        {
            BlockForeign("local network gateway", current.Id, current.Tags);
            return;
        }

        // The plan is blocked already when neither is known.
        if (endpoint is { Address: null, DnsName: null }) return;

        var operation = new SetLocalGateway
        {
            Id = id, Location = _link.Azure.Location, Mark = _link.Name, Networks = networks, Create = current is null,
            Address = endpoint.DnsName is null ? endpoint.Address : null, DnsName = endpoint.DnsName,
        };

        if (current is null)
        {
            _draft.Add("azure:local-gateway", ChangeAction.Create, InAzure("Local network gateway", id), $"Create the local network gateway '{name}'",
                operation, [new("Address of the Hyper-V end", null, endpoint.ToString()), new("Lab networks", null, string.Join(", ", networks))],
                TimeSpan.FromMinutes(1), "Remove the link.");
            Own(new OwnedItem(OwnedKind.AzureResource, id));
            _tunnelChanges = true;
            return;
        }

        var changes = new List<PropertyChange>();
        if ((current.DnsName ?? current.Address) != endpoint.ToString())
            changes.Add(new("Address of the Hyper-V end", current.DnsName ?? current.Address, endpoint.ToString()));
        if (!current.Networks.ToHashSet().SetEquals(networks))
            changes.Add(new("Lab networks", string.Join(", ", current.Networks), string.Join(", ", networks)));
        if (changes.Count == 0) return;

        _draft.Add("azure:local-gateway", ChangeAction.Update, InAzure("Local network gateway", id), $"Change the local network gateway '{name}'",
            operation, changes, TimeSpan.FromMinutes(2), "Set the values as they were.");
        _tunnelChanges = true;

        if (_facts.OtherLinks.Where(o => ResourceIds.Same(o.LocalGatewayId, id)).Select(o => $"'{o.Name}'").ToList() is { Count: > 0 } shared)
            _draft.Warn($"The local network gateway '{name}' also belongs to {string.Join(", ", shared)}, which change with it.");
    }

    private void PlanConnectionSettings()
    {
        var id = _link.Azure.ConnectionId;
        var name = ResourceIds.NameOf(id);
        var current = _facts.Connection.Value;
        var encryption = _link.Encryption;

        if (encryption is not null)
        {
            if (_link.HyperV.Gateway is not null && Encryption.NotInWindows(encryption) is { Count: > 0 } unknown)
            {
                _draft.Block($"Windows cannot use these encryption settings: {string.Join(", ", unknown)}.");
                return;
            }

            if (GatewaySizes.Find(Gateway?.Size ?? _link.Azure.GatewaySize)?.HasCustomEncryption == false)
            {
                _draft.Block("A Basic gateway cannot have encryption settings of its own.");
                return;
            }
        }

        var operation = new SetConnection
        {
            Id = id, Location = _link.Azure.Location, GatewayId = Gateway?.Id ?? _link.Azure.GatewayId, LocalGatewayId = _link.Azure.LocalGatewayId,
            Encryption = encryption, Key = _request.Key, Mark = _link.Name, Create = true,
        };

        if (current is not null)
        {
            // Windows only has IKEv2, so a tunnel of such a connection to a gateway machine never worked.
            if (_link.HyperV.Gateway is not null && !current.Protocol.Equals("IKEv2", StringComparison.OrdinalIgnoreCase))
            {
                _draft.Add("azure:connection", ChangeAction.Update, InAzure("Connection", id), $"Replace the connection '{name}' by one that uses IKEv2",
                    operation with { ReplaceOldVersion = true },
                    [new("Key exchange", current.Protocol, "IKEv2"), PropertyChange.Secret("Shared key", existsNow: true)],
                    TimeSpan.FromMinutes(4), "The old connection and its key are not kept.", isReversible: false);
                _createsConnection = true;
                _tunnelChanges = true;
                return;
            }

            var changes = new List<PropertyChange>();
            if (!SameEncryption(current.Encryption, encryption))
                changes.Add(new("Encryption", current.Encryption?.ToString() ?? "Azure's default", encryption?.ToString() ?? "Azure's default"));
            if (!current.Mode.Equals("Default", StringComparison.OrdinalIgnoreCase) && !current.Mode.Equals("ResponderOnly", StringComparison.OrdinalIgnoreCase))
                changes.Add(new("Who may start the connection", current.Mode == "InitiatorOnly" ? "only Azure" : current.Mode, "both ends"));
            if (current.UsesPolicySelectors) changes.Add(new("Policy-based traffic selectors", "on", "off"));
            if (changes.Count == 0) return;

            _draft.Add("azure:connection", ChangeAction.Update, InAzure("Connection", id), $"Change the connection '{name}'",
                operation with { Create = false }, changes, TimeSpan.FromMinutes(2), "Set the values as they were.");
            _tunnelChanges = true;
            return;
        }

        _draft.Add("azure:connection", ChangeAction.Create, InAzure("Connection", id), $"Create the connection '{name}'", operation,
        [
            new("Encryption", null, encryption?.ToString() ?? "Azure's default"),
            PropertyChange.Secret("Shared key", existsNow: false),
        ], TimeSpan.FromMinutes(2), "Remove the link.");
        Own(new OwnedItem(OwnedKind.AzureResource, id));
        _createsConnection = true;
        _tunnelChanges = true;
    }

    private static bool SameEncryption(EncryptionSettings? one, EncryptionSettings? other) =>
        one is null || other is null ? one == other
        : Encryption.Compare(one, other, out _) == EncryptionFit.Fits
            && (one.LifetimeSeconds, one.LifetimeKilobytes) == (other.LifetimeSeconds, other.LifetimeKilobytes);

    /// <summary>
    /// Every Azure resource of a link carries its name, so cleaning up a lab in Azure can tell that a link still
    /// needs it. A link that something else made gets the tag when Lab Manager takes it over.
    /// </summary>
    private void MarkResources()
    {
        var existing = new (string? Id, IReadOnlyDictionary<string, string>? Tags)[]
        {
            // One that this plan makes again gets the tag with that.
            (_createsConnection ? null : _facts.Connection.Value?.Id, _facts.Connection.Value?.Tags),
            (_facts.LocalGateway.Value?.Id, _facts.LocalGateway.Value?.Tags),
            (Gateway?.Id, Gateway?.Tags),
            (_facts.PublicIp.Value?.Id, _facts.PublicIp.Value?.Tags),
        };

        var unmarked = existing
            .Where(r => IsOurs(r.Id, r.Tags) && r.Tags?.GetValueOrDefault(LinkTags.Name) != _link.Name)
            .Select(r => r.Id!).ToList();
        if (unmarked.Count == 0) return;

        _draft.Add("azure:mark", ChangeAction.Update, new PlanResource("Azure resources", string.Join(", ", unmarked.Select(ResourceIds.NameOf)), Location: ResourceIds.LocationText(unmarked[0], _link.Azure.Location)),
            $"Mark the Azure resources of '{_link.Name}' as part of this link",
            new MarkResources(unmarked, _link.Name), [new($"Tag {LinkTags.Name}", null, _link.Name)], TimeSpan.FromSeconds(20), "Delete the tag.");
    }

    // --- Routes and rules that keep machines apart ---

    private void PlanAzureAccess(NetworkFacts network)
    {
        if (_facts.Access.Value is not { } access) return;

        var problems = AccessCheck.Find(network, access, _link.HyperV.Networks);
        if (!Allows(LinkAspects.AzureAccess))
        {
            if (IsNew) foreach (var problem in problems.Where(p => p.IsTotal))
                _draft.Warn($"{problem} The link works, but these machines and the lab do not reach each other. You can repair this afterwards.");
            if (Allows(LinkAspects.LocalGateway)) UpdateRules(network, access);
            return;
        }

        foreach (var problem in problems.Where(p => p.Table is not null).DistinctBy(p => (p.Table!.Id, p.Detour?.Name, p.Lab)))
        {
            var table = problem.Table!;
            var name = problem.Detour?.Name ?? $"to-lab-{problem.Lab.Network}-{problem.Lab.Length}";
            var range = problem.Detour?.Destination ?? problem.Lab;
            var id = $"{table.Id}/routes/{name}";

            _draft.Add($"azure:route:{table.Name}:{name}".ToLowerInvariant(), problem.Detour is null ? ChangeAction.Create : ChangeAction.Update, InAzure("Route", id),
                problem.Detour is null ? $"Add a route to {range} to the route table '{table.Name}'" : $"Send {range} to the gateway in the route table '{table.Name}'",
                new SetAzureRoute(table.Id, name, range),
                [new("Next hop", problem.Detour is { } detour ? detour.NextHopAddress is { } to ? $"{detour.NextHop} {to}" : detour.NextHop : null, "VirtualNetworkGateway")],
                TimeSpan.FromSeconds(30), problem.Detour is null ? "Delete the route." : "Set the next hop as it was.");
            if (problem.Detour is null) Own(new OwnedItem(OwnedKind.AzureRoute, id, Value: range.ToString()));
        }

        foreach (var blocks in problems.Where(p => p is { Rule: not null, IsTotal: true }).GroupBy(p => (p.Group!.Id, p.IsInbound)))
        {
            var group = blocks.First().Group!;
            var first = blocks.MinBy(b => b.Rule!.Priority)!.Rule!;
            var own = OwnRules(group).FirstOrDefault(r => r.IsInbound == blocks.Key.IsInbound);
            var free = own?.Priority < first.Priority ? own.Priority : NetworkRules.PriorityBefore(group, first);

            if (free is { } priority) AllowTraffic(network, group, blocks.Key.IsInbound, own, priority, $"{priority}, before '{first.Name}' ({first.Priority})");
            else _draft.Block($"The security group '{group.Name}' has no free number before its rule '{first.Name}'. Change that rule in Azure.");
        }
    }

    /// <summary>The rules that earlier plans of this link added to a security group.</summary>
    private IEnumerable<SecurityRuleFacts> OwnRules(SecurityGroupFacts group) =>
        group.Rules.Where(r => _owned.Any(o => o.Kind == OwnedKind.AzureSecurityRule && ResourceIds.Same(o.Id, $"{group.Id}/securityRules/{r.Name}")));

    /// <summary>Rules of this link follow its networks: a lab that joins is let in, and one that left no longer is.</summary>
    private void UpdateRules(NetworkFacts network, AccessFacts access)
    {
        static bool Same(IReadOnlyList<string> texts, IReadOnlyList<Ipv4Prefix> ranges) => texts.ToHashSet().SetEquals(ranges.Select(r => r.ToString()));

        foreach (var group in access.SecurityGroups)
            foreach (var rule in OwnRules(group).ToList())
            {
                var (labs, azure) = rule.IsInbound ? (rule.Sources, rule.Destinations) : (rule.Destinations, rule.Sources);
                if (!Same(labs, _link.HyperV.Networks) || !Same(azure, network.AddressSpace)) AllowTraffic(network, group, rule.IsInbound, rule, rule.Priority, $"{rule.Priority}");
            }
    }

    /// <summary>
    /// One rule for all networks of the link. With only those that are blocked right now, the next repair would lock the
    /// others out again.
    /// </summary>
    private void AllowTraffic(NetworkFacts network, SecurityGroupFacts group, bool isInbound, SecurityRuleFacts? now, int priority, string order)
    {
        // Links can share a security group, so the name has a part of the link's id.
        var name = now?.Name ?? $"LabManager-{(isInbound ? "from" : "to")}-lab-{_link.Id.ToString("N")[..8]}";
        var id = $"{group.Id}/securityRules/{name}";
        var (sources, destinations) = isInbound ? (_link.HyperV.Networks, network.AddressSpace) : (network.AddressSpace, _link.HyperV.Networks);

        _draft.Add($"azure:rule:{group.Name}:{(isInbound ? "in" : "out")}".ToLowerInvariant(), now is null ? ChangeAction.Create : ChangeAction.Update, InAzure("Security rule", id),
            $"Allow traffic {(isInbound ? "from" : "to")} the lab in the security group '{group.Name}'",
            new AllowLabTraffic { GroupId = group.Id, Name = name, Priority = priority, IsInbound = isInbound, Sources = sources, Destinations = destinations },
            now is null
                ? [new("Priority", null, order), new("From", null, string.Join(", ", sources)), new("To", null, string.Join(", ", destinations)), new("Ports", null, "all")]
                : new PropertyChange[]
                {
                    new("Priority", $"{now.Priority}", order), new("From", string.Join(", ", now.Sources), string.Join(", ", sources)), new("To", string.Join(", ", now.Destinations), string.Join(", ", destinations)),
                }.Where(c => c.Before != c.After),
            TimeSpan.FromSeconds(30), "Delete the rule.");
        Own(new OwnedItem(OwnedKind.AzureSecurityRule, id));
    }
}
