using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;

namespace LabManager.App.SampleData;

/// <summary>
/// An Azure subscription that exists only in memory and answers the requests Lab Manager makes the way Azure
/// Resource Manager does. The sample-data build shows it, and the tests of LabManager.Azure run against it.
///
/// It is as strict as Azure where that matters: an update loses what it does not send, a resource in use cannot be
/// deleted, and a change based on an old version is refused.
/// </summary>
internal sealed partial class InMemoryArm : HttpMessageHandler
{
    public const string Subscription = "22222222-2222-2222-2222-222222222222";
    public const string Tenant = "11111111-1111-1111-1111-111111111111";

    /// <summary>Lists that are part of the parent resource, by the type of the child.</summary>
    private static readonly HashSet<string> Embedded = new(StringComparer.OrdinalIgnoreCase)
    {
        "subnets", "virtualNetworkPeerings", "securityRules", "routes", "inboundNatRules",
    };

    private readonly object _gate = new();
    private readonly SortedDictionary<string, JsonObject> _resources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _power = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(Regex Path, Func<string> Json)> _answers = [];
    private readonly Dictionary<int, (int Polls, Action Finish, JsonObject? Error)> _operations = [];
    private int _version;
    private int _operation;

    /// <summary>Every request in order: "PUT /subscriptions/...", without the query.</summary>
    public List<string> Requests { get; } = [];

    /// <summary>Requests that change something.</summary>
    public IReadOnlyList<string> Changes
    {
        get { lock (_gate) return [.. Requests.Where(r => !r.StartsWith("GET ", StringComparison.Ordinal))]; }
    }

    /// <summary>
    /// How often a caller has to ask before a change is finished. 0 answers at once. While it runs, the resource
    /// shows that Azure is working on it.
    /// </summary>
    public int Polls { get; set; }

    /// <summary>Sees each request first, and can answer it: a refusal, or null after doing something of its own.</summary>
    public Func<HttpMethod, string, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>The state of each resource provider. One that is missing is registered.</summary>
    public Dictionary<string, string> Providers { get; } = new(StringComparer.OrdinalIgnoreCase);

    // ---- What is there ----

    public static string Group(string name) => $"/subscriptions/{Subscription}/resourceGroups/{name}";

    public static string Id(string group, string type, string name) => $"{Group(group)}/providers/{type}/{name}";

    /// <summary>Puts a resource in place without a request.</summary>
    /// <param name="power">For a virtual machine: "running" or "deallocated".</param>
    public InMemoryArm Add(string id, string json, string? power = null)
    {
        lock (_gate)
        {
            Store(id, JsonNode.Parse(json)!.AsObject(), "Succeeded");
            if (power is not null) _power[id] = power;
        }
        return this;
    }

    public InMemoryArm AddGroup(string name, string location = "westeurope", params (string Name, string Value)[] tags) =>
        Add(Group(name), new JsonObject
        {
            ["location"] = location,
            ["tags"] = new JsonObject(tags.Select(t => KeyValuePair.Create(t.Name, (JsonNode?)t.Value))),
        }.ToJsonString());

    /// <summary>Answers every GET whose path fits the pattern. For what is not a resource, such as quotas.</summary>
    public InMemoryArm Answer(string pathPattern, string json) => Answer(pathPattern, () => json);

    public InMemoryArm Answer(string pathPattern, Func<string> json)
    {
        lock (_gate) _answers.Insert(0, (new Regex(pathPattern, RegexOptions.IgnoreCase), json));
        return this;
    }

    /// <summary>A copy of a resource, or null.</summary>
    public JsonObject? Get(string id)
    {
        lock (_gate) return Find(id)?.DeepClone().AsObject();
    }

    /// <summary>Copies of the resources below another one, such as the records of a DNS zone.</summary>
    public IReadOnlyList<JsonObject> Children(string id)
    {
        lock (_gate) return [.. _resources.Where(r => r.Key.StartsWith(id + "/", StringComparison.OrdinalIgnoreCase)).Select(r => r.Value.DeepClone().AsObject())];
    }

    public void Remove(string id)
    {
        lock (_gate) Drop(id);
    }

    public string PowerOf(string id)
    {
        lock (_gate) return _power.GetValueOrDefault(id, "");
    }

    // ---- Requests ----

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath).TrimEnd('/');
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? null : JsonNode.Parse(request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult()) as JsonObject;

        lock (_gate)
        {
            Requests.Add($"{request.Method} {path}");
            var response = Intercept?.Invoke(request.Method, path)
                ?? (query["api-version"] is null ? Refuse(HttpStatusCode.BadRequest, "MissingApiVersionParameter", "The api-version query parameter is required.")
                    : Respond(request, path, query, body));
            response.RequestMessage = request;
            return response;
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(Send(request, cancellationToken));

    private HttpResponseMessage Respond(HttpRequestMessage request, string path, System.Collections.Specialized.NameValueCollection query, JsonObject? body)
    {
        if (OperationPath().Match(path) is { Success: true } poll) return PollOperation(int.Parse(poll.Groups[1].Value));

        if (request.Method == HttpMethod.Get)
        {
            foreach (var (pattern, json) in _answers) if (pattern.IsMatch(path)) return Json(json());
            if (path.EndsWith("/instanceView", StringComparison.OrdinalIgnoreCase))
                return Find(path[..^"/instanceView".Length]) is null ? Missing(path) : Json(InstanceView(path[..^"/instanceView".Length]).ToJsonString());
            if (List(path, query) is { } list) return Json(new JsonObject { ["value"] = list }.ToJsonString());
            if (ProviderPath().Match(path) is { Success: true } provider) return Json(Provider(provider.Groups[1].Value).ToJsonString());

            if (Find(path) is not { } found) return Missing(path);
            var copy = found.DeepClone().AsObject();
            if (query["$expand"]?.Contains("instanceView", StringComparison.OrdinalIgnoreCase) == true) AddInstanceView(path, copy);
            return Json(copy.ToJsonString());
        }

        if (request.Method == HttpMethod.Post) return Post(path);

        var existing = Find(path);
        if (request.Headers.TryGetValues("If-Match", out var match) && existing?["etag"]?.GetValue<string>() is { } etag && match.First() != etag)
            return Refuse(HttpStatusCode.PreconditionFailed, "PreconditionFailed", "The resource was changed.");

        if (request.Method == HttpMethod.Delete)
        {
            if (existing is null) return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (UserOf(path) is { } user)
                return Refuse(HttpStatusCode.BadRequest, InUseCode(path), $"{path} is in use by {user} and cannot be deleted.");
            return Finish(HttpStatusCode.Accepted, () => Drop(path), () => SetState(path, "Deleting"), null);
        }

        if (request.Method == HttpMethod.Patch)
        {
            if (existing is null) return Missing(path);
            Merge(existing, body!);
            return Finish(HttpStatusCode.OK, () => SetState(path, "Succeeded"), () => SetState(path, "Updating"), path);
        }

        if (GroupPath().Match(path) is { Success: true } group && !_resources.ContainsKey(group.Value))
            return Refuse(HttpStatusCode.NotFound, "ResourceGroupNotFound", $"Resource group '{group.Groups[1].Value}' could not be found.");

        Store(path, body!, "Succeeded", synchronizes: query["syncRemoteAddressSpace"] == "true");
        return Finish(existing is null ? HttpStatusCode.Created : HttpStatusCode.OK, () => SetState(path, "Succeeded"), () => SetState(path, "Updating"), path);
    }

    private HttpResponseMessage Post(string path)
    {
        var action = path[(path.LastIndexOf('/') + 1)..].ToLowerInvariant();
        var target = path[..path.LastIndexOf('/')];

        if (action == "register")
        {
            Providers[target[(target.LastIndexOf('/') + 1)..]] = "Registered";
            return Json("{}");
        }

        if (Find(target) is null) return Missing(target);
        var state = action switch { "start" or "restart" => "running", "deallocate" => "deallocated", "poweroff" => "stopped", _ => null };
        if (state is null) return Json("{}");
        return Finish(HttpStatusCode.Accepted, () => _power[target] = state, () => { }, null);
    }

    /// <summary>Finishes a change at once, or after the caller has asked for it often enough.</summary>
    private HttpResponseMessage Finish(HttpStatusCode status, Action finish, Action begin, string? answerWith)
    {
        if (Polls == 0)
        {
            finish();
            return answerWith is not null ? Json(Find(answerWith)!.ToJsonString(), status) : new HttpResponseMessage(HttpStatusCode.OK);
        }

        begin();
        _operations[++_operation] = (Polls, finish, null);
        var response = answerWith is not null ? Json(Find(answerWith)!.ToJsonString(), status) : new HttpResponseMessage(HttpStatusCode.Accepted);
        response.Headers.TryAddWithoutValidation("Azure-AsyncOperation",
            $"https://management.azure.com/subscriptions/{Subscription}/providers/Microsoft.Sample/locations/westeurope/operations/{_operation}?api-version=2024-07-01");
        response.Headers.TryAddWithoutValidation("Retry-After", "1");
        return response;
    }

    private HttpResponseMessage PollOperation(int number)
    {
        var (polls, finish, error) = _operations[number];
        if (polls > 1)
        {
            _operations[number] = (polls - 1, finish, error);
            return Json($$"""{"status":"InProgress","percentComplete":{{100 / polls}}}""");
        }

        finish();
        return Json("""{"status":"Succeeded"}""");
    }

    // ---- Lists ----

    private JsonArray? List(string path, System.Collections.Specialized.NameValueCollection query)
    {
        if (path.Equals("/tenants", StringComparison.OrdinalIgnoreCase))
            return [JsonNode.Parse($$"""{"id":"/tenants/{{Tenant}}","tenantId":"{{Tenant}}","displayName":"Contoso","defaultDomain":"contoso.onmicrosoft.com"}""")];
        if (path.Equals("/subscriptions", StringComparison.OrdinalIgnoreCase))
            return [JsonNode.Parse($$"""{"id":"/subscriptions/{{Subscription}}","subscriptionId":"{{Subscription}}","displayName":"Contoso labs","state":"Enabled"}""")];

        if (path.EndsWith("/resourceGroups", StringComparison.OrdinalIgnoreCase)) return Copy(_resources.Where(r => TypeOf(r.Key).Length == 0));

        if (path.EndsWith("/resources", StringComparison.OrdinalIgnoreCase))
        {
            var scope = path[..^"/resources".Length] + "/";
            var tag = TagFilter().Match(query["$filter"] ?? "");
            return Copy(_resources.Where(r => TypeOf(r.Key).Length > 0 && r.Key.StartsWith(scope, StringComparison.OrdinalIgnoreCase)
                && (!tag.Success || string.Equals(r.Value["tags"]?[tag.Groups[1].Value]?.GetValue<string>(), tag.Groups[2].Value, StringComparison.OrdinalIgnoreCase))),
                withoutProperties: true);
        }

        // ".../virtualNetworks/hub/subnets"
        var last = path[(path.LastIndexOf('/') + 1)..];
        if (Embedded.Contains(last) && Find(path[..path.LastIndexOf('/')]) is { } parent)
            return parent["properties"]?[last]?.DeepClone() as JsonArray ?? [];

        // "/subscriptions/x/providers/Microsoft.Network/virtualNetworks", with or without a resource group, and
        // ".../privateDnsZones/lab.example/virtualNetworkLinks"
        if (ListPath().Match(path) is not { Success: true } list) return null;
        var under = list.Groups[1].Value + "/";
        var items = _resources.Where(r => r.Key.StartsWith(under, StringComparison.OrdinalIgnoreCase)
            && TypeOf(r.Key).Equals(TypeOf(path + "/x"), StringComparison.OrdinalIgnoreCase)).ToList();

        var result = Copy(items);
        if (query["statusOnly"] == "true" || query["$expand"]?.Contains("instanceView", StringComparison.OrdinalIgnoreCase) == true)
            foreach (var item in result.OfType<JsonObject>()) AddInstanceView(item["id"]!.GetValue<string>(), item);
        return result;
    }

    private static JsonArray Copy(IEnumerable<KeyValuePair<string, JsonObject>> resources, bool withoutProperties = false)
    {
        var list = new JsonArray();
        foreach (var (_, resource) in resources)
        {
            var copy = resource.DeepClone().AsObject();
            if (withoutProperties) { copy.Remove("properties"); copy.Remove("etag"); }
            list.Add(copy);
        }
        return list;
    }

    private JsonObject InstanceView(string id) => new()
    {
        ["statuses"] = new JsonArray(
            new JsonObject { ["code"] = "ProvisioningState/succeeded", ["displayStatus"] = "Provisioning succeeded" },
            new JsonObject { ["code"] = "PowerState/" + _power.GetValueOrDefault(id, "running") }),
    };

    private void AddInstanceView(string id, JsonObject machine)
    {
        if (TypeOf(id).Equals("Microsoft.Compute/virtualMachines", StringComparison.OrdinalIgnoreCase))
            machine["properties"]!["instanceView"] = InstanceView(id);
    }

    private JsonObject Provider(string name) => new()
    {
        ["namespace"] = name,
        ["registrationState"] = Providers.GetValueOrDefault(name, "Registered"),
        ["resourceTypes"] = new JsonArray(new JsonObject
        {
            ["resourceType"] = "things", ["apiVersions"] = new JsonArray("2025-01-01-preview", "2024-03-01", "2023-01-01"),
        }),
    };

    // ---- Storage ----

    private JsonObject? Find(string id)
    {
        if (_resources.TryGetValue(id, out var resource)) return resource;
        return Split(id) is var (parent, type, name) && Embedded.Contains(type) ? Child(parent, type, name) : null;
    }

    private JsonObject? Child(string parentId, string type, string name) =>
        (Find(parentId)?["properties"]?[type] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(c => string.Equals(c["name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase));

    private static (string Parent, string Type, string Name) Split(string id)
    {
        var parts = id.Split('/');
        return parts.Length < 3 ? ("", "", "") : (string.Join('/', parts[..^2]), parts[^2], parts[^1]);
    }

    /// <param name="synchronizes">For a peering: it reads the address ranges of the other network again.</param>
    private void Store(string id, JsonObject resource, string state, bool synchronizes = false)
    {
        resource = resource.DeepClone().AsObject();
        var type = TypeOf(id);
        resource["id"] = id;
        resource["name"] = id[(id.LastIndexOf('/') + 1)..];
        resource["type"] = type.Length > 0 ? type : "Microsoft.Resources/resourceGroups";
        resource["etag"] = NewTag();
        if (resource["properties"] is not JsonObject properties) resource["properties"] = properties = [];
        properties["provisioningState"] = state;

        if (Split(id) is var (parent, childType, name) && Embedded.Contains(childType))
        {
            var owner = Find(parent) ?? throw new InvalidOperationException($"'{parent}' does not exist.");
            if (owner["properties"]![childType] is not JsonArray list) owner["properties"]![childType] = list = [];
            var index = list.ToList().FindIndex(c => string.Equals(c?["name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase));
            var level = index < 0 || synchronizes ? null : list[index]?["properties"]?["peeringSyncLevel"]?.DeepClone();
            if (index < 0) list.Add(resource);
            else
            {
                if (list[index]?["properties"]?["ipConfigurations"] is { } inside) properties["ipConfigurations"] = inside.DeepClone();
                list[index] = resource;
            }
            owner["etag"] = NewTag();
            if (childType.Equals("virtualNetworkPeerings", StringComparison.OrdinalIgnoreCase)) Connect(parent, resource, level);
            return;
        }

        var ranges = Find(id)?["properties"]?["addressSpace"]?.ToJsonString();

        if (type.Equals("Microsoft.Network/virtualNetworks", StringComparison.OrdinalIgnoreCase) && !properties.ContainsKey("subnets")
            && Find(id)?["properties"]?["subnets"] is { } subnets)
            properties["subnets"] = subnets.DeepClone();

        foreach (var list in Embedded)
            foreach (var child in (properties[list] as JsonArray ?? []).OfType<JsonObject>())
            {
                child["id"] = $"{id}/{list}/{child["name"]!.GetValue<string>()}";
                child["etag"] ??= NewTag();
                if (child["properties"] is not JsonObject childProperties) child["properties"] = childProperties = [];
                childProperties["provisioningState"] = "Succeeded";
            }

        _resources[id] = resource;
        if (ranges is not null && ranges != properties["addressSpace"]?.ToJsonString()) AgePeerings(id);
        MarkUsers(id, properties);
    }

    /// <summary>A public address says who uses it, and a subnet what is in it.</summary>
    private void MarkUsers(string id, JsonObject user)
    {
        void Mark(JsonNode? address, string property, string value)
        {
            if (address?["id"]?.GetValue<string>() is { } key && _resources.TryGetValue(key, out var found)) found["properties"]![property] = new JsonObject { ["id"] = value };
        }

        foreach (var address in user["publicIpAddresses"] as JsonArray ?? []) Mark(address, "natGateway", id);
        foreach (var list in new[] { "ipConfigurations", "frontendIPConfigurations" })
            foreach (var configuration in user[list] as JsonArray ?? [])
            {
                var own = $"{id}/{list}/{configuration?["name"]}";
                Mark(configuration?["properties"]?["publicIPAddress"], "ipConfiguration", own);

                if (configuration?["properties"]?["subnet"]?["id"]?.GetValue<string>() is not { } subnet || Find(subnet)?["properties"] is not JsonObject properties) continue;
                if (properties["ipConfigurations"] is not JsonArray inside) properties["ipConfigurations"] = inside = [];
                if (!inside.Any(i => Refers(i, id, ""))) inside.Add(new JsonObject { ["id"] = own });
            }
    }

    /// <summary>The networks peered with this one use its old address ranges until somebody synchronizes them.</summary>
    private void AgePeerings(string id)
    {
        foreach (var own in Peerings(id)) own["properties"]!["peeringSyncLevel"] = "RemoteNotInSync";
        foreach (var other in _resources.Keys.ToList().SelectMany(Peerings).Where(p => LeadsTo(p, id))) other["properties"]!["peeringSyncLevel"] = "LocalNotInSync";
    }

    private void SetState(string id, string state)
    {
        if (Find(id) is not { } resource) return;
        resource["properties"]!["provisioningState"] = state;
        resource["etag"] = NewTag();
    }

    /// <summary>A peering works once both networks have one to the other. One whose other side was deleted never does again.</summary>
    /// <param name="level">What it had before, when the request does not synchronize it.</param>
    private void Connect(string networkId, JsonObject peering, JsonNode? level)
    {
        var back = Peerings(peering["properties"]?["remoteVirtualNetwork"]?["id"]?.GetValue<string>() ?? "").FirstOrDefault(p => LeadsTo(p, networkId));
        var works = back is not null && back["properties"]!["peeringState"]?.GetValue<string>() != "Disconnected";
        peering["properties"]!["peeringState"] = works ? "Connected" : "Initiated";
        peering["properties"]!["peeringSyncLevel"] = level ?? (works ? "FullyInSync" : "RemoteNotInSync");
        if (!works || level is not null) return;
        back!["properties"]!["peeringState"] = "Connected";
        back["properties"]!["peeringSyncLevel"] = "FullyInSync";
    }

    private IEnumerable<JsonObject> Peerings(string networkId) =>
        (Find(networkId)?["properties"]?["virtualNetworkPeerings"] as JsonArray ?? []).OfType<JsonObject>();

    private static bool LeadsTo(JsonObject peering, string networkId) =>
        string.Equals(peering["properties"]?["remoteVirtualNetwork"]?["id"]?.GetValue<string>(), networkId, StringComparison.OrdinalIgnoreCase);

    private void Drop(string id)
    {
        if (Split(id) is var (parent, type, name) && Embedded.Contains(type) && Child(parent, type, name) is { } child)
        {
            ((JsonArray)child.Parent!).Remove(child);
            Find(parent)!["etag"] = NewTag();
            if (type.Equals("virtualNetworkPeerings", StringComparison.OrdinalIgnoreCase))
                foreach (var back in Peerings(child["properties"]?["remoteVirtualNetwork"]?["id"]?.GetValue<string>() ?? "").Where(p => LeadsTo(p, parent)))
                    back["properties"]!["peeringState"] = "Disconnected";
            return;
        }

        // Azure deletes the parts of a machine that are set to go with it.
        var parts = new List<string>();
        if (TypeOf(id).Equals("Microsoft.Compute/virtualMachines", StringComparison.OrdinalIgnoreCase) && Find(id) is { } machine)
            CollectParts(machine, parts);

        foreach (var key in _resources.Keys.Where(k => k.Equals(id, StringComparison.OrdinalIgnoreCase)
            || k.StartsWith(id + "/", StringComparison.OrdinalIgnoreCase)).ToList()) _resources.Remove(key);
        foreach (var part in parts) _resources.Remove(part);
        _power.Remove(id);

        foreach (var (key, resource) in _resources)
        {
            foreach (var gone in parts.Append(id)) Forget(resource, gone, TypeOf(key));
            foreach (var peering in (resource["properties"]?["virtualNetworkPeerings"] as JsonArray ?? []).OfType<JsonObject>().Where(p => LeadsTo(p, id)))
                peering["properties"]!["peeringState"] = "Disconnected";
        }
    }

    /// <summary>What Azure writes into a resource about others that use it. It does not keep them, and goes with them.</summary>
    private static bool IsBackReference(string type, string name) => type.ToLowerInvariant() switch
    {
        "microsoft.network/publicipaddresses" => name is "ipConfiguration" or "natGateway",
        "microsoft.network/virtualnetworks" => name is "ipConfigurations",
        _ => name is "virtualMachine" or "managedBy" or "backendIPConfiguration",
    };

    private static void Forget(JsonNode? node, string id, string type)
    {
        if (node is JsonArray list)
        {
            // An entry with nothing but an id is a back reference too: the addresses in a subnet.
            foreach (var item in list.OfType<JsonObject>().Where(i => i.Count == 1 && i.ContainsKey("id") && Refers(i, id, "")).ToList()) list.Remove(item);
            foreach (var item in list) Forget(item, id, type);
        }

        if (node is not JsonObject fields) return;
        foreach (var name in fields.Select(f => f.Key).Where(n => IsBackReference(type, n) && fields[n] is JsonObject or JsonValue && Refers(fields[n], id, "")).ToList()) fields.Remove(name);
        foreach (var (_, value) in fields) Forget(value, id, type);
    }

    private static void CollectParts(JsonNode? node, List<string> parts)
    {
        if (node is JsonArray list) foreach (var item in list) CollectParts(item, parts);
        if (node is not JsonObject fields) return;

        if ((fields["deleteOption"] ?? fields["properties"]?["deleteOption"])?.GetValue<string>() == "Delete"
            && (fields["managedDisk"]?["id"] ?? fields["id"])?.GetValue<string>() is { } id) parts.Add(id);
        foreach (var (_, value) in fields) CollectParts(value, parts);
    }

    /// <summary>The first resource that refers to this one, not counting what is deleted with it.</summary>
    private string? UserOf(string id)
    {
        var type = TypeOf(id);
        if (type.Length == 0) return null; // a resource group takes everything with it
        if (type.Equals("Microsoft.Compute/virtualMachines", StringComparison.OrdinalIgnoreCase)) return null;

        // Only a machine holds on to these. All others that name them just say who uses what.
        var onlyMachines = type.Equals("Microsoft.Compute/disks", StringComparison.OrdinalIgnoreCase) || type.Equals("Microsoft.Network/networkInterfaces", StringComparison.OrdinalIgnoreCase);

        foreach (var (key, resource) in _resources)
        {
            if (onlyMachines && !TypeOf(key).Equals("Microsoft.Compute/virtualMachines", StringComparison.OrdinalIgnoreCase)) continue;
            if (key.Equals(id, StringComparison.OrdinalIgnoreCase) || key.StartsWith(id + "/", StringComparison.OrdinalIgnoreCase)) continue;
            // Azure allows deleting a network that others are peered or linked with.
            if (TypeOf(key).EndsWith("/virtualNetworkLinks", StringComparison.OrdinalIgnoreCase)) continue;
            if (Refers(resource, id, TypeOf(key), isRoot: true)) return key;
        }
        return null;
    }

    /// <param name="type">The type of the resource, to leave out what it only says about its users.</param>
    private static bool Refers(JsonNode? node, string id, string type, bool isRoot = false) => node switch
    {
        JsonArray list => list.Any(i => Refers(i, id, type)),
        JsonObject fields => fields.Any(f =>
            !(isRoot && f.Key == "id") && f.Key != "virtualNetworkPeerings"
            && !(f.Key == "id" && fields.ContainsKey("etag")) // an embedded child's own id
            && !(type.Length > 0 && IsBackReference(type, f.Key))
            && Refers(f.Value, id, type)),
        JsonValue value when value.TryGetValue(out string? text) =>
            text.Equals(id, StringComparison.OrdinalIgnoreCase) || text.StartsWith(id + "/", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static string InUseCode(string id) => TypeOf(id).Split('/')[^1].ToLowerInvariant() switch
    {
        "subnets" or "virtualnetworks" => "InUseSubnetCannotBeDeleted",
        "networksecuritygroups" => "InUseNetworkSecurityGroupCannotBeDeleted",
        "routetables" => "InUseRouteTableCannotBeDeleted",
        "publicipaddresses" => "PublicIPAddressCannotBeDeleted",
        "networkinterfaces" => "NicInUse",
        _ => "OperationNotAllowed",
    };

    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (name, value) in patch)
        {
            if (value is null) target.Remove(name);
            else if (value is JsonObject changes && target[name] is JsonObject current) Merge(current, changes);
            else target[name] = value.DeepClone();
        }
    }

    /// <summary>"Microsoft.Network/virtualNetworks/subnets", or empty for a resource group.</summary>
    private static string TypeOf(string id)
    {
        var start = id.LastIndexOf("/providers/", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return "";
        var parts = id[(start + "/providers/".Length)..].Split('/');
        return string.Join('/', parts.Where((_, i) => i == 0 || i % 2 == 1));
    }

    private string NewTag() => $"W/\"{++_version}\"";

    // ---- Answers ----

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Refuse(HttpStatusCode status, string code, string message) =>
        Json(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString(), status);

    private static HttpResponseMessage Missing(string path) =>
        Refuse(HttpStatusCode.NotFound, "ResourceNotFound", $"The resource '{path}' was not found.");

    [GeneratedRegex(@"/operations/(\d+)$")]
    private static partial Regex OperationPath();

    [GeneratedRegex(@"^/subscriptions/[^/]+/providers/([^/]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ProviderPath();

    [GeneratedRegex(@"^/subscriptions/[^/]+/resourceGroups/([^/]+)(?=/)", RegexOptions.IgnoreCase)]
    private static partial Regex GroupPath();

    /// <summary>A path that ends in a type: the names and types after the provider alternate, so their count is odd.</summary>
    [GeneratedRegex(@"^(/subscriptions/[^/]+(?:/resourceGroups/[^/]+)?)/providers/([^/]+/[^/]+(?:/[^/]+/[^/]+)*)$", RegexOptions.IgnoreCase)]
    private static partial Regex ListPath();

    [GeneratedRegex(@"tagName eq '([^']+)' and tagValue eq '([^']*)'", RegexOptions.IgnoreCase)]
    private static partial Regex TagFilter();
}
