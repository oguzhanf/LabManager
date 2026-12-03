using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LabManager.Agent.Chat;

/// <summary>Reads Server-Sent Events and yields each event's data payload.</summary>
public static class SseParser
{
    /// <summary>
    /// Yields the data of each event. Multiple data lines in one event are joined
    /// with a newline, comment lines (":") are ignored, and the "[DONE]" sentinel
    /// ends the stream. A final event without a trailing blank line is still delivered.
    /// </summary>
    public static async IAsyncEnumerable<string> ReadDataAsync(
        TextReader reader, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var data = new StringBuilder();
        var hasData = false;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);

            if (line is null || line.Length == 0)
            {
                if (hasData)
                {
                    var payload = data.ToString();
                    data.Clear();
                    hasData = false;
                    if (payload == "[DONE]") yield break;
                    yield return payload;
                }

                if (line is null) yield break;
                continue;
            }

            if (line[0] == ':') continue;

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var value = line.AsSpan(5);
                if (value.Length > 0 && value[0] == ' ') value = value[1..];
                if (hasData) data.Append('\n');
                data.Append(value);
                hasData = true;
            }
            // event:, id:, retry: carry nothing the chat API needs.
        }
    }
}

/// <summary>
/// Folds streamed chat-completion chunks into text deltas and a final
/// <see cref="ChatCompletion"/>. Tool calls arrive as fragments (id and name first,
/// the arguments JSON in pieces, keyed by index) and are reassembled here.
/// </summary>
public sealed class ChatStreamAccumulator
{
    private sealed class PendingCall
    {
        public string Id = "";
        public string Name = "";
        public readonly StringBuilder Arguments = new();
    }

    private readonly StringBuilder _content = new();
    private readonly SortedDictionary<int, PendingCall> _calls = [];
    private string? _finishReason;
    private TokenUsage? _usage;
    private int _lastIndex = -1;

    /// <summary>Applies one chunk. Returns the text and reasoning deltas it carried, if any.</summary>
    public (string? Text, string? Reasoning) Apply(string chunkJson)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(chunkJson);
        }
        catch (JsonException)
        {
            return (null, null);
        }

        if (root is not JsonObject obj) return (null, null);

        if (obj["error"] is JsonNode err)
            throw new ChatClientException(err["message"]?.GetValue<string>() ?? err.ToJsonString());

        if (obj["usage"] is JsonObject usage)
        {
            _usage = new TokenUsage(
                usage["prompt_tokens"]?.GetValue<int>() ?? 0,
                usage["completion_tokens"]?.GetValue<int>() ?? 0);
        }

        string? text = null, reasoning = null;

        if (obj["choices"] is JsonArray { Count: > 0 } choices && choices[0] is JsonObject choice)
        {
            if (choice["finish_reason"] is JsonNode { } fr && fr.GetValueKind() == JsonValueKind.String)
                _finishReason = fr.GetValue<string>();

            if (choice["delta"] is JsonObject delta)
            {
                if (delta["content"] is JsonNode c && c.GetValueKind() == JsonValueKind.String)
                {
                    text = c.GetValue<string>();
                    _content.Append(text);
                }

                var r = delta["reasoning_content"] ?? delta["reasoning"];
                if (r is not null && r.GetValueKind() == JsonValueKind.String)
                    reasoning = r.GetValue<string>();

                if (delta["tool_calls"] is JsonArray calls)
                {
                    foreach (var item in calls)
                        if (item is JsonObject call) ApplyToolCall(call);
                }
            }
        }

        return (text, reasoning);
    }

    private void ApplyToolCall(JsonObject call)
    {
        var id = call["id"]?.GetValue<string>();
        int index;

        if (call["index"] is JsonNode idx && idx.GetValueKind() == JsonValueKind.Number)
        {
            index = idx.GetValue<int>();
        }
        else if (!string.IsNullOrEmpty(id))
        {
            // No index: a call with an id we already know continues it, otherwise it starts a new one.
            var existing = _calls.FirstOrDefault(kv => kv.Value.Id == id);
            index = existing.Value is not null ? existing.Key : _lastIndex + 1;
        }
        else
        {
            index = Math.Max(_lastIndex, 0);
        }

        _lastIndex = index;
        if (!_calls.TryGetValue(index, out var pending))
            _calls[index] = pending = new PendingCall();

        if (!string.IsNullOrEmpty(id)) pending.Id = id;

        if (call["function"] is JsonObject fn)
        {
            if (fn["name"] is JsonNode n && n.GetValueKind() == JsonValueKind.String)
            {
                var name = n.GetValue<string>();
                // Some servers repeat the whole name on every fragment; others send it once.
                if (pending.Name.Length == 0) pending.Name = name;
                else if (pending.Name != name && !pending.Name.EndsWith(name, StringComparison.Ordinal))
                    pending.Name += name;
            }

            if (fn["arguments"] is JsonNode a && a.GetValueKind() == JsonValueKind.String)
                pending.Arguments.Append(a.GetValue<string>());
        }
    }

    public ChatCompletion Complete()
    {
        var calls = _calls.Values
            .Where(c => c.Name.Length > 0)
            .Select((c, i) => new ToolCall(
                c.Id.Length > 0 ? c.Id : $"call_{i}_{Guid.NewGuid():N}"[..16],
                c.Name,
                c.Arguments.Length == 0 ? "{}" : c.Arguments.ToString()))
            .ToList();

        return new ChatCompletion(_content.ToString(), calls, _finishReason, _usage);
    }
}
