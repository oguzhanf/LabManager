namespace LabManager.Core.Features;

/// <summary>
/// Orders search results the way a user expects: every word has to be found, the beginning of a name counts
/// more than its middle, and a name counts more than a description.
/// </summary>
public static class SearchRanking
{
    /// <summary>The matching items, best first. With an empty query: all of them, in the order they came.</summary>
    /// <param name="title">The name of an item.</param>
    /// <param name="other">Further texts that may match: keywords, a description.</param>
    public static IReadOnlyList<T> Rank<T>(
        string query, IEnumerable<T> items, Func<T, string> title, Func<T, IEnumerable<string>> other)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return items.ToList();

        return items
            .Select((item, index) => (Item: item, Index: index, Title: title(item), Score: Score(words, title(item), other(item).ToList())))
            .Where(r => r.Score > 0)
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Title.Length)
            .ThenBy(r => r.Index)
            .Select(r => r.Item)
            .ToList();
    }

    /// <summary>Zero when a word is found nowhere.</summary>
    private static int Score(string[] words, string title, List<string> other)
    {
        var total = 0;

        foreach (var word in words)
        {
            var score = title.Equals(word, StringComparison.CurrentCultureIgnoreCase) ? 100
                : title.StartsWith(word, StringComparison.CurrentCultureIgnoreCase) ? 80
                : Math.Max(Find(title, word, atWordStart: 60, inside: 40), other.Select(o => Find(o, word, 20, 10)).DefaultIfEmpty().Max());

            if (score == 0) return 0;
            total += score;
        }

        return total;
    }

    private static int Find(string text, string word, int atWordStart, int inside)
    {
        var best = 0;

        for (var at = text.IndexOf(word, StringComparison.CurrentCultureIgnoreCase);
             at >= 0 && best < atWordStart;
             at = at + 1 < text.Length ? text.IndexOf(word, at + 1, StringComparison.CurrentCultureIgnoreCase) : -1)
        {
            // "lab1-DC1" and "GatewaySubnet" both have two words.
            var starts = at == 0 || !char.IsLetterOrDigit(text[at - 1]) || (char.IsUpper(text[at]) && char.IsLower(text[at - 1]));
            best = Math.Max(best, starts ? atWordStart : inside);
        }

        return best;
    }
}
