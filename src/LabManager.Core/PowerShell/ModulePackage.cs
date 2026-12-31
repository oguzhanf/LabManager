using System.Text.RegularExpressions;

namespace LabManager.Core.PowerShell;

/// <summary>
/// The versions of a module that will do, as packages write them: "2.3.37" for that version or a newer one, "[2.3.37]" for
/// exactly that one, "[2.0, 3.0)" for what is between two, and "(, )" for any.
/// </summary>
public sealed class VersionRange
{
    public static VersionRange Any { get; } = new("any version", null, null);

    private readonly string _text;
    private readonly Version? _from, _to;
    private readonly bool _leavesOutFrom, _leavesOutTo;

    private VersionRange(string text, Version? from, Version? to, bool leavesOutFrom = false, bool leavesOutTo = false) =>
        (_text, _from, _to, _leavesOutFrom, _leavesOutTo) = (text, from, to, leavesOutFrom, leavesOutTo);

    public static VersionRange AtLeast(string version) => new($"{version} or newer", Read(version), null);

    public static VersionRange Exactly(string version) => new(version, Read(version), Read(version));

    /// <exception cref="FormatException">It is none of these.</exception>
    public static VersionRange Parse(string? text)
    {
        text = text?.Trim() ?? "";
        if (text.Length == 0) return Any;
        if (text[0] is not ('[' or '(')) return AtLeast(text);
        if (text.Length < 3 || text[^1] is not (']' or ')')) throw new FormatException($"'{text}' is no range of versions.");

        var parts = text[1..^1].Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 1) return Exactly(parts[0]);
        if (parts.Length > 2) throw new FormatException($"'{text}' is no range of versions.");

        var (from, to) = (parts[0].Length > 0 ? Read(parts[0]) : null, parts[1].Length > 0 ? Read(parts[1]) : null);
        return from is null && to is null ? Any
            : to is null && text[0] == '[' ? AtLeast(parts[0])
            : new(text, from, to, text[0] == '(', text[^1] == ')');
    }

    public bool Contains(Version version) =>
        (_from is null || (_leavesOutFrom ? version > _from : version >= _from)) && (_to is null || (_leavesOutTo ? version < _to : version <= _to));

    public override string ToString() => _text;

    /// <summary>A preview counts like the release it is for.</summary>
    private static Version Read(string text) => ModuleVersions.Parse(text.Split('-')[0]) ?? throw new FormatException($"'{text}' is no version.");
}

/// <summary>A module that something needs.</summary>
public sealed record ModuleNeed(string Name, VersionRange Versions);

/// <summary>One release of a module that can be installed.</summary>
/// <param name="Address">Where the package is. A source can keep it on another server.</param>
/// <param name="Sha512">The hash of the package in Base64, or null when the source does not name one.</param>
public sealed partial record ModulePackage(string Name, string Version, string Address, string? Sha512)
{
    /// <summary>A name becomes a folder and a part of an address, so it cannot be just anything.</summary>
    public static bool IsName(string name) => UsableName().IsMatch(name);

    [GeneratedRegex("^[A-Za-z0-9_]([A-Za-z0-9_.-]{0,98}[A-Za-z0-9_])?$")]
    private static partial Regex UsableName();
}

/// <summary>What a source says about a release.</summary>
/// <param name="Needs">What it needs. Null when the source does not know that yet: some look into a package only when somebody has downloaded it.</param>
public sealed record ModuleRelease(ModulePackage Package, Version Version, IReadOnlyList<ModuleNeed>? Needs);
