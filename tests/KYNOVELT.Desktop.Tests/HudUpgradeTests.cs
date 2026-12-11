using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Desktop.Controls;
using KYNOVELT.Providers;
using KYNOVELT.Security;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public sealed class HudUpgradeTests
{
    private static Task OnDesktop(Func<Task> test, int timeoutSeconds = 25)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var ui = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(ui));
            ui.BeginInvoke(new Action(async () =>
            {
                try { await test(); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { ui.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
    }

    private sealed class StreamingOfflineConnection : IDesktopConnection, IStreamingAgentProvider
    {
        public Func<AgentRequest, Action<ProviderTextDelta>, CancellationToken, Task<AgentReply>> OnStream { get; set; } =
            (_, onDelta, _) =>
            {
                onDelta(new ProviderTextDelta("Offline streaming reply", IsReasoning: false, Turn: 1));
                return Task.FromResult(new AgentReply("Offline streaming reply", []));
            };

        public Task CheckAsync(CancellationToken token) => Task.CompletedTask;
        public Task<ProviderReply> RequestAsync(string text, CancellationToken token) =>
            Task.FromResult<ProviderReply>(new Conversation("Offline reply"));
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken token) =>
            OnStream(request, _ => { }, token);
        public Task<AgentReply> ContinueStreamingAsync(AgentRequest request, Action<ProviderTextDelta> onDelta, CancellationToken token) =>
            OnStream(request, onDelta, token);
        public void Dispose() { }
    }

    private static WorkspaceViewModel CreateConfiguredVm(
        StreamingOfflineConnection connection,
        ApiProtocol protocol = ApiProtocol.Responses,
        string? apiKey = null)
    {
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => connection);
        vm.Form.Kind = ProviderKind.OpenAI;
        vm.Form.Protocol = protocol;
        vm.Form.DisplayName = "HUD Upgrade Fixture";
        vm.Form.Model = "gpt-5.4";
        vm.Form.Tools = true;
        Assert.True(vm.Configure(apiKey ?? Guid.NewGuid().ToString("N")));
        return vm;
    }

    [Fact]
    public void WebHudAiCoreUrlUsesCleanDocumentAndCoreJsAcceptsTransparentAndHudMessages()
    {
        string origin = $"https://{WebHudEnvironment.VirtualHost}";
        Assert.True(WebHudEnvironment.IsModuleDocument($"{origin}/ai-core/index.html", "ai-core"));
        Assert.False(WebHudEnvironment.IsModuleDocument($"{origin}/ai-core/index.html?state=idle&transparent=1&hud=0", "ai-core"));

        string? webHudDir = WebHudEnvironment.ResolveWebHudDirectory();
        Assert.NotNull(webHudDir);
        string coreJs = File.ReadAllText(Path.Combine(webHudDir!, "ai-core", "core.js"));
        Assert.Contains("msg.transparent", coreJs);
        Assert.Contains("msg.hud", coreJs);

        string? dir = AppContext.BaseDirectory;
        string? orbCsPath = null;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string candidate = Path.Combine(dir, "src", "KYNOVELT.Desktop", "Controls", "AiCoreOrbControl.xaml.cs");
            if (File.Exists(candidate)) { orbCsPath = candidate; break; }
            dir = Path.GetDirectoryName(dir);
        }
        Assert.NotNull(orbCsPath);
        string orbSource = File.ReadAllText(orbCsPath!);
        Assert.DoesNotContain("/ai-core/index.html?", orbSource);
        Assert.DoesNotContain("WebView2", orbSource);
        Assert.DoesNotContain("Three", orbSource, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public Task StreamingDeltasPopulateLiveResponsePropertiesAndClearOnCompletion() => OnDesktop(async () =>
    {
        var midStreamObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var conn = new StreamingOfflineConnection
        {
            OnStream = async (_, onDelta, ct) =>
            {
                onDelta(new ProviderTextDelta("Thinking about layout...", IsReasoning: true, Turn: 1));
                onDelta(new ProviderTextDelta("Hello ", IsReasoning: false, Turn: 1));
                onDelta(new ProviderTextDelta("HUD!", IsReasoning: false, Turn: 1));
                midStreamObserved.TrySetResult();
                await releaseStream.Task.WaitAsync(ct);
                return new AgentReply("Hello HUD!", []);
            }
        };

        await using var vm = CreateConfiguredVm(conn);
        vm.Input = "Say hello";
        var runTask = vm.SubmitComposerAsync();

        await midStreamObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.True(vm.IsStreamingReply);
        Assert.Equal("Hello HUD!", vm.StreamingReplyText);
        Assert.Equal("Hello HUD!", vm.BarDisplayReply);
        Assert.Equal("Hello HUD!", vm.VoiceDisplayReply);

        releaseStream.TrySetResult();
        await runTask;

        Assert.False(vm.IsStreamingReply);
        Assert.Equal("", vm.StreamingReplyText);
        Assert.Equal("Hello HUD!", vm.BarLastReply);
    });

    [Fact]
    public Task StreamingDeltasRejectSecretDisclosure() => OnDesktop(async () =>
    {
        string key = "sk-test-" + Guid.NewGuid().ToString("N");
        var conn = new StreamingOfflineConnection
        {
            OnStream = (_, onDelta, _) =>
            {
                onDelta(new ProviderTextDelta($"Leaked secret: {key}", IsReasoning: false, Turn: 1));
                return Task.FromResult(new AgentReply($"Leaked secret: {key}", []));
            }
        };

        await using var vm = CreateConfiguredVm(conn, apiKey: key);
        vm.Input = "Test secret guard";
        await vm.SubmitComposerAsync();

        Assert.False(vm.IsStreamingReply);
        Assert.Equal("", vm.StreamingReplyText);
        Assert.Equal("", vm.BarLastReply);
        Assert.Contains(vm.SelectedThread.Messages, message => message.Author.Contains("Provider failed", StringComparison.Ordinal));
        Assert.Equal("The AI connection ended before I could finish.", vm.SelectedThread.Messages.Last().Text);
    });

    [Fact]
    public Task SessionTogglesDefaultToFalseAndResetAcrossNewThread() => OnDesktop(async () =>
    {
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);

        Assert.False(vm.AllowBrowserAutomation);
        Assert.False(vm.AllowDeveloperToolchain);
        Assert.False(vm.AllowBlender);
        Assert.False(vm.VoiceConversationEnabled);
        Assert.True(vm.AutoSpeakReplies);
        Assert.False(vm.IncludeMemoryAndSkillContext);
        Assert.False(vm.ActiveCommandCatalog.AllowDeveloperToolchain);
        Assert.False(vm.ActiveCommandCatalog.AllowBlender);
        Assert.False(CommandCatalog.CreateDefault().AllowDeveloperToolchain);

        vm.AllowBrowserAutomation = true;
        Assert.False(vm.AllowBrowserAutomation);
        vm.BrowserWorkPageInput = "http://127.0.0.1:5155/";
        vm.AllowBrowserAutomation = true;
        Assert.True(vm.AllowBrowserAutomation);
        vm.AllowDeveloperToolchain = true;
        vm.AllowBlender = true;

        Assert.True(vm.ActiveCommandCatalog.AllowDeveloperToolchain);
        Assert.True(vm.ActiveCommandCatalog.AllowBlender);
        Assert.Contains("Browser", vm.ActiveScopeSummary);
        Assert.False(vm.HasAnyDevCapability);
        Assert.DoesNotContain("version checks", vm.ActiveScopeSummary);
        vm.AllowTerminalExecution = true;
        Assert.Equal(vm.ActiveCommandCatalog.IsDeveloperToolchainEnabled, vm.ActiveScopeSummary.Contains("Developer", StringComparison.Ordinal));
        Assert.Equal(vm.ActiveCommandCatalog.IsBlenderEnabled, vm.ActiveScopeSummary.Contains("Blender", StringComparison.Ordinal));
        Assert.False(vm.AllowBuildAndTest);
        Assert.DoesNotContain("Build/Test", vm.ActiveScopeSummary);

        vm.NewThread();

        Assert.False(vm.AllowBrowserAutomation);
        Assert.Empty(vm.BrowserWorkPageInput);
        Assert.False(vm.AllowDeveloperToolchain);
        Assert.False(vm.AllowBlender);
        Assert.False(vm.ActiveCommandCatalog.AllowDeveloperToolchain);
        Assert.False(vm.ActiveCommandCatalog.AllowBlender);
    });

    [Fact]
    public Task EnrollingLocalPageRegistersScopedBrowserToolsAndLeavesUnadvertisedEffortUnset() => OnDesktop(async () =>
    {
        AgentRequest? captured = null;
        var conn = new StreamingOfflineConnection
        {
            OnStream = (req, onDelta, _) =>
            {
                captured = req;
                onDelta(new ProviderTextDelta("Checked tools.", IsReasoning: false, Turn: 1));
                return Task.FromResult(new AgentReply("Checked tools.", []));
            }
        };

        await using var vm = CreateConfiguredVm(conn, ApiProtocol.Responses);
        vm.ComputerUseEnabled = true;
        vm.BrowserWorkPageInput = "http://127.0.0.1:5155/";
        vm.AllowBrowserAutomation = true;
        vm.SelectedReasoningEffort = "high";
        vm.Work.Execute(null);
        Assert.True(vm.InWorkMode);
        vm.Input = "Inspect the active browser session.";

        await vm.SubmitComposerAsync();

        Assert.NotNull(captured);
        Assert.Null(captured!.ReasoningEffort);
        Assert.Contains(captured.Tools, t => t.Name == "browser.navigate");
        Assert.Contains(captured.Tools, t => t.Name == "browser.inspect");
        Assert.Contains(captured.Tools, t => t.Name == "browser.act");
        Assert.DoesNotContain(captured.Tools, t => t.Name == "browser.screenshot");

        vm.SyncReasoningEffortFromModel(["minimal", "medium", "high"], "minimal");
        Assert.Equal("minimal", vm.SelectedReasoningEffort);
        Assert.Equal(["minimal", "medium", "high"], vm.ReasoningEffortChoices);
        vm.SyncReasoningEffortFromModel(null, null);
        Assert.Null(vm.SelectedReasoningEffort);
        Assert.Empty(vm.ReasoningEffortChoices);
    });

    [Fact]
    public Task WorkMemoryToolsRequireSessionConsentAndNeverInjectStoredText() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-hud-recall-");
        try
        {
            var requests = new List<AgentRequest>();
            var conn = new StreamingOfflineConnection
            {
                OnStream = (req, onDelta, _) =>
                {
                    requests.Add(req);
                    onDelta(new ProviderTextDelta("Ok", IsReasoning: false, Turn: 1));
                    return Task.FromResult(new AgentReply("Ok", []));
                }
            };

            await using var vm = CreateConfiguredVm(conn);
            var mem = new MemoryStore(Path.Combine(root.FullName, "memory"));
            var skills = new SkillStore(Path.Combine(root.FullName, "skills"));
            mem.Add(MemoryCategory.UserPreference, "BuildStyle", "Obsidian Cyan HUD");
            skills.Add("SiteVerify", "Verify HTML links", "/verify", ["Inspect index.html", "Check anchors"]);
            vm.AttachStoresForTest(mem, skills);

            async Task CheckRequest(string objective, bool declared)
            {
                int start = requests.Count;
                vm.Input = objective;
                await vm.SubmitComposerAsync();
                var request = Assert.Single(requests.Skip(start));
                var tools = request.Tools.Where(tool => tool.Name.StartsWith("memory.", StringComparison.Ordinal) ||
                    tool.Name.StartsWith("skill.", StringComparison.Ordinal)).Select(tool => tool.Name).Order().ToArray();
                Assert.Equal(declared ? ["memory.delete", "memory.save", "memory.search", "skill.save", "skill.search"] : Array.Empty<string>(), tools);
                Assert.DoesNotContain("Obsidian Cyan HUD", request.Objective);
                Assert.DoesNotContain("SiteVerify", request.Objective);
                Assert.DoesNotContain(request.History, message =>
                    message.Text.Contains("Obsidian Cyan HUD", StringComparison.Ordinal) ||
                    message.Text.Contains("SiteVerify", StringComparison.Ordinal));
                Assert.Empty(request.Exchanges);
            }

            vm.ComputerUseEnabled = true;
            vm.Work.Execute(null);
            Assert.True(vm.InWorkMode);
            Assert.False(vm.IncludeMemoryAndSkillContext);
            await CheckRequest("Check HUD layout", false);
            vm.IncludeMemoryAndSkillContext = true;
            await CheckRequest("BuildStyle", true);
            await CheckRequest("Unrelated objective", true);
            vm.Chat.Execute(null);
            await CheckRequest("Check memory", false);
            vm.Work.Execute(null);

            var original = vm.ActiveProfile;
            vm.NewProfile();
            vm.Form.Kind = ProviderKind.OpenAI;
            vm.Form.DisplayName = "Second offline profile";
            vm.Form.Model = original!.Config.Model;
            vm.Form.Protocol = original.Config.Protocol;
            vm.Form.Tools = true;
            Assert.True(vm.Configure(Guid.NewGuid().ToString("N")), vm.Feedback);
            Assert.Equal(original.Config.Destination, vm.ActiveProfile!.Config.Destination);
            Assert.False(vm.IncludeMemoryAndSkillContext);
            await CheckRequest("Second profile", false);
            vm.ActiveProfile = original;
            Assert.False(vm.IncludeMemoryAndSkillContext);
            vm.IncludeMemoryAndSkillContext = true;
            vm.IncludeMemoryAndSkillContext = false;
            await CheckRequest("Revoked", false);
            vm.IncludeMemoryAndSkillContext = true;
            vm.NewThread();
            Assert.False(vm.IncludeMemoryAndSkillContext);
            Assert.Single(vm.MemoryEntries);
            Assert.Single(vm.SkillEntries);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    });

    [Fact]
    public Task VoiceConversationRoutesThroughTrustedComposerWhileVoiceChannelRemainsRejected() => OnDesktop(async () =>
    {
        AgentRequest? captured = null;
        var conn = new StreamingOfflineConnection
        {
            OnStream = (request, onDelta, _) =>
            {
                captured = request;
                onDelta(new ProviderTextDelta("Voice reply ready.", IsReasoning: false, Turn: 1));
                return Task.FromResult(new AgentReply("Voice reply ready.", []));
            }
        };

        await using var vm = CreateConfiguredVm(conn);
        Assert.False(vm.VoiceEnabled);

        vm.ComputerUseEnabled = true;
        vm.VoiceModeActive = true;
        vm.Work.Execute(null);
        Assert.True(vm.InWorkMode);
        vm.Input = "Unsent project draft";
        Assert.Null(await vm.SubmitVoiceTranscriptAsync("Do not submit", CancellationToken.None));
        Assert.Null(captured);
        vm.VoiceConversationEnabled = true;
        Assert.True(vm.AutoSpeakReplies);

        string? spoken = await vm.SubmitVoiceTranscriptAsync("Summarize status", CancellationToken.None);
        Assert.Equal("Voice reply ready.", spoken);
        Assert.NotEmpty(captured!.Tools);
        Assert.Equal("Unsent project draft", vm.Input);
        Assert.True(vm.InWorkMode);
        Assert.Contains(vm.SelectedThread.Messages, m => m.IsUser && m.Text == "Summarize status");
        Assert.Contains(vm.SelectedThread.Messages, m => m.IsModel && m.Text == "Voice reply ready.");

        Assert.True(vm.IncludeContext);
        await vm.SubmitVoiceTranscriptAsync("And the previous status?", CancellationToken.None);
        Assert.Equal(new[] { "Summarize status", "Voice reply ready." }, captured!.History.Select(m => m.Text));

        // Provider ExecutionTask.RunTurnAsync continues to reject InteractionChannel.Voice directly.
        using var task = new ExecutionTask(new RegisteredTools(), new UserAuthority([]).Policy, vm, ExecutionBudget.Default);
        var rejected = await task.RunTurnAsync(new UserInstruction("Hello", InteractionChannel.Voice), conn, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(ExecutionStatus.Rejected, rejected.Status);
    });

    [Fact]
    public Task ContinuousVoiceQueuesCompleteSentencesBeforeTheProviderFinishes() => OnDesktop(async () =>
    {
        const string first = "Dr. Rao set the dial to 2.5.";
        const string second = "The room is ready.";
        var partialReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSentence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn = new StreamingOfflineConnection
        {
            OnStream = async (_, onDelta, ct) =>
            {
                onDelta(new ProviderTextDelta("Internal analysis. ", IsReasoning: true));
                onDelta(new ProviderTextDelta(first));
                partialReceived.SetResult();
                await allowSentence.Task.WaitAsync(ct);
                onDelta(new ProviderTextDelta(" The room"));
                completeReceived.SetResult();
                await allowCompletion.Task.WaitAsync(ct);
                onDelta(new ProviderTextDelta(" is ready."));
                return new AgentReply(first + " " + second, []);
            }
        };

        await using var vm = CreateConfiguredVm(conn);
        vm.VoiceModeActive = true;
        vm.VoiceConversationEnabled = true;
        Assert.True(vm.VoiceConversationEnabled);
        var queued = new List<string>();
        var turn = vm.SubmitVoiceTranscriptAsync("How is the room?", CancellationToken.None,
            (speech, _) => queued.Add(speech));
        try
        {
            await partialReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Empty(queued);
            allowSentence.SetResult();
            await completeReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.False(turn.IsCompleted);
            Assert.Equal(first, Assert.Single(queued));
        }
        finally
        {
            allowSentence.TrySetResult();
            allowCompletion.TrySetResult();
        }

        Assert.Null(await turn);
        Assert.Equal([first, second], queued);
        Assert.Equal(first + " " + second, vm.VoiceDisplayReply);
    });

    [Fact]
    public Task ComputerUseCapabilitiesAndLocalPreviewUpdateWorkspaceState() => OnDesktop(async () =>
    {
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
        Assert.True(vm.CurrentComputerUseCapabilities.CanMutate);

        vm.ComputerUseEnabled = true;
        vm.ViewOnlyMode = true;
        Assert.False(vm.CurrentComputerUseCapabilities.CanMutate);
        Assert.False(vm.CurrentComputerUseCapabilities.CanClick);
        Assert.False(vm.CurrentComputerUseCapabilities.CanType);
        Assert.False(vm.CurrentComputerUseCapabilities.CanScroll);
        Assert.Equal("View Only", vm.ComputerUseCapabilitySummary);

        var bmp = BitmapSource.Create(64, 64, 96, 96, PixelFormats.Bgra32, null, new byte[64 * 64 * 4], 64 * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        vm.UpdateLocalScreenPreview(new AgentPng(ms.ToArray()), "Notepad · 64x64");
        await Dispatcher.Yield(DispatcherPriority.Background);

        Assert.NotNull(vm.DesktopPreview);
        Assert.NotNull(vm.MiniPreviewImage);
        Assert.True(vm.HasMiniPreview);
        Assert.Equal("Notepad · 64x64", vm.ActiveTargetPointerText);
    });

    [Fact]
    public Task WorkbenchDefaultsClosedAndTogglesCleanly() => OnDesktop(async () =>
    {
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
        Assert.True(vm.InChat);
        Assert.False(vm.IsWorkbenchOpen);

        vm.ToggleWorkbenchCommand.Execute(null);
        Assert.True(vm.IsWorkbenchOpen);

        vm.OpenWorkbenchTerminalCommand.Execute(null);
        Assert.True(vm.IsWorkbenchOpen);
        Assert.Equal(2, vm.SelectedWorkbenchTab);

        vm.ToggleWorkbenchCommand.Execute(null);
        Assert.False(vm.IsWorkbenchOpen);

        vm.Projects.Execute(null);
        Assert.True(vm.InProjects);
        Assert.False(vm.IsWorkbenchOpen);
        vm.ToggleWorkbenchCommand.Execute(null);
        Assert.True(vm.IsWorkbenchOpen);

        vm.CommandCenter.Execute(null);
        Assert.True(vm.InChat);
        Assert.True(vm.IsWorkbenchOpen);
    });
}
