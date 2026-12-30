using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LabManager.Azure.Arm;

/// <summary>Reads, compares and changes the JSON of Azure resources.</summary>
public static class ArmJson
{
    // ---- Reading ----

    /// <param name="path">Property names with dots: "properties.addressSpace.addressPrefixes".</param>
    public static JsonNode? At(this JsonNode? node, string path)
    {
        foreach (var name in path.Split('.')) node = Property(node, name);
        return node;
    }

    /// <summary>The text at a path, or an empty string. Numbers and booleans count as text.</summary>
    public static string Text(this JsonNode? node, string path) => Scalar(node.At(path)) ?? "";

    public static bool Flag(this JsonNode? node, string path) => node.At(path) is JsonValue value && value.TryGetValue(out bool flag) && flag;

    public static int Number(this JsonNode? node, string path) =>
        int.TryParse(node.Text(path), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;

    public static IReadOnlyList<string> Texts(this JsonNode? node, string path) =>
        node.At(path) is JsonArray array ? [.. array.Select(Scalar).OfType<string>()] : [];

    public static IReadOnlyList<JsonObject> Items(this JsonNode? node, string path) =>
        node.At(path) is JsonArray array ? [.. array.OfType<JsonObject>()] : [];

    public static IReadOnlyDictionary<string, string> Tags(this JsonNode? node) =>
        (node.At("tags") as JsonObject ?? []).ToDictionary(t => t.Key, t => Scalar(t.Value) ?? "", StringComparer.OrdinalIgnoreCase);

    public static string Id(this JsonNode? node) => node.Text("id");

    public static string Name(this JsonNode? node) => node.Text("name");

    /// <summary>The short form of a region: "West Europe" is "westeurope".</summary>
    public static string Region(string name) => name.Replace(" ", "").ToLowerInvariant();

    private static string? Scalar(JsonNode? node) => node is JsonValue value
        ? value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString()
        : null;

    private static JsonNode? Property(JsonNode? node, string name) => node is JsonObject parent
        ? parent.TryGetPropertyValue(name, out var exact) ? exact
            : parent.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value
        : null;

    // ---- Comparing ----

    /// <summary>True when the live resource has every value that is wanted. See <see cref="FindDifference"/>.</summary>
    public static bool Has(JsonNode? live, JsonNode? wanted) => FindDifference(wanted, live) is null;

    /// <summary>
    /// Finds the first value of <paramref name="wanted"/> that <paramref name="live"/> does not have. Azure adds
    /// properties of its own, so what only the live resource has does not count. Null in what is wanted means
    /// "not set".
    /// </summary>
    /// <returns>The path of the difference, or null when there is none.</returns>
    public static string? FindDifference(JsonNode? wanted, JsonNode? live, string path = "")
    {
        switch (wanted)
        {
            case null:
                return IsUnset(live) ? null : path;

            case JsonObject fields:
                foreach (var (name, value) in fields)
                    if (FindDifference(value, Property(live, name), Join(path, name)) is { } difference)
                        return difference;
                return null;

            case JsonArray list:
                if (live is not JsonArray liveList) return list.Count == 0 && live is null ? null : path;
                if (list.Count != liveList.Count) return path;
                for (var i = 0; i < list.Count; i++)
                    if (FindDifference(list[i], Counterpart(list[i], liveList, i), $"{path}[{i}]") is { } difference)
                        return difference;
                return null;

            default:
                return SameValue(Scalar(wanted)!, Scalar(live), path) ? null : path;
        }
    }

    /// <summary>
    /// The first value a patch would change that is neither as the patch wants it nor as it was at the review, or
    /// null when the patch still fits.
    /// </summary>
    public static string? FindConflict(JsonObject patch, JsonObject? atReview, JsonNode? live, string path = "")
    {
        foreach (var (name, value) in patch)
        {
            var here = Join(path, name);
            var (before, now) = (Property(atReview, name), Property(live, name));

            if (value is JsonObject changes)
            {
                if (FindConflict(changes, before as JsonObject, now, here) is { } conflict) return conflict;
            }
            else if (FindDifference(value, now, here) is not null
                && (FindDifference(before, now, here) ?? FindDifference(now, before, here)) is not null)
            {
                return here;
            }
        }

        return null;
    }

    /// <summary>An item with a name is the same item wherever it is in the list. For all others the order counts.</summary>
    private static JsonNode? Counterpart(JsonNode? item, JsonArray list, int index) =>
        item is JsonObject && item.Name() is { Length: > 0 } name
            ? list.FirstOrDefault(i => i.Name().Equals(name, StringComparison.OrdinalIgnoreCase))
            : list[index];

    private static bool SameValue(string wanted, string? live, string path)
    {
        if (live is null) return wanted.Length == 0;

        // The value of a tag is free text. Everywhere else Azure ignores case, and often answers in another one.
        if (path.StartsWith("tags.", StringComparison.OrdinalIgnoreCase)) return wanted == live;
        return wanted.Equals(live, StringComparison.OrdinalIgnoreCase) || (path == "location" && Region(wanted) == Region(live));
    }

    private static bool IsUnset(JsonNode? node) =>
        node is null or JsonArray { Count: 0 } or JsonObject { Count: 0 } || Scalar(node) is { Length: 0 };

    private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";

    // ---- Changing ----

    /// <summary>
    /// Applies a JSON merge patch (RFC 7386): objects are merged, null removes a property, and everything else,
    /// lists included, is replaced.
    /// </summary>
    public static JsonObject Merge(JsonObject target, JsonObject patch)
    {
        var result = (JsonObject)target.DeepClone();
        foreach (var (name, value) in patch)
        {
            var key = result.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Key ?? name;
            if (value is null) result.Remove(key);
            else result[key] = value is JsonObject changes ? Merge(result[key] as JsonObject ?? [], changes) : value.DeepClone();
        }

        return result;
    }

    /// <summary>What a resource has now for each value a patch would change, in the shape of the patch.</summary>
    public static JsonObject ValuesFor(JsonObject patch, JsonNode? live)
    {
        var result = new JsonObject();
        foreach (var (name, value) in patch)
        {
            var now = Property(live, name);
            result[name] = value is JsonObject changes ? ValuesFor(changes, now) : now?.DeepClone();
        }

        return result;
    }
}
