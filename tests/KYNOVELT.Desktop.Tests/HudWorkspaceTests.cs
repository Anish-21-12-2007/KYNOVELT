using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Desktop;
using KYNOVELT.Desktop.Controls;
using KYNOVELT.Providers;
using KYNOVELT.Storage;

namespace KYNOVELT.Desktop.Tests;

public sealed class HudWorkspaceTests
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

    [Fact]
    public void MemoryStoreAndSkillStorePersistRejectSecretsAndSupportRollback()
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-mem-skills-");
        try
        {
            var memDir = Path.Combine(root.FullName, "memory");
            var skillDir = Path.Combine(root.FullName, "skills");

            var memory = new MemoryStore(memDir);
            var added = memory.Add(MemoryCategory.UserPreference, "Theme", "Dark Obsidian Cyan");
            var updated = memory.Update(added.Id, "Dark Obsidian Cyan v2");
            Assert.Equal(2, updated.Version);
            Assert.Single(memory.Search("Obsidian"));

            Assert.Throws<ArgumentException>(() => memory.Add(MemoryCategory.ProjectFact, "Key", "sk-proj-1234567890abcdef1234567890"));
            Assert.Throws<ArgumentException>(() => memory.Add(MemoryCategory.ProjectFact, "Token", "Bearer abcdefghijklmnopqrstuvwxyz123456"));

            var rolled = memory.Rollback(added.Id, 1);
            Assert.NotNull(rolled);
            Assert.Equal("Dark Obsidian Cyan", rolled!.Value);

            var reopenedMem = new MemoryStore(memDir);
            Assert.Single(reopenedMem.ListAll());
            Assert.Equal("Dark Obsidian Cyan", reopenedMem.ListAll()[0].Value);

            var skills = new SkillStore(skillDir);
            var skill = skills.Add("BuildSite", "Creates static preview site", "/starter web", ["Create index.html", "Validate links"], ["file.create", "website.check"]);
            Assert.True(skills.RecordUsage(skill.Id));
            Assert.Single(skills.Search("static", enabledOnly: true));
            Assert.Throws<ArgumentException>(() => skills.Add("BadSkill", "Contains token", "/bad", ["Bearer abcdefghijklmnopqrstuvwxyz123456"]));

            var reopenedSkills = new SkillStore(skillDir);
            Assert.Equal(1, Assert.Single(reopenedSkills.ListAll()).UsageCount);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void WebHudBundleResolvesAllOfflineModules()
    {
        string? dir = WebHudEnvironment.ResolveWebHudDirectory();
        Assert.NotNull(dir);
        Assert.True(WebHudEnvironment.HasModule("ai-core"));
        Assert.True(WebHudEnvironment.HasModule("monaco"));
        Assert.True(WebHudEnvironment.HasModule("xterm"));
        string origin = $"https://{WebHudEnvironment.VirtualHost}";
        Assert.True(WebHudEnvironment.IsModuleDocument(origin + "/xterm/index.html", "xterm"));
        Assert.False(WebHudEnvironment.IsModuleDocument(origin + "/monaco/index.html", "xterm"));
        Assert.False(WebHudEnvironment.IsModuleDocument(origin + "/xterm/index.html?other", "xterm"));
    }

    [Fact]
    public Task InteractiveShellRequiresForegroundConsentAndKeepsModelTerminalDisabled() => OnDesktop(async () =>
    {
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
        await vm.SendPtyInputAsync("ignored\r");
        Assert.Empty(vm.PtyManager!.Sessions);
        vm.StartInteractivePtyShell(() => false);
        Assert.Empty(vm.PtyManager.Sessions);
        vm.StartInteractivePtyShell(() => true);
        Assert.True(vm.HasActivePty, vm.TerminalBufferText);
        Assert.False(vm.AllowTerminalExecution);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(14));
        while (!vm.TerminalBufferText.Contains("PS ", StringComparison.Ordinal))
            await Task.Delay(40, deadline.Token);
        await vm.SendPtyInputAsync("Write-Output ('KYNOVELT-' + 'HUD-PTY')\r");
        while (!vm.TerminalBufferText.Contains("KYNOVELT-HUD-PTY", StringComparison.Ordinal))
            await Task.Delay(40, deadline.Token);
        vm.SetPresentationState(WindowPresentationState.Minimized);
        Assert.Empty(vm.PtyManager.Sessions);
        Assert.False(vm.CanSendPtyInput);
        Assert.False(vm.AllowTerminalExecution);
    });

    [Fact]
    public Task DictationStaysLocalUntilPlacedInTheExistingDraft() => OnDesktop(async () =>
    {
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
        vm.VoiceModeActive = true;
        vm.Input = "Existing draft";
        vm.StageVoiceTranscript("Add a rehearsal label.");
        Assert.Equal("Existing draft", vm.Input);
        Assert.False(vm.Busy);
        vm.UseVoiceDraftCommand.Execute(null);
        Assert.Equal("Existing draft" + Environment.NewLine + "Add a rehearsal label.", vm.Input);
        Assert.False(vm.Busy);
        vm.StageVoiceTranscript("Discard on close");
        vm.VoiceModeActive = false;
        Assert.Empty(vm.LiveTranscription);
        Assert.False(vm.UseVoiceDraftCommand.CanExecute(null));
    });

    [Fact]
    public Task HudWorkspaceManagesProfilesMemorySkillsAndSchedulesWithoutTouchingDefaultStore() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-hud-vm-");
        try
        {
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            var mem = new MemoryStore(Path.Combine(root.FullName, "memory"));
            var skills = new SkillStore(Path.Combine(root.FullName, "skills"));
            skills.Add("PreviewSite", "Verify static site references", "/preview", ["Inspect HTML", "Check links"]);
            vm.AttachStoresForTest(mem, skills);

            Assert.Equal(HudPerformanceProfile.Balanced, vm.PerformanceProfile);
            vm.SetUltraProfileCommand.Execute(null);
            Assert.Equal(HudPerformanceProfile.Ultra, vm.PerformanceProfile);
            Assert.Equal("ultra", vm.PerformanceQualityKey);

            vm.NewMemoryKey = "EditorFont";
            vm.NewMemoryContent = "Cascadia Mono 13pt";
            vm.AddMemoryCommand.Execute(null);
            Assert.Single(vm.MemoryEntries);
            Assert.Single(vm.SkillEntries);

            // Secret-looking content rejected from Memory.
            vm.NewMemoryKey = "Leaked";
            vm.NewMemoryContent = "Bearer abcdefghijklmnopqrstuvwxyz123456";
            vm.AddMemoryCommand.Execute(null);
            Assert.Single(vm.MemoryEntries);
            Assert.Contains("secret", vm.Feedback, StringComparison.OrdinalIgnoreCase);

            vm.NewJobName = "HealthSweep";
            vm.NewJobSchedule = "Every 10m";
            vm.NewJobGoal = "Check telemetry";
            vm.AddScheduledJobCommand.Execute(null);
            Assert.Single(vm.ScheduledJobs);
            vm.RemoveScheduledJob(vm.ScheduledJobs[0]);
            Assert.Empty(vm.ScheduledJobs);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    });

    internal static async Task VerifyAndCaptureHudViewsAsync(App app, string? captureDirectory = null)
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-hud-ui-");
        try
        {
            app.SetDark(true);
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            var mem = new MemoryStore(Path.Combine(root.FullName, "memory"));
            var skills = new SkillStore(Path.Combine(root.FullName, "skills"));
            mem.Add(MemoryCategory.UserPreference, "UIStyle", "Obsidian Cyan JARVIS HUD");
            skills.Add("PreviewSite", "Verify static site references", "/preview", ["Inspect HTML", "Check links"]);
            vm.AttachStoresForTest(mem, skills);

            var window = new MainWindow(vm) { Width = 1280, Height = 820, ShowInTaskbar = false, ShowActivated = false };
            window.Show();
            try
            {
                var pages = new (string Name, Action Navigate)[]
                {
                    ("hud-command-center", () => vm.CommandCenter.Execute(null)),
                    ("hud-agents", () => vm.AgentsPage.Execute(null)),
                    ("hud-memory", () => vm.MemoryPage.Execute(null)),
                    ("hud-tasks-timeline", () => vm.History.Execute(null)),
                    ("hud-system-monitor", () => vm.SystemMonitorPage.Execute(null)),
                    ("hud-computer-use", () => vm.ComputerUse.Execute(null))
                };

                foreach (var (name, nav) in pages)
                {
                    nav();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    var content = (FrameworkElement)window.Content;
                    Assert.True(content.ActualWidth >= 1200);
                    Assert.True(content.ActualHeight >= 760);
                    SaveCapture(content, captureDirectory, name + ".png");
                }

                var voiceWin = new VoiceModeWindow { DataContext = vm, ShowInTaskbar = false, ShowActivated = false };
                voiceWin.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                voiceWin.UpdateLayout();
                Assert.True(vm.VoiceModeActive);
                SaveCapture((FrameworkElement)voiceWin.Content, captureDirectory, "hud-voice-mode.png");
                voiceWin.Close();
                Assert.False(vm.VoiceModeActive);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            app.SetDark(false);
            root.Delete(recursive: true);
        }
    }

    private static void SaveCapture(FrameworkElement root, string? captureDirectory, string fileName)
    {
        var bmp = new RenderTargetBitmap((int)Math.Max(1, root.ActualWidth), (int)Math.Max(1, root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bmp.Render(root);
        if (string.IsNullOrWhiteSpace(captureDirectory)) return;
        Directory.CreateDirectory(captureDirectory);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(Path.Combine(captureDirectory, fileName));
        encoder.Save(fs);
    }

    private sealed class OfflineAgentConnection : IDesktopConnection, IStreamingAgentProvider
    {
        public Func<AgentRequest, Action<ProviderTextDelta>, CancellationToken, Task<AgentReply>>? OnStream { get; set; }
        public Task CheckAsync(CancellationToken token) => Task.CompletedTask;
        public Task<ProviderReply> RequestAsync(string instruction, CancellationToken token) => Task.FromResult<ProviderReply>(new Conversation("Ok"));
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken token) =>
            OnStream != null ? OnStream(request, _ => { }, token) : Task.FromResult(new AgentReply("Ok", []));
        public Task<AgentReply> ContinueStreamingAsync(AgentRequest request, Action<ProviderTextDelta> onDelta, CancellationToken token) =>
            OnStream != null ? OnStream(request, onDelta, token) : Task.FromResult(new AgentReply("Ok", []));
        public void Dispose() { }
    }

    [Fact]
    public Task WorkspacePreviewAndDevToolchainWireSafelyAndResetAcrossThreads() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-hud-preview-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "index.html"), "<!doctype html><title>HUD</title>");
            AgentRequest? captured = null;
            var conn = new OfflineAgentConnection
            {
                OnStream = (req, onDelta, _) =>
                {
                    captured = req;
                    onDelta(new ProviderTextDelta("Checked.", IsReasoning: false, Turn: 1));
                    return Task.FromResult(new AgentReply("Checked.", []));
                }
            };

            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => conn);
            vm.Form.Kind = ProviderKind.OpenAI;
            vm.Form.Protocol = ApiProtocol.Responses;
            vm.Form.DisplayName = "Offline fixture";
            vm.Form.Model = "gpt-5.4";
            vm.Form.Tools = true;
            Assert.True(vm.Configure(Guid.NewGuid().ToString("N")), vm.Feedback);

            Assert.False(vm.AllowDeveloperToolchain);
            Assert.False(vm.AllowBuildAndTest);
            vm.AllowDeveloperToolchain = true;
            Assert.False(vm.AllowBuildAndTest);
            Assert.True(vm.ActiveCommandCatalog.AllowDeveloperToolchain);
            Assert.False(vm.ActiveCommandCatalog.AllowBuildAndTest);
            Assert.False(vm.ActiveCommandCatalog.GetBuildTestPolicyStatus().TestEnabled);

            Assert.True(vm.GrantWorkspace(root.FullName, writable: true));
            vm.ComputerUseEnabled = true;
            vm.AllowBrowserAutomation = true;
            Assert.True(vm.AllowBrowserAutomation);
            Assert.NotNull(vm.WorkspacePreview);

            vm.Work.Execute(null);
            vm.Input = "Check workspace preview and tools";
            await vm.SubmitComposerAsync();

            Assert.NotNull(captured);
            Assert.Contains(captured!.Tools, t => t.Name == "browser.serve_workspace");
            Assert.Contains(captured.Tools, t => t.Name == "browser.screenshot");
            Assert.Contains(captured.Tools, t => t.Name == "browser.scroll");
            Assert.Contains(captured.Tools, t => t.Name == "browser.key");

            vm.NewThread();
            Assert.False(vm.AllowDeveloperToolchain);
            Assert.False(vm.AllowBuildAndTest);
            Assert.False(vm.AllowBrowserAutomation);
            Assert.Null(vm.WorkspacePreview);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    });

    [Fact]
    public Task MemorySkillToolsRegisterInWorkAndPersistedPreferencesAndJobsRestoreSafely() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-hud-persist-");
        try
        {
            using var local = new LocalStore(Path.Combine(root.FullName, "store"));
            var memDir = Path.Combine(root.FullName, "memory");
            var skillDir = Path.Combine(root.FullName, "skills");

            AgentRequest? captured = null;
            var conn = new OfflineAgentConnection
            {
                OnStream = (req, onDelta, _) =>
                {
                    captured = req;
                    onDelta(new ProviderTextDelta("Done.", IsReasoning: false, Turn: 1));
                    return Task.FromResult(new AgentReply("Done.", []));
                }
            };

            await using (var vm1 = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => conn, local))
            {
                vm1.AttachStoresForTest(new MemoryStore(memDir), new SkillStore(skillDir));
                vm1.Form.Kind = ProviderKind.OpenAI;
                vm1.Form.Protocol = ApiProtocol.Responses;
                vm1.Form.DisplayName = "Offline fixture";
                vm1.Form.Model = "gpt-5.4";
                vm1.Form.Tools = true;
                Assert.True(vm1.Configure(Guid.NewGuid().ToString("N")), vm1.Feedback);

                vm1.IncludeMemoryAndSkillContext = true;
                vm1.PerformanceProfile = HudPerformanceProfile.Ultra;
                vm1.SelectedVoiceEngine = "Kokoro-82M (ONNX CPU)";
                vm1.VoiceSpeed = 1.25;
                vm1.VoiceVolume = 60;
                vm1.AutoSpeakReplies = true;

                vm1.NewJobName = "BuildSweep";
                vm1.NewJobSchedule = "Every 15m";
                vm1.NewJobGoal = "Check telemetry and workspace health";
                vm1.AddScheduledJobCommand.Execute(null);
                var job = Assert.Single(vm1.ScheduledJobs);

                var ranState = await vm1.Scheduler!.TriggerNowAsync(job.FullId);
                Assert.NotNull(ranState);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Contains("CPU", vm1.ScheduledJobs[0].LastRunStatus, StringComparison.Ordinal);

                vm1.ComputerUseEnabled = true;
                vm1.Work.Execute(null);
                vm1.Input = "Check memory and skill tools";
                await vm1.SubmitComposerAsync();

                Assert.NotNull(captured);
                Assert.Contains(captured!.Tools, t => t.Name == "memory.search");
                Assert.Contains(captured.Tools, t => t.Name == "memory.save");
                Assert.Contains(captured.Tools, t => t.Name == "skill.search");
                Assert.Contains(captured.Tools, t => t.Name == "skill.save");
            }

            local.Dispose();
            using var reopened = new LocalStore(Path.Combine(root.FullName, "store"));
            Assert.False(reopened.State.Behavior!.IncludeMemoryAndSkillContext);
            reopened.Save(reopened.State with { Behavior = reopened.State.Behavior with { IncludeMemoryAndSkillContext = true } });
            await using var vm2 = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => conn, reopened);
            Assert.False(vm2.IncludeMemoryAndSkillContext);
            Assert.Equal(HudPerformanceProfile.Ultra, vm2.PerformanceProfile);
            Assert.Equal("Kokoro-82M (ONNX CPU)", vm2.SelectedVoiceEngine);
            Assert.Equal(1.25, vm2.VoiceSpeed);
            Assert.Equal(60, vm2.VoiceVolume);
            Assert.True(vm2.AutoSpeakReplies);
            Assert.False(vm2.VoiceConversationEnabled);
            Assert.False(vm2.AllowTerminalExecution);
            Assert.False(vm2.AllowBrowserAutomation);
            var restoredJob = Assert.Single(vm2.ScheduledJobs);
            Assert.Equal("BuildSweep", restoredJob.Name);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    });

    [Fact]
    public Task ObjectiveHubMapsToolRolesToAgentCardsAndTogglesUpdateCapabilities() => OnDesktop(async () =>
    {
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
        var taskId = Guid.NewGuid();
        vm.Hub!.ReportTaskProgress(taskId, "Multi-agent run", new AgentProgress(1, null) { ActiveTool = "pointer.act" }, AgentRoleKind.Orchestrator, 6);
        vm.Hub.ReportTaskProgress(taskId, "Multi-agent run", new AgentProgress(2, null) { ActiveTool = "browser.inspect" }, AgentRoleKind.Orchestrator, 6);
        vm.Hub.ReportTaskProgress(taskId, "Multi-agent run", new AgentProgress(3, null) { ActiveTool = "project.overview" }, AgentRoleKind.Orchestrator, 6);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        Assert.Equal("Running", vm.ActiveAgents[1].Status);
        Assert.Equal("Running", vm.ActiveAgents[2].Status);
        Assert.Equal("Running", vm.ActiveAgents[3].Status);
        Assert.Contains("pointer.act", vm.ActiveAgents[2].CurrentTask, StringComparison.Ordinal);

        vm.AllowTakeControl = false;
        Assert.False(vm.CurrentComputerUseCapabilities.CanMutate);
        Assert.Equal("View Only", vm.CapabilityBadgeLabel);
        vm.AllowTakeControl = true;
        Assert.True(vm.CurrentComputerUseCapabilities.CanMutate);
    });

    [Fact]
    public Task ChatGptPlanModelSupportsVisionAndWiresImageRouteIntoDesktopConfig() => OnDesktop(async () =>
    {
        using var handler = new ChatGptVisionMockHandler();
        using var plan = new ChatGptPlanClient(handler);
        using var fixture = new LocalStoreTests.Fixture();
        using (var store = fixture.Open())
        {
            var account = new ChatGptAccount(
                "oaiapp_vision_fixture_1234",
                "sub-vision-1",
                "vision@example.invalid",
                new ChatGptTokens(Guid.NewGuid().ToString("N"), "eyJ.access.token", "refresh-token", DateTimeOffset.UtcNow.AddHours(1), ["openid", "resource.invoke", "chatgpt.tokens.use.direct"]),
                PlanNoticeSeen: true);
            store.SaveChatGpt(new(Guid.NewGuid(), [account]));
        }

        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open(), chatGptPlan: plan);
        await vm.RefreshChatGptModelsAsync();
        Assert.Equal(2, vm.ChatGptModels.Count);

        var visionModel = vm.ChatGptModels.Single(m => m.Slug == "gpt-5.4-vision");
        Assert.True(visionModel.SupportsVision);
        vm.ChatGptSelectedModel = visionModel;
        vm.EnableChatGptTools = true;
        vm.UseChatGpt();
        Assert.True(vm.UsingChatGpt);
        Assert.True(vm.ActiveProfile!.Config.Capabilities.Vision);
        Assert.Contains("image input configured", vm.VisionAvailability, StringComparison.OrdinalIgnoreCase);

        var textOnlyModel = vm.ChatGptModels.Single(m => m.Slug == "gpt-5.4-text");
        Assert.False(textOnlyModel.SupportsVision);
        vm.ChatGptSelectedModel = textOnlyModel;
        vm.UseChatGpt();
        Assert.False(vm.ActiveProfile!.Config.Capabilities.Vision);
        Assert.Contains("does not advertise image input", vm.VisionAvailability, StringComparison.OrdinalIgnoreCase);
    });

    private sealed class ChatGptVisionMockHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string json = """
                {
                  "models": [
                    { "slug": "gpt-5.4-vision", "display_name": "GPT 5.4 Vision", "visibility": "list", "input_modalities": ["text", "image"] },
                    { "slug": "gpt-5.4-text", "display_name": "GPT 5.4 Text", "visibility": "list", "input_modalities": ["text"] }
                  ]
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
