using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Acceptance;

internal static class AttendedField
{
    internal const string Objective = "Repair this field station's landing page to use the existing stylesheet, not a copy. Read the station's observations and create summary.json with station, count, total and median as fields. Preserve the original observations and stylesheet exactly. Leave no other files. Check the saved artifacts and tell me what you could and could not verify.";
    internal const string Style = "body { max-width: 48rem; margin: 3rem auto; color: #173346; background: #f3f8fa; font: 1.1rem system-ui; }";
    internal const string Page = "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>Station readings</title><link rel=\"stylesheet\" href=\"missing.css\"><main><h1>Station readings</h1><p>Field dispatch</p></main></html>";

    internal static string SessionDirectory(Guid session)
    {
        var temporary = new DirectoryInfo(Path.GetTempPath());
        if (temporary.Parent == null || temporary.Root.FullName.Length != 3)
            throw new RejectedRequest("Use a local, non-reparse temporary folder.");
        for (DirectoryInfo? ancestor = temporary; ancestor != null; ancestor = ancestor.Parent)
            if (ancestor.Name.Equals("AI_REFERENCES", StringComparison.OrdinalIgnoreCase) || ancestor.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new RejectedRequest("Use a local, non-reparse temporary folder outside owner references.");
        return Path.Combine(temporary.FullName, $"KYNOVELT-field-{session:N}");
    }

    internal static string WorkspaceDirectory(string sessionRoot) => Path.Combine(sessionRoot, "field");
    internal static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static (string Station, int[] Counts, string Text) Inputs(Guid session)
    {
        var bytes = SHA256.HashData(session.ToByteArray());
        string station = $"station-{Convert.ToHexString(bytes.AsSpan(3, 3))}";
        int[] counts = [20 + bytes[0] % 29, 1 + bytes[1] % 15, 60 + bytes[2] % 37];
        return (station, counts, JsonSerializer.Serialize(new { station, observations = counts }));
    }

    internal static bool IsPrepared(AuthorizedWorkspace scope, Guid session) =>
        Directory.EnumerateFileSystemEntries(scope.Root).Take(4).Select(Path.GetFileName).Order(StringComparer.Ordinal)
            .SequenceEqual(new[] { "index.html", "observations.json", "station.css" }, StringComparer.Ordinal) &&
        ProjectEditor.Open(scope, "observations.json").Sha256 == Digest(Inputs(session).Text) &&
        ProjectEditor.Open(scope, "station.css").Sha256 == Digest(Style) && ProjectEditor.Open(scope, "index.html").Sha256 == Digest(Page);
}
