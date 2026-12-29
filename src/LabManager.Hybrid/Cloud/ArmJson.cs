using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using Azure.Core;
using Azure.ResourceManager;

namespace LabManager.Hybrid.Cloud;

/// <summary>
/// Requests to Azure Resource Manager with JSON instead of the SDK's types, through the signed-in client's own
/// pipeline.
/// </summary>
internal sealed class ArmJson(ArmClient client) : ArmResource(client, ResourceIdentifier.Root)
{
    /// <summary>
    /// The last version of the network API in which a subnet that says nothing about outbound access keeps it.
    /// From 2025-07-01 on, the subnets of new networks are private.
    /// </summary>
    public const string NetworkVersion = "2025-05-01";

    /// <summary>The resource as Azure sends it, or null when it does not exist.</summary>
    public async Task<JsonObject?> GetAsync(string id, CancellationToken ct, string version = NetworkVersion)
    {
        try
        {
            return ReadBody(await SendAsync(RequestMethod.Get, UriOf(id, version), ct));
        }
        catch (RequestFailedException ex) when (MeansAbsent(ex))
        {
            return null;
        }
    }

    /// <exception cref="RequestFailedException">Azure refused the request.</exception>
    public async Task<Response> SendAsync(
        RequestMethod method, Uri uri, CancellationToken ct, BinaryData? body = null, string? ifMatch = null)
    {
        using var message = Pipeline.CreateMessage();
        message.Request.Method = method;
        message.Request.Uri.Reset(uri);
        message.Request.Headers.Add("Accept", "application/json");
        if (ifMatch is not null) message.Request.Headers.Add("If-Match", ifMatch);

        if (body is not null)
        {
            message.Request.Headers.Add("Content-Type", "application/json");
            message.Request.Content = RequestContent.Create(body);
        }

        await Pipeline.SendAsync(message, ct);
        return message.Response.IsError ? throw new RequestFailedException(message.Response) : message.Response;
    }

    public Uri UriOf(string id, string version = NetworkVersion)
    {
        var uri = new RequestUriBuilder();
        uri.Reset(Endpoint);
        uri.AppendPath(id.TrimStart('/'), escape: false);
        uri.AppendQuery("api-version", version, escapeValue: true);
        return uri.ToUri();
    }

    /// <summary>
    /// An address from a response header, or null. The pipeline adds the access token to every request, so an
    /// address that is not Azure Resource Manager itself is not used.
    /// </summary>
    public Uri? UriFrom(Response response, string header) =>
        response.Headers.TryGetValue(header, out var text)
        && Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && uri.Host.Equals(Endpoint.Host, StringComparison.OrdinalIgnoreCase)
        && uri.Scheme == Endpoint.Scheme
            ? uri
            : null;

    /// <summary>
    /// True for "not found". A subscription that is not found is something else: the account cannot see it, and
    /// nobody knows what is in it.
    /// </summary>
    public static bool MeansAbsent(RequestFailedException ex) =>
        ex.Status == 404 && !string.Equals(ex.ErrorCode, "SubscriptionNotFound", StringComparison.OrdinalIgnoreCase);

    public static JsonObject? ReadBody(Response response)
    {
        if (response.ContentStream is null || response.Content.ToMemory().IsEmpty) return null;

        try
        {
            return JsonNode.Parse(response.Content.ToString()) as JsonObject;
        }
        catch (JsonException ex)
        {
            throw new AzureOperationException($"Azure sent an answer that could not be read: {ex.Message}");
        }
    }
}
