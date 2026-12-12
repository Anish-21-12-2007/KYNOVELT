using System.Text.Json;
using System.Text.RegularExpressions;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

internal sealed record ChromeProfiles(string Name, string? Directory, bool Active)
{
    private const RegexOptions Flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    internal static bool ValidDirectory(string directory) =>
        Regex.IsMatch(directory, @"\A(?:Default|Profile [0-9]{1,8})\z", RegexOptions.CultureInvariant);

    internal static string? RequestedName(string instruction)
    {
        if (!Regex.IsMatch(instruction, @"\bChrome\b", Flags) ||
            Regex.IsMatch(instruction, @"\b(?:not|never|don['’]?t|without|avoid)\b", Flags)) return null;
        var match = Regex.Match(instruction,
            """\b(?:select|choose|click|use|using|with|switch to|open|in)\s+(?:(?:on|my|the|a|Chrome)\s+)*["']?(?<name>(?!(?:and|then|select|click|use)\b)[\p{L}\d_-]+(?: (?!(?:and|then|select|click|use)\b)[\p{L}\d_-]+){0,3}?)["']?\s+(?:profile|account)\b""", Flags);
        if (!match.Success) match = Regex.Match(instruction,
            """\b(?:profile|account)\s+(?:named |called )?["']?(?<name>[\p{L}\d_-]+)(?![\p{L}\d_-])""", Flags);
        string name = match.Groups["name"].Value;
        if (name.Length is 0 or > 64 || Regex.IsMatch(name, @"\b(and|then|chrome|profile|account|in|on|with|for|select|search|click|use)\b", Flags))
            return null;
        return name;
    }

    internal static ChromeProfiles Read(string name, string? localState = null)
    {
        var missing = new ChromeProfiles(name, null, false);
        try
        {
            string path = localState ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Google", "Chrome", "User Data", "Local State");
            CommandCatalog.EnsureNoReparseSegments(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length is <= 0 or > 8 * 1024 * 1024) return missing;
            using var document = JsonDocument.Parse(file);
            var profile = document.RootElement.GetProperty("profile");
            var matches = profile.GetProperty("info_cache").EnumerateObject().Where(e =>
                ValidDirectory(e.Name) && e.Value.TryGetProperty("name", out var label) &&
                name.Equals(label.GetString(), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length != 1) return missing;
            string directory = matches[0].Name;
            bool active = profile.TryGetProperty("last_used", out var used) && used.GetString() == directory ||
                profile.TryGetProperty("last_active_profiles", out var list) && list.ValueKind == JsonValueKind.Array &&
                list.EnumerateArray().Any(item => item.GetString() == directory);
            return new(name, directory, active);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or
            KeyNotFoundException or JsonException or RejectedRequest)
        {
            return missing;
        }
    }

    internal bool MatchesCard(string label) =>
        Regex.IsMatch(label, @"(?:^|\bprofile[: ]+)" + Regex.Escape(Name) + @"(?:$|[,\r\n]| profile\b)", Flags);
}
