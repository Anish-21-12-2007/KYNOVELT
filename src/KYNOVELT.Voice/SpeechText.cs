using System.Text.RegularExpressions;

namespace KYNOVELT.Voice;

public static class TtsTextSanitizer
{
    public static string ConciseReply(string text, int budget = 480)
    {
        if (budget <= 0) return "";
        string clean = Sanitize(text);
        if (clean.Length <= budget) return clean;
        int sentence = clean.LastIndexOfAny(['.', '!', '?'], budget - 1);
        if (sentence >= 0) return clean[..(sentence + 1)];
        int space = clean.LastIndexOf(' ', budget - 1);
        return space > 0 ? clean[..space].TrimEnd(',', ':', '-') + "." : "";
    }

    public static string Sanitize(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        text = Regex.Replace(text, @"(?s)(\x60{3}|~~~).*?(?:\1|\z)", " code snippet ");
        text = Regex.Replace(text, @"!?\[([^\]\r\n]+)\]\((?:[^()\r\n]|\([^()\r\n]*\))*\)", "$1",
            RegexOptions.NonBacktracking);
        text = Regex.Replace(text, @"(?m)^[ \t]*(?:#{1,6}|[-+*>]|\d+[.)])[ \t]+", "");
        text = Regex.Replace(text, @"(?m)^[ \t]*[-=_*]{3,}[ \t]*$", "");
        text = Regex.Replace(text, @"[\x60*~]|__|(?<!\w)_|_(?!\w)", "").Replace('_',' ');
        text = Regex.Replace(text, @"(?im)\bcompleted\s+\d+(?:\s*(?:of|/)\s*\d+)?\s+actions?\b[.:!; -]*", "");
        text = Regex.Replace(text, @"(?im)^\s*(?:verification (?:evidence|details)|verified by|tool results?|action log|evidence|sha-?256)\s*[:·].*$", "");
        text = Regex.Replace(text, @"[|►→✓✔•◆]+", " ");
        return Regex.Replace(text, @"[^\S\n]+", " ").Trim();
    }
}

public static class SpeechNames
{
    public const string Defaults = "KYNOVELT\nAntigravity\nWin+Shift+R\nUppala Anish\nGitHub\nLegionSpace\nPowerShell\nPerplexity\nVS Code\nCopilot\nChrome\nEdge\nCodex\nGemini\n" +
        "gino weld -> KYNOVELT\nknovelt -> KYNOVELT\nknovelt trepo -> KYNOVELT repo\n" +
        "git hub -> GitHub\nlegion space -> LegionSpace\npower shell -> PowerShell\nukpale rish -> Uppala Anish";

    private static Dictionary<string,string> Entries(string? vocabulary)
    {
        var names = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in (vocabulary ?? Defaults).Split('\n').Take(100))
        {
            var pair = line.Split("->", 2, StringSplitOptions.TrimEntries);
            if (pair.Any(s => s.Length is 0 or > 80 || s.Any(char.IsControl))) continue;
            names[pair[0]] = pair[^1];
            names.TryAdd(pair[^1], pair[^1]);
        }
        return names;
    }

    public static string Prompt(string? vocabulary) =>
        string.Join(", ", Entries(vocabulary).Values.Distinct(StringComparer.OrdinalIgnoreCase).Take(60));

    public static string Correct(string text, string? vocabulary)
    {
        var names = Entries(vocabulary);
        if (names.Count == 0 || text.Length == 0) return text;
        var pattern = @"(?<![\w])(?:" + string.Join("|", names.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape)) + @"|[\p{L}]{7,})(?![\w])";
        return Regex.Replace(text, pattern, m =>
        {
            if (names.TryGetValue(m.Value, out var exact)) return exact;
            // One phonetic near-match for long names only. Never expand a fuzzy alias into an instruction.
            var candidates = names.Values.Where(s => s.Length >= 7 && s.All(char.IsLetter) &&
                s.Length == m.Length && char.ToUpperInvariant(s[0]) == char.ToUpperInvariant(m.Value[0]) &&
                s.Zip(m.Value).Count(p => char.ToUpperInvariant(p.First) != char.ToUpperInvariant(p.Second)) == 1)
                .Distinct().Take(2).ToArray();
            return candidates.Length == 1 ? candidates[0] : m.Value;
        }, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
