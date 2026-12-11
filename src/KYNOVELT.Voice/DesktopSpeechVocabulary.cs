using System.Text.RegularExpressions;

namespace KYNOVELT.Voice;

internal static partial class DesktopSpeechVocabulary
{
    [GeneratedRegex(@"\b(?<verb>open|close|launch|start|focus|switch to|select)\s+(?<app>microsoft e(?=[.?!,;]|$|\s+then\b)|microsoft edge|google chrome|vs code|visual studio code|copi(?:lot)?|lenov(?:o)? van(?:tage)?|windows power\s?shell|power\s?shell|perplexity|codex|gemini|kynovelt)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppCommand();

    internal static string Apply(string text, bool english) => english
        ? AppCommand().Replace(text, match => match.Groups["verb"].Value + " " +
            (match.Groups["app"].Value.ToLowerInvariant() switch
            {
                "microsoft e" or "microsoft edge" => "Microsoft Edge",
                "google chrome" => "Google Chrome",
                "vs code" => "VS Code",
                "visual studio code" => "Visual Studio Code",
                "copi" or "copilot" => "Copilot",
                "lenov van" or "lenovo van" or "lenov vantage" or "lenovo vantage" => "Lenovo Vantage",
                "windows power shell" or "windows powershell" => "Windows PowerShell",
                "power shell" or "powershell" => "PowerShell",
                "perplexity" => "Perplexity",
                "codex" => "Codex",
                "gemini" => "Gemini",
                _ => "KYNOVELT"
            }))
        : text;
}
