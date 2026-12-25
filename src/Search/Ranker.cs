namespace DeskShelf;

/// <summary>How well a name answers what has been typed. Pure, so it can be tested on its own.</summary>
internal static class Ranker
{
    /// <summary>Higher is better; 0 means no match.</summary>
    public static int Score(string query, string name)
    {
        query = query.Trim();
        if (query.Length == 0 || name.Length == 0) return 0;
        const StringComparison any = StringComparison.CurrentCultureIgnoreCase;
        if (name.Equals(query, any)) return 100;
        if (name.StartsWith(query, any)) return 90;

        var words = Words(name);
        if (words.Skip(1).Any(w => w.StartsWith(query, any))) return 75;
        var initials = string.Concat(words.Select(w => w[0]));
        if (query.Length > 1 && initials.StartsWith(query, any)) return 70; // "vsc" finds Visual Studio Code
        if (name.Contains(query, any)) return 60;
        var parts = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1 && words.Count >= parts.Length)
        {
            var firstWords = words.Count - parts.Length + 1;
            for (var count = 1; count <= firstWords; count++)
            {
                var prefix = count == 1 ? words[0].StartsWith(parts[0], any) : initials[..count].Equals(parts[0], any);
                if (prefix && parts.Skip(1).Select((part, i) => words[count + i].StartsWith(part, any)).All(matches => matches))
                    return 65; // "vs code" finds Visual Studio Code
            }
        }

        // The letters in order, with gaps: "pchm" finds PyCharm. Tighter matches rank higher.
        if (query.Length < 3) return 0;
        var at = 0;
        var first = -1;
        foreach (var c in query.Where(c => c != ' '))
        {
            while (at < name.Length && char.ToUpperInvariant(name[at]) != char.ToUpperInvariant(c)) at++;
            if (at == name.Length) return 0;
            if (first < 0) first = at;
            at++;
        }
        var gaps = at - first - query.Count(c => c != ' ');
        return gaps > query.Length + 3 ? 0 : Math.Max(10, 40 - gaps * 3 - first);
    }

    // Words split at spaces and punctuation, and where lower case turns to upper: "IntelliJ", "PowerPoint".
    private static List<string> Words(string name)
    {
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i <= name.Length; i++)
        {
            var inside = i < name.Length && char.IsLetterOrDigit(name[i]);
            var hump = inside && start >= 0 && char.IsUpper(name[i]) && char.IsLower(name[i - 1]);
            if (start >= 0 && (!inside || hump)) { words.Add(name[start..i]); start = -1; }
            if (inside && start < 0) start = i;
        }
        return words;
    }

    /// <summary>The best few, with things used often and things on the screen nudged ahead.</summary>
    public static List<T> Rank<T>(string query, IEnumerable<T> items, Func<T, string> name, Func<T, int> favour, int take) =>
        items.Select(item => (item, score: Score(query, name(item))))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score + favour(x.item))
            .ThenBy(x => name(x.item).Length)
            .ThenBy(x => name(x.item), StringComparer.CurrentCultureIgnoreCase)
            .Take(take)
            .Select(x => x.item)
            .ToList();
}
