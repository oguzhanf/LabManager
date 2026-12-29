using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.ResourceManager;

namespace LabManager.Azure.Arm;

/// <summary>Azure refused a request or could not finish it. The message is ready to show.</summary>
/// <param name="status">The HTTP status, or 0 when nothing answered.</param>
/// <param name="code">Azure's own code: "InUseSubnetCannotBeDeleted".</param>
public sealed class ArmException(int status, string code, string message, Exception? inner = null) : InvalidOperationException(message, inner)
{
    public int Status { get; } = status;
    public string Code { get; } = code;

    /// <summary>The account may not do this.</summary>
    public bool IsForbidden => Status == 403;

    /// <summary>Somebody changed the resource after it was read.</summary>
    internal bool IsOverwrite => Status == 412;

    /// <summary>Another change to the same resource has to finish first.</summary>
    internal bool IsBusy => Code is "AnotherOperationInProgress" or "RetryableError" or "ReferencedResourceNotProvisioned";
}

/// <summary>
/// Requests to Azure Resource Manager in plain JSON, over the client of the session: its sign-in, its retries and
/// its connection. It adds what every request needs: the API version of the type, following a list to its end, and
/// waiting until Azure has finished.
/// </summary>
public sealed class ArmApi
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    /// <summary>How long another change to the same resource may take before this one gives up.</summary>
    private static readonly TimeSpan BusyLimit = TimeSpan.FromMinutes(10);

    private readonly PipelineAccess _access;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;
    private readonly Dictionary<string, string> _foundVersions = new(StringComparer.OrdinalIgnoreCase);

    public ArmApi(ArmClient client) : this(client, Task.Delay) { }

    /// <param name="wait">Waits between two questions. Tests do not.</param>
    internal ArmApi(ArmClient client, Func<TimeSpan, CancellationToken, Task> wait)
    {
        _access = new PipelineAccess(client);
        _wait = wait;
    }

    /// <summary>The client gives its pipeline only to classes derived from the SDK's resource.</summary>
    private sealed class PipelineAccess(ArmClient client) : ArmResource(client, ResourceIdentifier.Root)
    {
        public HttpPipeline Http => Pipeline;
        public Uri Address => Endpoint;
    }

    private sealed record Reply(int Status, JsonNode? Body, string? Operation, string? Location, TimeSpan? RetryAfter);

    // ---- Reading ----

    /// <returns>The resource, or null when it does not exist.</returns>
    public async Task<JsonObject?> GetAsync(string resourceId, CancellationToken cancellationToken = default, string suffix = "", string query = "")
    {
        var version = await VersionAsync(resourceId, cancellationToken);
        var reply = await SendAsync(RequestMethod.Get, Address(resourceId + suffix, version, query), null, null, cancellationToken, missingIsFine: true);
        return reply.Body as JsonObject;
    }

    /// <summary>Something that is not a resource with a type of its own, such as an image. Null when it does not exist.</summary>
    internal async Task<JsonObject?> ReadAsync(string path, string apiVersion, CancellationToken cancellationToken = default) =>
        (await SendAsync(RequestMethod.Get, Address(path, apiVersion, ""), null, null, cancellationToken, missingIsFine: true)).Body as JsonObject;

    /// <summary>Every item of a list, across all its pages.</summary>
    /// <param name="path">"/subscriptions/.../providers/Microsoft.Network/virtualNetworks"</param>
    /// <param name="query">More query parameters: "$filter=..."</param>
    public async Task<IReadOnlyList<JsonObject>> ListAsync(string path, string apiVersion, CancellationToken cancellationToken = default, string query = "")
    {
        var items = new List<JsonObject>();
        Uri? next = Address(path, apiVersion, query);

        while (next is not null)
        {
            var reply = await SendAsync(RequestMethod.Get, next, null, null, cancellationToken);
            items.AddRange(reply.Body is JsonArray all ? all.OfType<JsonObject>() : reply.Body.Items("value"));
            next = reply.Body.Text("nextLink") is { Length: > 0 } link ? Trusted(link) : null;
        }

        return items;
    }

    /// <summary>Every resource of a type in the subscription.</summary>
    public Task<IReadOnlyList<JsonObject>> ListAsync(string subscriptionId, ArmType type, CancellationToken cancellationToken = default) =>
        ListAsync($"/subscriptions/{subscriptionId}/providers/{type.Type}", type.ApiVersion, cancellationToken);

    // ---- Changing ----

    /// <summary>Creates or replaces a resource and waits until Azure has finished.</summary>
    /// <param name="onlyIfUnchanged">The ETag the resource must still have.</param>
    /// <param name="query">More query parameters: "syncRemoteAddressSpace=true".</param>
    public Task PutAsync(
        string resourceId, JsonObject body, CancellationToken cancellationToken = default,
        string? onlyIfUnchanged = null, Action<string, double?>? onProgress = null, string query = "") =>
        ChangeAsync(RequestMethod.Put, resourceId, "", body, onlyIfUnchanged, onProgress, query, cancellationToken);

    /// <summary>Changes single values of a resource and waits until Azure has finished.</summary>
    public Task PatchAsync(
        string resourceId, JsonObject patch, CancellationToken cancellationToken = default,
        string? onlyIfUnchanged = null, Action<string, double?>? onProgress = null) =>
        ChangeAsync(RequestMethod.Patch, resourceId, "", patch, onlyIfUnchanged, onProgress, "", cancellationToken);

    /// <summary>Runs an action such as "deallocate" and waits until it is done.</summary>
    public Task PostAsync(
        string resourceId, string action, CancellationToken cancellationToken = default,
        JsonObject? body = null, Action<string, double?>? onProgress = null) =>
        ChangeAsync(RequestMethod.Post, resourceId, "/" + action, body, null, onProgress, "", cancellationToken);

    /// <summary>Deletes a resource and waits until it is gone. One that does not exist is fine.</summary>
    public async Task DeleteAsync(
        string resourceId, CancellationToken cancellationToken = default, Action<string, double?>? onProgress = null, string query = "")
    {
        await ChangeAsync(RequestMethod.Delete, resourceId, "", null, null, onProgress, query, cancellationToken);
        await WaitUntilGoneAsync(resourceId, cancellationToken, onProgress);
    }

    /// <summary>Waits for a change that is already running.</summary>
    /// <exception cref="ArmException">Azure could not finish it.</exception>
    public async Task WaitUntilReadyAsync(string resourceId, CancellationToken cancellationToken = default, Action<string, double?>? onProgress = null)
    {
        while (await GetAsync(resourceId, cancellationToken) is { } resource)
        {
            var state = StateOf(resource);
            if (HasFailed(state))
                throw new ArmException(200, state, $"Azure could not finish the change to '{ArmId.NameOf(resourceId)}'. Its state is {state}.");
            if (!IsChanging(state)) return;

            onProgress?.Invoke($"Azure is working: {state}", null);
            await _wait(PollInterval, cancellationToken);
        }
    }

    public async Task WaitUntilGoneAsync(string resourceId, CancellationToken cancellationToken = default, Action<string, double?>? onProgress = null)
    {
        while (await GetAsync(resourceId, cancellationToken) is not null)
        {
            onProgress?.Invoke("Azure is deleting it", null);
            await _wait(PollInterval, cancellationToken);
        }
    }

    /// <summary>Waits until a resource provider can be used in the subscription.</summary>
    public async Task WaitUntilRegisteredAsync(string providerId, CancellationToken cancellationToken = default, Action<string, double?>? onProgress = null)
    {
        while ((await GetAsync(providerId, cancellationToken)).Text("registrationState").Equals("Registering", StringComparison.OrdinalIgnoreCase))
        {
            onProgress?.Invoke("Azure is registering it", null);
            await _wait(PollInterval, cancellationToken);
        }
    }

    public static string StateOf(JsonNode resource) => resource.Text("properties.provisioningState");

    public static bool HasFailed(string provisioningState) => provisioningState is "Failed" or "Canceled";

    /// <summary>True for the states of a resource that Azure is still working on.</summary>
    public static bool IsChanging(string provisioningState) =>
        provisioningState.Length > 0 && provisioningState != "Succeeded" && !HasFailed(provisioningState);

    private async Task ChangeAsync(
        RequestMethod method, string resourceId, string suffix, JsonObject? body, string? onlyIfUnchanged,
        Action<string, double?>? onProgress, string query, CancellationToken cancellationToken)
    {
        var address = Address(resourceId + suffix, await VersionAsync(resourceId, cancellationToken), query);
        var deleting = method == RequestMethod.Delete;
        var waited = TimeSpan.Zero;

        while (true)
        {
            try
            {
                var reply = await SendAsync(method, address, body, onlyIfUnchanged, cancellationToken, missingIsFine: deleting);
                await FollowAsync(reply, onProgress, cancellationToken);
                break;
            }
            catch (ArmException ex) when (ex.IsBusy && waited < BusyLimit)
            {
                onProgress?.Invoke("Waiting for another change to finish in Azure", null);
                waited += PollInterval;
                await _wait(PollInterval, cancellationToken);
            }
        }

        if (!deleting) await WaitUntilReadyAsync(resourceId, cancellationToken, onProgress);
    }

    /// <summary>Follows a long operation to its end, in either of the two ways Azure announces one.</summary>
    private async Task FollowAsync(Reply reply, Action<string, double?>? onProgress, CancellationToken cancellationToken)
    {
        if (reply.Operation is not null)
        {
            var address = Trusted(reply.Operation);
            while (true)
            {
                await _wait(reply.RetryAfter ?? PollInterval, cancellationToken);
                reply = await SendAsync(RequestMethod.Get, address, null, null, cancellationToken);

                var status = reply.Body.Text("status");
                if (HasFailed(status)) throw Error(reply.Status, reply.Body, $"Azure stopped the operation: {status}.");
                if (status is "Succeeded" or "") return;

                var percent = reply.Body.Number("percentComplete");
                onProgress?.Invoke("Azure is working", percent is > 0 and <= 100 ? percent / 100.0 : null);
            }
        }

        while (reply is { Status: 202, Location: { } location })
        {
            onProgress?.Invoke("Azure is working", null);
            await _wait(reply.RetryAfter ?? PollInterval, cancellationToken);
            var next = await SendAsync(RequestMethod.Get, Trusted(location), null, null, cancellationToken, missingIsFine: true);
            reply = next with { Location = next.Location ?? location };
        }
    }

    // ---- Requests ----

    private Uri Address(string path, string apiVersion, string query) =>
        new(_access.Address, $"{path}?api-version={apiVersion}{(query.Length > 0 ? "&" + query : "")}");

    /// <summary>
    /// Azure answers with addresses to continue at, and each request carries the user's token. So only addresses
    /// of Azure Resource Manager itself are followed.
    /// </summary>
    private Uri Trusted(string address)
    {
        var uri = new Uri(_access.Address, address);
        var host = _access.Address.Host;
        return uri.Scheme == Uri.UriSchemeHttps && (uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase))
            ? uri
            : throw new ArmException(0, "UnexpectedAddress", $"Azure answered with an address outside {host}, so the request was stopped.");
    }

    private async Task<Reply> SendAsync(
        RequestMethod method, Uri address, JsonObject? body, string? onlyIfUnchanged, CancellationToken cancellationToken,
        bool missingIsFine = false)
    {
        using var message = _access.Http.CreateMessage();
        message.Request.Method = method;
        message.Request.Uri.Reset(address);
        message.Request.Headers.Add("Accept", "application/json");
        if (onlyIfUnchanged is not null) message.Request.Headers.Add("If-Match", onlyIfUnchanged);
        if (body is not null)
        {
            message.Request.Headers.Add("Content-Type", "application/json");
            message.Request.Content = RequestContent.Create(BinaryData.FromString(body.ToJsonString()));
        }

        try
        {
            await _access.Http.SendAsync(message, cancellationToken);
        }
        catch (Exception ex) when (ex is RequestFailedException or AggregateException)
        {
            throw new ArmException(0, "Unreachable", SignInErrors.Describe(ex), ex);
        }

        var response = message.Response;
        var json = Parse(response);
        var missing = response.Status == 404 && missingIsFine && json.Text("error.code") != "SubscriptionNotFound";
        if (response.IsError && !missing) throw Error(response.Status, json, $"Azure answered with status {response.Status}.");

        return new Reply(
            response.Status,
            missing ? null : json,
            Header(response, "Azure-AsyncOperation"),
            Header(response, "Location"),
            int.TryParse(Header(response, "Retry-After"), out var seconds) ? TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 60)) : null);
    }

    private static string? Header(Response response, string name) => response.Headers.TryGetValue(name, out var value) ? value : null;

    private static JsonNode? Parse(Response response)
    {
        if (response.ContentStream is null || response.Content.ToMemory().IsEmpty) return null;
        try { return JsonNode.Parse(response.Content.ToMemory().Span); }
        catch (JsonException) { return null; }
    }

    /// <summary>Azure often puts the useful sentence into the first detail, under a general one.</summary>
    private static ArmException Error(int status, JsonNode? json, string fallback)
    {
        var error = json.At("error") ?? json;
        var detail = error.Items("details").FirstOrDefault(d => d.Text("message").Length > 0);
        var (code, message) = (error.Text("code"), error.Text("message"));

        if (detail is not null && !message.Contains(detail.Text("message"), StringComparison.Ordinal))
        {
            message = $"{message} {detail.Text("message")}".Trim();
            if (detail.Text("code") is { Length: > 0 } inner) code = inner;
        }

        return new ArmException(status, code, message.Length > 0 ? message : fallback);
    }

    // ---- API versions ----

    /// <summary>For a type the app does not know: the newest stable version its provider offers.</summary>
    private async Task<string> VersionAsync(string resourceId, CancellationToken cancellationToken)
    {
        if (ArmTypes.Find(resourceId) is { } known) return known.ApiVersion;

        var id = new ResourceIdentifier(resourceId);
        var type = id.ResourceType;
        lock (_foundVersions) if (_foundVersions.TryGetValue(type.ToString(), out var found)) return found;

        var provider = await SendAsync(RequestMethod.Get,
            Address($"/subscriptions/{id.SubscriptionId}/providers/{type.Namespace}", ArmTypes.Get(ArmTypes.ResourceGroups).ApiVersion, ""),
            null, null, cancellationToken);
        var versions = provider.Body.Items("resourceTypes")
            .FirstOrDefault(t => t.Text("resourceType").Equals(type.Type, StringComparison.OrdinalIgnoreCase)).Texts("apiVersions")
            .OrderDescending(StringComparer.Ordinal).ToList();

        // A stable version is only a date. A preview has a suffix.
        var version = versions.Find(v => v.Length == "2024-07-01".Length) ?? versions.FirstOrDefault()
            ?? throw new ArmException(404, "UnknownResourceType", $"Azure does not say how to work with '{type}'.");

        lock (_foundVersions) _foundVersions[type.ToString()] = version;
        return version;
    }
}
