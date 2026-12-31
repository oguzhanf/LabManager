using System.Text.Json.Nodes;
using LabManager.Core.Networking;
using LabManager.Core.Plans;
using LabManager.Hybrid.Cloud;
using LabManager.Hybrid.Diagnosis;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Plans;

/// <summary>The steps in Azure.</summary>
public sealed partial class LinkPlanExecutor
{
    /// <summary>A gateway often needs 45 minutes, and sometimes much longer.</summary>
    private static readonly TimeSpan GatewayLimit = TimeSpan.FromMinutes(120);

    /// <summary>The migration of a gateway goes through these, in this order.</summary>
    private static readonly string[] MigrationPhases =
        ["Prepare", "PrepareSucceeded", "Execute", "ExecuteSucceeded", "Commit", "CommitSucceeded"];

    // --- Looking -----------------------------------------------------------------------------

    private async Task<StepCheck> CheckAzureAsync(AzureOperation operation, CancellationToken ct)
    {
        switch (operation)
        {
            case AddAddressRange add:
                return Judge(RangesOf(await RequireAsync(add.NetworkId, ct)).Contains(add.Range.ToString()));

            case RemoveAddressRange remove:
                return Judge(await Writer.GetAsync(remove.NetworkId, ct) is not { } network || !RangesOf(network).Contains(remove.Range.ToString()));

            case CreateGatewaySubnet create:
                return CheckGatewaySubnet(await Writer.GetAsync(SubnetIdOf(create), ct), create);

            case CleanGatewaySubnet clean:
                var subnet = PropertiesOf(await RequireAsync(clean.SubnetId, ct));
                return Judge(!(clean.TakesSecurityGroup && subnet["networkSecurityGroup"] is not null) && !(clean.TakesRouteTable && subnet["routeTable"] is not null));

            case CreatePublicIp create:
                if (await Writer.GetAsync(create.Id, ct) is not { } publicIp) return StepCheck.NotApplied();
                EnsureOurs(create.Id, TagOf(publicIp), create.Mark);

                // It is busy for as long as its gateway is being created, and that does not matter here.
                return Judge(AzureWriter.StateOf(publicIp) != "Failed", create.Id);

            case CreateGateway create:
                if (await Reader.GetGatewayAsync(create.Id, ct) is not { } created) return StepCheck.NotApplied();
                EnsureOurs(create.Id, created.Tags.GetValueOrDefault(LinkTags.Name), create.Mark);
                return Judge(create.Id, created.State);

            case ResizeGateway resize:
                var resized = await RequireGatewayAsync(resize.Id, ct);
                return Judge(resize.Id, resized.State, resized.Size.Equals(resize.Size, StringComparison.OrdinalIgnoreCase) ? null : $"Its size is {resized.Size}.");

            case MigrateGateway migrate:
                return CheckMigration(await RequireGatewayAsync(migrate.Id, ct), migrate.Phase);

            case SetLocalGateway set:
                return await CheckLocalGatewayAsync(set, ct);

            case SetConnection set:
                return await CheckConnectionAsync(set, ct);

            case ReplaceKey replace:
                return Judge(_isKeyNew && await Reader.GetSharedKeyAsync(replace.ConnectionId, ct) == _key, replace.ConnectionId);

            case MarkResources mark:
                foreach (var id in mark.Ids)
                    if (await Writer.GetAsync(id, ct) is { } resource && TagOf(resource) != mark.Mark) return StepCheck.NotApplied();
                return StepCheck.Applied();

            case SetAzureRoute set:
                await RequireAsync(set.TableId, ct);
                var route = PropertiesOf(await Writer.GetAsync(RouteIdOf(set), ct));
                return Judge(HasText(route, "nextHopType", "VirtualNetworkGateway") && HasText(route, "addressPrefix", set.Range.ToString()));

            case AllowLabTraffic allow:
                await RequireAsync(allow.GroupId, ct);
                return Judge(IsRuleAsPlanned(PropertiesOf(await Writer.GetAsync(RuleIdOf(allow), ct)), allow));

            case SetAzureDns set:
                return Judge(DnsServersOf(await RequireAsync(set.AdapterId, ct)).SequenceEqual(set.Servers));

            case SetAzureForwarder set:
                return await CheckForwarderAsync(set, ct);

            case RemoveAzureForwarder remove:
                if (await Reader.GetServerAsync(remove.MachineId, ct) is null) return StepCheck.Applied("The machine no longer exists");
                return JudgeRemoved(await AzureGuests.ReadForwarderAsync(remove.MachineId, remove.Zone, ct), remove.Servers);

            case DeleteAzureResource delete:
                if (await Writer.GetAsync(delete.Id, ct) is not { } doomed) return StepCheck.Applied();
                if (TagOf(doomed) != delete.Mark)
                    throw new PlanOutOfDateException($"'{ResourceIds.NameOf(delete.Id)}' was changed in Azure and may no longer belong to this link. Make a new plan.");
                return AzureWriter.StateOf(doomed) == "Deleting" ? StepCheck.InProgress("Azure is deleting it", delete.Id) : StepCheck.NotApplied();

            default:
                throw NotKnown(operation);
        }
    }

    /// <summary>A forwarder that something else set is not replaced. The plan could not show it, so nobody has agreed to that.</summary>
    private async Task<StepCheck> CheckForwarderAsync(SetAzureForwarder set, CancellationToken ct)
    {
        var servers = await AzureGuests.ReadForwarderAsync(set.MachineId, set.Zone, ct);

        if (servers.Count > 0 && !IsSame(servers, set.Servers) && !(set.Replaces is { } ours && IsSame(servers, ours)))
            throw new InvalidOperationException(
                $"'{ResourceIds.NameOf(set.MachineId)}' in Azure already forwards names in {set.Zone} to {string.Join(", ", servers)}. Remove that forwarder there, or change the link so that it does not set one.");

        return Judge(IsSame(servers, set.Servers));
    }

    /// <summary>A forwarder that has other servers by now belongs to whoever changed it, so nothing is left to do.</summary>
    private static StepCheck JudgeRemoved(IReadOnlyList<string> now, IReadOnlyList<Ipv4Address> ours) =>
        now.Count == 0 ? StepCheck.Applied()
        : IsSame(now, ours) ? StepCheck.NotApplied()
        : StepCheck.Applied($"It stays, because it was changed to {string.Join(", ", now)}");

    private static bool IsSame(IReadOnlyList<string> servers, IReadOnlyList<Ipv4Address> wanted) => servers.ToHashSet().SetEquals(wanted.Select(s => s.ToString()));

    private static StepCheck CheckGatewaySubnet(JsonObject? subnet, CreateGatewaySubnet create)
    {
        if (subnet is null) return StepCheck.NotApplied();

        var properties = PropertiesOf(subnet);
        var ranges = (properties["addressPrefixes"] as JsonArray)?.Select(p => (string?)p) ?? [(string?)properties["addressPrefix"]];
        if (!ranges.SequenceEqual([create.Range.ToString()]))
            throw new PlanOutOfDateException(
                $"'{ResourceIds.NameOf(create.NetworkId)}' has a GatewaySubnet by now, with the range {string.Join(", ", ranges)}. Make a new plan, which uses it.");

        return Judge(AzureWriter.StateOf(subnet) != "Failed");
    }

    private static StepCheck CheckMigration(GatewayFacts gateway, MigrationPhase wanted)
    {
        // After the end nothing is left that says there was a migration.
        if (gateway is { MigrationPhase: null, IsRetired: false, HasBasicPublicIp: false }) return StepCheck.Applied();

        var reached = Array.FindIndex(MigrationPhases, p => p.Equals(gateway.MigrationPhase, StringComparison.OrdinalIgnoreCase));
        var needed = ((int)wanted * 2) + 1;

        if (reached >= needed) return StepCheck.Applied();
        return reached == needed - 1 && gateway.State.Equals("Updating", StringComparison.OrdinalIgnoreCase)
            ? StepCheck.InProgress($"Azure: {gateway.MigrationPhase}", gateway.Id)
            : StepCheck.NotApplied(gateway.MigrationError ?? "");
    }

    private async Task<StepCheck> CheckLocalGatewayAsync(SetLocalGateway set, CancellationToken ct)
    {
        if (await Reader.GetLocalGatewayAsync(set.Id, ct) is not { } current)
            return set.Create ? StepCheck.NotApplied() : throw IsGone(set.Id);
        if (set.Create) EnsureOurs(set.Id, current.Tags.GetValueOrDefault(LinkTags.Name), set.Mark);

        var isSame = current.Address == set.Address?.ToString() && current.DnsName == set.DnsName && current.Networks.ToHashSet().SetEquals(set.Networks);
        return Judge(set.Id, current.State, isSame ? null : $"It has {current.DnsName ?? current.Address} with {string.Join(", ", current.Networks)}.");
    }

    private async Task<StepCheck> CheckConnectionAsync(SetConnection set, CancellationToken ct)
    {
        if (await Reader.GetConnectionAsync(set.Id, ct) is not { } current)
            return set.Create ? StepCheck.NotApplied() : throw IsGone(set.Id);

        if (set.ReplaceOldVersion && !IsCurrentVersion(current)) return StepCheck.NotApplied($"It uses {current.Protocol}.");
        if (set.Create) EnsureOurs(set.Id, current.Tags.GetValueOrDefault(LinkTags.Name), set.Mark);

        var hasEncryption = set.Encryption is null || current.Encryption is null
            ? set.Encryption is null && current.Encryption is null
            : Encryption.Compare(set.Encryption, current.Encryption, out _) == EncryptionFit.Fits;

        return Judge(set.Id, current.State,
            !hasEncryption ? "Its encryption settings are different."
            : current.Mode is "InitiatorOnly" ? "Only Azure may start it."
            : current.UsesPolicySelectors ? "It uses policy-based traffic selectors."
            : null);
    }

    private static bool IsRuleAsPlanned(JsonObject rule, AllowLabTraffic allow)
    {
        bool Has(string one, string many, IReadOnlyList<Ipv4Prefix> wanted)
        {
            var values = (rule[many] as JsonArray ?? []).Select(v => (string?)v).ToHashSet();
            if ((string?)rule[one] is { Length: > 0 } single) values.Add(single);
            return values.SetEquals(wanted.Select(w => w.ToString()));
        }

        return HasText(rule, "access", "Allow") && HasText(rule, "direction", allow.IsInbound ? "Inbound" : "Outbound")
            && (int?)rule["priority"] == allow.Priority
            && Has("sourceAddressPrefix", "sourceAddressPrefixes", allow.Sources)
            && Has("destinationAddressPrefix", "destinationAddressPrefixes", allow.Destinations);
    }

    // --- Changing --------------------------------------------------------------------------------

    private async Task ApplyAzureAsync(AzureOperation operation, PlanContext context, CancellationToken ct)
    {
        switch (operation)
        {
            case AddAddressRange add:
                await Writer.ChangeAsync(add.NetworkId, n => ListOf(PropertiesOf(n)["addressSpace"]!.AsObject(), "addressPrefixes").Add(add.Range.ToString()), _report, ct);
                break;

            case RemoveAddressRange remove:
                await Writer.ChangeAsync(remove.NetworkId, n =>
                {
                    var ranges = ListOf(PropertiesOf(n)["addressSpace"]!.AsObject(), "addressPrefixes");
                    ranges.RemoveAll(r => (string?)r == remove.Range.ToString());
                }, _report, ct);
                break;

            case CreateGatewaySubnet create:
                await Writer.SetAsync(SubnetIdOf(create), [], s => PropertiesOf(s)["addressPrefix"] = create.Range.ToString(), _report, ct);
                break;

            case CleanGatewaySubnet clean:
                await Writer.ChangeAsync(clean.SubnetId, s =>
                {
                    if (clean.TakesSecurityGroup) PropertiesOf(s).Remove("networkSecurityGroup");
                    if (clean.TakesRouteTable) PropertiesOf(s).Remove("routeTable");
                }, _report, ct);
                _mustReconnect = true;
                break;

            case CreatePublicIp create:
                await Writer.SetAsync(create.Id, New(create.Location, create.Mark), ip =>
                {
                    ip["sku"] = new JsonObject { ["name"] = "Standard", ["tier"] = "Regional" };
                    PropertiesOf(ip)["publicIPAllocationMethod"] = "Static";
                    PropertiesOf(ip)["publicIPAddressVersion"] = "IPv4";
                }, _report, ct);
                break;

            case CreateGateway create:
                await Writer.SetAsync(create.Id, New(create.Location, create.Mark), g => Fill(PropertiesOf(g), create), _report, ct, GatewayLimit);
                break;

            case ResizeGateway resize:
                await Writer.ChangeAsync(resize.Id, g => PropertiesOf(g)["sku"] = SkuOf(resize.Size), _report, ct, GatewayLimit);
                _mustReconnect = true;
                break;

            case MigrateGateway migrate:
                await MigrateAsync(migrate, ct);
                _mustReconnect = true;
                break;

            case SetLocalGateway set:
                await Writer.SetAsync(set.Id, New(set.Location, set.Mark), g => Fill(PropertiesOf(g), set), _report, ct);
                _mustReconnect = true;
                break;

            case SetConnection set:
                await SetConnectionAsync(set, context, ct);
                _mustReconnect = true;
                break;

            case ReplaceKey replace:
                await Writer.SetSharedKeyAsync(replace.ConnectionId, NewKey(replace.Key, context), _report, ct);
                _isKeyNew = true;
                _mustReconnect = true;
                break;

            case MarkResources mark:
                foreach (var id in mark.Ids)
                    if (await Writer.GetAsync(id, ct) is { } resource && TagOf(resource) is var tag && tag != mark.Mark)
                        await (mark.Mark is null ? Writer.RemoveTagAsync(id, LinkTags.Name, tag!, ct) : Writer.SetTagAsync(id, LinkTags.Name, mark.Mark, ct));
                break;

            case SetAzureRoute set:
                await Writer.SetAsync(RouteIdOf(set), [], r =>
                {
                    PropertiesOf(r)["addressPrefix"] = set.Range.ToString();
                    PropertiesOf(r)["nextHopType"] = "VirtualNetworkGateway";
                    PropertiesOf(r).Remove("nextHopIpAddress");
                }, _report, ct);
                break;

            case AllowLabTraffic allow:
                await Writer.SetAsync(RuleIdOf(allow), [], r => Fill(PropertiesOf(r), allow), _report, ct);
                break;

            case SetAzureDns set:
                await Writer.ChangeAsync(set.AdapterId, a =>
                {
                    if (PropertiesOf(a)["dnsSettings"] is not JsonObject settings) PropertiesOf(a)["dnsSettings"] = settings = [];
                    settings["dnsServers"] = Texts(set.Servers);
                }, _report, ct);
                break;

            case SetAzureForwarder set:
                _report($"Running a script in '{ResourceIds.NameOf(set.MachineId)}' in Azure");
                await AzureGuests.SetForwarderAsync(set.MachineId, set.Zone, set.Servers, ct);
                break;

            case RemoveAzureForwarder remove:
                _report($"Running a script in '{ResourceIds.NameOf(remove.MachineId)}' in Azure");
                await AzureGuests.RemoveForwarderAsync(remove.MachineId, remove.Zone, remove.Servers, ct);
                break;

            case DeleteAzureResource delete:
                // Azure does not delete a gateway that it is still creating.
                await Writer.WaitUntilSettledAsync(delete.Id, _report, ct, GatewayLimit);
                await Writer.DeleteAsync(delete.Id, _report, ct, GatewayLimit);
                break;

            default:
                throw NotKnown(operation);
        }
    }

    private async Task MigrateAsync(MigrateGateway migrate, CancellationToken ct)
    {
        // The last phase deletes what the gateway could go back to.
        if (migrate.Phase == MigrationPhase.Commit)
        {
            var gateway = await RequireGatewayAsync(migrate.Id, ct);
            if (!gateway.State.Equals("Succeeded", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"'{gateway.Name}' does not work after the move (state {gateway.State}), so the move was not made final. Take it back in the Azure portal.");
            if (migrate.Address is { } address && gateway.PublicAddress != address)
                throw new InvalidOperationException($"'{gateway.Name}' has the address {gateway.PublicAddress} instead of {address} after the move, so the move was not made final. Take it back in the Azure portal.");
        }

        await Writer.MigrateGatewayAsync(migrate.Id, migrate.Phase.ToString().ToLowerInvariant(), _report, ct, GatewayLimit);
    }

    private async Task SetConnectionAsync(SetConnection set, PlanContext context, CancellationToken ct)
    {
        var current = await Reader.GetConnectionAsync(set.Id, ct);
        if (set.ReplaceOldVersion && current is not null && !IsCurrentVersion(current))
        {
            await Writer.DeleteAsync(set.Id, _report, ct);
            current = null;
        }

        var key = current is null ? NewKey(set.Key, context) : null;
        await Writer.SetAsync(set.Id, New(set.Location, set.Mark), c =>
        {
            var properties = PropertiesOf(c);
            if (key is not null)
            {
                properties["virtualNetworkGateway1"] = new JsonObject { ["id"] = set.GatewayId, ["properties"] = new JsonObject() };
                properties["localNetworkGateway2"] = new JsonObject { ["id"] = set.LocalGatewayId, ["properties"] = new JsonObject() };
                properties["connectionType"] = "IPsec";
                properties["connectionProtocol"] = "IKEv2";
                properties["enableBgp"] = false;
                properties["sharedKey"] = key;
            }

            properties["connectionMode"] = "Default";
            properties["usePolicyBasedTrafficSelectors"] = false;
            properties["ipsecPolicies"] = set.Encryption is { } encryption ? new JsonArray(PolicyOf(encryption)) : new JsonArray();
        }, _report, ct);

        if (key is not null) _isKeyNew = true;
    }

    // --- The JSON of Azure's resources ---------------------------------------------------------------

    private static void Fill(JsonObject gateway, CreateGateway create)
    {
        gateway["gatewayType"] = "Vpn";
        gateway["vpnType"] = "RouteBased";
        gateway["enableBgp"] = false;
        gateway["activeActive"] = false;
        gateway["sku"] = SkuOf(create.Size);
        if (GatewaySizes.Find(create.Size)?.Generation is { } generation) gateway["vpnGatewayGeneration"] = generation;
        gateway["ipConfigurations"] = new JsonArray(new JsonObject
        {
            ["name"] = "default",
            ["properties"] = new JsonObject
            {
                ["privateIPAllocationMethod"] = "Dynamic",
                ["subnet"] = new JsonObject { ["id"] = create.SubnetId },
                ["publicIPAddress"] = new JsonObject { ["id"] = create.PublicIpId },
            },
        });
    }

    /// <summary>Azure takes an address or a name. The one that is not used has to go.</summary>
    private static void Fill(JsonObject localGateway, SetLocalGateway set)
    {
        localGateway.Remove("gatewayIpAddress");
        localGateway.Remove("fqdn");
        if (set.DnsName is { } name) localGateway["fqdn"] = name;
        else localGateway["gatewayIpAddress"] = set.Address?.ToString();
        localGateway["localNetworkAddressSpace"] = new JsonObject { ["addressPrefixes"] = Texts(set.Networks) };
    }

    private static void Fill(JsonObject rule, AllowLabTraffic allow)
    {
        rule["description"] = "Lets a lab on a Hyper-V host use its link. Made by Lab Manager.";
        rule["priority"] = allow.Priority;
        rule["direction"] = allow.IsInbound ? "Inbound" : "Outbound";
        rule["access"] = "Allow";
        rule["protocol"] = "*";
        rule["sourcePortRange"] = "*";
        rule["destinationPortRange"] = "*";
        rule["sourceAddressPrefixes"] = Texts(allow.Sources);
        rule["destinationAddressPrefixes"] = Texts(allow.Destinations);
    }

    private static JsonObject PolicyOf(EncryptionSettings encryption) => new()
    {
        ["saLifeTimeSeconds"] = encryption.LifetimeSeconds,
        ["saDataSizeKilobytes"] = encryption.LifetimeKilobytes,
        ["ipsecEncryption"] = encryption.IpsecEncryption,
        ["ipsecIntegrity"] = encryption.IpsecIntegrity,
        ["ikeEncryption"] = encryption.IkeEncryption,
        ["ikeIntegrity"] = encryption.IkeIntegrity,
        ["dhGroup"] = encryption.DhGroup,
        ["pfsGroup"] = encryption.PfsGroup,
    };

    private static JsonObject New(string location, string mark) => new()
    {
        ["location"] = location,
        ["tags"] = new JsonObject { [LinkTags.Name] = mark },
    };

    private static JsonObject SkuOf(string size) => new() { ["name"] = size, ["tier"] = size };

    private static JsonArray Texts<T>(IEnumerable<T> values) => new([.. values.Select(v => JsonValue.Create(v?.ToString()))]);

    /// <summary>The properties of a resource. Added when it has none yet.</summary>
    private static JsonObject PropertiesOf(JsonObject? resource)
    {
        if (resource?["properties"] is JsonObject properties) return properties;
        var added = new JsonObject();
        if (resource is not null) resource["properties"] = added;
        return added;
    }

    private static JsonArray ListOf(JsonObject owner, string name)
    {
        if (owner[name] is not JsonArray list) owner[name] = list = [];
        return list;
    }

    private static List<string?> RangesOf(JsonObject network) =>
        (PropertiesOf(network)["addressSpace"]?["addressPrefixes"] as JsonArray ?? []).Select(p => (string?)p).ToList();

    private static List<string?> DnsServersOf(JsonObject adapter) =>
        (PropertiesOf(adapter)["dnsSettings"]?["dnsServers"] as JsonArray ?? []).Select(s => (string?)s).ToList();

    private static string? TagOf(JsonObject resource) => (string?)resource["tags"]?[LinkTags.Name];

    private static bool HasText(JsonObject properties, string name, string value) =>
        string.Equals((string?)properties[name], value, StringComparison.OrdinalIgnoreCase);

    private static string SubnetIdOf(CreateGatewaySubnet create) => $"{create.NetworkId}/subnets/{NetworkFacts.GatewaySubnetName}";
    private static string RouteIdOf(SetAzureRoute set) => $"{set.TableId}/routes/{set.Name}";
    private static string RuleIdOf(AllowLabTraffic allow) => $"{allow.GroupId}/securityRules/{allow.Name}";

    private static bool IsCurrentVersion(ConnectionFacts connection) => connection.Protocol.Equals("IKEv2", StringComparison.OrdinalIgnoreCase);

    // --- Verdicts ---------------------------------------------------------------------------------------

    private static StepCheck Judge(bool isAsWanted, string? id = null) =>
        isAsWanted ? StepCheck.Applied("", id) : StepCheck.NotApplied();

    /// <param name="difference">What is not as planned, or null.</param>
    private static StepCheck Judge(string id, string state, string? difference = null) => state switch
    {
        "" or "Succeeded" => difference is null ? StepCheck.Applied("", id) : StepCheck.NotApplied(difference),
        "Failed" or "Canceled" => StepCheck.NotApplied($"Azure reports the state {state}."),
        _ => StepCheck.InProgress($"Azure: {state}", id),
    };

    private async Task<JsonObject> RequireAsync(string id, CancellationToken ct) => await Writer.GetAsync(id, ct) ?? throw IsGone(id);

    private async Task<GatewayFacts> RequireGatewayAsync(string id, CancellationToken ct) => await Reader.GetGatewayAsync(id, ct) ?? throw IsGone(id);

    private static PlanOutOfDateException IsGone(string id) => new($"'{ResourceIds.NameOf(id)}' no longer exists in Azure. Make a new plan.");

    /// <summary>
    /// A resource that the plan wants to create is there already. It is fine when an earlier run of this plan made it,
    /// and the tag tells. Anything else belongs to someone else.
    /// </summary>
    private static void EnsureOurs(string id, string? tag, string mark)
    {
        if (tag != mark)
            throw new PlanOutOfDateException(
                $"'{ResourceIds.NameOf(id)}' exists in Azure by now, and something else made it. Make a new plan, or choose another name.");
    }
}
