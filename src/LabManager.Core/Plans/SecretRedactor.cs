using System.Text.Json;
using System.Text.Json.Nodes;

namespace LabManager.Core.Plans;

/// <summary>
/// Replaces known secret values in text that is about to be shown or logged.
///
/// A safety net, not the plan: nothing should put a secret in a message. But a cloud API or a PowerShell
/// error can repeat its input, and that text must not reach a log.
/// </summary>
public sealed class SecretRedactor
{
    private readonly IReadOnlyList<string> _forms;

    public SecretRedactor(IEnumerable<string>? secrets) =>
        _forms = (secrets ?? [])
            .Where(s => s.Length > 0)
            // As typed, inside JSON that is itself a string value, and inside a URL.
            .SelectMany(s => new[] { s, JsonEncodedText.Encode(s).ToString(), Uri.EscapeDataString(s) })
            .Distinct(StringComparer.Ordinal)
            // Longest first, so a secret that contains another one is replaced whole.
            .OrderByDescending(s => s.Length)
            .ToList();

    public string Redact(string text)
    {
        foreach (var form in _forms) text = text.Replace(form, PropertyChange.Hidden, StringComparison.Ordinal);
        return text;
    }

    /// <summary>
    /// Replaces secrets in every string value below this node. Works on values rather than on the finished
    /// JSON text, so a secret that looks like JSON cannot break the record. Returns true when it found one.
    /// </summary>
    public bool Redact(JsonNode? node)
    {
        if (_forms.Count == 0) return false;

        var found = false;

        switch (node)
        {
            case JsonObject obj:
                foreach (var name in obj.Select(p => p.Key).ToList())
                    if (Replace(obj[name], out var value)) { obj[name] = value; found = true; }
                    else found |= Redact(obj[name]);
                break;

            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                    if (Replace(array[i], out var value)) { array[i] = value; found = true; }
                    else found |= Redact(array[i]);
                break;
        }

        return found;
    }

    private bool Replace(JsonNode? node, out JsonNode? replacement)
    {
        replacement = null;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text)) return false;

        var redacted = Redact(text);
        if (ReferenceEquals(redacted, text) || redacted == text) return false;

        replacement = JsonValue.Create(redacted);
        return true;
    }
}
