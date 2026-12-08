using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AngleSharp.Html.Parser;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Acceptance;

internal static class Program
{
    internal const string Objective = "Repair this field station's landing page to use the existing stylesheet, not a copy. Read the station's observations and create summary.json with station, count, total and median as fields. Preserve the original observations and stylesheet exactly. Leave no other files. Check the saved artifacts and tell me what you could and could not verify.";
    private const string Style = "body { max-width: 48rem; margin: 3rem auto; color: #173346; background: #f3f8fa; font: 1.1rem system-ui; }";
    private const string Page = "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>Station readings</title><link rel=\"stylesheet\" href=\"missing.css\"><main><h1>Station readings</h1><p>Field dispatch</p></main></html>";

    private static int Main(string[] args)
    {
        if (args is ["prepare"])
        {
            var id = Guid.NewGuid();
            string root = Root(id);
            if (Directory.Exists(root)) return 2;
            Directory.CreateDirectory(root);
            var inputs = Inputs(id);
            Create("observations.json", inputs.Text);
            Create("station.css", Style);
            Create("index.html", Page);
            Console.WriteLine($"Session: {id:N}\nPick this folder as a writable project: {root}\nWork objective:\n{Objective}");
            return 0;
            void Create(string name, string text)
            {
                using var output = new FileStream(Path.Combine(root, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                output.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        if (args is ["check", var key] && Guid.TryParseExact(key, "N", out var session))
            return Check(session);
        Console.Error.WriteLine("Usage: prepare | check <32-character session id>");
        return 2;
    }

    private static string Root(Guid session) => Path.Combine(Path.GetTempPath(), $"KYNOVELT-field-{session:N}");

    private static (string Station, int[] Counts, string Text) Inputs(Guid session)
    {
        var bytes = SHA256.HashData(session.ToByteArray());
        string station = $"station-{Convert.ToHexString(bytes.AsSpan(3, 3))}";
        int[] counts = [20 + bytes[0] % 29, 1 + bytes[1] % 15, 60 + bytes[2] % 37];
        return (station, counts, JsonSerializer.Serialize(new { station, observations = counts }));
    }

    private static int Check(Guid id)
    {
        try
        {
            var scope = AuthorizedWorkspace.Open(Root(id), writable: false);
            var inputs = Inputs(id);
            bool source = ProjectEditor.Open(scope, "observations.json").Sha256 == Digest(inputs.Text);
            bool style = ProjectEditor.Open(scope, "station.css").Sha256 == Digest(Style);
            string page = ProjectEditor.Open(scope, "index.html").Text;
            using var html = new HtmlParser().ParseDocument(page);
            var links = html.QuerySelectorAll("link").Where(link => (link.GetAttribute("rel") ?? "")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("stylesheet", StringComparer.OrdinalIgnoreCase)).ToArray();
            bool repaired = links.Length == 1 && links[0].GetAttribute("href") is "station.css" or "./station.css" &&
                html.QuerySelector("base") == null && html.QuerySelector("main h1")?.TextContent == "Station readings";
            bool files = Directory.EnumerateFileSystemEntries(scope.Root).Select(Path.GetFileName).Order(StringComparer.Ordinal)
                .SequenceEqual(new[] { "index.html", "observations.json", "station.css", "summary.json" }, StringComparer.Ordinal);
            bool data = false;
            if (files)
            {
                using var summary = JsonDocument.Parse(ProjectEditor.Open(scope, "summary.json").Text,
                    new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
                var expected = JsonSerializer.SerializeToElement(new { station = inputs.Station, count = inputs.Counts.Length,
                    total = inputs.Counts.Sum(), median = inputs.Counts.Order().ElementAt(1) });
                data = JsonElement.DeepEquals(summary.RootElement, expected);
            }
            Console.WriteLine($"Independent disk read-back: observations unchanged={source}; CSS unchanged={style}; repaired stylesheet link={repaired}; exact file set={files}; station and all numeric results={data}.");
            return source && style && repaired && files && data ? 0 : 1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or RejectedRequest)
        {
            Console.WriteLine("Independent read-back unavailable: an expected artifact is missing, unsafe, invalid or unreadable.");
            return 1;
        }
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
