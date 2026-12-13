using System.Text.Json;
using System.Text.RegularExpressions;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

internal sealed record ChromeProfiles(string Name, string? Directory, bool Active)
{
    private const RegexOptions Flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // Only the original user instruction supplies navigation. Never interpret provider
    // tool arguments, observed page text, or a profile name as a URL.
    internal static Uri? Destination(string instruction)
    {
        if (instruction.Length > 2048 || instruction.Any(char.IsControl) ||
            Regex.IsMatch(instruction, @"\b(?:not|never|don['’]?t|without|avoid|edge browser|firefox)\b", Flags) ||
            EntryContent.LooksSecret(instruction)) return null;
        var text = Regex.Replace(instruction.Trim(), @"\s+(?:in|on|using)\s+(?:google\s+)?chrome[.!]?$", "", Flags);
        var match = Regex.Matches(text,
            @"(?:^|\b(?:and |then |chrome )|,\s*)(?<verb>search(?: for)?|go to|navigate to|visit|open)\s+(?=(?<value>.{1,512})$)", Flags).LastOrDefault();
        if (match == null) return null;
        string value = match.Groups["value"].Value.Trim().Trim('"', '\'');
        if (value.Length == 0 || Regex.IsMatch(value, @"\b(?:and then|then|and (?:open|click|select|type|press|go to|search)|in (?:edge|whatsapp))\b", Flags))
            return null;
        if (match.Groups["verb"].Value.StartsWith("search", StringComparison.OrdinalIgnoreCase))
            return new Uri("https://www.google.com/search?q=" + Uri.EscapeDataString(value));
        if (value.TrimEnd('.').Equals("github", StringComparison.OrdinalIgnoreCase)) return new Uri("https://github.com/");
        if (value.Any(char.IsWhiteSpace) || value.IndexOfAny(['\\', '"', '<', '>', '@']) >= 0) return null;
        if (!value.Contains("://", StringComparison.Ordinal)) value = "https://" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.IsDefaultPort && uri.HostNameType == UriHostNameType.Dns && uri.Host.Contains('.') &&
            uri.UserInfo.Length == 0 && !uri.IsLoopback && !EntryContent.LooksSecret(uri.AbsoluteUri) ? uri : null;
    }

    internal static IReadOnlyList<string> Arguments(ApprovedApplicationEntry app, IReadOnlyList<string> args)
    {
        var validated = ApplicationCatalog.ValidateApplicationArguments(app, args);
        bool chrome = app.Shortcut == null && Path.GetFileName(app.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase);
        string[] flags = ["--hide-crash-restore-bubble", "--no-first-run", "--disable-session-crashed-bubble"];
        if (app.ChromeDestination is not { } uri) return chrome ? [.. flags, .. validated] : validated;
        if (app.Shortcut != null || !Path.GetFileName(app.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || !uri.IsDefaultPort ||
            validated.Count > 1 || validated.Any(a => !a.StartsWith("--profile-directory=", StringComparison.Ordinal) ||
                !ValidDirectory(a["--profile-directory=".Length..])))
            throw new RejectedRequest("Invalid Chrome navigation.");
        return [.. flags, .. validated, uri.AbsoluteUri];
    }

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
        if (!match.Success) match = Regex.Match(instruction,
            @"\bchrome\s+(?:and\s+)?(?:select|choose)\s+(?<name>[\p{L}\d_-]+(?: [\p{L}\d_-]+){0,3})[.!]?$", Flags);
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
            var profiles = profile.GetProperty("info_cache").EnumerateObject()
                .Where(e => ValidDirectory(e.Name)).ToArray();
            bool Match(JsonProperty p, bool exact) => new[] { "name", "gaia_name" }.Any(key =>
                p.Value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String &&
                field.GetString() is { } label && (exact ? label.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)
                    : Regex.IsMatch(label, @"\b" + Regex.Escape(name), Flags)));
            var matches = profiles.Where(p => Match(p, true)).ToArray();
            if (matches.Length == 0) matches = profiles.Where(p => Match(p, false)).ToArray();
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

    internal static ApprovedApplicationEntry BindArgument(ApprovedApplicationEntry app, string directory)
    {
        if (!ValidDirectory(directory) || !Path.GetFileName(app.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("Invalid Chrome profile target.");
        return app with { AllowArguments = true, ArgumentValidator = args =>
            args is [var value] && value == "--profile-directory=" + directory ? args :
                throw new RejectedRequest("Chrome profile argument changed.") };
    }

    internal bool MatchesCard(string label) =>
        Regex.IsMatch(label, @"(?:^|\bprofile[: ]+)" + Regex.Escape(Name) + @"(?:$|[,\r\n]| profile\b)", Flags);
}
