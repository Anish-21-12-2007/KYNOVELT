using System.IO;
using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public Task WorkFixtureRepairsSyntaxAfterFailedChecklistAndRechecksTheSameCriteria() => OnDesktop(async () =>
    {
        using var store = new LocalStoreTests.Fixture();
        var folder = Directory.CreateTempSubdirectory("KYNOVELT-source-repair-");
        try
        {
            const string name = "Meter.cs";
            const string before = "class Meter { int Count => 17 }";
            const string after = "class Meter { int Count => 17; }";
            string path = Path.Combine(folder.FullName, name);
            File.WriteAllText(path, before);
            var criteria = new { checks = new object[] { new { kind = "sourceSyntax", path = name },
                new { kind = "jsonValue", path = "summary.json", pointer = "/count", expected = "17" } } };
            string? digest = null;
            var provider = new AgentFixture((request, _) =>
            {
                int turn = request.Exchanges.Count;
                if (turn == 2)
                {
                    var feedback = Assert.Single(request.Exchanges[^1].Results);
                    Assert.StartsWith("criteria_failed:", feedback.Recovery);
                }
                if (turn == 3)
                {
                    using var report = JsonDocument.Parse(Assert.Single(request.Exchanges[^1].Results).Data!);
                    Assert.Equal("CS1002", report.RootElement.GetProperty("issues")[0].GetProperty("code").GetString());
                }
                if (turn == 4)
                {
                    using var metadata = JsonDocument.Parse(Assert.Single(request.Exchanges[^1].Results).Data!);
                    digest = metadata.RootElement.GetProperty("sha256").GetString();
                }
                return Task.FromResult(turn switch
                {
                    0 => ActionReply("file.create", new { fileName = "summary.json", content = "{\"count\":17}" }, turn),
                    1 or 5 => ActionReply("objective.verify", criteria, turn),
                    2 => ActionReply("project.check_source", new { path = name }, turn),
                    3 => ActionReply("file.metadata", new { path = name }, turn),
                    4 => ActionReply("project.patch", new { path = name, sha256 = digest, oldText = "=> 17 }", replacement = "=> 17; }" }, turn),
                    _ => new AgentReply("The source parses and the summary contains the requested count. No build or tests ran.", [])
                });
            });
            await using var vm = AgentDesktop(provider, store.Open());
            Assert.True(await vm.OpenProjectFolderAsync(folder.FullName, writable: true));
            vm.Work.Execute(null);
            vm.Input = "Fix the meter syntax, save its numeric count in summary.json, and verify both outcomes.";
            var run = vm.SubmitComposerAsync();
            foreach (string nameToReview in new[] { "file.create", "objective.verify", "project.check_source", "file.metadata", "project.patch", "objective.verify" })
            {
                await Task.WhenAny(run, WaitForReview(vm));
                Assert.Equal(nameToReview, vm.Pending?.Action.Tool);
                Assert.True(vm.Decide(vm.Pending!, true));
            }
            await run;
            Assert.Equal(ObjectiveState.Completed, vm.Inspected?.ObjectiveStatus);
            Assert.Equal(after, File.ReadAllText(path));
            using var saved = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder.FullName, "summary.json")));
            Assert.Equal(17, saved.RootElement.GetProperty("count").GetInt32());
        }
        finally
        {
            folder.Delete(true);
            string journal = Path.Combine(store.Root, "recovery");
            if (Directory.Exists(journal)) Directory.Delete(journal, true);
        }
    }, timeoutSeconds: 40);
}
