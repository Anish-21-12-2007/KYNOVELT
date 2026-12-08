using System.IO;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public Task WorkClarificationWaitsForAnAnswerThenRequiresSeparateFileApproval() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-clarification-");
        try
        {
            string work = root.CreateSubdirectory("work").FullName;
            string output = Path.Combine(work, "handoff.txt");
            string marker = Path.Combine(work, "station.txt");
            File.WriteAllText(marker, "Existing station");
            const string question = "What rehearsal label should I put in the handoff?";
            const string choice = "Evergreen 12";
            string key = Guid.NewGuid().ToString("N");
            string? observed = null;
            var provider = new AgentFixture((request, _) =>
            {
                int turn = request.Exchanges.Count;
                Assert.Contains(request.Tools, tool => tool.Name == "work.ask_user" && tool.RequiresExclusiveTurn);
                if (turn == 0)
                    return Task.FromResult(new AgentReply("", [
                        new("mixed-file", "file.create", """{"fileName":"handoff.txt","content":"premature"}"""),
                        new("mixed-question", "work.ask_user", JsonSerializer.Serialize(new { question }))
                    ]));
                if (turn == 1)
                {
                    Assert.Equal(2, request.Exchanges[0].Results.Count);
                    Assert.All(request.Exchanges[0].Results, rejected =>
                    {
                        Assert.Equal(nameof(ExecutionStatus.Rejected), rejected.Status);
                        Assert.StartsWith("ask_user_alone", rejected.Recovery);
                    });
                    Assert.False(File.Exists(output));
                }
                if (turn == 2)
                {
                    using var data = JsonDocument.Parse(Assert.Single(request.Exchanges[1].Results).Data!);
                    observed = "Label: " + data.RootElement.GetProperty("answer").GetString();
                    Assert.False(File.Exists(output));
                }
                return Task.FromResult(turn switch
                {
                    1 => ActionReply("work.ask_user", new { question }, turn),
                    2 => ActionReply("file.create", new { fileName = "handoff.txt", content = observed }, turn),
                    3 => ActionReply("objective.verify", new { checks = new object[] {
                        new { kind = "text", path = "handoff.txt", expected = observed },
                        new { kind = "preservation", path = "." }
                    } }, turn),
                    _ => new AgentReply("Saved and verified.", [])
                });
            });

            await using var vm = AgentDesktop(provider, new LocalStore(root.CreateSubdirectory("app-state").FullName), key);
            Assert.True(await vm.OpenProjectFolderAsync(work, writable: true));
            Assert.Equal("Ask Me", vm.ModeLabel);
            vm.Work.Execute(null);
            vm.Input = "Ask for my rehearsal label first, then create and verify the handoff note. Preserve the existing files.";
            var remaining = vm.SubmitComposerAsync();
            await WaitForReview(vm);
            var clarification = vm.Pending!;
            Assert.Equal("work.ask_user", clarification.Action.Tool);
            Assert.Equal(Risk.HighImpact, clarification.Action.Risk);
            Assert.True(vm.AwaitingClarification);
            Assert.False(vm.ShowActionReview);
            Assert.Equal(question, vm.ClarificationPrompt);
            Assert.StartsWith("https://", vm.ClarificationDestination);
            Assert.False(vm.Decide(clarification, approve: true));
            Assert.False(File.Exists(output));
            vm.ClarificationDraft = key;
            Assert.False(vm.SendClarification(clarification));
            Assert.True(vm.AwaitingClarification);
            vm.ClarificationDraft = choice;
            Assert.True(vm.SendClarification(clarification));
            Assert.False(vm.SendClarification(clarification));

            await WaitForReview(vm);
            Assert.Equal("file.create", vm.Pending!.Action.Tool);
            Assert.False(vm.SendClarification(vm.Pending));
            Assert.Empty(vm.ClarificationDraft);
            Assert.False(File.Exists(output));
            Assert.True(vm.Decide(vm.Pending, approve: true));
            await WaitForReview(vm);
            Assert.Equal("objective.verify", vm.Pending!.Action.Tool);
            Assert.True(vm.Decide(vm.Pending, approve: true));
            await remaining;

            Assert.Equal(ObjectiveState.Completed, vm.Inspected!.ObjectiveStatus);
            Assert.Equal("Label: " + choice, File.ReadAllText(output));
            Assert.Equal("Existing station", File.ReadAllText(marker));
            var answered = Assert.Single(vm.Inspected.Steps, step => step.Name == "work.ask_user" && step.State == "Answered");
            Assert.DoesNotContain(question, answered.Preview);
            Assert.DoesNotContain(choice, answered.Detail);
            Assert.DoesNotContain(choice, answered.Evidence);
        }
        finally { root.Delete(recursive: true); }
    }, timeoutSeconds: 30);

    [Fact]
    public async Task PreservationCannotProveNewEntriesOrAHashSuppliedAfterTheBaseline()
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-preservation-");
        try
        {
            string marker = Path.Combine(root.FullName, "marker.txt");
            File.WriteAllText(marker, "before");
            var verifier = new FilesystemTool.ObjectiveVerifier(AuthorizedWorkspace.Open(root.FullName, writable: true),
                "Preserve the existing workspace", _ => false);
            File.WriteAllText(marker, "after");
            root.CreateSubdirectory("new-folder");
            string after = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(marker)));
            var action = verifier.Validate(JsonSerializer.Serialize(new { checks = new object[] {
                new { kind = "preservation", path = "marker.txt", expected = after },
                new { kind = "preservation", path = "new-folder" },
                new { kind = "preservation", path = "." }
            } }));
            var result = await verifier.ExecuteAsync(action,
                new(new(Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddSeconds(10), CancellationToken.None));
            Assert.All(Assert.IsType<ObjectiveEvidence>(result.Evidence).Requirements,
                requirement => Assert.Equal(RequirementState.Failed, requirement.State));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public Task WorkClarificationCancellationClearsTheDraftAndRejectsLateAnswers() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-clarification-cancel-");
        try
        {
            string work = root.CreateSubdirectory("work").FullName;
            int requests = 0;
            var provider = new AgentFixture((_, _) =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(ActionReply("work.ask_user", new { question = "What should the note say?" }, 0));
            });

            await using var vm = AgentDesktop(provider, new LocalStore(root.CreateSubdirectory("app-state").FullName));
            Assert.True(await vm.OpenProjectFolderAsync(work, writable: true));
            Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
            vm.Work.Execute(null);
            vm.Input = "Ask what the note should say.";
            var remaining = vm.SubmitComposerAsync();
            await WaitForReview(vm);
            var clarification = vm.Pending!;
            Assert.Equal(Risk.HighImpact, clarification.Action.Risk);
            Assert.True(vm.AwaitingClarification);
            vm.ClarificationDraft = "Unsaved answer";
            vm.EmergencyStop();
            Assert.False(vm.SendClarification(clarification));
            await remaining;

            Assert.False(vm.AwaitingClarification);
            Assert.Empty(vm.ClarificationDraft);
            Assert.Null(vm.Pending);
            Assert.Equal(1, Volatile.Read(ref requests));
            Assert.Equal(ObjectiveState.Cancelled, vm.Inspected!.ObjectiveStatus);
            Assert.Empty(Directory.GetFileSystemEntries(work));
        }
        finally { root.Delete(recursive: true); }
    }, timeoutSeconds: 28);
}
