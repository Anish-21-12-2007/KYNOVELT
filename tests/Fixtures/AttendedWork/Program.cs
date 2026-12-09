using System.Text;
using System.Text.Json;
using AngleSharp.Html.Parser;
using KYNOVELT.Core;
using KYNOVELT.Tools;
using static KYNOVELT.Acceptance.AttendedField;

namespace KYNOVELT.Acceptance;

internal static class Program
{
    private static int Main(string[] args)
    {
        try { return Run(args); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or RejectedRequest)
        {
            Console.Error.WriteLine("The synthetic session could not be safely accessed. No result is certified.");
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        if (args is ["prepare"])
        {
            var id = Guid.NewGuid();
            var sessionRoot = SessionDirectory(id);
            string root = WorkspaceDirectory(sessionRoot);
            if (Path.Exists(sessionRoot)) return 2;
            Directory.CreateDirectory(root);
            var scope = AuthorizedWorkspace.Open(root, writable: false);
            var inputs = Inputs(id);
            Create("observations.json", inputs.Text);
            Create("station.css", Style);
            Create("index.html", Page);
            if (!IsPrepared(scope, id)) return 1;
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

    private static int Check(Guid id)
    {
        try
        {
            var sessionRoot = SessionDirectory(id);
            var scope = AuthorizedWorkspace.Open(WorkspaceDirectory(sessionRoot), writable: false);
            if (Path.Exists(Path.Combine(sessionRoot, ".private")))
            {
                Console.Error.WriteLine("The attended host is still open or private-state cleanup is incomplete. No result is certified.");
                return 1;
            }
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
}
