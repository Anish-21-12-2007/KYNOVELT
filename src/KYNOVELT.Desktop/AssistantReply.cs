using System.Text.RegularExpressions;

namespace KYNOVELT.Desktop;

internal static partial class AssistantReply
{
    [GeneratedRegex(
        @"\b(?:\d+\s+actions?(?:\(s\))?\s+independently verified|Whole-objective verification is outstanding|Actions independently verified:\s*\d+(?:\s+of\s+\d+)?|(?:Cancelled\.\s*)?Earlier verified actions:\s*\d+|\d+ earlier actions?(?:\(s\))? remain verified|Re-observed\s+\d+\s+controls?|(?:Keyboard\s+)?Input may have reached the target|Window changed, closed, became protected(?: or requires human attention)?(?:\.\s+Refresh the target)?|LaunchedAndFocused|LaunchedBackground|AlreadyRunningFocused)\b[.!]?[ \t]*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InternalStatus();

    [GeneratedRegex(@"\b(?:desktop[._](?:focus_window|list_windows|capture_screen|switch_window|close_app|close_window|click|move|scroll|double_click|press_keys|verify)|window[._](?:focus|observe|list|invoke|enter_text|set_state|drag_select)|application[._](?:list|launch|focus|close)|screen[._]observe|keyboard[._]act|pointer[._]act|vision[._]authorize_image)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ToolIdentifier();

    internal static string Clean(string text) => ToolIdentifier().Replace(InternalStatus().Replace(
        text.Replace("See the activity timeline for what happened.", "", StringComparison.OrdinalIgnoreCase), ""), match =>
        match.Value.ToLowerInvariant().Replace('.', '_') switch
        {
            "desktop_capture_screen" or "screen_observe" => "monitor capture",
            "desktop_focus_window" or "desktop_switch_window" or "window_focus" => "window focus",
            "desktop_list_windows" or "window_list" => "window list",
            "desktop_close_app" or "desktop_close_window" => "window close",
            "desktop_press_keys" or "keyboard_act" => "keyboard shortcut",
            _ => "desktop action"
        }).Trim();

    internal static string WithConfirmedProfile(string reply, string profile)
    {
        string clean = Regex.Replace(reply,
            @"(?im)(?:^|(?<=[.!?])\s+)(?:I (?:couldn['’]t|could not|can['’]t|cannot|was unable to) (?:independently )?(?:confirm|verify) (?:the )?(?:active )?Chrome profile(?: after it opened)?)[.!]?(?=\s|$)", "").Trim();
        return clean.Length == 0 ? $"Selected the {profile} Chrome profile." : clean;
    }

    internal static string WithSavedScreenshot(string reply, string path)
    {
        string description = Regex.Replace(reply,
            @"(?im)(?:^|(?<=[.!?])\s+)(?:I (?:haven['’]t|didn['’]t|couldn['’]t|have not|did not) sav(?:e|ed) (?:the |this |a )?(?:screenshot|image)|I saved (?:the |this |a )?(?:screenshot|image)|Saved screenshot|The screenshot (?:was|is) (?:not )?saved)\b[^\r\n.!?]*(?:\.png)?[.!?]?", "").Trim();
        return (description.Length == 0 ? "" : description + "\n\n") + $"Saved screenshot to {path}";
    }

    internal static string VerifiedWindowSequence(string reply, IReadOnlyList<string> actions)
    {
        // Only summarize a verified sequence of launches followed by a matching close.
        // Preserve unrelated warnings and failures for non-window tasks.
        if (actions.Count < 2 || !actions[^1].StartsWith("Closed ", StringComparison.Ordinal) ||
            actions.Take(actions.Count - 1).Any(a => !a.StartsWith("Opened ", StringComparison.Ordinal)))
            return reply;
        string[] opened = actions.Take(actions.Count - 1).Select(a => a[7..].TrimEnd('.')).ToArray();
        string closed = actions[^1][7..].TrimEnd('.');
        if (!opened.Contains(closed, StringComparer.OrdinalIgnoreCase)) return reply;
        string list = opened.Length == 1 ? opened[0] : string.Join(", ", opened[..^1]) + " and " + opened[^1];
        return $"Opened {list}, then closed {closed}.";
    }

    internal static string DisplaySavedReply(string text, bool localSummary)
    {
        if (text.Trim().Equals("See the activity timeline for what happened.", StringComparison.OrdinalIgnoreCase))
            return "The saved record doesn't confirm the final outcome.";
        if (localSummary && (InternalStatus().IsMatch(text) || ToolIdentifier().IsMatch(text)))
            return text.Contains("Cancelled.", StringComparison.OrdinalIgnoreCase) ? "Stopped." :
                "The saved record doesn't confirm the final outcome.";
        if (!InternalStatus().IsMatch(text) && !ToolIdentifier().IsMatch(text)) return text;

        string clean = Clean(text);
        return clean.Length == 0 ? "No reply was available." : clean;
    }
}
