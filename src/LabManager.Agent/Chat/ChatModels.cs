using System.Text.Json.Serialization;

namespace LabManager.Agent.Chat;

public static class ChatRoles
{
    public const string System = "system";
    public const string User = "user";
    public const string Assistant = "assistant";
    public const string Tool = "tool";
}

/// <summary>A function call the model asked for. <see cref="Arguments"/> is the raw JSON text it produced.</summary>
public sealed record ToolCall(string Id, string Name, string Arguments);

/// <summary>One message of an OpenAI-style conversation. Also the persisted form.</summary>
public sealed record ChatMessage
{
    public string Role { get; init; } = ChatRoles.User;
    public string? Content { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ToolCall>? ToolCalls { get; init; }

    /// <summary>For role=tool: the id of the call this answers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolCallId { get; init; }

    public static ChatMessage System(string text) => new() { Role = ChatRoles.System, Content = text };
    public static ChatMessage User(string text) => new() { Role = ChatRoles.User, Content = text };
    public static ChatMessage ToolResult(string callId, string content) =>
        new() { Role = ChatRoles.Tool, ToolCallId = callId, Content = content };
}

/// <summary>A tool offered to the model, in the flat shape the registry generates.</summary>
public sealed record ToolSpec(string Name, string Description, System.Text.Json.Nodes.JsonObject ParametersSchema);

public sealed record ChatRequest
{
    public required IReadOnlyList<ChatMessage> Messages { get; init; }
    public IReadOnlyList<ToolSpec> Tools { get; init; } = [];
    public bool EnableThinking { get; init; }
    public double Temperature { get; init; } = 0.3;
}

public sealed record TokenUsage(int PromptTokens, int CompletionTokens);

/// <summary>The fully assembled assistant reply once a stream ends.</summary>
public sealed record ChatCompletion(
    string Content,
    IReadOnlyList<ToolCall> ToolCalls,
    string? FinishReason,
    TokenUsage? Usage);

/// <summary>Events produced while a reply streams in.</summary>
public abstract record ChatEvent
{
    public sealed record Text(string Delta) : ChatEvent;
    public sealed record Reasoning(string Delta) : ChatEvent;

    /// <summary>A transient notice such as "model loading, retrying".</summary>
    public sealed record Status(string Message) : ChatEvent;

    public sealed record Completed(ChatCompletion Completion) : ChatEvent;
}

/// <summary>The model endpoint. Faked in tests.</summary>
public interface IChatClient
{
    IAsyncEnumerable<ChatEvent> StreamAsync(ChatRequest request, CancellationToken ct = default);
}

public sealed class ChatClientException(string message, int? statusCode = null, Exception? inner = null)
    : Exception(message, inner)
{
    public int? StatusCode { get; } = statusCode;
}
