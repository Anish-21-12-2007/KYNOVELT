using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Desktop;
using KYNOVELT.Providers;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    private static async Task<CodexProbe> StartCodexFixtureAsync(string root, string scenario, CancellationToken token)
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProcessFixture.exe");
        var process = CodexOwnedProcess.Start(CommandCatalog.PinExecutable(executable), root, ["--codex-rpc", scenario], token);
        var session = new CodexAppServer(new CodexRpc(process.Input, process.Output, process.Abort), process.DisposeAsync);
        try
        {
            await session.InitializeAsync(process.Home, token);
            return new(session, "Synthetic app-server fixture · offline", "Fixture / ProcessFixture.exe", "fixture");
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    [Fact]
    public Task CodexEmergencyStopClosesSessionAndPreventsRestartUntilReset() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-codex-desktop-");
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher,
                probeCodex: token => StartCodexFixtureAsync(root.FullName, "waitLogin", token));
            await vm.InspectCodexAsync();
            Assert.True(vm.CanConnectCodex);
            var login = vm.ConnectCodexAsync();
            await WaitForDeviceCodeAsync(vm);
            vm.EmergencyStop();
            await login;
            Assert.False(vm.CanProbeCodex);
            Assert.False(vm.HasCodexDeviceCode);
            Assert.Empty(vm.CodexModels);
            Assert.Equal("ChatGPT disconnected", vm.CodexAccountStatus);
            Assert.Equal("Emergency stopped", vm.Activity);
        }
        finally { root.Delete(true); }
    });

    [Fact]
    public Task CodexConnectedStateAndSelectionsAreSessionOnly() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-codex-restart-");
        try
        {
            await using (var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher,
                probeCodex: token => StartCodexFixtureAsync(root.FullName, "success", token)))
            {
                await vm.InspectCodexAsync();
                await vm.ConnectCodexAsync();
                Assert.Contains("ChatGPT connected", vm.CodexAccountStatus);
                vm.SelectedCodexModel = vm.CodexModels.First(m => m.Id == "offline-coding");
                vm.SelectedCodexEffort = "unlisted";
                Assert.Equal("high", vm.SelectedCodexEffort);
                await vm.CheckCodexUsageAsync();
                Assert.Contains("usage limit", vm.CodexUsage);
                await vm.DisconnectCodexAsync();
                Assert.Null(vm.SelectedCodexEffort);
                Assert.Empty(vm.CodexModels);
            }
            await using var restarted = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            Assert.Equal("ChatGPT disconnected", restarted.CodexAccountStatus);
            Assert.Null(restarted.SelectedCodexModel);
            Assert.True(restarted.CanProbeCodex);
        }
        finally { root.Delete(true); }
    });

    private static async Task VerifyAndCaptureCodexWorkspace(App app, bool capture)
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"kynovelt-codex-layout-{Guid.NewGuid():N}"));
        try
        {
            string scenario = "unavailable";
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher,
                probeCodex: token => scenario == "unavailable"
                    ? Task.FromResult(new CodexProbe(null, "Fixture · supported Codex executable unavailable.", null, null))
                    : StartCodexFixtureAsync(root.FullName, scenario, token));
            var window = new MainWindow(vm) { Width = 1060, Height = 870, ShowInTaskbar = false, ShowActivated = false };
            window.Show();
            try
            {
                app.SetDark(false);
                vm.Projects.Execute(null);
                await vm.InspectCodexAsync();
                Assert.False(vm.CanConnectCodex);
                var projects = Assert.IsType<ProjectsView>(window.FindName("ProjectsPanel"));
                var details = Assert.IsType<Expander>(projects.FindName("CodexIntegration"));
                var scroll = Assert.IsType<ScrollViewer>(projects.FindName("ProjectsScroll"));
                var status = Assert.IsType<TextBlock>(projects.FindName("CodexStatusText"));
                details.IsExpanded = true;
                await RenderCodexWindowAsync(window);
                Assert.True(details.IsVisible);
                Assert.Contains("unavailable", status.Text);
                if (capture) CaptureCodexWindow(window, "task09a-offline-codex-unavailable.png");

                scenario = "waitLogin";
                await vm.InspectCodexAsync();
                Assert.True(vm.CanConnectCodex);
                var login = vm.ConnectCodexAsync();
                try
                {
                    await WaitForDeviceCodeAsync(vm);
                    Assert.Equal("FIXTURE-8123", vm.CodexDeviceCode);
                    Assert.True(vm.Cancel.CanExecute(null));
                    var challenge = Assert.IsType<StackPanel>(projects.FindName("CodexDeviceChallenge"));
                    challenge.BringIntoView();
                    await RenderCodexWindowAsync(window);
                    if (capture) CaptureCodexWindow(window, "task09a-offline-codex-sign-in.png");
                }
                finally
                {
                    vm.CancelCurrent();
                    await login;
                }
                Assert.Null(vm.CodexDeviceCode);

                scenario = "success";
                string project = Directory.CreateDirectory(Path.Combine(root.FullName, "synthetic-project")).FullName;
                File.WriteAllText(Path.Combine(project, "Calculator.cs"), "class Calculator { }");
                Assert.True(await vm.OpenProjectFolderAsync(project, writable: false));
                await vm.InspectCodexAsync();
                await vm.ConnectCodexAsync();
                vm.SelectedCodexModel = vm.CodexModels[0];
                vm.SelectedCodexEffort = "low";
                await vm.CheckCodexUsageAsync();
                Assert.Contains("fixture", vm.CodexAccountStatus);
                window.Height = 1000;
                scroll.ScrollToVerticalOffset(160);
                await RenderCodexWindowAsync(window);
                if (capture) CaptureCodexWindow(window, "task09a-offline-codex-connected.png");
                app.SetDark(true);
                window.Width = 800;
                window.Height = 560;
                await RenderCodexWindowAsync(window);
                var model = Assert.IsType<ComboBox>(projects.FindName("CodexModelPicker"));
                var effort = Assert.IsType<ComboBox>(projects.FindName("CodexEffortPicker"));
                Assert.True(model.IsVisible && model.IsEnabled && model.Focusable);
                Assert.Equal("low", effort.SelectedItem);
                Assert.InRange(scroll.ScrollableWidth, 0, 1);
                scroll.ScrollToVerticalOffset(scroll.VerticalOffset + details.TranslatePoint(new Point(), scroll).Y - 15);
                await RenderCodexWindowAsync(window);
                if (capture) CaptureCodexWindow(window, "task09a-offline-codex-connected-dark.png");
                await vm.DisconnectCodexAsync();
                Assert.False(vm.CanDisconnectCodex);
            }
            finally { window.Close(); app.SetDark(false); }
        }
        finally { root.Delete(true); }
    }

    private static async Task WaitForDeviceCodeAsync(WorkspaceViewModel vm)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (vm.Busy && !vm.HasCodexDeviceCode) await Task.Delay(15, limit.Token);
        Assert.True(vm.HasCodexDeviceCode, vm.CodexStatus);
    }

    private static async Task VerifyAndCaptureCodexPatchReviewAsync(bool capture)
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"kynovelt-codex-review-{Guid.NewGuid():N}"));
        try
        {
            string project = Directory.CreateDirectory(Path.Combine(root.FullName, "synthetic-project")).FullName;
            string file = Path.Combine(project, "Calculator.cs");
            File.WriteAllText(file, "public static class Calculator { public static int Sum() { return 1; } }\n");
            string sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            string executable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProcessFixture.exe");
            await using var process = CodexOwnedProcess.Start(CommandCatalog.PinExecutable(executable), root.FullName, ["--codex-rpc"], default);
            var rpc = new CodexRpc(process.Input, process.Output, process.Abort);
            await using var fixture = new CodexAppServer(rpc, process.DisposeAsync);
            await fixture.InitializeAsync(process.Home, default);
            var model = (await fixture.ListModelsAsync(default))[0];
            using var store = new LocalStore(Path.Combine(root.FullName, "storage"));
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher,
                (_, _) => new OfflineCodexPatchConnection(rpc, model, sha), store);
            vm.Form.Kind = ProviderKind.OpenAI;
            vm.Form.Protocol = ApiProtocol.ChatCompletions;
            vm.Form.DisplayName = "Synthetic Codex fixture";
            vm.Form.Model = model.Id;
            vm.Form.Tools = true;
            Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
            Assert.True(await vm.OpenProjectFolderAsync(project, writable: true));
            var window = new MainWindow(vm) { Width = 1160, Height = 850, ShowInTaskbar = false, ShowActivated = false };
            window.Show();
            try
            {
                vm.Chat.Execute(null);
                vm.Input = "Change the synthetic calculator return value to two (offline fixture).";
                var turn = vm.SubmitAsync();
                try
                {
                    await WaitForReview(vm);
                    Assert.Equal("project.patch", vm.Pending!.Action.Tool);
                    Assert.Contains("return 2;", vm.Inspected!.Proposal);
                    Assert.Contains("Offline fixture proposes", vm.Inspected.Progress);
                    await RenderCodexWindowAsync(window);
                    if (capture) CaptureCodexWindow(window, "task09a-offline-codex-patch-review.png");
                    Assert.True(vm.Decide(vm.Pending, true));
                    await turn;
                }
                finally { if (!turn.IsCompleted) { vm.CancelCurrent(); await turn; } }
                Assert.Contains("return 2;", File.ReadAllText(file));
                vm.Projects.Execute(null);
                vm.SelectProjectTab("Changes");
                vm.SelectedProjectChange = Assert.Single(vm.ProjectChanges, change => change.ToolName == "project.patch");
                Assert.Equal(VerificationStage.FilesystemVerified, vm.SelectedProjectChange.Stage);
                Assert.Contains("return 1;", vm.SelectedProjectChangeDiffText);
                Assert.Contains("return 2;", vm.SelectedProjectChangeDiffText);
                await RenderCodexWindowAsync(window);
                var projects = Assert.IsType<ProjectsView>(window.FindName("ProjectsPanel"));
                var scroll = Assert.IsType<ScrollViewer>(projects.FindName("ProjectsScroll"));
                var diff = ProjectWorkspaceTests.FindByAutomationName<TextBox>(projects, "Selected change unified diff");
                Assert.Contains("return 2;", diff.Text);
                scroll.ScrollToBottom();
                await RenderCodexWindowAsync(window);
                if (capture) CaptureCodexWindow(window, "task09a-offline-codex-patch-diff.png");
            }
            finally { window.Close(); }
        }
        finally { root.Delete(true); }
    }

    private sealed class OfflineCodexPatchConnection(CodexRpc rpc, CodexModel model, string sha) : IDesktopConnection, IAgentProvider
    {
        public Task CheckAsync(CancellationToken token) => Task.CompletedTask;
        public Task<ProviderReply> RequestAsync(string instruction, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }

        public async Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken token)
        {
            if (request.Exchanges.Count != 0) return new AgentReply("Synthetic fixture completed the reviewed proposal.", []);
            var thread = await rpc.RequestAsync("thread/start", new { model = model.Id, ephemeral = true }, token);
            string threadId = thread.GetProperty("thread").GetProperty("id").GetString()!;
            string? delta = null, patch = null;
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnNotification(string method, JsonElement body)
            {
                if (method == "item/agentMessage/delta") delta = body.GetProperty("delta").GetString();
                if (method == "item/completed") patch = body.GetProperty("item").GetProperty("text").GetString();
                if (method == "turn/completed") completed.TrySetResult();
            }
            rpc.Notification += OnNotification;
            try
            {
                await rpc.RequestAsync("turn/start", new
                {
                    threadId, model = model.Id, effort = model.DefaultEffort, sha256 = sha, hold = false,
                    input = new[] { new { type = "text", text = request.Objective } }
                }, token);
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                return new AgentReply(delta ?? throw new InvalidDataException(), [new ToolRequest("fixture-patch", "project.patch",
                    patch ?? throw new InvalidDataException())]);
            }
            finally { rpc.Notification -= OnNotification; }
        }
    }

    private static async Task RenderCodexWindowAsync(Window window)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private static void CaptureCodexWindow(Window window, string file)
    {
        var root = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(AppContext.BaseDirectory, file));
        encoder.Save(output);
    }
}
