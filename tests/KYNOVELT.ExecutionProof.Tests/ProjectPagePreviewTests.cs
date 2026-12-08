using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Tests;

public sealed class ProjectPagePreviewTests
{
    [Fact]
    public void ProjectionKeepsStaticContentButDoesNotReplayPageAuthority()
    {
        using var fixture = new PreviewFixture();
        fixture.Write("index.html", """
            <!doctype html><html lang="en"><head>
            <title>A &amp; B</title><link rel="stylesheet" href="./style.css">
            <link rel="preconnect" href="https://outside.invalid">
            <link rel="stylesheet" href="https://outside.invalid/style.css">
            <meta http-equiv="refresh" content="0;url=https://outside.invalid">
            </head><body class="theme" onload="something()">
            <h1 id="first">Evidence</h1><a href="#first">Skip</a>
            <a href="https://outside.invalid">External text</a>
            <script>neverReplay</script><iframe src="https://outside.invalid">frame</iframe>
            <svg xmlns="http://www.w3.org/2000/svg"><text>svg</text></svg>
            <form action="https://outside.invalid"><input></form>
            </body></html>
            """);
        fixture.Write("style.css", ".theme h1 { color: teal }");
        var snapshot = fixture.Prepare("index.html");
        Assert.Equal(1, snapshot.StyleSheets);
        Assert.Equal(0, snapshot.Images);
        Assert.True(snapshot.Omitted >= 8);
        Assert.Contains("A &amp; B", snapshot.Html);
        Assert.Contains("<h1 id=\"first\">Evidence</h1>", snapshot.Html);
        Assert.Contains("href=\"#first\"", snapshot.Html);
        Assert.Contains("<style>.theme h1 { color: teal }</style>", snapshot.Html);
        Assert.Contains("default-src 'none'", snapshot.Html);
        Assert.DoesNotContain("outside.invalid", snapshot.Html);
        Assert.DoesNotContain("onload", snapshot.Html);
        Assert.DoesNotContain("neverReplay", snapshot.Html);
        Assert.DoesNotContain("<iframe", snapshot.Html);
        Assert.DoesNotContain("<svg", snapshot.Html);
        Assert.DoesNotContain("<form", snapshot.Html);
        Assert.Matches("^[A-F0-9]{64}$", snapshot.FileSha256);
        Assert.Matches("^[A-F0-9]{64}$", snapshot.PreviewSha256);
    }

    [Fact]
    public void PreviewRequiresExactSavedVersionAndCannotOpenAssetsThroughForbiddenPaths()
    {
        using var fixture = new PreviewFixture();
        fixture.Write("index.html", """
            <link rel="stylesheet" href="%2e%2e/test.css">
            <link rel="stylesheet" href="AI_REFERENCES/styles.css">
            <link rel="stylesheet" href="missing.css">
            <link rel="stylesheet" href="tokens.json">
            <img src="not-a-raster.png"><h1>Allowed content</h1>
            """);
        fixture.Write(@"AI_REFERENCES\styles.css", "forbidden-marker");
        fixture.Write("not-a-raster.png", "<svg></svg>");
        var scope = fixture.Open();
        var original = ProjectEditor.Open(scope, "index.html");
        var snapshot = ProjectPagePreview.Prepare(scope, original);
        Assert.Equal(0, snapshot.StyleSheets);
        Assert.Equal(0, snapshot.Images);
        Assert.DoesNotContain("forbidden-marker", snapshot.Html);
        fixture.Write("index.html", "<p>New saved content</p>");
        Assert.Throws<RejectedRequest>(() => ProjectPagePreview.Prepare(scope, original));
        var renamedGrant = AuthorizedWorkspace.Open(fixture.Root, writable: false);
        Assert.Throws<RejectedRequest>(() => ProjectPagePreview.Prepare(renamedGrant, original));
    }

    [Fact]
    public void OversizedDomAndCancelledPreparationFailClosed()
    {
        using var fixture = new PreviewFixture();
        fixture.Write("index.html", string.Concat(Enumerable.Repeat("<p>Row</p>", ProjectPagePreview.MaximumNodes)));
        Assert.Throws<RejectedRequest>(() => fixture.Prepare("index.html"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var scope = fixture.Open();
        var saved = ProjectEditor.Open(scope, "index.html");
        Assert.ThrowsAny<OperationCanceledException>(() => ProjectPagePreview.Prepare(scope, saved, token: cancelled.Token));
    }

    private sealed class PreviewFixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("KYNOVELT-page-projection-");
        public string Root => root.FullName;
        public AuthorizedWorkspace Open() => AuthorizedWorkspace.Open(Root, writable: false);
        public ProjectPageSnapshot Prepare(string relative)
        {
            var scope = Open();
            return ProjectPagePreview.Prepare(scope, ProjectEditor.Open(scope, relative));
        }
        public void Write(string relative, string contents)
        {
            string path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
        }
        public void Dispose() => root.Delete(recursive: true);
    }
}
