using System.IO;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    private sealed class FilesystemStore : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("KYNOVELT-task07-data-");
        public LocalStore Open() => new(root.FullName);
        public void Dispose() => root.Delete(recursive: true);
    }

    private static AgentReply FilesystemFixture(AgentRequest request, CancellationToken _)
    {
        ToolRequest Call(int id, string name, object args) => new("filesystem-" + id, name, JsonSerializer.Serialize(args));
        Assert.Contains(request.Tools, t => t.Name == "file.edit" && t.WireName == "file_edit");
        Assert.Contains(request.Tools, t => t.Name == "filesystem.recover");
        Assert.All(request.Exchanges.SelectMany(e => e.Results), result => Assert.True(result.Verified));
        switch (request.Exchanges.Count)
        {
            case 0:
                return new("Create synthetic documents.", [
                    Call(1, "file.create", new { fileName = "one.txt", content = "notes" }),
                    Call(2, "file.create", new { fileName = "two.txt", content = "draft" })]);
            case 1:
                return new("Inspect the first document.", [
                    Call(3, "file.read", new { path = "one.txt", lineCount = 1 }),
                    Call(4, "file.metadata", new { path = "one.txt" })]);
            case 2:
                Assert.Equal("notes", request.Exchanges[1].Results[0].Data);
                using (var metadata = JsonDocument.Parse(request.Exchanges[1].Results[1].Data!))
                {
                    return new("Revise and prepare the classification folder.", [
                        Call(5, "file.edit", new { path = "one.txt", content = "\nreviewed", mode = "append",
                            sha256 = metadata.RootElement.GetProperty("sha256").GetString() }),
                        Call(6, "directory.create", new { path = "classified" })]);
                }
            case 3:
                return new("Classify the verified files.", [
                    Call(7, "file.move", new { path = "one.txt", destination = "classified\\one.txt" }),
                    Call(8, "file.move", new { path = "two.txt", destination = "classified\\two.txt" })]);
            default:
                Assert.All(request.Exchanges[3].Results, result => Assert.NotNull(result.RecoveryId));
                return new("Both files were classified. The notes file was edited.", []);
        }
    }

    [Theory]
    [InlineData("approve", "Verified")]
    [InlineData("deny", "Denied")]
    [InlineData("cancel", "Cancelled")]
    [InlineData("stop", "Cancelled")]
    public Task AuthorizationsAndLocalRecoveryUseRealWorkspaceDispatcher(string decision, string expected) => OnDesktop(async () =>
    {
        using var storage = new FilesystemStore();
        var directory = Directory.CreateTempSubdirectory("KYNOVELT-synthetic-files-");
        try
        {
            var provider = new AgentFixture((request, token) => Task.FromResult(FilesystemFixture(request, token)));
            await using (var vm = AgentDesktop(provider, storage.Open()))
            {
                Assert.True(vm.GrantWorkspace(directory.FullName, true), vm.WorkspaceNotice);
                vm.ShareFilePages = true;
                vm.Input = "Organize the synthetic workspace";
                var task = vm.SubmitAsync();
                int steps = decision == "approve" ? 8 : 2;
                for (int i = 0; i < steps; i++)
                {
                    await WaitForReview(vm);
                    var review = vm.Pending!;
                    Assert.Equal(directory.FullName, review.Action.Details.ResourceScope);
                    Assert.False(vm.Decide(review with { Challenge = Guid.NewGuid() }, true));
                    if (i == 1 && decision == "stop") vm.EmergencyStop();
                    else if (i == 1 && decision == "cancel") vm.CancelCurrent();
                    else Assert.True(vm.Decide(review, i != 1 || decision == "approve"));
                }
                await task;
                Assert.Equal(expected, vm.Inspected!.State);
                if (decision != "approve")
                {
                    Assert.Equal("notes", File.ReadAllText(Path.Combine(directory.FullName, "one.txt")));
                    Assert.False(File.Exists(Path.Combine(directory.FullName, "two.txt")));
                    return;
                }
                Assert.Equal("notes\nreviewed", File.ReadAllText(Path.Combine(directory.FullName, "classified", "one.txt")));
                Assert.Equal("draft", File.ReadAllText(Path.Combine(directory.FullName, "classified", "two.txt")));
                Assert.False(File.Exists(Path.Combine(directory.FullName, "one.txt")));
                Assert.Equal(8, vm.Inspected.Steps.Count);
                var record = vm.RecoveryRecords.Single(r => r.Kind == RecoveryKind.Move && r.Original == "two.txt");
                var recovery = vm.RestoreWorkspaceAsync(record);
                await WaitForReview(vm);
                Assert.Equal("filesystem.recover", vm.Pending!.Action.Tool);
                Assert.Equal(Risk.HighImpact, vm.Pending.Action.Risk);
                Assert.True(vm.Decide(vm.Pending, true));
                await recovery;
                Assert.Equal("Verified", vm.Inspected.State);
                Assert.Equal("draft", File.ReadAllText(Path.Combine(directory.FullName, "two.txt")));
                Assert.False(File.Exists(Path.Combine(directory.FullName, "classified", "two.txt")));
                vm.RemoveWorkspace();
                Assert.Null(vm.ActiveWorkspace);
                Assert.False(vm.ShareFilePages);
            }
            await using var restarted = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: storage.Open());
            Assert.Empty(restarted.WorkspaceGrants);
            Assert.Null(restarted.ActiveWorkspace);
            Assert.False(restarted.Busy);
            Assert.True(restarted.GrantWorkspace(directory.FullName, false));
            Assert.Contains(restarted.RecoveryRecords, r => r.State == RecoveryState.Restored);
        }
        finally { directory.Delete(recursive: true); }
    });

    [Fact]
    public Task LocalInspectionAndRootSwitchStaySeparateFromProviderContext() => OnDesktop(async () =>
    {
        var first = Directory.CreateTempSubdirectory("KYNOVELT-test-root-");
        var second = Directory.CreateTempSubdirectory("KYNOVELT-test-root-");
        try
        {
            File.WriteAllText(Path.Combine(first.FullName, "note.txt"), "Local only.");
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            Assert.True(vm.GrantWorkspace(first.FullName, false));
            await vm.BrowseWorkspaceAsync(".");
            await vm.PreviewWorkspaceAsync(Assert.Single(vm.LocalEntries));
            Assert.Equal("Local only.", vm.LocalPreview);
            Assert.Empty(vm.SelectedThread.Messages);
            vm.ShareFilePages = true;
            Assert.True(vm.GrantWorkspace(second.FullName, true));
            Assert.Equal(2, vm.WorkspaceGrants.Count);
            Assert.False(vm.ShareFilePages);
            Assert.Empty(vm.LocalEntries);
            Assert.Empty(vm.LocalPreview);
            vm.RemoveWorkspace();
            Assert.Single(vm.WorkspaceGrants);
            Assert.Null(vm.ActiveWorkspace);
        }
        finally { first.Delete(true); second.Delete(true); }
    });

    private static async Task CaptureFilesystemWorkspace(App app)
    {
        using var storage = new FilesystemStore();
        var directory = Directory.CreateTempSubdirectory("KYNOVELT-offline-files-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "review.txt"), "Offline fixture. This preview stays in KYNOVELT.");
            Directory.CreateDirectory(Path.Combine(directory.FullName, "classified"));
            string originalHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(Path.Combine(directory.FullName, "review.txt"))));
            var provider = new AgentFixture((request, _) => Task.FromResult(request.Exchanges.Count switch
            {
                0 => new AgentReply("Edit a synthetic file.", [new("edit", "file.edit", JsonSerializer.Serialize(new
                    { path = "review.txt", mode = "append", sha256 = originalHash, content = "\nReviewed and ready to classify." }))]),
                1 => new AgentReply("Move a synthetic file.", [new("move", "file.move",
                    """{"path":"review.txt","destination":"classified\\review.txt"}""")]),
                _ => new AgentReply("Verified result received by the offline fixture.", [])
            }));
            await using var vm = AgentDesktop(provider, storage.Open());
            Assert.True(vm.GrantWorkspace(directory.FullName, true));
            await vm.BrowseWorkspaceAsync(".");
            await vm.PreviewWorkspaceAsync(vm.LocalEntries.Single(e => e.RelativePath == "review.txt"));
            vm.Workspaces.Execute(null);
            using var capture = new SettingsCaptureWindow(new MainWindow(vm)
                { Width = 940, Height = 740, ShowActivated = false, ShowInTaskbar = false });
            capture.Window.Show();
            app.SetDark(false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            RenderAgent(capture.Window, "task07-offline-workspace.png");

            vm.Chat.Execute(null);
            vm.Input = "Classify the offline fixture file.";
            var task = vm.SubmitAsync();
            await WaitForReview(vm);
            Assert.Contains("Exact input:", vm.Inspected!.Proposal);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            RenderAgent(capture.Window, "task07-offline-edit.png");
            Assert.True(vm.Decide(vm.Pending, true));
            await WaitForReview(vm);
            Assert.Contains("classified", vm.Inspected!.Proposal);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            RenderAgent(capture.Window, "task07-offline-review.png");
            Assert.True(vm.Decide(vm.Pending, true));
            await task;
            Assert.Equal("Verified", vm.Inspected.State);
            vm.Workspaces.Execute(null);
            Assert.True(vm.SetTheme(true));
            app.SetDark(true);
            capture.Window.Width = 800;
            capture.Window.Height = 710;
            await vm.BrowseWorkspaceAsync("classified");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var panel = (FilesystemView)capture.Window.FindName("FilesystemPanel");
            ((ScrollViewer)panel.FindName("WorkspaceScroll")).ScrollToEnd();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            RenderAgent(capture.Window, "task07-offline-recovery-dark.png");
            app.SetDark(false);
        }
        finally { directory.Delete(true); }
    }
}
