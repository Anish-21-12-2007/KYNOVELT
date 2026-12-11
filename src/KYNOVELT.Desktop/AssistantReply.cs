using System.Text.RegularExpressions;

namespace KYNOVELT.Desktop;

internal static partial class AssistantReply
{
    [GeneratedRegex(
        @"\b(?:\d+\s+actions?(?:\(s\))?\s+independently verified|Whole-objective verification is outstanding|Actions independently verified:\s*\d+(?:\s+of\s+\d+)?|(?:Cancelled\.\s*)?Earlier verified actions:\s*\d+|\d+ earlier actions?(?:\(s\))? remain verified|Listed\s+\d+\s+open Windows applications|Re-observed\s+\d+\s+controls?|(?:Keyboard\s+)?Input may have reached the target|Window changed, closed, became protected(?: or requires human attention)?(?:\.\s+Refresh the target)?|LaunchedAndFocused|LaunchedBackground|AlreadyRunningFocused)\b[.!]?[ \t]*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InternalStatus();

    internal static string Clean(string text) => InternalStatus().Replace(text, "").Trim();

    internal static string DisplaySavedReply(string text, bool localSummary)
    {
        if (!InternalStatus().IsMatch(text)) return text;
        if (localSummary)
            return text.Contains("Cancelled.", StringComparison.OrdinalIgnoreCase) ? "Stopped." :
                "I couldn't confirm that the task finished.";

        string clean = Clean(text);
        return clean.Length == 0 ? "No reply was available." : clean;
    }
}
