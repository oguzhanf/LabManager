using System.Text;
using System.Text.RegularExpressions;

namespace LabManager.Agent.Chat;

public enum AnswerPartKind
{
    Paragraph,
    Heading,
    ListItem,

    /// <summary>Lines whose spacing matters: a code block or a table.</summary>
    Code,
}

/// <summary>A piece of text with one look.</summary>
public sealed record AnswerRun(string Text, bool IsBold = false, bool IsCode = false);

/// <param name="Marker">For a list item: the bullet or the number before it.</param>
/// <param name="Level">For a list item: how deep it is nested, from 0.</param>
public sealed record AnswerPart(AnswerPartKind Kind, IReadOnlyList<AnswerRun> Runs, string Marker = "", int Level = 0);

/// <summary>
/// Splits a model's answer into parts to show. Understands the little Markdown that models use in a chat and
/// leaves everything else as it is.
///
/// Links are not made clickable: a model must not be able to hide where one goes behind a friendly text.
/// </summary>
public static partial class AnswerText
{
    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+(?<text>.+?)\s*#*\s*$")]
    private static partial Regex HeadingLine();

    [GeneratedRegex(@"^(?<indent>\s*)(?<marker>[-*+•]|\d{1,3}[.)])\s+(?<text>.+)$")]
    private static partial Regex ListLine();

    [GeneratedRegex(@"`(?<code>[^`\n]+)`|\*\*(?<bold>[^*\n]+)\*\*|__(?<bold>[^_\n]+)__")]
    private static partial Regex Styled();

    /// <summary>Works on a half finished answer as well, so it can be called again for each piece that arrives.</summary>
    public static IReadOnlyList<AnswerPart> Parse(string text)
    {
        var parts = new List<AnswerPart>();
        var paragraph = new StringBuilder();
        StringBuilder? code = null;
        var isTable = false;

        void EndParagraph()
        {
            if (paragraph.Length > 0) parts.Add(new AnswerPart(AnswerPartKind.Paragraph, RunsOf(paragraph.ToString())));
            paragraph.Clear();
        }

        void EndCode()
        {
            if (code is { Length: > 0 }) parts.Add(new AnswerPart(AnswerPartKind.Code, [new AnswerRun(code.ToString(), IsCode: true)]));
            code = null;
            isTable = false;
        }

        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var isFence = line.TrimStart().StartsWith("```", StringComparison.Ordinal);

            if (code is not null && !isTable)
            {
                if (isFence) EndCode();
                else AppendLine(code, line);
                continue;
            }

            if (line.TrimStart().StartsWith('|'))
            {
                EndParagraph();
                isTable = true;
                AppendLine(code ??= new StringBuilder(), line);
                continue;
            }

            EndCode();

            if (isFence)
            {
                EndParagraph();
                code = new StringBuilder();
            }
            else if (string.IsNullOrWhiteSpace(line))
            {
                EndParagraph();
            }
            else if (HeadingLine().Match(line) is { Success: true } heading)
            {
                EndParagraph();
                parts.Add(new AnswerPart(AnswerPartKind.Heading, RunsOf(heading.Groups["text"].Value)));
            }
            else if (ListLine().Match(line) is { Success: true } item)
            {
                EndParagraph();
                var marker = item.Groups["marker"].Value;
                parts.Add(new AnswerPart(AnswerPartKind.ListItem, RunsOf(item.Groups["text"].Value),
                    char.IsDigit(marker[0]) ? marker : "•", item.Groups["indent"].Value.Replace("\t", "    ").Length / 2));
            }
            else
            {
                AppendLine(paragraph, line.TrimEnd());
            }
        }

        EndParagraph();
        EndCode();
        return parts;
    }

    private static void AppendLine(StringBuilder text, string line)
    {
        if (text.Length > 0) text.Append('\n');
        text.Append(line);
    }

    private static List<AnswerRun> RunsOf(string text)
    {
        var runs = new List<AnswerRun>();
        var at = 0;

        foreach (Match match in Styled().Matches(text))
        {
            if (match.Index > at) runs.Add(new AnswerRun(text[at..match.Index]));
            runs.Add(match.Groups["code"] is { Success: true } code
                ? new AnswerRun(code.Value, IsCode: true)
                : new AnswerRun(match.Groups["bold"].Value, IsBold: true));
            at = match.Index + match.Length;
        }

        if (at < text.Length) runs.Add(new AnswerRun(text[at..]));
        return runs;
    }
}
