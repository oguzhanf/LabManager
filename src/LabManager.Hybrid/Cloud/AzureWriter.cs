using System.Text.Json.Nodes;
using Azure;
using Azure.Core;
using Azure.ResourceManager;
using LabManager.Hybrid.Model;

namespace LabManager.Hybrid.Cloud;

/// <summary>Azure accepted an operation and could not complete it. The message is ready to show.</summary>
internal sealed class AzureOperationException(string message) : InvalidOperationException(message);

/// <summary>
/// Changes Azure resources and waits until each change is complete.
///
/// A change to something that exists sends back exactly what was read, with only the change in it. The SDK's types
/// would drop every property they do not know, and in a virtual network a missing subnet means "delete it".
/// </summary>
/// <param name="delay">How to wait between two looks. Tests do not wait.</param>
internal sealed class AzureWriter(ArmClient client, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    /// <summary>A version that has the migration to a Standard public IP. The one for all other requests may not.</summary>
    private const string MigrationVersion = "2026-03-01";

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    /// <summary>15 minutes at one attempt every ten seconds.</summary>
    private const int BusyAttempts = 90;

    /// <summary>Five minutes, on top of what the client itself tries again.</summary>
    private const int MostUnanswered = 30;

    private readonly ArmJson _arm = new(client);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    /// <summary>The resource as Azure sends it, or null when it does not exist.</summary>
    public Task<JsonObject?> GetAsync(string id, CancellationToken ct) => _arm.GetAsync(id, ct);

    /// <summary>Changes a resource, or creates it when it does not exist.</summary>
    /// <param name="start">What a new resource has besides the change: its region and its tag.</param>
    public async Task SetAsync(
        string id, JsonObject start, Action<JsonObject> change, Action<string>? report, CancellationToken ct, TimeSpan? limit = null)
    {
        if (await GetAsync(id, ct) is not null)
        {
            await ChangeAsync(id, change, report, ct, limit);
            return;
        }

        change(start);
        await PutAsync(id, BinaryData.FromString(start.ToJsonString()), ifMatch: null, report, ct, limit);
    }

    /// <summary>
    /// Changes a resource that exists. Azure refuses it when someone else changed the resource after it was read
    /// here, so no other change is lost.
    /// </summary>
    public async Task ChangeAsync(
        string id, Action<JsonObject> change, Action<string>? report, CancellationToken ct, TimeSpan? limit = null)
    {
        var name = ResourceIds.NameOf(id);
        var resource = await GetAsync(id, ct) ?? throw new AzureOperationException($"'{name}' no longer exists in Azure.");
        var version = (string?)resource["etag"];

        change(resource);

        try
        {
            await PutAsync(id, BinaryData.FromString(resource.ToJsonString()), version, report, ct, limit);
        }
        catch (RequestFailedException ex) when (ex.Status == 412)
        {
            throw new AzureOperationException(
                $"Someone else changed '{name}' at the same moment, so nothing was changed. Make a new plan.");
        }
    }

    /// <summary>Deletes a resource and waits until it is gone. One that is already gone is fine.</summary>
    public async Task DeleteAsync(string id, Action<string>? report, CancellationToken ct, TimeSpan? limit = null)
    {
        try
        {
            await FollowAsync(await SendAsync(RequestMethod.Delete, _arm.UriOf(id), report, ct), id, report, ct, limit);
        }
        catch (RequestFailedException ex) when (ArmJson.MeansAbsent(ex))
        {
            return;
        }

        await WaitUntilGoneAsync(id, report, ct, limit);
    }

    /// <summary>Sets the key of a connection. It is in the body of the request only.</summary>
    public async Task SetSharedKeyAsync(string connectionId, string key, Action<string>? report, CancellationToken ct)
    {
        var body = new JsonObject { ["value"] = key };
        var response = await SendAsync(RequestMethod.Put, _arm.UriOf($"{connectionId}/sharedkey"), report, ct, BinaryData.FromString(body.ToJsonString()));
        await FollowAsync(response, connectionId, report, ct, limit: null);
    }

    /// <summary>Sets one tag of a resource and leaves its others alone.</summary>
    public Task SetTagAsync(string id, string name, string value, CancellationToken ct) => ChangeTagAsync(id, "Merge", name, value, ct);

    public Task RemoveTagAsync(string id, string name, string value, CancellationToken ct) => ChangeTagAsync(id, "Delete", name, value, ct);

    private Task ChangeTagAsync(string id, string operation, string name, string value, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["operation"] = operation,
            ["properties"] = new JsonObject { ["tags"] = new JsonObject { [name] = value } },
        };
        return SendAsync(RequestMethod.Patch, _arm.UriOf($"{id}/providers/Microsoft.Resources/tags/default", "2021-04-01"), null, ct, BinaryData.FromString(body.ToJsonString()));
    }

    /// <summary>Runs one phase of the migration of a gateway to a Standard public IP: "prepare", "execute", "commit".</summary>
    public async Task MigrateGatewayAsync(string id, string phase, Action<string>? report, CancellationToken ct, TimeSpan limit)
    {
        var body = phase == "prepare"
            ? BinaryData.FromString("""{"migrationType":"UpgradeDeploymentToStandardIP"}""")
            : null;

        var response = await SendAsync(RequestMethod.Post, _arm.UriOf($"{id}/{phase}Migration", MigrationVersion), report, ct, body);
        await FollowAsync(response, id, report, ct, limit);
    }

    /// <summary>
    /// Waits for work on a resource that an earlier run started. All that is left of it is the state that Azure
    /// shows on the resource itself.
    /// </summary>
    public Task WaitUntilReadyAsync(string id, Action<string>? report, CancellationToken ct, TimeSpan? limit = null) =>
        WaitAsync(id, report, ct, limit, async () => StateOf(await GetAsync(id, ct)) switch
        {
            null or "Succeeded" => null,
            "Failed" or "Canceled" => throw new AzureOperationException(
                $"Azure could not complete the change to '{ResourceIds.NameOf(id)}'. The activity log of its resource group has the reason."),
            var state => state,
        });

    /// <summary>Waits until Azure does nothing with a resource any more, whether that went well or not.</summary>
    public Task WaitUntilSettledAsync(string id, Action<string>? report, CancellationToken ct, TimeSpan? limit = null) =>
        WaitAsync(id, report, ct, limit, async () => StateOf(await GetAsync(id, ct)) is var state and not (null or "Succeeded" or "Failed" or "Canceled") ? state : null);

    public Task WaitUntilGoneAsync(string id, Action<string>? report, CancellationToken ct, TimeSpan? limit = null) =>
        WaitAsync(id, report, ct, limit, async () =>
            await GetAsync(id, ct) is { } resource ? StateOf(resource) ?? "Deleting" : null);

    /// <summary>"Succeeded", "Updating", "Failed", or null when there is no resource or it has no such state.</summary>
    public static string? StateOf(JsonObject? resource) => (string?)resource?["properties"]?["provisioningState"];

    private async Task PutAsync(
        string id, BinaryData body, string? ifMatch, Action<string>? report, CancellationToken ct, TimeSpan? limit) =>
        await FollowAsync(await SendAsync(RequestMethod.Put, _arm.UriOf(id), report, ct, body, ifMatch), id, report, ct, limit);

    /// <summary>
    /// Sends a change, and again while Azure is busy with an earlier one. A gateway and everything connected to it
    /// take one change at a time.
    /// </summary>
    private async Task<Response> SendAsync(
        RequestMethod method, Uri uri, Action<string>? report, CancellationToken ct, BinaryData? body = null, string? ifMatch = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await _arm.SendAsync(method, uri, ct, body, ifMatch);
            }
            catch (RequestFailedException ex) when (attempt < BusyAttempts && ex.ErrorCode is "AnotherOperationInProgress" or "RetryableError" or "InUseByAnotherOperation")
            {
                report?.Invoke("Azure is still busy with an earlier change");
                await _delay(PollInterval, ct);
            }
        }
    }

    /// <summary>
    /// Waits for the end of the operation that a response started. The operation itself says why it failed, which
    /// the resource does not.
    /// </summary>
    private async Task FollowAsync(Response response, string id, Action<string>? report, CancellationToken ct, TimeSpan? limit)
    {
        if (_arm.UriFrom(response, "Azure-AsyncOperation") is { } operation)
        {
            await WaitAsync(id, report, ct, limit, async () =>
            {
                var result = ArmJson.ReadBody(await _arm.SendAsync(RequestMethod.Get, operation, ct));

                return (string?)result?["status"] switch
                {
                    "Succeeded" => null,
                    "Failed" or "Canceled" => throw new AzureOperationException(ReasonOf(result!, id)),
                    var status => status ?? "Updating",
                };
            });
        }
        else if (response.Status == 202 && _arm.UriFrom(response, "Location") is { } location)
        {
            // It answers 202 until the end, and then with the result or the error.
            await WaitAsync(id, report, ct, limit, async () =>
                (await _arm.SendAsync(RequestMethod.Get, location, ct)).Status == 202 ? "Updating" : null);
        }

        // The resource can still be busy for a moment after its operation ended, and would refuse the next change.
        await WaitUntilReadyAsync(id, report, ct, limit);
    }

    /// <param name="look">Returns what Azure is doing, or null when it is done.</param>
    private async Task WaitAsync(
        string id, Action<string>? report, CancellationToken ct, TimeSpan? limit, Func<Task<string?>> look)
    {
        var longest = limit ?? TimeSpan.FromMinutes(30);
        var unanswered = 0;

        // Azure goes on working while nobody looks, so a short time without an answer is no failure.
        async Task<string?> LookAsync()
        {
            try
            {
                var state = await look();
                unanswered = 0;
                return state;
            }
            catch (RequestFailedException ex) when (ex.Status is 0 or 408 or 429 or >= 500 && ++unanswered <= MostUnanswered)
            {
                return "no answer at the moment";
            }
        }

        for (var waited = TimeSpan.Zero; await LookAsync() is { } state; waited += PollInterval)
        {
            if (waited >= longest)
                throw new TimeoutException(
                    $"Azure is still working on '{ResourceIds.NameOf(id)}' after {longest.TotalMinutes:0} minutes. " +
                    "It may still finish. Make a new plan later, which continues from there.");

            report?.Invoke($"Azure: {state}, {waited.TotalMinutes:0} minutes so far");
            await _delay(PollInterval, ct);
        }
    }

    private static string ReasonOf(JsonObject result, string id)
    {
        var text = $"Azure could not complete the change to '{ResourceIds.NameOf(id)}'";
        var reason = (string?)result["error"]?["message"];
        var code = (string?)result["error"]?["code"];

        return reason is { Length: > 0 } ? $"{text}: {reason}{(code is null ? "" : $" ({code})")}" : $"{text}.";
    }
}
