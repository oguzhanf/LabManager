using System.Text.Json.Nodes;
using LabManager.Azure.Arm;
using LabManager.Azure.Inventory;
using LabManager.Core.Plans;

namespace LabManager.Azure.Networking;

/// <summary>Private DNS zones: names that only the networks linked to a zone can look up.</summary>
public sealed partial class AzureNetworkPlans
{
    private const string Everywhere = "global"; // a zone is in no region

    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> CreateZoneAsync(ZoneDraft draft, CancellationToken cancellationToken = default)
    {
        var id = ArmId.Of(Subscription, draft.Place.Group, ArmTypes.PrivateZones, draft.Name);
        var work = await BeginAsync($"Create the private DNS zone '{draft.Name}'", id, cancellationToken);
        AddPlace(work, draft.Place);
        work.Block(NetworkRules.CheckZone(draft.Name));
        if (!work.IsBlocked && work.Azure.PrivateZones.Any(z => ArmId.Same(z.Id, id))) work.Block($"There is already a private DNS zone '{draft.Name}' in '{draft.Place.Group}'.");
        foreach (var link in draft.Links) CheckLink(work, draft.Name, link);
        if (work.IsBlocked) return await FinishAsync(work, cancellationToken);

        work.Plan.Create(id, new JsonObject { ["location"] = Everywhere });
        work.Costs.Add(prices.PrivateZoneAsync($"Private DNS zone '{draft.Name}'"));
        work.NotIncluded.Add("Lookups in the zone");
        foreach (var link in draft.Links) AddLink(work, id, link, []);
        if (draft.Links.Count == 0) work.Plan.Warnings.Add("Nobody can look up names in the zone until a network is linked to it.");
        return await FinishAsync(work, cancellationToken);
    }

    private static void CheckLink(Work work, string zone, ZoneLinkDraft link)
    {
        var network = work.Network(link.NetworkId);
        var links = work.Azure.PrivateZones.SelectMany(z => z.Links.Select(l => (Zone: z, Link: l))).Where(l => ArmId.Same(l.Link.NetworkId, network.Id)).ToList();
        if (link.RegistersMachines && links.FirstOrDefault(l => l.Link.RegistersMachines && !ArmId.Same(l.Zone.Name, zone)).Zone is { } other)
            work.Block($"Machines of '{network.Name}' already register in '{other.Name}', and a network can only do that in one zone.");
        if (links.FirstOrDefault(l => ArmId.Same(l.Zone.Name, zone)).Zone is { } same)
            work.Block($"'{network.Name}' is already linked to a zone '{same.Name}'.");
        if (network.DnsServers.Count > 0)
            work.Plan.Warnings.Add($"'{network.Name}' has DNS servers of its own. Its machines only find names of the zone when these forward them to {NetworkRules.AzureDns}.");
    }

    private static void AddLink(Work work, string zoneId, ZoneLinkDraft link, IReadOnlyList<AzureDnsZoneLink> existing)
    {
        var network = ArmId.NameOf(link.NetworkId);
        var name = network;
        for (var i = 2; existing.Any(l => ArmId.Same(l.Name, name)); i++) name = $"{network}-{i}";
        work.Plan.Create(ArmId.Child(zoneId, "virtualNetworkLinks", name), Resource(Everywhere, new JsonObject
        {
            ["virtualNetwork"] = Reference(link.NetworkId), ["registrationEnabled"] = link.RegistersMachines,
        }), new("Network", null, network), new("Records for its machines", null, RegistrationText(link.RegistersMachines)));
    }

    private static string RegistrationText(bool registers) => registers ? "Kept by Azure" : "None";

    private static AzureDnsZone Zone(Work work, string id) => work.Azure.PrivateZones.FirstOrDefault(z => ArmId.Same(z.Id, id))
        ?? throw new ArmException(404, "ResourceNotFound", $"The private DNS zone '{ArmId.NameOf(id)}' does not exist any more.");

    /// <summary>Lets a network look up names in a zone, or changes whether its machines register there.</summary>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> LinkZoneAsync(string zoneId, ZoneLinkDraft draft, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"Link '{ArmId.NameOf(draft.NetworkId)}' to the zone '{ArmId.NameOf(zoneId)}'", zoneId, cancellationToken);
        var zone = Zone(work, zoneId);
        CheckOwner(work, zone);

        if (zone.Links.FirstOrDefault(l => ArmId.Same(l.NetworkId, draft.NetworkId)) is { } now)
        {
            if (now.RegistersMachines != draft.RegistersMachines)
                work.Plan.Update(now.Id, await work.ReadAsync(now.Id, cancellationToken), Properties(new JsonObject { ["registrationEnabled"] = draft.RegistersMachines }),
                    [new("Records for its machines", RegistrationText(now.RegistersMachines), RegistrationText(draft.RegistersMachines))]);
            return await FinishAsync(work, cancellationToken);
        }

        CheckLink(work, zone.Name, draft);
        if (!work.IsBlocked) AddLink(work, zoneId, draft, zone.Links);
        return await FinishAsync(work, cancellationToken);
    }

    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> UnlinkZoneAsync(string linkId, CancellationToken cancellationToken = default)
    {
        var zoneId = ArmId.ParentOf(linkId);
        var work = await BeginAsync($"Take '{ArmId.NameOf(linkId)}' off the zone '{ArmId.NameOf(zoneId)}'", zoneId, cancellationToken);
        var zone = Zone(work, zoneId);
        CheckOwner(work, zone);
        await AddUnlinkAsync(work, zone, linkId, cancellationToken);
        return await FinishAsync(work, cancellationToken);
    }

    private static async Task AddUnlinkAsync(Work work, AzureDnsZone zone, string linkId, CancellationToken cancellationToken)
    {
        var live = await work.ReadAsync(linkId, cancellationToken);
        var network = ArmId.NameOf(live.Text("properties.virtualNetwork.id"));
        work.Plan.Delete(linkId, live, $"Machines in '{network}' do not find names in '{zone.Name}' any more{(live.Flag("properties.registrationEnabled") ? ", and their own records are removed" : "")}.", "properties.virtualNetwork.id");
    }

    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> DeleteZoneAsync(string id, CancellationToken cancellationToken = default)
    {
        var work = await BeginAsync($"Delete the private DNS zone '{ArmId.NameOf(id)}'", id, cancellationToken);
        var zone = Zone(work, id);
        CheckOwner(work, zone);
        foreach (var link in zone.Links) await AddUnlinkAsync(work, zone, link.Id, cancellationToken);

        var records = await AzureReader.ReadRecordsAsync(work.Api, id, cancellationToken);
        work.Plan.ConfirmationName = zone.Name;
        work.Plan.Delete(id, await work.ReadAsync(id, cancellationToken), records.Count == 0 ? "It has no records." : $"Its records are lost: {string.Join(", ", records.Select(r => $"{r.Name} ({r.Type})"))}.", "properties.internalId");
        return await FinishAsync(work, cancellationToken);
    }

    // ---- Records ----

    /// <summary>Adds a record to a zone or changes one.</summary>
    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> SaveRecordAsync(RecordDraft draft, CancellationToken cancellationToken = default)
    {
        var (zoneId, type) = (draft.ZoneId, draft.Type.ToUpperInvariant());
        var work = await BeginAsync($"{(draft.Id is null ? "Add" : "Change")} the record '{draft.Name}' in '{ArmId.NameOf(zoneId)}'", zoneId, cancellationToken);
        CheckOwner(work, Zone(work, zoneId));
        work.Block(NetworkRules.CheckRecord(draft));

        var records = await AzureReader.ReadRecordsAsync(work.Api, zoneId, cancellationToken);
        var sameName = records.Where(r => ArmId.Same(r.Name, draft.Name) && !ArmId.Same(r.Id, draft.Id)).ToList();
        if (sameName.FirstOrDefault(r => r.Type == type) is not null) work.Block($"There is already a {type} record '{draft.Name}'. Add the value to that one.");
        else if (sameName.FirstOrDefault(r => type == "CNAME" || r.Type == "CNAME") is { } other) work.Block($"'{draft.Name}' has a {other.Type} record. A name with a CNAME record takes no other.");
        if (records.FirstOrDefault(r => ArmId.Same(r.Id, draft.Id)) is { IsAutomatic: true } automatic) work.Block($"Azure keeps the record '{automatic.Name}' for a machine. It cannot be changed.");
        if (work.IsBlocked) return await FinishAsync(work, cancellationToken);

        var values = RecordValues(type, draft.Values);
        values["ttl"] = draft.TimeToLiveSeconds;
        if (draft.Id is null)
        {
            work.Plan.Create($"{zoneId}/{type}/{draft.Name}", Properties(values), new("Type", null, type), new("Leads to", null, string.Join(", ", draft.Values)), new("Time to live", null, $"{draft.TimeToLiveSeconds} seconds"));
        }
        else
        {
            var now = records.FirstOrDefault(r => ArmId.Same(r.Id, draft.Id)) ?? throw new ArmException(404, "ResourceNotFound", $"The record '{draft.Name}' does not exist any more.");
            List<PropertyChange> shown = [];
            if (!now.Values.SequenceEqual(draft.Values)) shown.Add(new("Leads to", string.Join(", ", now.Values), string.Join(", ", draft.Values)));
            if (now.TimeToLiveSeconds != draft.TimeToLiveSeconds) shown.Add(new("Time to live", $"{now.TimeToLiveSeconds} seconds", $"{draft.TimeToLiveSeconds} seconds"));
            if (shown.Count > 0) work.Plan.Update(now.Id, await work.ReadAsync(now.Id, cancellationToken), Properties(values), shown);
        }

        return await FinishAsync(work, cancellationToken);
    }

    private static JsonObject RecordValues(string type, IReadOnlyList<string> values)
    {
        static string[] Parts(string value) => value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        static JsonArray All(IEnumerable<string> list, Func<string, JsonObject> make) => new([.. list.Select(make)]);
        return type switch
        {
            "A" => new() { ["aRecords"] = All(values, v => new() { ["ipv4Address"] = v }) },
            "AAAA" => new() { ["aaaaRecords"] = All(values, v => new() { ["ipv6Address"] = v }) },
            "CNAME" => new() { ["cnameRecord"] = new JsonObject { ["cname"] = values[0] } },
            "MX" => new() { ["mxRecords"] = All(values, v => new() { ["preference"] = int.Parse(Parts(v)[0]), ["exchange"] = Parts(v)[1] }) },
            "PTR" => new() { ["ptrRecords"] = All(values, v => new() { ["ptrdname"] = v }) },
            "SRV" => new() { ["srvRecords"] = All(values, v => new() { ["priority"] = int.Parse(Parts(v)[0]), ["weight"] = int.Parse(Parts(v)[1]), ["port"] = int.Parse(Parts(v)[2]), ["target"] = Parts(v)[3] }) },
            // One text can have several parts of up to 255 characters.
            _ => new() { ["txtRecords"] = All(values, v => new() { ["value"] = Texts(v.Chunk(255).Select(c => new string(c))) }) },
        };
    }

    /// <exception cref="InvalidOperationException">See <see cref="SaveNetworkAsync"/>.</exception>
    public async Task<ChangePlan> DeleteRecordAsync(string id, CancellationToken cancellationToken = default)
    {
        var zoneId = ArmId.ParentOf(id);
        var work = await BeginAsync($"Delete the record '{ArmId.NameOf(id)}' in '{ArmId.NameOf(zoneId)}'", zoneId, cancellationToken);
        CheckOwner(work, Zone(work, zoneId));
        var live = await work.ReadAsync(id, cancellationToken);
        if (live.Flag("properties.isAutoRegistered")) work.Block("Azure keeps this record for a machine. It goes with the machine.");
        var values = (await AzureReader.ReadRecordsAsync(work.Api, zoneId, cancellationToken)).FirstOrDefault(r => ArmId.Same(r.Id, id))?.Values ?? [];
        work.Plan.Delete(id, live, $"The name leads nowhere any more. It was: {string.Join(", ", values)}.", "etag");
        return await FinishAsync(work, cancellationToken);
    }
}
