using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Tests;

public sealed class WebsiteProjectTests
{
    [Fact]
    public void CheckFollowsNestedPagesAndConfinesSharedStylesToTheSiteRoot()
    {
        using var site = new SiteFixture();
        site.Write("site/index.html", """
            <link rel="stylesheet" href="./style.css">
            <a href="pages/about.html#info">About</a><a href="https://example.invalid/">External</a>
            """);
        site.Write("site/style.css", "h1 { color: teal; }");
        site.Write("site/pages/about.html", """
            <link rel="stylesheet" href="../style.css">
            <h1 id="info">About</h1><a href="../index.html">Home</a>
            """);
        site.Write("outside.css", "h1 { color: red; }");
        var report = ProjectWebsite.Check(site.Scope, "site/index.html", _ => false);
        Assert.True(report.Ready);
        Assert.Equal(new[] { "site/index.html", "site/pages/about.html" }, report.Pages);
        Assert.Equal(1, report.Stylesheets);
        Assert.Equal(1, report.ExternalLinks);

        var original = ProjectEditor.Open(site.Scope, "site/index.html");
        var preview = ProjectWebsite.PreparePreview(site.Scope, "site/index.html", "site/pages/about.html", original,
            _ => false, default);
        Assert.Equal(report.Snapshot, preview.Report.Snapshot);
        Assert.Contains("color: teal", preview.Page!.Html);

        site.Write("site/pages/about.html", """
            <link rel="stylesheet" href="../../outside.css"><script src="https://example.invalid/active.js"></script>
            <h1 id="different">About</h1>
            """);
        var changed = ProjectWebsite.PreparePreview(site.Scope, "site/index.html", "site/pages/about.html", original,
            _ => false, default);
        Assert.False(changed.Report.Ready);
        Assert.NotEqual(report.Snapshot, changed.Report.Snapshot);
        Assert.Contains(changed.Report.Issues, issue => issue.Problem == "Missing fragment");
        Assert.Contains(changed.Report.Issues, issue => issue.Problem == "Unsupported stylesheet reference");
        Assert.Contains(changed.Report.Issues, issue => issue.Problem == "Active or unsupported HTML feature");
        Assert.DoesNotContain("color: red", changed.Page!.Html);
        Assert.DoesNotContain("active.js", changed.Page.Html);
    }

    [Fact]
    public async Task WebsiteDisclosureRequiresExactReviewedReportAndWithholdsUnsafeReferences()
    {
        using var site = new SiteFixture();
        var tool = new WebsiteCheckTool(site.Scope, "https://example.invalid/provider", value => value.Contains("credential-marker"));
        const string request = """{"path":"index.html"}""";
        site.Write("index.html", """<a href="wanted.html">Missing</a>""");
        var pending = tool.Validate(request);
        Assert.Equal(Risk.HighImpact, tool.Risk);
        Assert.Contains("https://example.invalid/provider", pending.ReviewPreview);
        Assert.Contains("wanted.html", pending.ReviewPreview);

        var context = new ActionExecutionContext(new(Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddSeconds(20), default);
        site.Write("wanted.html", "<h1>Now present</h1>");
        var stale = await tool.ExecuteAsync(pending, context);
        Assert.Equal(ExecutionStatus.Rejected, stale.Status);
        Assert.Null(stale.Evidence);
        Assert.Null(stale.ModelData);

        string unsafeUrl = "https://example.invalid/remote-endpoint";
        site.Write("index.html", $"""<script src="{unsafeUrl}"></script><a href="wanted.html">Found</a>""");
        var refreshed = tool.Validate(request);
        Assert.DoesNotContain(unsafeUrl, refreshed.ReviewPreview);
        var result = await tool.ExecuteAsync(refreshed, context);
        Assert.Equal(ExecutionStatus.Verified, result.Status);
        Assert.Equal(refreshed.Target, result.Evidence?.Target);
        Assert.DoesNotContain(unsafeUrl, result.ModelData);
        using var data = JsonDocument.Parse(result.ModelData!);
        Assert.False(data.RootElement.GetProperty("ready").GetBoolean());
    }

    private sealed class SiteFixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("KYNOVELT-website-");
        internal AuthorizedWorkspace Scope => scope ??= AuthorizedWorkspace.Open(root.FullName, writable: true);
        private AuthorizedWorkspace? scope;

        internal void Write(string relative, string content)
        {
            string path = Path.Combine(root.FullName, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public void Dispose() => root.Delete(recursive: true);
    }
}
