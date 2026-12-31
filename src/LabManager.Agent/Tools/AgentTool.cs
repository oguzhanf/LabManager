using System.Text.Json;
using System.Text.Json.Nodes;
using LabManager.Agent.Chat;
using LabManager.Core.Capabilities;

namespace LabManager.Agent.Tools;

/// <summary>How much a tool can change. Decides the approval the UI must collect.</summary>
public enum ToolRisk
{
    /// <summary>Reads state. Runs without asking.</summary>
    ReadOnly,

    /// <summary>Changes state. The user must approve exactly what will run.</summary>
    Mutating,

    /// <summary>Destroys state. The user must type the target's name to confirm.</summary>
    Destructive,
}

/// <summary>One flat parameter of a tool. The schema generator only supports flat scalars on purpose.</summary>
public sealed record ToolParam(
    string Name,
    string Type,
    string Description,
    bool Required = true,
    IReadOnlyList<string>? Enum = null)
{
    public static ToolParam Str(string name, string description, bool required = true, IReadOnlyList<string>? values = null) =>
        new(name, "string", description, required, values);

    public static ToolParam Int(string name, string description, bool required = false) =>
        new(name, "integer", description, required);

    public static ToolParam Bool(string name, string description, bool required = false) =>
        new(name, "boolean", description, required);
}

/// <summary>Parsed tool arguments with forgiving accessors (small models send numbers as strings).</summary>
public sealed class ToolArgs(JsonElement root)
{
    public static ToolArgs Empty { get; } = new(JsonDocument.Parse("{}").RootElement.Clone());

    public JsonElement Root => root;

    public static ToolArgs Parse(string json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("Tool arguments must be a JSON object.");
        return new ToolArgs(doc.RootElement.Clone());
    }

    public bool Has(string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    public string GetString(string name, string fallback = "")
    {
        if (!root.TryGetProperty(name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? fallback,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
            // Models sometimes send an object where a JSON string was asked for (draft JSON).
            JsonValueKind.Object or JsonValueKind.Array => v.GetRawText(),
            _ => fallback,
        };
    }

    public int GetInt(string name, int fallback = 0)
    {
        if (!root.TryGetProperty(name, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out i)) return i;
        return fallback;
    }

    public bool GetBool(string name, bool fallback = false)
    {
        if (!root.TryGetProperty(name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(v.GetString(), out var b) ? b : fallback,
            _ => fallback,
        };
    }
}

/// <summary>What a tool returns to the model. <see cref="Content"/> is JSON or plain text.</summary>
public sealed record ToolResult(string Content, bool IsError = false, string? FollowJobId = null)
{
    public static ToolResult Ok(object value) => new(JsonSerializer.Serialize(value, AgentJson.Options));
    public static ToolResult Error(string message) => new(JsonSerializer.Serialize(new { error = message }, AgentJson.Options), true);

    /// <summary>A started job: returns the id, and asks the UI to stream its progress into the chat.</summary>
    public static ToolResult JobStarted(string jobId, string command) =>
        new(JsonSerializer.Serialize(new
        {
            jobId,
            command,
            status = "started",
            note = "Progress is shown to the user in the chat. Call get_job to check it.",
        }, AgentJson.Options), false, jobId);
}

public static class AgentJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
}

/// <summary>One labelled value on an approval card.</summary>
public sealed record ApprovalField(string Label, string Value);

/// <summary>
/// What a tool says about itself before it runs. Raw values: <see cref="ApprovalText"/> sanitises them
/// when the <see cref="ApprovalRequest"/> is built, so a tool cannot forget to.
/// </summary>
public sealed record ApprovalContent(
    string? Summary = null,
    IReadOnlyList<ApprovalField>? Fields = null,
    string? Code = null,
    string? CodeLanguage = null,
    string? CodeLabel = null);

/// <summary>
/// What the user is asked to approve. <see cref="Summary"/> is model-written (one sanitised line, unverified).
/// <see cref="Fields"/> are sanitised, their labels too: names of resources can be in both. <see cref="Code"/> is the full
/// text with control and bidi characters made visible; the UI shows it first.
/// </summary>
public sealed record ApprovalRequest(
    string ToolCallId,
    string ToolName,
    ToolRisk Risk,
    string Title,
    string? Summary,
    IReadOnlyList<ApprovalField> Fields,
    string? Code,
    string? CodeLanguage,
    string? CodeLabel,
    string? ConfirmTarget)
{
    public static ApprovalRequest Build(string toolCallId, AgentTool tool, ApprovalContent content, string? confirmTarget) =>
        new(toolCallId, tool.Name, tool.Risk, tool.Description,
            content.Summary is { Length: > 0 } sm ? ApprovalText.Line(sm, ApprovalText.SummaryLimit) : null,
            (content.Fields ?? []).Select(f => new ApprovalField(ApprovalText.Visible(f.Label), ApprovalText.Visible(f.Value))).ToList(),
            content.Code is { } code ? ApprovalText.Visible(code) : null,
            content.CodeLanguage,
            content.CodeLabel,
            confirmTarget);
}

/// <summary>The user's answer. <see cref="TypedConfirmation"/> must equal the target for destructive tools.</summary>
public sealed record ApprovalDecision(bool Approved, string? TypedConfirmation = null)
{
    public static ApprovalDecision Reject { get; } = new(false);
}

public interface IApprovalHandler
{
    Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct);
}

/// <summary>Lets a running tool report progress lines to the UI.</summary>
public sealed class ToolContext(Action<string>? progress = null)
{
    public void Report(string line) => progress?.Invoke(line);
}

public delegate Task<ToolResult> ToolHandler(ToolArgs args, ToolContext context, CancellationToken ct);

/// <summary>A callable capability: name, schema, risk and handler.</summary>
public sealed class AgentTool
{
    public AgentTool(
        string name, string description, ToolRisk risk, IReadOnlyList<ToolParam> parameters, ToolHandler handler)
    {
        Name = name;
        Description = description;
        Risk = risk;
        Parameters = parameters;
        Handler = handler;
    }

    public string Name { get; }
    public string Description { get; }
    public ToolRisk Risk { get; }
    public IReadOnlyList<ToolParam> Parameters { get; }
    public ToolHandler Handler { get; }

    /// <summary>
    /// The area the tool works on. Reading needs View there and changing needs Manage. Null only for a tool
    /// that reads something every area shares, such as the job list.
    /// </summary>
    public CapabilityArea? Area { get; init; }

    /// <summary>What the approval card shows: exactly what will run. Required for non-read-only tools.</summary>
    public Func<ToolArgs, ApprovalContent>? Describe { get; init; }

    /// <summary>String parameters that may hold free text (scripts, descriptions); shown in full as code or as the unverified summary.</summary>
    public IReadOnlyCollection<string> FreeTextParams { get; init; } = [];

    /// <summary>Longest allowed value of any other string parameter.</summary>
    public const int MaxValueLength = 256;

    /// <summary>Destructive tools: the name the user must type to confirm.</summary>
    public Func<ToolArgs, string>? ConfirmTarget { get; init; }

    /// <summary>Optional check run before asking for approval, so a hallucinated target never reaches the user.</summary>
    public Func<ToolArgs, CancellationToken, Task<string?>>? PreCheck { get; init; }

    /// <summary>Builds the flat JSON schema for this tool.</summary>
    public JsonObject BuildSchema()
    {
        var props = new JsonObject();
        var required = new JsonArray();

        foreach (var p in Parameters)
        {
            var prop = new JsonObject { ["type"] = p.Type, ["description"] = p.Description };
            if (p.Enum is { Count: > 0 })
            {
                var values = new JsonArray();
                foreach (var v in p.Enum) values.Add(v);
                prop["enum"] = values;
            }
            props[p.Name] = prop;
            if (p.Required) required.Add(p.Name);
        }

        var schema = new JsonObject { ["type"] = "object", ["properties"] = props };
        if (required.Count > 0) schema["required"] = required;
        return schema;
    }

    /// <summary>Checks required parameters and enum values. Returns an error message or null.</summary>
    public string? Validate(ToolArgs args)
    {
        foreach (var p in Parameters)
        {
            if (!args.Has(p.Name))
            {
                if (p.Required) return $"Missing required argument '{p.Name}'.";
                continue;
            }

            if (p.Enum is { Count: > 0 } values)
            {
                var given = args.GetString(p.Name);
                if (!values.Contains(given, StringComparer.OrdinalIgnoreCase))
                    return $"Argument '{p.Name}' must be one of: {string.Join(", ", values)}.";
            }

            if (p.Required && p.Type == "string" && args.GetString(p.Name).Trim().Length == 0)
                return $"Argument '{p.Name}' must not be empty.";

            // What the user sees on the approval card must be exactly what runs, so reject values that
            // cannot be shown faithfully on one line.
            if (p.Type == "string" && !FreeTextParams.Contains(p.Name) && ApprovalText.FindUnsafe(args.GetString(p.Name)) is { } why)
                return $"Argument '{p.Name}' {why}.";
        }

        return null;
    }
}

/// <summary>All tools offered to the model, by name.</summary>
public sealed class ToolRegistry
{
    private readonly Dictionary<string, AgentTool> _tools = new(StringComparer.Ordinal);

    public IReadOnlyCollection<AgentTool> Tools => _tools.Values;

    public void Register(AgentTool tool)
    {
        if (tool.Risk != ToolRisk.ReadOnly && tool.Describe is null)
            throw new ArgumentException($"{tool.Name}: non-read-only tools must describe what they will run.");
        if (tool.Risk == ToolRisk.Destructive && tool.ConfirmTarget is null)
            throw new ArgumentException($"{tool.Name}: destructive tools must name a confirmation target.");
        if (tool.Risk != ToolRisk.ReadOnly && tool.Area is null)
            throw new ArgumentException($"{tool.Name}: tools that change something must name their area.");

        if (!_tools.TryAdd(tool.Name, tool))
            throw new ArgumentException($"Tool '{tool.Name}' is already registered.");
    }

    public AgentTool? Find(string name) => _tools.GetValueOrDefault(name);

    /// <summary>The tools the access levels allow right now, as the model sees them.</summary>
    public IReadOnlyList<ToolSpec> ToSpecs(IAccessPolicy access) =>
        _tools.Values
            .Where(t => ToolAccess.FindDenial(t, access) is null)
            .Select(t => new ToolSpec(t.Name, t.Description, t.BuildSchema()))
            .ToList();
}

/// <summary>Decides whether the access levels allow a tool.</summary>
public static class ToolAccess
{
    /// <summary>
    /// Why the tool may not run, or null when it may. Both the assistant's own level and the level of the area
    /// the tool works on must be high enough.
    /// </summary>
    public static string? FindDenial(AgentTool tool, IAccessPolicy access)
    {
        var required = tool.Risk == ToolRisk.ReadOnly ? AccessLevel.View : AccessLevel.Manage;

        foreach (var area in new[] { CapabilityArea.Assistant, tool.Area ?? CapabilityArea.Assistant })
        {
            var actual = access.GetLevel(area);
            if (actual < required) return new AccessDeniedException(area, required, actual, $"The tool {tool.Name}").Message;
        }

        return null;
    }
}
