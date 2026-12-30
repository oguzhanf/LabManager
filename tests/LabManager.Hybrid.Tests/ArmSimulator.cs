using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.ResourceManager;
using LabManager.Azure;
using LabManager.Azure.Tests;

namespace LabManager.Hybrid.Tests;

/// <summary>A signed-in session whose client is a real <see cref="ArmClient"/> that talks to an <see cref="ArmSimulator"/>.</summary>
internal sealed class SimulatedAzure : IAzureSession
{
    public const string SubscriptionId = FakeAzureSession.SubscriptionId;
    public const string Group = "rg-hub";
    public const string Region = "westeurope";

    private readonly Lazy<ArmClient> _client;

    public SimulatedAzure() => _client = new(() => new ArmClient(new FakeCredential(), SubscriptionId, new ArmClientOptions
    {
        Transport = new HttpClientTransport(new HttpClient(Arm)),
        Retry = { MaxRetries = 0 },
    }));

    public ArmSimulator Arm { get; } = new();
    public AzureSessionInfo Current { get; set; } = FakeAzureSession.SignedInInfo;
    public event EventHandler? Changed { add { } remove { } }
    public ArmClient GetArmClient() => Current.IsSignedIn ? _client.Value : throw new AzureNotSignedInException(Current);

    /// <summary>What <see cref="TryRestoreAsync"/> brings back, or null when no sign-in is saved.</summary>
    public AzureSessionInfo? Saved { get; set; }

    public Task<bool> TryRestoreAsync(CancellationToken cancellationToken = default)
    {
        if (!Current.IsSignedIn && Saved is { } saved) Current = saved;
        return Task.FromResult(Current.IsSignedIn);
    }

    public static string Id(string type, string name) =>
        $"/subscriptions/{SubscriptionId}/resourceGroups/{Group}/providers/Microsoft.Network/{type}/{name}";

    private sealed class FakeCredential : TokenCredential
    {
        private static readonly AccessToken Token = new("not-a-real-token", DateTimeOffset.MaxValue);
        public override AccessToken GetToken(TokenRequestContext context, CancellationToken ct) => Token;
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken ct) => new(Token);
    }
}

/// <summary>
/// Azure Resource Manager for networks, in memory. It keeps what is sent to it and enforces the rules of Azure that a
/// plan can break: a virtual network loses the subnets that an update leaves out, nothing in use can be deleted,
/// and a gateway of a retired size refuses changes.
/// </summary>
internal sealed class ArmSimulator : HttpMessageHandler
{
    private const string Host = "https://management.azure.com";

    /// <summary>What Azure no longer creates or changes.</summary>
    private static readonly string[] RetiredSizes = ["VpnGw1", "VpnGw2", "VpnGw3", "VpnGw4", "VpnGw5", "Standard", "HighPerformance"];

    private readonly Dictionary<string, JsonObject> _resources = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Work that is still going on: how many more looks it takes, and what happens at the end.</summary>
    private readonly Dictionary<string, (int Looks, Action Finish)> _running = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, (string Status, string? Error)> _operations = [];
    private int _version;
    private int _addresses;

    /// <summary>Every change that was asked for: "PUT virtualNetworkGateways/vpngw-lab1". Reads are not in it.</summary>
    public List<string> Changes { get; } = [];

    /// <summary>The bodies of all requests, to check that no key was sent where it does not belong.</summary>
    public List<(string Path, string Body)> Bodies { get; } = [];

    /// <summary>The shared key of each connection.</summary>
    public Dictionary<string, string> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How often Azure answers "Updating" before a slow change is complete.</summary>
    public int Looks { get; set; } = 2;

    /// <summary>Changes that Azure accepts and then cannot complete, by the end of the id.</summary>
    public Dictionary<string, string> FailLater { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Requests that are refused at once, by a part of "METHOD path".</summary>
    public Dictionary<string, (HttpStatusCode Status, string Code, string Message)> Refuse { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Runs before each request, for a change that someone else makes in between.</summary>
    public Action<string>? BeforeRequest { get; set; }

    /// <summary>What a script in an Azure machine writes. Gets the machine's name and the script.</summary>
    public Func<string, string, string> RunCommand { get; set; } = (_, _) => "";

    /// <summary>The Data parameter of the script that is running in an Azure machine.</summary>
    public string LastRunCommandData { get; private set; } = "";

    /// <summary>The permissions of the account.</summary>
    public JsonArray Permissions { get; set; } = [new JsonObject { ["actions"] = new JsonArray("*"), ["notActions"] = new JsonArray() }];

    /// <summary>The resource as it is now, or null.</summary>
    public JsonObject? this[string id] => _resources.GetValueOrDefault(id);

    public IEnumerable<string> Ids => _resources.Keys;

    /// <summary>Puts a complete resource in place without any rules.</summary>
    public JsonObject Add(string type, string name, string json)
    {
        var id = type.Contains('.')
            ? $"/subscriptions/{SimulatedAzure.SubscriptionId}/resourceGroups/{SimulatedAzure.Group}/providers/{type}/{name}"
            : SimulatedAzure.Id(type, name);
        var resource = JsonNode.Parse(json)!.AsObject();
        Complete(id, resource);
        _resources[id] = resource;
        return resource;
    }

    /// <summary>Someone deletes a resource outside of the app.</summary>
    public void Remove(string id) => _resources.Remove(id);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(Send(request, ct));

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_resources)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath).TrimEnd('/');
            var body = request.Content is null ? "" : new StreamReader(request.Content.ReadAsStream(ct)).ReadToEnd();
            if (body.Length > 0) Bodies.Add((path, body));

            BeforeRequest?.Invoke($"{request.Method} {path}");

            var response = Answer(request, path, body.Length > 0 ? JsonNode.Parse(body) as JsonObject : null);
            response.RequestMessage = request;
            return response;
        }
    }

    private HttpResponseMessage Answer(HttpRequestMessage request, string path, JsonObject? body)
    {
        var method = request.Method.Method;

        foreach (var (part, refusal) in Refuse)
            if ($"{method} {path}".Contains(part, StringComparison.OrdinalIgnoreCase))
                return Error(refusal.Status, refusal.Code, refusal.Message);

        if (path.Contains("/operations/")) return AnswerOperation(path);
        if (path.EndsWith("/providers/Microsoft.Authorization/permissions", StringComparison.OrdinalIgnoreCase))
            return Json(new JsonObject { ["value"] = Permissions.DeepClone() });
        if (path.EndsWith("/providers/Microsoft.Resources/tags/default", StringComparison.OrdinalIgnoreCase))
            return MergeTags(path[..path.IndexOf("/providers/Microsoft.Resources/", StringComparison.OrdinalIgnoreCase)], body!);
        if (method == "GET" && TryList(request.RequestUri!, path) is { } list) return list;

        // Everything after the eight parts of a resource id is something inside that resource.
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var id = "/" + string.Join('/', parts.Take(8));
        var inside = parts.Skip(8).ToArray();

        if (inside.Length > 0) return AnswerInside(method, id, inside, body, request);

        switch (method)
        {
            case "GET":
                Look(id);
                return _resources.TryGetValue(id, out var found) ? Json(found) : NotFound(id);
            case "PUT":
                Changes.Add($"PUT {parts[6]}/{parts[7]}");
                return Put(id, body!, request);
            case "DELETE":
                Changes.Add($"DELETE {parts[6]}/{parts[7]}");
                return Delete(id);
            default:
                return Error(HttpStatusCode.MethodNotAllowed, "MethodNotAllowed", method);
        }
    }

    // --- Whole resources ------------------------------------------------------------

    private HttpResponseMessage Put(string id, JsonObject body, HttpRequestMessage request)
    {
        var existing = _resources.GetValueOrDefault(id);
        if (Precondition(existing, request) is { } changed) return changed;

        var type = id.Split('/')[^2];
        if (FindProblem(id, type, existing, body) is { } problem)
            return Error(HttpStatusCode.BadRequest, problem.Code, problem.Message);

        if (type == "connections" && (string?)body["properties"]?["sharedKey"] is { } key)
        {
            Keys[id] = key;
            body["properties"]!.AsObject().Remove("sharedKey");
        }

        if (existing?["tags"] is { } tags && body["tags"] is null) body["tags"] = tags.DeepClone();
        Complete(id, body);
        _resources[id] = body;

        if (type == "publicIPAddresses" && body["properties"]!["ipAddress"] is null)
            body["properties"]!["ipAddress"] = $"203.0.113.{100 + _addresses++}";

        if (type == "virtualNetworkGateways") Occupy(id, body);
        if (type == "connections") body["properties"]!["connectionStatus"] ??= "Unknown";

        return type == "virtualNetworkGateways"
            ? Start(id, "Updating", existing is null ? HttpStatusCode.Created : HttpStatusCode.OK, () => body["properties"]!["provisioningState"] = "Succeeded")
            : Json(body, existing is null ? HttpStatusCode.Created : HttpStatusCode.OK);
    }

    private (string Code, string Message)? FindProblem(string id, string type, JsonObject? existing, JsonObject body)
    {
        var properties = body["properties"] as JsonObject ?? [];

        switch (type)
        {
            case "virtualNetworks":
                var kept = (properties["subnets"] as JsonArray ?? []).Select(s => (string?)s!["name"]).ToList();
                var lost = (existing?["properties"]?["subnets"] as JsonArray ?? [])
                    .FirstOrDefault(s => !kept.Contains((string?)s!["name"]) && s["properties"]?["ipConfigurations"] is JsonArray { Count: > 0 });
                return lost is null ? null : ("InUseSubnetCannotBeDeleted", $"Subnet {lost["name"]} is in use and cannot be deleted.");

            case "virtualNetworkGateways":
                var size = SizeOf(body);
                var current = SizeOf(existing);
                if (existing is null && RetiredSizes.Contains(size))
                    return ("NonAzSkusNotAllowedForVPNGateway", $"VpnGw1-5 non-AZ SKUs are no longer supported for VPN gateways. {size}");
                if (current is not null && RetiredSizes.Contains(current) && size != current + "AZ")
                    return ("GatewaySkuRetired", "The gateway has a retired SKU and cannot be changed until it is migrated.");
                if (current == "Basic" && size != "Basic") return ("GatewaySkuChangeNotAllowed", "A Basic gateway cannot be resized.");
                return null;

            case "localNetworkGateways":
                return Connections().Any(c => Same(c["properties"]?["localNetworkGateway2"]?["id"], id) && IsRetired(GatewayOf(c)))
                    ? ("GatewaySkuRetired", "The gateway has a retired SKU and its connections cannot be changed until it is migrated.")
                    : null;

            case "connections":
                var gateway = GatewayOf(body);
                if (gateway is null) return ("ResourceNotFound", "The gateway of the connection does not exist.");
                if ((string?)gateway["properties"]!["provisioningState"] != "Succeeded")
                    return ("AnotherOperationInProgress", "The gateway is still being changed.");
                if (IsRetired(gateway)) return ("GatewaySkuRetired", "The gateway has a retired SKU and cannot be changed until it is migrated.");
                if (!_resources.ContainsKey((string?)properties["localNetworkGateway2"]?["id"] ?? ""))
                    return ("InvalidResourceReference", "The local network gateway of the connection does not exist.");
                if (SizeOf(gateway) == "Basic" && properties["ipsecPolicies"] is JsonArray { Count: > 0 })
                    return ("CustomIpsecPolicyNotSupported", "Custom IPsec policies are not supported on the Basic SKU.");
                return null;

            default:
                return null;
        }
    }

    private HttpResponseMessage Delete(string id)
    {
        if (!_resources.TryGetValue(id, out var resource)) return new HttpResponseMessage(HttpStatusCode.NoContent);

        var users = _resources.Values.Where(r => !Same(r["id"], id) && References(r, id)).Select(r => (string)r["name"]!).ToList();
        if (users.Count > 0 && id.Split('/')[^2] is not ("virtualNetworks" or "connections"))
            return Error(HttpStatusCode.BadRequest, "InUse", $"{resource["name"]} is used by {string.Join(", ", users)}.");

        return Start(id, "Deleting", HttpStatusCode.Accepted, () =>
        {
            _resources.Remove(id);
            Release(id);
        });
    }

    // --- Parts of resources -----------------------------------------------------------

    private HttpResponseMessage AnswerInside(string method, string id, string[] inside, JsonObject? body, HttpRequestMessage request)
    {
        if (!_resources.TryGetValue(id, out var resource)) return NotFound(id);
        var name = $"{id.Split('/')[^2]}/{resource["name"]}/{string.Join('/', inside)}";
        if (method != "GET") Changes.Add($"{method} {name}");

        switch (inside[0].ToLowerInvariant())
        {
            case "sharedkey" when method == "GET":
                return Json(new JsonObject { ["value"] = Keys.GetValueOrDefault(id, "") });
            case "sharedkey" when method == "PUT":
                if (IsRetired(GatewayOf(resource)))
                    return Error(HttpStatusCode.BadRequest, "GatewaySkuRetired", "The gateway has a retired SKU and cannot be changed until it is migrated.");
                Keys[id] = (string)body!["value"]!;
                return Json(new JsonObject { ["value"] = Keys[id] });

            case "connections":
                return Json(new JsonObject
                {
                    ["value"] = new JsonArray([.. Connections()
                        .Where(c => Same(c["properties"]?["virtualNetworkGateway1"]?["id"], id)).Select(c => c.DeepClone())]),
                });

            case "preparemigration": return Migrate(id, resource, "Prepare", () => { });
            case "executemigration":
                return Migrate(id, resource, "Execute", () =>
                {
                    resource["properties"]!["sku"] = new JsonObject { ["name"] = $"{SizeOf(resource)}AZ", ["tier"] = $"{SizeOf(resource)}AZ" };
                    var publicIp = _resources[(string)resource["properties"]!["ipConfigurations"]![0]!["properties"]!["publicIPAddress"]!["id"]!];
                    publicIp["sku"] = new JsonObject { ["name"] = "Standard", ["tier"] = "Regional" };
                });
            case "commitmigration": return Migrate(id, resource, "Commit", () => { });

            case "instanceview":
                return Json(new JsonObject
                {
                    ["statuses"] = new JsonArray(new JsonObject { ["code"] = "PowerState/x", ["displayStatus"] = (string?)resource["properties"]!["powerState"] ?? "VM running" }),
                });

            case "runcommand" when resource["properties"]!["powerState"] is not null:
                return Error(HttpStatusCode.Conflict, "OperationNotAllowed", "The operation requires the VM to be running (or set to run).");

            case "runcommand":
                var script = string.Join('\n', (body!["script"] as JsonArray ?? []).Select(l => (string?)l));
                LastRunCommandData = (string?)(body["parameters"] as JsonArray)?.FirstOrDefault()?["value"] ?? "";
                return Json(new JsonObject
                {
                    ["value"] = new JsonArray(
                        new JsonObject { ["code"] = "ComponentStatus/StdOut/succeeded", ["message"] = RunCommand((string)resource["name"]!, script) },
                        new JsonObject { ["code"] = "ComponentStatus/StdErr/succeeded", ["message"] = "" }),
                });

            case "subnets" or "routes" or "securityrules" when inside.Length == 2:
                return AnswerChild(method, resource, inside, body, request);

            default:
                return Error(HttpStatusCode.NotFound, "NotFound", $"The simulator does not know {name}.");
        }
    }

    private HttpResponseMessage AnswerChild(string method, JsonObject parent, string[] inside, JsonObject? body, HttpRequestMessage request)
    {
        var list = inside[0].ToLowerInvariant() switch { "subnets" => "subnets", "routes" => "routes", _ => "securityRules" };
        var children = parent["properties"]![list] as JsonArray;
        if (children is null) parent["properties"]![list] = children = [];

        var id = $"{parent["id"]}/{inside[0]}/{inside[1]}";
        var existing = children.FirstOrDefault(c => string.Equals((string?)c!["name"], inside[1], StringComparison.OrdinalIgnoreCase)) as JsonObject;

        switch (method)
        {
            case "GET":
                return existing is null ? NotFound(id) : Json(existing);

            case "PUT":
                if (Precondition(existing, request) is { } changed) return changed;
                Complete(id, body!);
                if (existing?["properties"]?["ipConfigurations"] is { } used) body!["properties"]!["ipConfigurations"] ??= used.DeepClone();
                if (existing is not null) children.Remove(existing);
                children.Add(body);
                parent["etag"] = NextVersion();
                return Json(body!, existing is null ? HttpStatusCode.Created : HttpStatusCode.OK);

            case "DELETE":
                if (existing is null) return new HttpResponseMessage(HttpStatusCode.NoContent);
                if (existing["properties"]?["ipConfigurations"] is JsonArray { Count: > 0 })
                    return Error(HttpStatusCode.BadRequest, "InUseSubnetCannotBeDeleted", $"Subnet {inside[1]} is in use.");
                children.Remove(existing);
                parent["etag"] = NextVersion();
                return new HttpResponseMessage(HttpStatusCode.OK);

            default:
                return Error(HttpStatusCode.MethodNotAllowed, "MethodNotAllowed", method);
        }
    }

    private HttpResponseMessage Migrate(string id, JsonObject gateway, string phase, Action change)
    {
        var status = new JsonObject { ["phase"] = phase, ["state"] = "InProgress" };
        gateway["properties"]!["virtualNetworkGatewayMigrationStatus"] = status;

        var response = Start(id, "Updating", HttpStatusCode.Accepted, () =>
        {
            change();
            status["phase"] = $"{phase}Succeeded";
            status["state"] = "Succeeded";
            gateway["properties"]!["provisioningState"] = "Succeeded";
        });

        // The real migration only gives a Location.
        var operation = response.Headers.GetValues("Azure-AsyncOperation").Single();
        response.Headers.Remove("Azure-AsyncOperation");
        response.Headers.Add("Location", operation.Replace("/operations/", "/operations/results-"));
        return response;
    }

    private HttpResponseMessage MergeTags(string id, JsonObject body)
    {
        if (!_resources.TryGetValue(id, out var resource)) return NotFound(id);
        Changes.Add($"PATCH {id.Split('/')[^2]}/{resource["name"]}/tags");

        var tags = resource["tags"] as JsonObject;
        if (tags is null) resource["tags"] = tags = [];

        foreach (var (name, value) in body["properties"]!["tags"]!.AsObject())
            if ((string?)body["operation"] == "Delete") tags.Remove(name);
            else tags[name] = value!.DeepClone();

        return Json(new JsonObject
        {
            ["id"] = $"{id}/providers/Microsoft.Resources/tags/default",
            ["name"] = "default",
            ["type"] = "Microsoft.Resources/tags",
            ["properties"] = new JsonObject { ["tags"] = tags.DeepClone() },
        });
    }

    private HttpResponseMessage? TryList(Uri uri, string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        Func<string, bool>? isWanted = null;

        if (parts.Length == 3 && parts[2] == "resources")
        {
            var filter = Uri.UnescapeDataString(uri.Query);
            isWanted = id => filter.Contains($"'{TypeOf(id)}'", StringComparison.OrdinalIgnoreCase);
        }
        else if (parts.Length == 5 && parts[2].Equals("providers", StringComparison.OrdinalIgnoreCase))
        {
            isWanted = id => TypeOf(id).Equals($"{parts[3]}/{parts[4]}", StringComparison.OrdinalIgnoreCase);
        }

        return isWanted is null ? null : Json(new JsonObject
        {
            ["value"] = new JsonArray([.. _resources.Where(r => isWanted(r.Key)).Select(r => r.Value.DeepClone())]),
        });
    }

    // --- Slow changes ----------------------------------------------------------------------

    private HttpResponseMessage Start(string id, string state, HttpStatusCode status, Action finish)
    {
        var resource = _resources[id];
        resource["properties"]!["provisioningState"] = state;
        var operation = $"op-{_operations.Count + 1}";
        _operations[operation] = ("InProgress", null);

        _running[id] = (Looks, () =>
        {
            if (FailLater.FirstOrDefault(f => id.EndsWith(f.Key, StringComparison.OrdinalIgnoreCase)) is { Value: { } error })
            {
                resource["properties"]!["provisioningState"] = "Failed";
                _operations[operation] = ("Failed", error);
                return;
            }

            finish();
            _operations[operation] = ("Succeeded", null);
        });
        _operationOf[operation] = id;

        var response = Json(resource, status);
        response.Headers.Add("Azure-AsyncOperation",
            $"{Host}/subscriptions/{SimulatedAzure.SubscriptionId}/providers/Microsoft.Network/locations/{SimulatedAzure.Region}/operations/{operation}");
        return response;
    }

    private readonly Dictionary<string, string> _operationOf = [];

    /// <summary>Every look at a resource or at its operation brings the running change closer to its end.</summary>
    private void Look(string id)
    {
        if (!_running.TryGetValue(id, out var work)) return;

        if (work.Looks > 0)
        {
            _running[id] = (work.Looks - 1, work.Finish);
            return;
        }

        _running.Remove(id);
        work.Finish();
    }

    private HttpResponseMessage AnswerOperation(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var isResult = name.StartsWith("results-", StringComparison.Ordinal);
        if (isResult) name = name["results-".Length..];

        Look(_operationOf[name]);
        var (status, error) = _operations[name];

        if (isResult)
            return status == "InProgress" ? Json([], HttpStatusCode.Accepted, withLocation: path)
                : error is null ? Json([])
                : Error(HttpStatusCode.BadRequest, "OperationFailed", error);

        var body = new JsonObject { ["status"] = status };
        if (error is not null) body["error"] = new JsonObject { ["code"] = "OperationFailed", ["message"] = error };
        return Json(body);
    }

    // --- Relations between resources -----------------------------------------------------------

    /// <summary>A gateway takes an address in its subnet and its public IP.</summary>
    private void Occupy(string id, JsonObject gateway)
    {
        foreach (var configuration in gateway["properties"]!["ipConfigurations"]!.AsArray().OfType<JsonObject>())
        {
            configuration["id"] ??= $"{id}/ipConfigurations/{configuration["name"]}";
            var self = new JsonObject { ["id"] = (string)configuration["id"]! };

            var subnetId = (string)configuration["properties"]!["subnet"]!["id"]!;
            if (FindSubnet(subnetId) is { } subnet)
            {
                var used = subnet["properties"]!["ipConfigurations"] as JsonArray;
                if (used is null) subnet["properties"]!["ipConfigurations"] = used = [];
                if (!used.Any(u => Same(u!["id"], (string)self["id"]!))) used.Add(self.DeepClone());
            }

            if ((string?)configuration["properties"]!["publicIPAddress"]?["id"] is { } ip && _resources.TryGetValue(ip, out var publicIp))
                publicIp["properties"]!["ipConfiguration"] = self;
        }
    }

    private void Release(string id)
    {
        foreach (var resource in _resources.Values)
        {
            if (((string?)resource["properties"]?["ipConfiguration"]?["id"])?.StartsWith(id, StringComparison.OrdinalIgnoreCase) == true)
                resource["properties"]!.AsObject().Remove("ipConfiguration");

            foreach (var subnet in resource["properties"]?["subnets"] as JsonArray ?? [])
                if (subnet!["properties"]?["ipConfigurations"] is JsonArray used)
                    foreach (var gone in used.Where(u => ((string)u!["id"]!).StartsWith(id, StringComparison.OrdinalIgnoreCase)).ToList())
                        used.Remove(gone);
        }
    }

    private JsonObject? FindSubnet(string id)
    {
        var at = id.IndexOf("/subnets/", StringComparison.OrdinalIgnoreCase);
        return at < 0 || !_resources.TryGetValue(id[..at], out var network) ? null
            : network["properties"]!["subnets"]!.AsArray().FirstOrDefault(s => Same(s!["name"], id[(at + 9)..])) as JsonObject;
    }

    private IEnumerable<JsonObject> Connections() => _resources.Where(r => TypeOf(r.Key).EndsWith("/connections")).Select(r => r.Value);

    private JsonObject? GatewayOf(JsonObject connection) =>
        _resources.GetValueOrDefault((string?)connection["properties"]?["virtualNetworkGateway1"]?["id"] ?? "");

    /// <summary>Unlike a public IP, a gateway has its SKU among its properties.</summary>
    private static string? SizeOf(JsonObject? gateway) => (string?)gateway?["properties"]?["sku"]?["name"];

    private static bool IsRetired(JsonObject? gateway) => RetiredSizes.Contains(SizeOf(gateway));

    private static bool References(JsonNode? node, string id) => node switch
    {
        JsonObject obj => obj.Any(p => p.Key == "id" ? Same(p.Value, id) : References(p.Value, id)),
        JsonArray array => array.Any(i => References(i, id)),
        _ => false,
    };

    // --- Plumbing ---------------------------------------------------------------------------------

    private HttpResponseMessage? Precondition(JsonObject? existing, HttpRequestMessage request) =>
        request.Headers.TryGetValues("If-Match", out var wanted) && existing is not null && wanted.Single() != (string?)existing["etag"]
            ? Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed", "Etag provided in if-match header does not match.")
            : null;

    private void Complete(string id, JsonObject resource)
    {
        resource["id"] = id;
        resource["name"] = id.Split('/')[^1];
        resource["type"] = TypeOf(id);
        resource["etag"] = NextVersion();
        if (resource["properties"] is null) resource["properties"] = new JsonObject();
        resource["properties"]!["provisioningState"] ??= "Succeeded";

        // A resource inside another one has its own id, whether it was sent with the parent or alone.
        foreach (var list in new[] { "subnets", "routes", "securityRules" })
            foreach (var child in resource["properties"]![list] as JsonArray ?? [])
                child!["id"] ??= $"{id}/{list}/{child["name"]}";
    }

    private string NextVersion() => $"W/\"{++_version}\"";

    private static string TypeOf(string id)
    {
        var parts = id.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 8 ? "" : parts.Length == 8 ? $"{parts[5]}/{parts[6]}" : $"{parts[5]}/{parts[6]}/{parts[8]}";
    }

    private static bool Same(JsonNode? node, string id) => string.Equals((string?)node, id, StringComparison.OrdinalIgnoreCase);

    private static HttpResponseMessage NotFound(string id) =>
        Error(HttpStatusCode.NotFound, "ResourceNotFound", $"The Resource '{id}' was not found.");

    private static HttpResponseMessage Error(HttpStatusCode status, string code, string message) =>
        Json(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }, status);

    private static HttpResponseMessage Json(JsonObject body, HttpStatusCode status = HttpStatusCode.OK, string? withLocation = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        response.Headers.Add("Retry-After", "0");
        if (withLocation is not null) response.Headers.Add("Location", Host + withLocation);
        return response;
    }
}
