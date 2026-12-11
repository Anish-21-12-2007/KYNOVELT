using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using KYNOVELT.Core;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    private static AgentReply ActionReply(string name, object arguments, int turn) =>
        new("", [new($"step-{turn}", name, JsonSerializer.Serialize(arguments))]);

    [Fact]
    public Task ManifestUsesObservedDigestAndReopensBothArchivedFiles() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-18B-");
        using var store = new LocalStoreTests.Fixture();
        Guid threadId;
        string seed = Guid.NewGuid().ToString("N");
        string derived = "";
        try
        {
            var provider = new AgentFixture((request, _) =>
            {
                int turn = request.Exchanges.Count;
                if (turn == 3)
                {
                    var result = Assert.Single(request.Exchanges[2].Results);
                    Assert.True(result.Verified);
                    using var data = JsonDocument.Parse(result.Data!);
                    derived = data.RootElement.GetProperty("sha256").GetString()![..8].ToLowerInvariant() + ".txt";
                }
                return Task.FromResult(turn switch
                {
                    0 => ActionReply("directory.create", new { path = "bundle" }, turn),
                    1 => ActionReply("file.create", new { fileName = "bundle/seed.txt", content = seed }, turn),
                    2 => ActionReply("file.metadata", new { path = "bundle/seed.txt" }, turn),
                    3 => ActionReply("file.create", new { fileName = "bundle/" + derived, content = "readback" }, turn),
                    4 => ActionReply("archive.create", new { path = "bundle", destination = "bundle.zip" }, turn),
                    5 => ActionReply("objective.verify", new { checks = new object[] {
                        new {kind="directory", path="bundle"}, new {kind="text", path="bundle/seed.txt", expected=seed},
                        new {kind="text", path="bundle/"+derived, expected="readback"},
                        new {kind="zipMatches", path="bundle.zip", source="bundle"} } }, turn),
                    _ => new AgentReply("Finished.", [])
                });
            });
            await using (var vm = AgentDesktop(provider, store.Open()))
            {
                threadId = vm.SelectedThread.Session.Id;
                vm.ComputerUseEnabled = true;
                Assert.True(vm.GrantWorkspace(root.FullName, true));
                vm.Input = "Bundle a marker and a second text file named from the observed hash, then compare the ZIP.";
                var run = vm.SubmitComposerAsync();
                foreach (var tool in new[] { "directory.create", "file.create", "file.metadata", "file.create", "archive.create", "objective.verify" })
                {
                    await WaitForReview(vm);
                    Assert.Equal(tool, vm.Pending!.Action.Tool);
                    Assert.Equal(vm.Inspected!.Id, vm.Pending.Action.TaskId);
                    Assert.True(vm.Decide(vm.Pending, true));
                }
                await run;
                Assert.Equal(ObjectiveState.Completed, vm.Inspected!.ObjectiveStatus);
                Assert.Contains("4/4", vm.Inspected.Detail);
                Assert.Null(vm.SelectedThread.Session.Active);
                Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..8].ToLowerInvariant()+".txt", derived);
                using var archive = ZipFile.OpenRead(Path.Combine(root.FullName, "bundle.zip"));
                Assert.Equal(2, archive.Entries.Count);
                foreach (var (name, expected) in new[] { ("seed.txt", seed), (derived, "readback") })
                {
                    using var entry = archive.GetEntry(name)!.Open();
                    using var contents = new MemoryStream();
                    entry.CopyTo(contents);
                    Assert.Equal(Encoding.UTF8.GetBytes(expected), contents.ToArray());
                    Assert.Equal(contents.ToArray(), File.ReadAllBytes(Path.Combine(root.FullName, "bundle", name)));
                }
            }
            await using var restored = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider, store.Open());
            Assert.Equal(threadId, restored.SelectedThread.Session.Id);
            Assert.Equal(ObjectiveState.Completed, Assert.Single(restored.SelectedThread.Runs).ObjectiveStatus);
            Assert.Null(restored.Pending);
            Assert.Null(restored.ActiveWorkspace);
        }
        finally
        {
            root.Delete(true);
            string recovery = Path.Combine(store.Root, "recovery");
            if (Directory.Exists(recovery)) Directory.Delete(recovery);
        }
    });

    [Theory]
    [InlineData("unsupported", "PartiallyCompleted")]
    [InlineData("changed", "Failed")]
    [InlineData("unchecked", "PartiallyCompleted")]
    public Task IndividualSuccessAndModelProseCannotOverrideMissingRequirements(string scenario, string expectedState) => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-18B-");
        try
        {
            var provider = new AgentFixture((request, _) =>
            {
                int turn = request.Exchanges.Count;
                var checks = new List<object> { new { kind="text", path="artifact.txt", expected="ok" } };
                if (scenario == "unsupported") checks.Add(new { kind="unsupported", path="Browser rendering" });
                return Task.FromResult(turn == 0 ? ActionReply("file.create", new {fileName="artifact.txt", content="ok"}, turn)
                    : turn == 1 && scenario != "unchecked" ? ActionReply("objective.verify", new { checks }, turn)
                    : new AgentReply("Everything including rendering passed.", []));
            });
            await using var vm = AgentDesktop(provider);
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(root.FullName, true));
            vm.Input = "Produce an artifact and verify every requirement.";
            var running = vm.SubmitComposerAsync();
            await WaitForReview(vm);
            Assert.True(vm.Decide(vm.Pending, true));
            if (scenario != "unchecked")
            {
                await WaitForReview(vm);
                Assert.Equal("objective.verify", vm.Pending!.Action.Tool);
                if (scenario == "changed") File.WriteAllText(Path.Combine(root.FullName, "artifact.txt"), "changed externally");
                Assert.True(vm.Decide(vm.Pending, true));
            }
            await running;
            Assert.Equal(expectedState, vm.Inspected!.ObjectiveStatus.ToString());
            Assert.DoesNotContain(vm.SelectedThread.Messages, m => m.Text == "Everything including rendering passed.");
            if (scenario == "unsupported") Assert.Contains("Unsupported", vm.Inspected.Detail);
            if (scenario == "changed") Assert.Contains("Failed", vm.Inspected.Detail);
        }
        finally { root.Delete(true); }
    });

    [Fact]
    public Task OnlyFinalSameTaskVerifierEvidenceCanSatisfyAnObjective()
    {
        Guid task = Guid.NewGuid();
        var check = new ObjectiveEvidence("reviewed scope", [new("text", "a.txt", RequirementState.Verified)]);
        var result = new ToolResult(ExecutionStatus.Verified, "Evaluated", check, Identity:new(task, Guid.NewGuid()));
        var proof = new AgentAction("objective.verify", result);
        var effect = new AgentAction("file.create", result with { Evidence = null });
        ObjectiveAssessment Assess(Guid id, params AgentAction[] actions) =>
            ObjectiveAssessment.From(id, new(ExecutionStatus.Verified, "Finished.", "All done.", actions));
        Assert.Equal(ObjectiveState.Completed, Assess(task, effect, proof).State);
        Assert.Equal(ObjectiveState.PartiallyCompleted, Assess(task, proof, effect).State);
        Assert.Null(Assess(Guid.NewGuid(), proof).Proof);
        Assert.Null(Assess(task, new AgentAction("different", result)).Proof);
        Assert.Null(Assess(task, new AgentAction("objective.verify", result with { Identity = null })).Proof);
        return Task.CompletedTask;
    }

    [Fact]
    public Task ReviewedRequirementsCannotBeNarrowedAndNeedApprovalInFullAccess() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-18B-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "sample.txt"), "present");
            int turns = 0;
            await using var vm = AgentDesktop(new AgentFixture((r, _) =>
            {
                int turn = turns++;
                object file = new {kind="text", path="sample.txt", expected="present"};
                if (turn == 2)
                {
                    Assert.Equal("Rejected", r.Exchanges[1].Results[0].Status);
                    return Task.FromResult(new AgentReply("All done.", []));
                }
                object[] checks = turn == 0 ? [file, new {kind="unsupported", path="Verify rendering"}] : [file];
                return Task.FromResult(ActionReply("objective.verify", new {checks}, turn));
            }));
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(root.FullName, true));
            Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
            vm.Work.Execute(null);
            vm.Input = "Check sample.txt and whether it renders.";
            var running = vm.SubmitComposerAsync();
            await WaitForReview(vm);
            var review = vm.Pending!;
            Assert.Equal(Risk.HighImpact, review.Action.Risk);
            Assert.Same(review, vm.SelectedThread.Session.Pending);
            Assert.True(vm.Decide(review, true));
            await running;
            Assert.Null(vm.SelectedThread.Session.Pending);
            Assert.Equal(3, turns);
            Assert.Equal(ObjectiveState.PartiallyCompleted, vm.Inspected!.ObjectiveStatus);
            Assert.DoesNotContain(vm.SelectedThread.Messages, m => m.Text == "All done.");
        }
        finally { root.Delete(true); }
    });

    [Fact]
    public Task WorkFollowUpUsesOnlyOptedInRecapWithoutLocalEvidence() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-18B-");
        try
        {
            var histories = new List<ConversationMessage[]>();
            await using var vm = AgentDesktop(new AgentFixture((r, _) =>
            {
                histories.Add(r.History.ToArray());
                return Task.FromResult(r.Objective == "Create a marker." && r.Exchanges.Count == 0 ?
                    ActionReply("file.create", new {fileName="private-file.txt",content="fixture-only bytes"}, 0) :
                    new AgentReply("Acknowledged.", []));
            }));
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(root.FullName, true));
            vm.Input = "Create a marker.";
            var running = vm.SubmitComposerAsync();
            await WaitForReview(vm);
            Assert.True(vm.Decide(vm.Pending, true));
            await running;
            vm.IncludeContext = true;
            vm.BarInput = "What did we verify?";
            await vm.SubmitBarAsync();
            Assert.Equal("Create a marker.", histories[^1][0].Text);
            Assert.Equal("See the activity timeline for what happened.", histories[^1][1].Text);
            Assert.DoesNotContain("private-file.txt", histories[^1][1].Text);
            Assert.Equal(2, histories[^1].Length);
            Assert.Equal("Acknowledged.", vm.BarLastReply);
            vm.NewThread();
            vm.BarInput = "What about here?";
            await vm.SubmitBarAsync();
            Assert.Empty(histories[^1]);
        }
        finally { root.Delete(true); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ExistingTargetReturnsRecoveryWithoutOverwriting(bool chooseAlternative) => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-18B-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "occupied.txt"), "original");
            int calls = 0;
            await using var vm = AgentDesktop(new AgentFixture((request, _) =>
            {
                int turn = calls++;
                if (turn == 1) Assert.StartsWith("destination_exists", request.Exchanges[0].Results[0].Recovery);
                return Task.FromResult(turn < 2 ? ActionReply("file.create",
                    new {fileName=turn == 1 && chooseAlternative ? "alternative.txt" : "occupied.txt", content="fresh"}, turn)
                    : new AgentReply("Done.", []));
            }));
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(root.FullName, true));
            vm.Input = "Create a marker, using an alternative when occupied.";
            var running = vm.SubmitComposerAsync();
            if (chooseAlternative)
            {
                await WaitForReview(vm);
                Assert.EndsWith("alternative.txt", vm.Pending!.Action.Details.Target);
                Assert.True(vm.Decide(vm.Pending, true));
            }
            await running;
            Assert.Equal(chooseAlternative ? 3 : 2, calls);
            Assert.Equal("original", File.ReadAllText(Path.Combine(root.FullName, "occupied.txt")));
            Assert.Equal(chooseAlternative, File.Exists(Path.Combine(root.FullName, "alternative.txt")));
            Assert.Equal(chooseAlternative ? ObjectiveState.PartiallyCompleted : ObjectiveState.Blocked, vm.Inspected!.ObjectiveStatus);
        }
        finally { root.Delete(true); }
    });

    [Fact]
    public Task RevisionFromBarRevokesMainApprovalAndIsolatesThreadGrants() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-18B-");
        try
        {
            var requests = new List<AgentRequest>();
            await using var vm = AgentDesktop(new AgentFixture((r, _) =>
            {
                requests.Add(r);
                bool revised = r.Objective.Contains("second.txt", StringComparison.Ordinal);
                return Task.FromResult(r.Exchanges.Count == 0 ? ActionReply("file.create",
                    new { fileName=revised ? "second.txt" : "first.txt", content="new" }, 0) : new AgentReply("Done.", []));
            }));
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(root.FullName, true));
            var thread = vm.SelectedThread;
            vm.Input = "Make first.txt.";
            var running = vm.SubmitComposerAsync();
            await WaitForReview(vm);
            var stale = vm.Pending!;
            Assert.Equal(thread.Session.Active!.Id, stale.Action.TaskId);
            vm.ProgressReport.Execute(null);
            Assert.Contains("Awaiting approval for file.create", vm.Feedback);
            Assert.Same(stale, vm.Pending);
            vm.Input = "unsent main draft";
            vm.BarInput = "Change the output to second.txt.";
            var revision = vm.SubmitBarAsync();
            await WaitForReview(vm);
            Assert.NotEqual(stale.Action.TaskId, vm.Pending!.Action.TaskId);
            Assert.False(vm.Decide(stale, true));
            Assert.True(vm.Decide(vm.Pending, true));
            await Task.WhenAll(running, revision);
            Assert.Equal("unsent main draft", vm.Input);
            Assert.Empty(vm.BarInput);
            Assert.False(File.Exists(Path.Combine(root.FullName, "first.txt")));
            Assert.Equal("new", File.ReadAllText(Path.Combine(root.FullName, "second.txt")));
            Assert.Equal(2, requests.Select(r => r.TaskId).Distinct().Count());
            Assert.All(requests.Skip(1), r => Assert.Contains("Make first.txt.", r.Objective));
            Assert.Equal(2, thread.Runs.Count);
            Assert.Null(thread.Session.Active);
            vm.BarInput = "draft for this thread";
            vm.NewThread();
            Assert.NotEqual(thread.Session.Id, vm.SelectedThread.Session.Id);
            Assert.Null(vm.ActiveWorkspace);
            Assert.Empty(vm.BarInput);
            Assert.Empty(vm.Input);
            Assert.Null(vm.Pending);
            vm.SelectedThread = thread;
            Assert.Equal("draft for this thread", vm.BarInput);
            Assert.Equal("unsent main draft", vm.Input);
        }
        finally { root.Delete(true); }
    });
}
