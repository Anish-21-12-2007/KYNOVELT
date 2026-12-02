using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Storage;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    private sealed class AgentFixture(Func<AgentRequest, CancellationToken, Task<AgentReply>> respond) : IDesktopConnection, IAgentProvider
    {
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken token) => respond(request, token);
        public Task<ProviderReply> RequestAsync(string text, CancellationToken token) => throw new InvalidOperationException("Expected agent request.");
        public Task CheckAsync(CancellationToken token) => Task.CompletedTask;
        public void Dispose() { }
    }

    private static WorkspaceViewModel AgentDesktop(AgentFixture provider, LocalStore? store = null, string? key = null)
    {
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider, store);
        FillProfile(vm, ProviderKind.Gemini, "Offline agent fixture");
        vm.Form.Tools = true;
        Assert.True(vm.Configure(key ?? Guid.NewGuid().ToString("N")), vm.Feedback);
        return vm;
    }

    private static AgentReply Files(AgentRequest request, CancellationToken _)
    {
        if (request.Exchanges.Count == 2) return new("The fixture received two verified results.", []);
        int index = request.Exchanges.Count + 1;
        if (index == 2) Assert.True(Assert.Single(request.Exchanges[0].Results).Verified);
        return new($"Prepare fixture file {index}.", [new($"call-{index}", "file.create",
            JsonSerializer.Serialize(new { fileName = $"step-{index}.txt", content = $"Offline content {index}" }))]);
    }

    [Theory]
    [InlineData("approve", "Verified")]
    [InlineData("deny", "Denied")]
    [InlineData("emergency", "Cancelled")]
    public Task AgentWorkspaceReviewsEachActionAndPersistsOnlyFinalSummary(string choice, string final) => OnDesktop(async () =>
    {
        using var store = new LocalStoreTests.Fixture();
        var provider = new AgentFixture((request, token) => Task.FromResult(Files(request, token)));
        string? root = null;
        try
        {
            await using (var vm = AgentDesktop(provider, store.Open()))
            {
                vm.Input = "Create two offline workspace files";
                var task = vm.SubmitAsync();
                await WaitForReview(vm);
                var first = vm.Pending!;
                root = first.Action.Details.ResourceScope;
                Assert.True(vm.Decide(first, true));
                await WaitForReview(vm);
                var second = vm.Pending!;
                Assert.NotEqual(first.Challenge, second.Challenge);
                Assert.False(vm.Decide(first, true));
                Assert.Single(vm.Inspected!.Steps, s => s.State == "Verified");
                using (var archive = System.IO.Compression.ZipFile.OpenRead(store.Snapshot))
                using (var metadata = archive.GetEntry("state.json")!.Open())
                    Assert.Empty(JsonSerializer.Deserialize<LocalState>(metadata)!.Conversations);
                if (choice == "emergency") vm.EmergencyStop();
                else Assert.True(vm.Decide(second, choice == "approve"));
                await task;
                Assert.Equal(final, vm.Inspected.State);
                Assert.Equal("Offline content 1", File.ReadAllText(first.Action.Details.Target));
                if (choice == "approve") Assert.Equal("Offline content 2", File.ReadAllText(second.Action.Details.Target));
                else Assert.False(File.Exists(second.Action.Details.Target));
                Assert.Equal(2, vm.Inspected.Steps.Count);
                Assert.Contains("SHA-256", vm.Inspected.Steps[0].Evidence);
                if (choice == "emergency") Assert.False(vm.CanSend);
            }
            await using var restored = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider, store.Open());
            Assert.Equal("Ask Me", restored.ModeLabel);
            Assert.False(restored.Busy);
            Assert.False(restored.IncludeContext);
            Assert.Null(restored.Pending);
            var summary = Assert.Single(restored.Runs);
            Assert.Equal(final, summary.State);
            Assert.NotNull(summary.Started);
            Assert.NotNull(summary.Finished);
            Assert.Equal(2, summary.Steps.Count);
            Assert.Contains("SHA-256", summary.Steps[0].Evidence);
            Assert.Empty(summary.Proposal);
        }
        finally { if (root != null) ClearAgentFixture(root); }
    });

    [Fact]
    public Task WorkComposerGatesToolsAndExecutesApprovedArchiveSteps() => OnDesktop(async () =>
    {
        using var store = new LocalStoreTests.Fixture();
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"KYNOVELT-work-fixture-{Guid.NewGuid():N}")).FullName;
        var provider = new AgentFixture((request, _) =>
        {
            if (request.Objective == "Explain ZIP.")
            {
                Assert.Empty(request.Tools);
                return Task.FromResult(new AgentReply("A ZIP stores files.", []));
            }
            Assert.Contains(request.Tools, tool => tool.Name == "archive.create");
            Assert.DoesNotContain(request.Tools, tool => tool.Name == "terminal.run");
            Assert.All(request.Exchanges, exchange => Assert.All(exchange.Results, item => Assert.True(item.Verified)));
            return Task.FromResult(request.Exchanges.Count switch
            {
                0 => new AgentReply("", [new("folder", "directory.create", """{"path":"demo"}""")]),
                1 => new AgentReply("", [new("file", "file.create", """{"fileName":"demo\\example.txt","content":"Verified Work fixture"}""")]),
                2 => new AgentReply("", [new("zip", "archive.create", """{"path":"demo","destination":"demo.zip"}""")]),
                _ => new AgentReply("Created the synthetic archive.", [])
            });
        });

        try
        {
            await using (var vm = AgentDesktop(provider, store.Open()))
            {
                Assert.False(vm.Work.CanExecute(null));
                vm.Input = "Explain ZIP.";
                await vm.SubmitComposerAsync();
                Assert.Equal("ConversationalReply", vm.Inspected!.State);
                vm.ComputerUseEnabled = true;
                Assert.True(vm.GrantWorkspace(root, true));
                vm.Work.Execute(null);
                Assert.True(vm.InWorkMode);
                vm.ExtendedWorkBudget = true;
                vm.Input = "Create a synthetic ZIP.";
                var run = vm.SubmitComposerAsync();
                await WaitForReview(vm);
                vm.TogglePause();
                Assert.True(vm.Decide(vm.Pending, true));
                await Task.Delay(150);
                Assert.True(vm.Busy);
                Assert.False(File.Exists(Path.Combine(root, "demo", "example.txt")));
                vm.TogglePause();
                for (int i = 0; i < 2; i++)
                {
                    await WaitForReview(vm);
                    Assert.True(vm.Decide(vm.Pending, true));
                }
                await run;
                Assert.Equal("Verified", vm.Inspected!.State);
                Assert.Equal("Verified Work fixture", File.ReadAllText(Path.Combine(root, "demo", "example.txt")));
                using var archive = System.IO.Compression.ZipFile.OpenRead(Path.Combine(root, "demo.zip"));
                Assert.NotNull(archive.GetEntry("example.txt"));
            }
            await using var restored = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider, store.Open());
            Assert.True(restored.ComputerUseEnabled);
            Assert.True(restored.InWorkMode);
            Assert.True(restored.ExtendedWorkBudget);
            Assert.Null(restored.ActiveWorkspace);
            Assert.Null(restored.Pending);
            Assert.Equal("Ask Me", restored.ModeLabel);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            string recovery = Path.Combine(store.Root, "recovery");
            if (Directory.Exists(recovery)) Directory.Delete(recovery);
        }
    });

    [Fact]
    public Task ContextOptInSendsOnlyCompletedTextPairsFromTheCurrentConversation() => OnDesktop(async () =>
    {
        var history = new List<ConversationMessage[]>();
        await using var vm = AgentDesktop(new AgentFixture((request, _) =>
        {
            history.Add(request.History.ToArray());
            return Task.FromResult(new AgentReply("hello " + request.Objective, []));
        }));
        vm.Input = "first";
        await vm.SubmitAsync();
        vm.IncludeContext = true;
        vm.Input = "second";
        await vm.SubmitAsync();
        vm.NewThread();
        vm.Input = "third";
        await vm.SubmitAsync();
        Assert.Empty(history[0]);
        Assert.Equal(new[] { "first", "hello first" }, history[1].Select(m => m.Text));
        Assert.Empty(history[2]);
    });

    [Fact]
    public Task CredentialEchoInNativeStateNeverBecomesApprovalOrHistory() => OnDesktop(async () =>
    {
        var key = Guid.NewGuid().ToString("N");
        await using var vm = AgentDesktop(new AgentFixture((_, _) =>
            Task.FromResult(new AgentReply("proposal", [new("id", "file.create", "{}")],
                JsonSerializer.SerializeToElement(new { signature = key })))), key: key);
        vm.Input = "fixture";
        await vm.SubmitAsync();
        Assert.Null(vm.Pending);
        Assert.Equal("ProviderFailed", vm.Inspected!.State);
        Assert.DoesNotContain(vm.SelectedThread.Messages, m => m.Text.Contains(key, StringComparison.Ordinal));
    });

    private static async Task CaptureAgentWorkspace(App app)
    {
        await using var vm = AgentDesktop(new AgentFixture((r, t) => Task.FromResult(Files(r, t))));
        using var capture = new SettingsCaptureWindow(new MainWindow(vm)
            { Width = 1100, Height = 720, ShowActivated = false, ShowInTaskbar = false });
        var window = capture.Window;
        window.Show();
        string? root = null;
        try
        {
            vm.Input = "Create two text files · offline fixture";
            var task = vm.SubmitAsync();
            await WaitForReview(vm);
            root = vm.Pending!.Action.Details.ResourceScope;
            var inspector = (InspectorView)window.FindName("Inspector");
            var approve = (Button)inspector.FindName("ApproveButton");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Same(vm.Pending, approve.Tag);
            approve.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForReview(vm);
            window.Width = 800;
            window.Height = 560;
            app.SetDark(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Assert.True(approve.IsVisible);
            Assert.Same(vm.Pending, approve.Tag);
            Assert.Contains(vm.Inspected!.Steps, s => s.State == "Verified");
            RenderAgent(window, "task06-offline-approval.png");
            approve.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await task;
            app.SetDark(false);
            window.Width = 1100;
            window.Height = 790;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal("Verified", vm.Inspected.State);
            Assert.All(vm.Inspected.Steps, s => Assert.Equal("Verified", s.State));
            RenderAgent(window, "task06-offline-completed.png");
        }
        finally
        {
            vm.EmergencyStop();
            await vm.DisposeAsync();
            if (root != null) ClearAgentFixture(root);
        }
    }

    private static void RenderAgent(MainWindow window, string name)
    {
        window.UpdateLayout();
        var root = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(AppContext.BaseDirectory, name));
        encoder.Save(output);
    }

    private static void ClearAgentFixture(string root)
    {
        var directory = new DirectoryInfo(root);
        Assert.StartsWith("KYNOVELT-", directory.Name);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), directory.Parent!.FullName, ignoreCase: true);
        File.Delete(Path.Combine(root, "step-1.txt"));
        File.Delete(Path.Combine(root, "step-2.txt"));
        directory.Delete();
    }
}
