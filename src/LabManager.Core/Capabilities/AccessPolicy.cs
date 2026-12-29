using System.Text.Json;

namespace LabManager.Core.Capabilities;

/// <summary>
/// Answers what the app may do in each area. Services take this and check it themselves, so a page or
/// an assistant tool that forgets to check still cannot get past it.
/// </summary>
public interface IAccessPolicy
{
    AccessLevel GetLevel(CapabilityArea area);

    /// <summary>Raised after a level changed, on the thread that changed it.</summary>
    event EventHandler<AccessLevelChangedEventArgs>? Changed;
}

public sealed class AccessLevelChangedEventArgs(CapabilityArea area, AccessLevel oldLevel, AccessLevel newLevel)
    : EventArgs
{
    public CapabilityArea Area { get; } = area;
    public AccessLevel OldLevel { get; } = oldLevel;
    public AccessLevel NewLevel { get; } = newLevel;
}

/// <summary>An operation needed a higher access level than its area has. The message is ready to show.</summary>
public sealed class AccessDeniedException(
    CapabilityArea area, AccessLevel required, AccessLevel actual, string operation)
    : InvalidOperationException(
        $"{operation} needs {required} access to {AreaCatalog.Get(area).Title}, which is set to {actual}. " +
        "You can change this on the Capabilities page.")
{
    public CapabilityArea Area { get; } = area;
    public AccessLevel Required { get; } = required;
    public AccessLevel Actual { get; } = actual;
}

public static class AccessPolicyExtensions
{
    /// <summary>True when the area is at least View. An area of null means "always available".</summary>
    public static bool CanView(this IAccessPolicy policy, CapabilityArea? area) =>
        area is not { } known || policy.GetLevel(known) >= AccessLevel.View;

    /// <summary>True when the area is at Manage. An area of null means "always available".</summary>
    public static bool CanManage(this IAccessPolicy policy, CapabilityArea? area) =>
        area is not { } known || policy.GetLevel(known) >= AccessLevel.Manage;

    /// <summary>Throws <see cref="AccessDeniedException"/> unless the area has the level.</summary>
    /// <param name="operation">What was attempted, as the start of a sentence: "Starting a machine".</param>
    public static void Require(
        this IAccessPolicy policy, CapabilityArea area, AccessLevel required, string operation)
    {
        var actual = policy.GetLevel(area);
        if (actual < required) throw new AccessDeniedException(area, required, actual, operation);
    }

    /// <summary>
    /// The refusal as text, for services that report failures instead of throwing. Null when the area has the level.
    /// </summary>
    public static string? WhyNot(
        this IAccessPolicy policy, CapabilityArea area, AccessLevel required, string operation)
    {
        var actual = policy.GetLevel(area);
        return actual < required ? new AccessDeniedException(area, required, actual, operation).Message : null;
    }

    public static void RequireView(this IAccessPolicy policy, CapabilityArea area, string operation) =>
        policy.Require(area, AccessLevel.View, operation);

    public static void RequireManage(this IAccessPolicy policy, CapabilityArea area, string operation) =>
        policy.Require(area, AccessLevel.Manage, operation);
}

/// <summary>Where the chosen levels are kept. The app keeps them in the secured state folder.</summary>
public interface IAccessLevelStore
{
    /// <summary>
    /// The saved levels, or null when none were ever saved. Throws when saved levels exist but cannot be
    /// read or trusted: that must never look like "none saved", which would restore the defaults.
    /// </summary>
    IReadOnlyDictionary<CapabilityArea, AccessLevel>? Load();

    void Save(IReadOnlyDictionary<CapabilityArea, AccessLevel> levels);
}

/// <summary>
/// The access levels in force, loaded from and saved to an <see cref="IAccessLevelStore"/>.
///
/// Fails closed: when the saved levels cannot be read or trusted, no area is higher than View until the
/// user sets the levels again, and <see cref="Problem"/> says why.
/// </summary>
public sealed class AccessPolicy : IAccessPolicy
{
    private readonly IAccessLevelStore _store;
    private readonly object _gate = new();
    private Dictionary<CapabilityArea, AccessLevel> _levels;

    public AccessPolicy(IAccessLevelStore store)
    {
        _store = store;
        (_levels, Problem) = Read();
    }

    /// <summary>Why the saved levels are not in force, or null when all is well.</summary>
    public string? Problem { get; private set; }

    public event EventHandler<AccessLevelChangedEventArgs>? Changed;

    public AccessLevel GetLevel(CapabilityArea area)
    {
        lock (_gate) return _levels.TryGetValue(area, out var level) ? level : AccessLevel.Off;
    }

    /// <summary>
    /// Saves the new level, then puts it in force. When saving fails it throws and nothing changes, so
    /// what is shown always matches what is stored.
    /// </summary>
    public void SetLevel(CapabilityArea area, AccessLevel level)
    {
        if (!Enum.IsDefined(level)) throw new ArgumentOutOfRangeException(nameof(level), level, "Unknown access level.");
        _ = AreaCatalog.Get(area);

        AccessLevel old;
        lock (_gate)
        {
            old = _levels[area];

            // With a problem pending, saving also replaces the unreadable file with what is in force now.
            if (old == level && Problem is null) return;

            var next = new Dictionary<CapabilityArea, AccessLevel>(_levels) { [area] = level };
            _store.Save(next);
            _levels = next;
            Problem = null;
        }

        if (old != level) Changed?.Invoke(this, new AccessLevelChangedEventArgs(area, old, level));
    }

    private (Dictionary<CapabilityArea, AccessLevel> Levels, string? Problem) Read()
    {
        try
        {
            var saved = _store.Load();

            // An area added by a later version is not in an older file: it starts at its default.
            return (AreaCatalog.All.ToDictionary(
                a => a.Area,
                a => saved is not null && saved.TryGetValue(a.Area, out var level) ? level : a.DefaultLevel), null);
        }
        catch (Exception ex)
        {
            return (AreaCatalog.All.ToDictionary(a => a.Area, _ => AccessLevel.View),
                "The saved access levels could not be read, so every area is limited to View until you set a level. " +
                ex.Message);
        }
    }
}

/// <summary>The stored form of the access levels.</summary>
public static class AccessLevelJson
{
    private const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string Serialize(IReadOnlyDictionary<CapabilityArea, AccessLevel> levels) =>
        JsonSerializer.Serialize(new
        {
            version = CurrentVersion,
            levels = levels.OrderBy(l => l.Key).ToDictionary(l => l.Key.ToString(), l => l.Value.ToString()),
        }, Indented);

    /// <summary>
    /// Reads levels. Areas this version does not know are skipped. Anything else that is not exactly
    /// understood throws <see cref="FormatException"/>, so the policy fails closed.
    /// </summary>
    public static IReadOnlyDictionary<CapabilityArea, AccessLevel> Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("version", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var number) || number != CurrentVersion
                || !root.TryGetProperty("levels", out var levels)
                || levels.ValueKind != JsonValueKind.Object)
                throw new FormatException("The access level file has an unknown format.");

            var result = new Dictionary<CapabilityArea, AccessLevel>();

            foreach (var entry in levels.EnumerateObject())
            {
                if (!TryParseName<CapabilityArea>(entry.Name, out var area)) continue;

                if (entry.Value.ValueKind != JsonValueKind.String
                    || !TryParseName<AccessLevel>(entry.Value.GetString(), out var level))
                    throw new FormatException($"The access level file has an unknown level for {entry.Name}.");

                result[area] = level;
            }

            return result;
        }
        catch (JsonException ex)
        {
            throw new FormatException("The access level file is damaged.", ex);
        }
    }

    /// <summary>Exact names only: Enum.TryParse would also accept numbers and comma-separated lists.</summary>
    private static bool TryParseName<T>(string? text, out T value) where T : struct, Enum
    {
        foreach (var candidate in Enum.GetValues<T>())
        {
            if (candidate.ToString() != text) continue;
            value = candidate;
            return true;
        }

        value = default;
        return false;
    }
}
