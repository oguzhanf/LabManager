using System.Text.Json;
using System.Text.Json.Serialization;
using LabManager.Core.Capabilities;

namespace LabManager.Core.Plans;

public enum ChangeAction
{
    /// <summary>Already as wanted. Listed so the review shows the whole picture.</summary>
    NoChange,
    Create,
    Update,
    Delete,
}

/// <summary>What a step works on.</summary>
/// <param name="Kind">The type in the user's words: "Virtual network".</param>
/// <param name="Id">The full id when there is one, such as an Azure resource id or a VM GUID.</param>
/// <param name="Location">Where it lives: "This host", or a resource group and region.</param>
public sealed record PlanResource(string Kind, string Name, string? Id = null, string? Location = null);

/// <summary>A property a step sets. Null means "not set".</summary>
public sealed record PropertyChange(string Name, string? Before, string? After)
{
    public const string Hidden = "(hidden)";

    /// <summary>A secret: the review says that it is set or replaced, never what it is.</summary>
    public static PropertyChange Secret(string name, bool existsNow) => new(name, existsNow ? Hidden : null, Hidden);
}

/// <summary>One change in a plan.</summary>
public sealed record ChangeStep
{
    /// <summary>
    /// Unique in the plan and derived from the resource ("vnet:hub"), never a counter or a new GUID, so the
    /// same change has the same id when the plan is built again.
    /// </summary>
    public required string Id { get; init; }

    public required ChangeAction Action { get; init; }

    public required PlanResource Resource { get; init; }

    /// <summary>A short instruction: "Create the VPN gateway 'vpngw-lab1'".</summary>
    public required string Title { get; init; }

    public IReadOnlyList<PropertyChange> Changes { get; init; } = [];

    /// <summary>True when data or a working setup is lost: a disk is deleted, a gateway is replaced.</summary>
    public required bool IsDestructive { get; init; }

    /// <summary>True when the change can be undone. <see cref="ReversalNote"/> says how, or why not.</summary>
    public required bool IsReversible { get; init; }

    public string? ReversalNote { get; init; }

    public TimeSpan? ExpectedDuration { get; init; }

    /// <summary>A step for something that is already as wanted.</summary>
    public static ChangeStep Unchanged(string id, PlanResource resource, string title) => new()
    {
        Id = id,
        Action = ChangeAction.NoChange,
        Resource = resource,
        Title = title,
        IsDestructive = false,
        IsReversible = true,
    };
}

/// <summary>One priced item.</summary>
/// <param name="Monthly">The price for a full month of running all the time, or null when none was found.</param>
public sealed record CostLine(string Item, decimal? Monthly, string Detail = "");

/// <summary>What a plan is expected to cost. Shown as an estimate, never as a quote.</summary>
public sealed record CostEstimate
{
    /// <summary>ISO 4217 code: "USD".</summary>
    public required string Currency { get; init; }

    public required IReadOnlyList<CostLine> Lines { get; init; }

    /// <summary>Where the prices come from and when they were read.</summary>
    public required string Basis { get; init; }

    /// <summary>What the total leaves out: "Data transfer out of Azure".</summary>
    public IReadOnlyList<string> NotIncluded { get; init; } = [];

    [JsonIgnore] public decimal MonthlyTotal => Lines.Sum(l => l.Monthly ?? 0);

    /// <summary>False when an item has no price, so the real total is higher than <see cref="MonthlyTotal"/>.</summary>
    [JsonIgnore] public bool IsComplete => Lines.All(l => l.Monthly is not null);
}

/// <summary>
/// A secret the plan needs when it is applied, such as a VPN shared key. The plan only names it. The value
/// is asked for in the review and reaches the job through the protected request file.
/// </summary>
/// <param name="Prompt">What to ask the user for: "Shared key for the VPN connection".</param>
public sealed record PlanSecret(string Name, string Prompt);

/// <summary>
/// A set of ordered changes, shown to the user before anything happens and then applied exactly as shown.
///
/// A plan is plain data without secrets: it is written to the job log and can be read back from there.
/// </summary>
public sealed record ChangePlan
{
    /// <summary>New each time a plan is built. An approval names it, so a rebuilt plan needs a new review.</summary>
    public required Guid Id { get; init; }

    /// <summary>Names the executor that applies it: "azure.network", "hybrid.link".</summary>
    public required string Kind { get; init; }

    /// <summary>
    /// The areas the plan changes, the owning one first. Each must be at Manage, so a hybrid link that
    /// creates an Azure gateway also needs the Azure area.
    /// </summary>
    public required IReadOnlyList<CapabilityArea> Areas { get; init; }

    /// <summary>What the plan changes as a whole: "hybrid:lab1". Only one plan per scope runs at a time.</summary>
    public required string Scope { get; init; }

    /// <summary>True when no other job may run at the same time, because the plan replaces what jobs use.</summary>
    public bool RunsAlone { get; init; }

    public required string Title { get; init; }

    public string Summary { get; init; } = "";

    /// <summary>In the order they run.</summary>
    public required IReadOnlyList<ChangeStep> Steps { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Reasons the plan cannot be applied. Any blocker stops it.</summary>
    public IReadOnlyList<string> Blockers { get; init; } = [];

    public CostEstimate? Cost { get; init; }

    /// <summary>What the user types to confirm a destructive plan: normally the name of what is lost.</summary>
    public string? ConfirmationName { get; init; }

    public IReadOnlyList<PlanSecret> Secrets { get; init; } = [];

    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>The executor's own input: the wanted state as JSON. It is logged, so it must not hold a secret.</summary>
    public JsonElement? Payload { get; init; }

    [JsonIgnore] public bool HasChanges => Steps.Any(s => s.Action != ChangeAction.NoChange);

    [JsonIgnore] public bool IsDestructive => Steps.Any(s => s.IsDestructive && s.Action != ChangeAction.NoChange);
}

/// <summary>The user's decision on one plan.</summary>
/// <param name="TypedConfirmation">What the user typed, for a destructive plan.</param>
public sealed record PlanApproval(Guid PlanId, string? TypedConfirmation = null);

/// <summary>The JSON form of plans and their results, in request files and job logs.</summary>
public static class PlanJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Options);

    /// <exception cref="FormatException">The JSON is not a complete value of this type.</exception>
    public static T FromElement<T>(JsonElement element)
    {
        try
        {
            return element.Deserialize<T>(Options)
                ?? throw new FormatException($"The JSON holds no {typeof(T).Name}.");
        }
        catch (JsonException ex)
        {
            throw new FormatException($"The JSON is not a valid {typeof(T).Name}: {ex.Message}", ex);
        }
    }
}
