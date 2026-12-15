using System.Globalization;
using System.Text.RegularExpressions;

namespace PiSharp.Tui;

public static class TuiFuzzy
{
    private static double ScorePositions(string textLower, IReadOnlyList<int> positions)
    {
        double score = 0;
        var lastMatchIndex = -1;
        var consecutive = 0;
        foreach (var i in positions)
        {
            if (lastMatchIndex == i - 1) { consecutive++; score -= consecutive * 5; }
            else
            {
                consecutive = 0;
                if (lastMatchIndex >= 0) score += (i - lastMatchIndex - 1) * 2;
            }
            if (i == 0 || "-_./:".Contains(textLower[i - 1]) || char.IsWhiteSpace(textLower[i - 1])) score -= 10;
            score += i * 0.1;
            lastMatchIndex = i;
        }
        return score;
    }

    private static (bool Matches, double Score) MatchQuery(string query, string textLower)
    {
        if (query.Length == 0) return (true, 0);
        if (query.Length > textLower.Length) return (false, 0);
        var positions = new List<int>();
        var last = -1;
        for (var qi = 0; qi < query.Length; qi++)
        {
            var i = textLower.IndexOf(query[qi], last + 1);
            if (i == -1) return (false, 0);
            positions.Add(i); last = i;
        }
        var score = ScorePositions(textLower, positions);
        for (var start = textLower.IndexOf(query, StringComparison.Ordinal); start != -1; start = textLower.IndexOf(query, start + 1, StringComparison.Ordinal))
        {
            for (var k = 0; k < positions.Count; k++) positions[k] = start + k;
            score = Math.Min(score, ScorePositions(textLower, positions));
        }
        if (query == textLower) score -= 100;
        return (true, score);
    }

    public static (bool Matches, double Score) FuzzyMatch(string query, string text)
    {
        var q = query.ToLowerInvariant(); var t = text.ToLowerInvariant();
        var primary = MatchQuery(q, t);
        if (primary.Matches) return primary;
        var m1 = Regex.Match(q, @"^([a-z]+)([0-9]+)$");
        var m2 = Regex.Match(q, @"^([0-9]+)([a-z]+)$");
        var swapped = m1.Success ? m1.Groups[2].Value + m1.Groups[1].Value : m2.Success ? m2.Groups[2].Value + m2.Groups[1].Value : "";
        if (swapped.Length == 0) return primary;
        var sw = MatchQuery(swapped, t);
        if (!sw.Matches) return primary;
        return (true, sw.Score + 5);
    }

    public static List<T> FuzzyFilter<T>(IEnumerable<T> items, string query, Func<T, string> getText)
    {
        if (string.IsNullOrWhiteSpace(query)) return items.ToList();
        var tokens = Regex.Split(query.Trim(), @"[\s/]+").Where(t => t.Length > 0).ToList();
        if (tokens.Count == 0) return items.ToList();
        var results = new List<(T Item, double Score, int Index)>();
        var idx = 0;
        foreach (var item in items)
        {
            var text = getText(item);
            double total = 0; var all = true;
            foreach (var token in tokens)
            {
                var m = FuzzyMatch(token, text);
                if (m.Matches) total += m.Score;
                else { all = false; break; }
            }
            if (all) results.Add((item, total, idx));
            idx++;
        }
        return results.OrderBy(r => r.Score).ThenBy(r => r.Index).Select(r => r.Item).ToList();
    }
}
