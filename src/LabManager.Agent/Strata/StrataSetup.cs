using System.Text.Json;

namespace LabManager.Agent.Strata;

/// <summary>What the Strata /setup document says about the LAN model endpoint.</summary>
public sealed record StrataSetup
{
    public string BaseUrl { get; init; } = "";
    public string ApiKey { get; init; } = "";
    public string Model { get; init; } = "";
    public int ContextWindow { get; init; }
    public int MaxParallelRequests { get; init; } = 1;
    public bool Reachable { get; init; }
    public bool Loaded { get; init; }
    public bool SupportsStreaming { get; init; }
    public bool SupportsTools { get; init; }

    /// <summary>Parses the /setup JSON. Throws <see cref="FormatException"/> when required fields are missing.</summary>
    public static StrataSetup Parse(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new FormatException("The setup document of the model server is not valid JSON.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new FormatException("The setup document of the model server is not a JSON object.");

            var baseUrl = Str(root, "base_url");
            var model = Str(root, "model");
            if (baseUrl.Length == 0) throw new FormatException("The setup document of the model server has no base_url.");
            if (model.Length == 0) throw new FormatException("The setup document of the model server has no model.");

            var apiKey = Str(root, "api_key");
            if (apiKey.Length == 0 && root.TryGetProperty("authentication", out var auth))
            {
                // Fall back to "Bearer <key>" from the authentication block.
                var value = Str(auth, "value");
                apiKey = value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? value[7..] : value;
            }

            var status = root.TryGetProperty("model_status", out var s) ? s : default;
            var caps = root.TryGetProperty("capabilities", out var c) ? c : default;

            return new StrataSetup
            {
                BaseUrl = baseUrl.TrimEnd('/'),
                ApiKey = apiKey,
                Model = model,
                ContextWindow = Int(root, "context_window"),
                MaxParallelRequests = Math.Max(1, Int(root, "max_parallel_requests")),
                Reachable = Bool(status, "reachable"),
                Loaded = Bool(status, "loaded"),
                SupportsStreaming = Bool(caps, "streaming"),
                SupportsTools = Bool(caps, "tools"),
            };
        }
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    private static int Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetInt32(out var i) ? i : 0;

    private static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}

/// <summary>User-editable assistant settings. Contains no secrets; the override key is stored separately.</summary>
public sealed record AssistantSettings
{
    /// <summary>Empty on purpose: the endpoint is user-configured (setup URL, or override base URL + model + key).</summary>
    public const string DefaultSetupUrl = "";

    public string SetupUrl { get; init; } = DefaultSetupUrl;

    /// <summary>When set, replaces the base URL from /setup.</summary>
    public string OverrideBaseUrl { get; init; } = "";

    /// <summary>When set, replaces the model from /setup.</summary>
    public string OverrideModel { get; init; } = "";

    public bool EnableThinking { get; init; }
}

/// <summary>The resolved endpoint a chat request is sent to. Holds the key in memory only.</summary>
public sealed record StrataConnection
{
    public required string BaseUrl { get; init; }
    public required string ApiKey { get; init; }
    public required string Model { get; init; }
    public int ContextWindow { get; init; }
    public bool Loaded { get; init; } = true;
    public bool Reachable { get; init; } = true;
}

/// <summary>The endpoint origins (scheme://host:port) that were trusted on the first successful connect.</summary>
public sealed record EndpointPin(string SetupOrigin, string BaseOrigin);

/// <summary>An endpoint refused by policy, or one that changed since it was pinned. The message is user-facing.</summary>
public sealed class StrataEndpointException(string message) : InvalidOperationException(message);

/// <summary>Rules for which endpoints the assistant may talk to (and so may send a key to).</summary>
public static class EndpointPolicy
{
    /// <summary>scheme://host:port, lower case.</summary>
    public static string Origin(Uri uri) => $"{uri.Scheme}://{uri.IdnHost.ToLowerInvariant()}:{uri.Port}";

    /// <summary>
    /// Parses an http(s) URL and applies the transport rule: plain http only for loopback, private
    /// or link-local IP addresses (the LAN); anything else must use https. Throws <see cref="StrataEndpointException"/>.
    /// </summary>
    public static Uri Require(string url, string what)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new StrataEndpointException($"The {what} '{url}' is not a valid http or https URL.");

        if (uri.Scheme == "http" && !IsPrivateHost(uri))
            throw new StrataEndpointException(
                $"The {what} '{url}' uses plain http to a non-private address. Use https, or an address on the local network.");

        return uri;
    }

    /// <summary>True for localhost and IP literals in loopback, RFC1918, 169.254/16, fc00::/7 and fe80::/10.</summary>
    public static bool IsPrivateHost(Uri uri)
    {
        var host = uri.IdnHost;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip)) return false;

        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(ip)) return true;

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254);
        }

        return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;
    }

    public static bool SameHost(Uri a, Uri b) =>
        string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>Throws when the setup or base origin differs from the pinned one.</summary>
    public static void CheckPin(EndpointPin pinned, EndpointPin actual)
    {
        if (pinned == actual) return;
        throw new StrataEndpointException(ChangeMessage(pinned, actual));
    }

    public static string ChangeMessage(EndpointPin from, EndpointPin to) =>
        $"The model server changed from {Describe(from)} to {Describe(to)}. " +
        "Nothing was sent. Open Connection on the Assistant page and confirm the new address to continue.";

    private static string Describe(EndpointPin p) => $"{p.BaseOrigin} (setup {p.SetupOrigin})";
}

/// <summary>Fetches and parses the Strata /setup document.</summary>
public sealed class StrataSetupClient(HttpClient http)
{
    public async Task<StrataSetup> FetchAsync(string setupUrl, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, setupUrl);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return StrataSetup.Parse(json);
    }
}

/// <summary>
/// Resolves the connection from /setup plus optional overrides, caching it until
/// <see cref="Invalidate"/> (call after a 401 or a connection failure, since the
/// address or key may have rotated).
/// <para>
/// Key rules: the override key goes only to <see cref="AssistantSettings.OverrideBaseUrl"/>; the /setup key
/// goes only to /setup's base_url, and only when that host equals the setup URL's host. The endpoint is
/// pinned on first connect; a changed origin is refused until <see cref="ConfirmPendingChange"/>.
/// </para>
/// </summary>
public sealed class StrataConnectionProvider(
    StrataSetupClient setupClient,
    Func<AssistantSettings> settings,
    Func<string?> overrideApiKey,
    Func<EndpointPin?>? loadPin = null,
    Action<EndpointPin>? savePin = null)
{
    private StrataConnection? _cached;
    private EndpointPin? _memoryPin;

    public StrataSetup? LastSetup { get; private set; }

    /// <summary>Set when /setup pointed somewhere new. Cleared by <see cref="ConfirmPendingChange"/>.</summary>
    public (EndpointPin From, EndpointPin To)? PendingChange { get; private set; }

    public void Invalidate() => _cached = null;

    /// <summary>
    /// The user accepted the change shown in Settings. Pins it only if it is still exactly the pending
    /// change the user was shown; otherwise returns false and pins nothing.
    /// </summary>
    public bool ConfirmPendingChange(EndpointPin shownFrom, EndpointPin shownTo)
    {
        if (PendingChange is not { } change || change.From != shownFrom || change.To != shownTo) return false;
        StorePin(change.To);
        PendingChange = null;
        Invalidate();
        return true;
    }

    private EndpointPin? LoadPin() => loadPin is null ? _memoryPin : loadPin();

    private void StorePin(EndpointPin pin)
    {
        _memoryPin = pin;
        savePin?.Invoke(pin);
    }

    public async Task<StrataConnection> GetAsync(CancellationToken ct = default, bool refresh = false)
    {
        if (_cached is not null && !refresh) return _cached;

        var s = settings();
        var key = overrideApiKey();
        var hasOverrideUrl = s.OverrideBaseUrl.Length > 0;
        var hasFullOverride = hasOverrideUrl && s.OverrideModel.Length > 0 && !string.IsNullOrEmpty(key);

        if (!hasFullOverride)
        {
            if (string.IsNullOrWhiteSpace(s.SetupUrl))
                throw new StrataEndpointException("No model is set up yet. Open Connection on the Assistant page and enter a setup address, or the address, model and API key of a server.");
            var setupUri = EndpointPolicy.Require(s.SetupUrl, "setup address");
            var setup = await setupClient.FetchAsync(s.SetupUrl, ct).ConfigureAwait(false);
            LastSetup = setup;

            var resolved = Resolve(s, key, setup); // refuses a base_url on another host than the setup URL
            var baseUri = EndpointPolicy.Require(resolved.BaseUrl, "model address");

            // With an override base URL, setup's base_url is never contacted, so it is not pinned.
            if (!hasOverrideUrl) CheckAndPin(setupUri, baseUri);
            return _cached = resolved;
        }

        var full = Resolve(s, key, null);
        EndpointPolicy.Require(full.BaseUrl, "model address");
        return _cached = full;
    }

    private void CheckAndPin(Uri setupUri, Uri baseUri)
    {
        var actual = new EndpointPin(EndpointPolicy.Origin(setupUri), EndpointPolicy.Origin(baseUri));
        var pinned = LoadPin();
        if (pinned is null) { StorePin(actual); return; }

        if (pinned != actual)
        {
            PendingChange = (pinned, actual);
            EndpointPolicy.CheckPin(pinned, actual);
        }
    }

    /// <summary>
    /// Combines settings and /setup. The override key is bound to the override base URL and is never
    /// sent anywhere else; the /setup key is used only for /setup's own base_url (same host as the setup URL).
    /// </summary>
    public static StrataConnection Resolve(AssistantSettings s, string? overrideKey, StrataSetup? setup)
    {
        var useOverrideUrl = s.OverrideBaseUrl.Length > 0;
        if (!useOverrideUrl && setup is not null
            && Uri.TryCreate(s.SetupUrl, UriKind.Absolute, out var setupUri)
            && Uri.TryCreate(setup.BaseUrl, UriKind.Absolute, out var baseUri)
            && !EndpointPolicy.SameHost(setupUri, baseUri))
        {
            throw new StrataEndpointException(
                $"The setup document names the address {EndpointPolicy.Origin(baseUri)}, which is on a different host than " +
                $"the setup address ({EndpointPolicy.Origin(setupUri)}). The key was not sent.");
        }

        return new StrataConnection
        {
            BaseUrl = (useOverrideUrl ? s.OverrideBaseUrl : setup?.BaseUrl ?? "").TrimEnd('/'),
            ApiKey = useOverrideUrl ? overrideKey ?? "" : setup?.ApiKey ?? "",
            Model = s.OverrideModel.Length > 0 ? s.OverrideModel : setup?.Model ?? "",
            ContextWindow = setup?.ContextWindow ?? 0,
            Loaded = setup?.Loaded ?? true,
            Reachable = setup?.Reachable ?? true,
        };
    }
}
