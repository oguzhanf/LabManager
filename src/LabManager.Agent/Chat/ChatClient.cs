using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LabManager.Agent.Strata;

namespace LabManager.Agent.Chat;

/// <summary>
/// OpenAI-compatible chat completions over HttpClient, streaming (SSE).
///
/// Strata serves one request at a time, so calls are serialised here. When the
/// model is not loaded (HTTP 503 or a "loading" error) the call waits and retries;
/// a 401 refreshes the connection from /setup once, since the key may have rotated.
/// </summary>
public sealed class ChatClient : IChatClient
{
    private readonly HttpClient _http;
    private readonly StrataConnectionProvider _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public int MaxLoadRetries { get; init; } = 8;
    public TimeSpan LoadRetryDelay { get; init; } = TimeSpan.FromSeconds(4);

    public ChatClient(HttpClient http, StrataConnectionProvider connection)
    {
        _http = http;
        _connection = connection;
    }

    public async IAsyncEnumerable<ChatEvent> StreamAsync(
        ChatRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var connection = await _connection.GetAsync(ct).ConfigureAwait(false);
            var refreshed = false;
            var loadRetries = 0;

            while (true)
            {
                HttpResponseMessage response;
                try
                {
                    response = await SendAsync(connection, request, ct).ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    if (!refreshed)
                    {
                        // The address may have changed; re-read /setup once.
                        refreshed = true;
                        connection = await TryRefreshAsync(ct) ?? throw Offline(ex);
                        continue;
                    }

                    throw Offline(ex);
                }

                using (response)
                {
                    if (response.IsSuccessStatusCode)
                    {
                        await foreach (var ev in ReadStreamAsync(response, ct).ConfigureAwait(false))
                            yield return ev;
                        yield break;
                    }

                    var body = await SafeReadAsync(response, ct).ConfigureAwait(false);

                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && !refreshed)
                    {
                        refreshed = true;
                        connection = await _connection.GetAsync(ct, refresh: true).ConfigureAwait(false);
                        continue;
                    }

                    if (IsModelLoading(response.StatusCode, body) && loadRetries < MaxLoadRetries)
                    {
                        loadRetries++;
                        yield return new ChatEvent.Status(
                            $"Model is loading, retrying ({loadRetries}/{MaxLoadRetries})...");
                        await Task.Delay(LoadRetryDelay, ct).ConfigureAwait(false);
                        continue;
                    }

                    throw new ChatClientException(
                        $"The model server returned {(int)response.StatusCode}: {Truncate(body, 300)}",
                        (int)response.StatusCode);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<StrataConnection?> TryRefreshAsync(CancellationToken ct)
    {
        try
        {
            return await _connection.GetAsync(ct, refresh: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static ChatClientException Offline(Exception inner) =>
        new($"Cannot reach the model server: {inner.Message}", null, inner);

    private async Task<HttpResponseMessage> SendAsync(
        StrataConnection connection, ChatRequest request, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, connection.BaseUrl + "/chat/completions")
        {
            Content = new StringContent(BuildBody(connection, request).ToJsonString(), Encoding.UTF8, "application/json"),
        };

        if (connection.ApiKey.Length > 0)
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey);

        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        return await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    /// <summary>Builds the request body. Public so tests can check the wire shape.</summary>
    public static JsonObject BuildBody(StrataConnection connection, ChatRequest request)
    {
        var messages = new JsonArray();
        foreach (var m in request.Messages)
        {
            var o = new JsonObject { ["role"] = m.Role };

            if (m.Role == ChatRoles.Assistant && m.ToolCalls is { Count: > 0 })
            {
                o["content"] = string.IsNullOrEmpty(m.Content) ? null : m.Content;
                var calls = new JsonArray();
                foreach (var c in m.ToolCalls)
                {
                    calls.Add(new JsonObject
                    {
                        ["id"] = c.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments },
                    });
                }
                o["tool_calls"] = calls;
            }
            else
            {
                o["content"] = m.Content ?? "";
            }

            if (m.ToolCallId is not null) o["tool_call_id"] = m.ToolCallId;
            messages.Add(o);
        }

        var body = new JsonObject
        {
            ["model"] = connection.Model,
            ["messages"] = messages,
            ["stream"] = true,
            ["temperature"] = request.Temperature,
            ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = request.EnableThinking },
        };

        if (request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var t in request.Tools)
            {
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = t.Name,
                        ["description"] = t.Description,
                        ["parameters"] = JsonNode.Parse(t.ParametersSchema.ToJsonString()),
                    },
                });
            }
            body["tools"] = tools;
            body["tool_choice"] = "auto";
        }

        return body;
    }

    private static async IAsyncEnumerable<ChatEvent> ReadStreamAsync(
        HttpResponseMessage response, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var acc = new ChatStreamAccumulator();

        await foreach (var data in SseParser.ReadDataAsync(reader, ct).ConfigureAwait(false))
        {
            var (text, reasoning) = acc.Apply(data);
            if (!string.IsNullOrEmpty(text)) yield return new ChatEvent.Text(text);
            if (!string.IsNullOrEmpty(reasoning)) yield return new ChatEvent.Reasoning(reasoning);
        }

        yield return new ChatEvent.Completed(acc.Complete());
    }

    internal static bool IsModelLoading(HttpStatusCode status, string body) =>
        status == HttpStatusCode.ServiceUnavailable
        || body.Contains("loading", StringComparison.OrdinalIgnoreCase)
        || body.Contains("not loaded", StringComparison.OrdinalIgnoreCase);

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return "";
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
