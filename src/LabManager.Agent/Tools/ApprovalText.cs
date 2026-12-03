using System.Globalization;
using System.Text;

namespace LabManager.Agent.Tools;

/// <summary>
/// Sanitising for text a model controls before it is shown on an approval card.
/// Model text must not be able to fake lines, hide content or reorder what the user reads.
/// </summary>
public static class ApprovalText
{
    public const int SummaryLimit = 160;

    /// <summary>
    /// Null when the value is a plain short single line. Otherwise why not: control, format (bidi,
    /// zero-width) or line-separator characters, or longer than <see cref="AgentTool.MaxValueLength"/>.
    /// </summary>
    public static string? FindUnsafe(string? value)
    {
        if (value is null) return null;
        if (value.Length > AgentTool.MaxValueLength) return $"is longer than {AgentTool.MaxValueLength} characters";
        foreach (var ch in value)
        {
            var c = char.GetUnicodeCategory(ch);
            if (c is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return $"contains a control or invisible character (U+{(int)ch:X4})";
        }

        return null;
    }

    /// <summary>
    /// One plain line: control characters, newlines and invisible format characters (bidi overrides,
    /// zero-width) are dropped or become spaces, whitespace is collapsed and the result is capped.
    /// </summary>
    public static string Line(string? text, int maxLength = SummaryLimit)
    {
        if (string.IsNullOrEmpty(text)) return "";

        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            var category = char.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.Format) continue; // bidi overrides/isolates, zero-width, BOM
            if (char.IsWhiteSpace(ch) || category is UnicodeCategory.Control
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
            sb.Append(ch);
        }

        var line = sb.ToString();
        if (line.Length <= maxLength) return line;

        var cut = maxLength;
        if (char.IsLowSurrogate(line[cut])) cut--; // do not split a surrogate pair
        return line[..cut].TrimEnd() + "…";
    }

    /// <summary>
    /// The full text with nothing hidden: line breaks and tabs stay, every other control, bidi or
    /// invisible character becomes a visible marker such as &lt;U+202E&gt;.
    /// </summary>
    public static string Visible(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\n' || ch == '\t') { sb.Append(ch); continue; }
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') continue; // CRLF: keep the \n only
                sb.Append("<U+000D>");
                continue;
            }

            var category = char.GetUnicodeCategory(ch);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                sb.Append("<U+").Append(((int)ch).ToString("X4", CultureInfo.InvariantCulture)).Append('>');
            else
                sb.Append(ch);
        }

        return sb.ToString();
    }
}
