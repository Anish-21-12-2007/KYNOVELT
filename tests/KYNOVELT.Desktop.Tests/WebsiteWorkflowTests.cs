using System.IO;
using System.IO.Compression;
using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public Task WorkRepairsAnObservedWebsiteLinkAndVerifiesTheArtifactAndZip() => OnDesktop(async () =>
    {
        using var store = new LocalStoreTests.Fixture();
        var root = Directory.CreateTempSubdirectory("KYNOVELT-website-work-");
        const string index = """
            <!doctype html><title>Trail atlas</title><link rel="stylesheet" href="style.css">
            <main><h1>Trail atlas</h1><p>Field guide for a weekend walk.</p><a href="notes.html#route">Route notes</a></main>
            """;
        const string css = "body { color: #67e8ef; background: #081725; } h1 { font: 42px Georgia; }";
        const string about = """<!doctype html><title>Route notes</title><link rel="stylesheet" href="style.css"><h1 id="route">Route notes</h1>""";
        string? repair = null;
        var provider = new AgentFixture((request, _) =>
        {
            int turn = request.Exchanges.Count;
            Assert.Contains(request.Tools, tool => tool.Name == "project.check_website");
            Assert.DoesNotContain(request.Tools, tool => tool.Name is "terminal.run" or "screen.observe");
            if (turn is 4 or 6)
            {
                var readback = Assert.Single(request.Exchanges[turn - 1].Results);
                Assert.True(readback.Verified);
                using var report = JsonDocument.Parse(readback.Data!);
                Assert.Equal(turn == 6, report.RootElement.GetProperty("ready").GetBoolean());
                if (turn == 4)
                    repair = report.RootElement.GetProperty("issues")[0].GetProperty("page").GetString();
            }
            return Task.FromResult(turn switch
            {
                0 => ActionReply("directory.create", new { path = "atlas" }, turn),
                1 => ActionReply("file.create", new { fileName = "atlas/index.html", content = index }, turn),
                2 => ActionReply("file.create", new { fileName = "atlas/style.css", content = css }, turn),
                3 or 5 => ActionReply("project.check_website", new { path = "atlas/index.html" }, turn),
                4 => ActionReply("file.create", new { fileName = repair, content = about }, turn),
                6 => ActionReply("archive.create", new { path = "atlas", destination = "atlas.zip" }, turn),
                7 => ActionReply("objective.verify", new { checks = new object[]
                {
                    new { kind = "websiteReferences", path = "atlas/index.html" },
                    new { kind = "zipMatches", path = "atlas.zip", source = "atlas" }
                } }, turn),
                _ => new AgentReply("Website ready.", [])
            });
        });
        try
        {
            await using var vm = AgentDesktop(provider, store.Open());
            Assert.True(await vm.OpenProjectFolderAsync(root.FullName, writable: true));
            vm.Work.Execute(null);
            vm.Input = "Create a small two-page trail atlas with shared styling, check its links, and deliver a matching ZIP.";
            Assert.True(vm.InWorkMode && vm.WorkProviderReady && vm.CanSend, vm.Feedback);
            var run = vm.SubmitComposerAsync();
            foreach (string name in new[] { "directory.create", "file.create", "file.create", "project.check_website",
                         "file.create", "project.check_website", "archive.create", "objective.verify" })
            {
                await Task.WhenAny(run, WaitForReview(vm));
                Assert.True(vm.Pending != null, $"No review for {name}. {vm.Inspected?.State} {vm.Inspected?.Detail} {vm.Feedback}\n" +
                    string.Join("\n", vm.Inspected?.Steps.Select(step => $"{step.Name}: {step.State} {step.Detail}") ?? []));
                Assert.Equal(name, vm.Pending!.Action.Tool);
                if (name == "project.check_website")
                {
                    Assert.Equal(Risk.HighImpact, vm.Pending.Action.Risk);
                    Assert.Contains("https://", vm.Pending.Action.Details.ReviewPreview);
                }
                Assert.True(vm.Decide(vm.Pending, true));
            }
            await run;
            Assert.Equal("atlas/notes.html", repair);
            Assert.Equal(ObjectiveState.Completed, vm.Inspected!.ObjectiveStatus);
            Assert.Contains("2/2", vm.Inspected.Detail);
            using (var zip = ZipFile.OpenRead(Path.Combine(root.FullName, "atlas.zip")))
            {
                Assert.Equal(3, zip.Entries.Count);
                foreach (var (name, expected) in new[] { ("index.html", index), ("style.css", css), ("notes.html", about) })
                {
                    using var stream = zip.GetEntry(name)!.Open();
                    using var reader = new StreamReader(stream);
                    Assert.Equal(expected, reader.ReadToEnd());
                    Assert.Equal(expected, File.ReadAllText(Path.Combine(root.FullName, "atlas", name)));
                }
            }

            vm.Editor.Execute(null);
            var tab = Assert.IsType<EditorTab>(await vm.OpenEditorFileAsync("atlas/index.html"));
            var page = Assert.IsType<PreparedEditorWebsite>(await vm.PrepareEditorWebsiteAsync(vm.ActiveWorkspace!,
                "atlas/index.html", "atlas/notes.html", tab));
            Assert.True(page.Report.Ready);
            Assert.Equal("atlas/notes.html", page.SelectedPage);
            Assert.Contains("Route notes", page.Page!.Snapshot.Html);
            Assert.Contains("#67e8ef", page.Page.Snapshot.Html);
            string? capture = Environment.GetEnvironmentVariable("KYNOVELT_TEST_WEBSITE_CAPTURE_DIRECTORY");
            if (!string.IsNullOrWhiteSpace(capture))
            {
                Directory.CreateDirectory(capture);
                File.Copy(Path.Combine(root.FullName, "atlas.zip"), Path.Combine(capture, "trail-atlas.zip"), overwrite: true);
            }
        }
        finally
        {
            root.Delete(recursive: true);
            foreach (string name in new[] { "recovery", "web-preview" })
            {
                string temporary = Path.Combine(store.Root, name);
                if (Directory.Exists(temporary)) Directory.Delete(temporary);
            }
        }
    }, timeoutSeconds: 40);
}
