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

    internal static string Clean(string text) => ToolIdentifier().Replace(InternalStatus().Replace(text, ""), match =>
        match.Value.ToLowerInvariant().Replace('.', '_') switch
        {
            "desktop_capture_screen" or "screen_observe" => "monitor capture",
            "desktop_focus_window" or "desktop_switch_window" or "window_focus" => "window focus",
            "desktop_list_windows" or "window_list" => "window list",
            "desktop_close_app" or "desktop_close_window" => "window close",
            "desktop_press_keys" or "keyboard_act" => "keyboard shortcut",
            _ => "desktop action"
        }).Trim();

    internal static string DisplaySavedReply(string text, bool localSummary)
    {
        if (localSummary && (InternalStatus().IsMatch(text) || ToolIdentifier().IsMatch(text)))
            return text.Contains("Cancelled.", StringComparison.OrdinalIgnoreCase) ? "Stopped." :
                "See the activity timeline for what happened.";
        if (!InternalStatus().IsMatch(text) && !ToolIdentifier().IsMatch(text)) return text;

        string clean = Clean(text);
        return clean.Length == 0 ? "No reply was available." : clean;
    }
}
