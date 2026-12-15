using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Desktop.Controls;
using KYNOVELT.Providers;
using KYNOVELT.Security;
using KYNOVELT.Storage;
using KYNOVELT.Voice;
using Microsoft.Web.WebView2.Core;
using Xunit.Abstractions;

namespace KYNOVELT.Desktop.Tests;

[Collection(nameof(DesktopWindowCollection))]
public sealed class RealWorldDesktopAndVisualE2ETests(ITestOutputHelper output)
{
    private sealed class ScriptedAgentConnection(Func<AgentRequest, int, AgentReply> script) : IDesktopConnection, IStreamingAgentProvider
    {
        private int turn;
        public Task CheckAsync(CancellationToken token) => Task.CompletedTask;
        public Task<ProviderReply> RequestAsync(string text, CancellationToken token) =>
            Task.FromResult<ProviderReply>(new Conversation("Offline fixture reply"));
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken token)
        {
            turn++;
            return Task.FromResult(script(request, turn));
        }
        public Task<AgentReply> ContinueStreamingAsync(AgentRequest request, Action<ProviderTextDelta> onDelta, CancellationToken token)
        {
            turn++;
            var reply = script(request, turn);
            if (!string.IsNullOrEmpty(reply.Text))
                onDelta(new ProviderTextDelta(reply.Text, IsReasoning: false, Turn: turn));
            return Task.FromResult(reply);
        }
        public void Dispose() { }
    }

    private sealed class AutoApproveChannel(UserAuthority authority) : IApprovalChannel
    {
        public List<ApprovalRequest> Requests { get; } = [];
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation)
        {
            Requests.Add(request);
            return Task.FromResult(authority.Approve(request));
        }
    }

    [Fact]
    public async Task MemorySkillTools_VoiceAudioReadiness_And_DesktopSessionStatus_E2E()
    {
        string tempRoot = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"kynovelt-e2e-desktop-{Guid.NewGuid():N}")).FullName;
        try
        {
            var memory = new MemoryStore(Path.Combine(tempRoot, "memory"));
            var skills = new SkillStore(Path.Combine(tempRoot, "skills"));
            var tools = new MemorySkillTools(memory, skills, approvedDestination: "https://fixture.invalid/v1/responses", allowWrites: true);

            var grants = tools.Declarations.Select(d => new ScopeGrant(d.Name, MemorySkillTools.MemoryScope)).ToArray();
            var authority = new UserAuthority(grants);
            authority.ChangeMode(PermissionMode.ApproveForMe);
            var approvals = new AutoApproveChannel(authority);

            int seq = 0;
            string NextId() => $"mem-{++seq}";
            var provider = new ScriptedAgentConnection((_, turn) => turn switch
            {
                1 => new AgentReply("Saving memory and skill.",
                [
                    new ToolRequest(NextId(), "memory.save", """{"category":"ProjectFact","key":"HudTheme","value":"Obsidian Cyan E2E","scope":"e2e","tags":["hud"]}"""),
                    new ToolRequest(NextId(), "skill.save", """{"name":"VerifyPreview","description":"Serve and inspect local site","triggerPattern":"/preview","steps":["Start WorkspacePreviewServer","Run browser.inspect"],"requiredTools":["browser.serve_workspace","browser.inspect"]}""")
                ]),
                2 => new AgentReply("Searching memory and skills, and testing secret guard.",
                [
                    new ToolRequest(NextId(), "memory.search", """{"query":"Obsidian","limit":5}"""),
                    new ToolRequest(NextId(), "skill.search", """{"query":"preview","limit":5}"""),
                    new ToolRequest(NextId(), "memory.save", """{"category":"MistakeNote","key":"SecretLeak","value":"sk-proj-1234567890abcdef1234567890"}""")
                ]),
                3 => new AgentReply("Deleting test memory entry.",
                [
                    new ToolRequest(NextId(), "memory.delete", """{"key":"HudTheme","category":"ProjectFact"}""")
                ]),
                _ => new AgentReply("Memory/skill E2E complete.", [])
            });

            using var task = new ExecutionTask(tools, authority.Policy, approvals, new ExecutionBudget(16, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1)));
            var outcome = await task.RunAgentAsync(
                new UserInstruction("Save, search, reject secret, and delete memory/skill.", InteractionChannel.Text),
                provider,
                [],
                nativeFunctions: true,
                TimeSpan.FromSeconds(15),
                new AgentLimits(MaxTurns: 6, MaxActions: 10, MaxFailures: 3),
                CancellationToken.None);

            Assert.Equal(ExecutionStatus.CompletedWithFailures, outcome.Status);
            Assert.Equal(6, outcome.Actions.Count);
            Assert.Equal(ExecutionStatus.Verified, outcome.Actions[0].Result.Status); // memory.save
            Assert.Equal(ExecutionStatus.Verified, outcome.Actions[1].Result.Status); // skill.save
            Assert.Equal(ExecutionStatus.Verified, outcome.Actions[2].Result.Status); // memory.search
            Assert.Equal(ExecutionStatus.Verified, outcome.Actions[3].Result.Status); // skill.search
            Assert.Equal(ExecutionStatus.Rejected, outcome.Actions[4].Result.Status); // secret rejected
            Assert.Equal(ExecutionStatus.Verified, outcome.Actions[5].Result.Status); // memory.delete
            Assert.Empty(memory.ListAll());
            Assert.Single(skills.ListAll());

            var audio = WindowsAudioDevices.CheckAudioDeviceReadiness();
            output.WriteLine($"AudioReadiness: IsReady={audio.IsReady}, Inputs={audio.InputDeviceCount} [{string.Join("; ", audio.InputDevices)}], Outputs={audio.OutputDeviceCount} [{string.Join("; ", audio.OutputDevices)}], Summary='{audio.DiagnosticSummary}'");

            bool normalDesktop = GraphicalWindows.NormalDesktop();
            string inputDesktopName = GetDesktopName(OpenInputDesktop(0, false, 1), closeHandle: true);
            string threadDesktopName = GetDesktopName(GetThreadDesktop(GetCurrentThreadId()), closeHandle: false);
            output.WriteLine($"DesktopSession: NormalDesktop={normalDesktop}, InputDesktop='{inputDesktopName}', ThreadDesktop='{threadDesktopName}'");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public Task CaptureAndVerifyAllThreeInterfaces_MainWindow_WorkWindow_VoiceModeWindow() =>
        WpfTestProcess.RunAsync(WpfScenario.VisualInterfaces, 45, output);

    [Fact]
    public Task CompanionPermissionAndVoiceSurviveMainWindowMinimization() =>
        WpfTestProcess.RunAsync(WpfScenario.CompanionLifecycle, 35, output);

    internal static async Task VerifyCompanionLifecycleAsync(App app)
    {
        app.SetDark(true);
        using var fixture = new LocalStoreTests.Fixture();
        var request = new TaskCompletionSource<AgentRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ScriptedAgentConnection((turn, _) =>
        {
            request.TrySetResult(turn);
            return new AgentReply("The desktop is ready.", []);
        });
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider, fixture.Open(),
            automaticAppDiscovery: _ => new([]));
        vm.Form.Model = "gpt-5.4";
        vm.Form.Tools = true;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")), vm.Feedback);
        var audio = new CompanionAudioFixture();
        vm.CompanionVoiceFactory = (config, _) => new VoiceSessionCoordinator(audio, audio, audio, audio,
            new EnergyVoiceActivityDetector(silenceTimeoutMs: 50, minSpeechMs: 50), config: config);
        vm.ComputerUseEnabled = false;
        vm.SetCapsuleReadOnly(true);

        var main = new MainWindow(vm) { ShowActivated = false, ShowInTaskbar = false };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        main.Closed += (_, _) => closed.TrySetResult();
        main.Show();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            string cache = Path.Combine(Path.GetTempPath(), "KYNOVELT", "WebHud", Environment.ProcessId.ToString());
            Assert.False(Directory.Exists(cache));
            Assert.False(vm.ComputerUseEnabled);

            vm.ToggleVoiceModeCommand.Execute(null);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(vm.ComputerUseEnabled);
            Assert.True(vm.DesktopCompanionActive);
            Assert.True(vm.IsVoiceListening);
            Assert.Equal(WindowState.Minimized, main.WindowState);
            var capsule = Assert.Single(app.Windows.OfType<WorkWindow>(), window => window.IsVisible);
            var voice = Assert.Single(app.Windows.OfType<VoiceModeWindow>(), window => window.IsVisible);
            var badge = Assert.Single(app.Windows.OfType<ComputerUseBadgeWindow>(), window => window.IsVisible);
            Assert.All(new Window[] { capsule, voice, badge }, window =>
            {
                Assert.Null(window.Owner);
                Assert.True(window.Topmost);
            });
            Assert.False(badge.ShowActivated);

            main.WindowState = WindowState.Normal;
            main.WindowState = WindowState.Minimized;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(capsule.IsVisible && voice.IsVisible && badge.IsVisible);
            Assert.True(audio.IsCapturing && vm.IsVoiceListening);
            Assert.Equal(1, audio.StartCount);
            Assert.False(vm.IsWorkbenchOpen);

            audio.Emit(0.2f);
            audio.Emit(0);
            var turn = await request.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Contains(turn.Tools, tool => tool.Name == "desktop.list_windows");
            Assert.All(turn.Tools, tool => Assert.True(WorkspaceViewModel.IsCompanionReadTool(tool), tool.Name));
            await audio.Played.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Equal(WindowState.Minimized, main.WindowState);
            Assert.True(voice.IsVisible && capsule.IsVisible && badge.IsVisible);
            Assert.False(Directory.Exists(cache));

            vm.ToggleCompanionMicrophone();
            Assert.True(vm.MicMuted);
            Assert.True(audio.IsCapturing);
            voice.SwitchToTyping();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(audio.IsCapturing);
            Assert.True(capsule.IsVisible && badge.IsVisible);
            await Task.Delay(1000);
            Console.WriteLine($"Companion PID {Environment.ProcessId} kept independent windows and synthetic voice active with the main window minimized. WebView2 cache uninitialized.");
        }
        finally
        {
            main.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            app.SetDark(false);
        }
    }

    internal sealed class CompanionAudioFixture(string transcript = "List the visible Windows apps.") : IAudioInputCapture, IAudioOutputPlayer, IEmotionAwareSpeechRecognizer, ISpeechSynthesisProvider
    {
        public int StartCount { get; private set; }
        public bool IsCapturing { get; private set; }
        public bool IsPlaying => false;
        public bool IsAvailable => true;
        public string BackendName => "Synthetic overlay fixture";
        public int SampleRate => 16000;
        public float Volume { get; set; }
        public TaskCompletionSource Played { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event EventHandler<AudioFrameEventArgs>? FrameCaptured;
        public event EventHandler<float>? AudioLevelChanged;
        public event EventHandler<float>? PlaybackLevelChanged;

        public Task StartAsync(CancellationToken cancellation = default)
        {
            IsCapturing = true;
            StartCount++;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellation = default)
        {
            IsCapturing = false;
            return Task.CompletedTask;
        }

        public void Emit(float level)
        {
            AudioLevelChanged?.Invoke(this, level);
            byte[] pcm = new byte[3200];
            if (level > 0) Array.Fill(pcm, (byte)28);
            FrameCaptured?.Invoke(this, new AudioFrameEventArgs(pcm, level, SampleRate, DateTimeOffset.UtcNow));
        }

        public Task<SenseVoiceTranscript> TranscribeDetailedAsync(EncodedAudio speech, CancellationToken cancellation = default) =>
            Task.FromResult(SenseVoiceTagParser.Parse(transcript));
        public Task<string> TranscribeAsync(EncodedAudio speech, CancellationToken cancellation) =>
            Task.FromResult("List the visible Windows apps.");
        internal string Spoken { get; private set; } = "";
        public Task<EncodedAudio> SynthesizeAsync(string text, CancellationToken cancellation)
        {
            Spoken += text;
            return Task.FromResult(new EncodedAudio("audio/wav", new byte[48]));
        }
        public Task PlayAsync(EncodedAudio audio, CancellationToken cancellation = default)
        {
            PlaybackLevelChanged?.Invoke(this, .2f);
            Played.TrySetResult();
            return Task.CompletedTask;
        }

        public void Stop() { }
        public void Dispose() => IsCapturing = false;
    }

    [Fact]
    public Task AnimatedDeckKeepsRenderMemoryBounded() =>
        WpfTestProcess.RunAsync(WpfScenario.IdleStartup, 60, output);

    internal static async Task VerifyIdleStartupAsync(App app)
    {
        using var fixture = new LocalStoreTests.Fixture();
        app.SetDark(true);
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open());
        var window = new MainWindow(vm) { Title = "KYNOVELT — Offline render check", Width = 1280, Height = 820,
            ShowInTaskbar = false, ShowActivated = false };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await Task.Delay(2500);
            Assert.True(vm.Empty);
            Assert.False(vm.IsWorkbenchOpen);
            Assert.False(vm.HasConnectedModel);
            Assert.False(Directory.Exists(Path.Combine(Path.GetTempPath(), "KYNOVELT", "WebHud", Environment.ProcessId.ToString())));
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            process.Refresh();
            Console.WriteLine($"Empty WPF workspace at 2.5 s (PID {process.Id}): {process.WorkingSet64 / 1048576.0:F1} MiB working set, " +
                $"{process.PrivateMemorySize64 / 1048576.0:F1} MiB private bytes. WebView2 cache uninitialized.");
            if (Environment.GetEnvironmentVariable("KYNOVELT_E2E_CAPTURE_DIR") is { Length: > 0 } captureDir)
            {
                Directory.CreateDirectory(captureDir);
                SaveWpfCapture((FrameworkElement)window.Content, captureDir, "main-empty.png");
            }

            // Render only the isolated workspace, never the surrounding screen. Reuse the same
            // surface, allow WPF to compose between frames, then compare after warming its caches.
            var surface = new RenderTargetBitmap(1280, 820, 96, 96, PixelFormats.Pbgra32);
            long baseline = 0;
            for (int frame = 1; frame <= 32; frame++)
            {
                surface.Clear();
                surface.Render((FrameworkElement)window.Content);
                await Task.Delay(60);
                if (frame == 8)
                {
                    process.Refresh();
                    baseline = process.PrivateMemorySize64;
                }
            }
            process.Refresh();
            long growth = process.PrivateMemorySize64 - baseline;
            Console.WriteLine($"After 32 WPF renders: {process.WorkingSet64 / 1048576.0:F1} MiB working set, " +
                $"{process.PrivateMemorySize64 / 1048576.0:F1} MiB private, {growth / 1048576.0:F1} MiB private change after warmup.");
            Assert.True(growth < 96L * 1024 * 1024, "Private memory grew by at least 96 MiB across 24 warm WPF renders.");
            Assert.False(Directory.Exists(Path.Combine(Path.GetTempPath(), "KYNOVELT", "WebHud", Environment.ProcessId.ToString())));
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            app.SetDark(false);
        }

    }

    internal static async Task VerifyVisualInterfacesAsync(App app)
    {
        string? envDir = Environment.GetEnvironmentVariable("KYNOVELT_E2E_CAPTURE_DIR");
        bool keepCaptures = !string.IsNullOrWhiteSpace(envDir);
        string captureDir = keepCaptures
            ? envDir!
            : Path.Combine(Path.GetTempPath(), $"kynovelt-e2e-visual-{Guid.NewGuid():N}");
        string tempStoreRoot = Path.Combine(Path.GetTempPath(), $"kynovelt-e2e-ui-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(captureDir);
        Directory.CreateDirectory(tempStoreRoot);

        app.SetDark(true);

        try
        {
            var conn = new ScriptedAgentConnection((_, _) => new AgentReply("The **workspace** is ready. Use this command to build the *Debug* solution.\n\n- Run the build in `PowerShell`.\n- Check the test results.\n\n```powershell\ndotnet build KYNOVELT.slnx -c Debug\n```", []));
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => conn,
                store: new LocalStore(Path.Combine(tempStoreRoot, "workspace")));
            vm.Form.Kind = ProviderKind.OpenAI;
            vm.Form.Protocol = ApiProtocol.Responses;
            vm.Form.DisplayName = "KYNOVELT E2E HUD";
            vm.Form.Model = "gpt-5.4";
            vm.Form.Tools = true;
            Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));

            var mem = new MemoryStore(Path.Combine(tempStoreRoot, "memory"));
            var skills = new SkillStore(Path.Combine(tempStoreRoot, "skills"));
            mem.Add(MemoryCategory.UserPreference, "VisualTheme", "Obsidian Cyan HUD");
            mem.Add(MemoryCategory.ProjectFact, "PreviewServer", "127.0.0.1 ephemeral loopback");
            skills.Add("BuildAndVerify", "Build project and run CDP inspect", "/verify", ["Run terminal.run", "Inspect consoleErrors"]);
            vm.AttachStoresForTest(mem, skills);

            vm.NewJobName = "SystemSweep";
            vm.NewJobSchedule = "Every 15m";
            vm.NewJobGoal = "Check diagnostics and logs";
            vm.AddScheduledJobCommand.Execute(null);

            // Populate a real assistant reply & preview image for rich UI inspection
            vm.Input = "Verify system readiness and preview status.";
            await vm.SubmitComposerAsync();

            var previewBmp = BitmapSource.Create(160, 100, 96, 96, PixelFormats.Bgra32, null, BuildPreviewPixels(160, 100), 160 * 4);
            var previewEnc = new PngBitmapEncoder();
            previewEnc.Frames.Add(BitmapFrame.Create(previewBmp));
            using (var ms = new MemoryStream())
            {
                previewEnc.Save(ms);
                vm.UpdateLocalScreenPreview(new AgentPng(ms.ToArray()), "StarDodge · 160x100");
            }

            // Populate 30-bar waveform & voice transcript for VoiceModeWindow inspection
            for (int i = 0; i < vm.VoiceWaveformBars.Count; i++)
            {
                double h = 8 + 38 * Math.Abs(Math.Sin((i + 1) * 0.42));
                vm.VoiceWaveformBars[i].Height = h;
                vm.VoiceWaveformBars[i].Opacity = 0.55 + 0.45 * (h / 46.0);
            }
            vm.StageVoiceTranscript("Verify all workspace tools and render a cyan core in Blender.");

            // 1. MainWindow across key HUD views
            var mainWindow = new MainWindow(vm) { Width = 1280, Height = 820, ShowInTaskbar = false, ShowActivated = false };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mainWindow.Closed += (_, _) => closed.TrySetResult();
            mainWindow.Show();
            try
            {
                var pages = new (string FileName, Action Navigate)[]
                {
                    ("main-conversation.png", () => vm.Chat.Execute(null)),
                    ("main-agents.png", () => vm.AgentsPage.Execute(null)),
                    ("main-memory.png", () => vm.MemoryPage.Execute(null)),
                    ("main-graphical.png", () => vm.ComputerUse.Execute(null)),
                    ("main-terminal.png", () => vm.Terminal.Execute(null))
                };

                foreach (var (fileName, navigate) in pages)
                {
                    navigate();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    mainWindow.UpdateLayout();
                    await Task.Delay(120);
                    var content = (FrameworkElement)mainWindow.Content;
                    Assert.True(content.ActualWidth >= 1200);
                    Assert.True(content.ActualHeight >= 760);
                    if (fileName == "main-conversation.png")
                    {
                        var markdown = Assert.Single(FindMarkdownReplies(content), reply => reply.IsVisible);
                        var firstParagraph = Assert.IsType<Paragraph>(markdown.Document.Blocks.FirstBlock);
                        Assert.Contains(firstParagraph.Inlines, inline => inline is Bold);
                        Assert.Contains(firstParagraph.Inlines, inline => inline is Italic);
                        var bullets = Assert.IsType<System.Windows.Documents.List>(firstParagraph.NextBlock);
                        Assert.Equal(2, bullets.ListItems.Count);
                        var bullet = Assert.IsType<Paragraph>(bullets.ListItems.FirstListItem.Blocks.FirstBlock);
                        Assert.Contains(bullet.Inlines, inline => inline is Run { Text: "PowerShell", Background: not null });
                    }
                    string saved = SaveWpfCapture(content, captureDir, fileName);
                    Console.WriteLine($"Captured MainWindow view: {saved} ({new FileInfo(saved).Length} bytes)");
                }

                // Return to Command Center & verify Workbench defaults closed (zero WebView2 spawned on idle startup)
                vm.CommandCenter.Execute(null);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.False(vm.IsWorkbenchOpen);

                // 2. WorkWindow (Floating Work Bar)
                vm.ComputerUseEnabled = true;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var workWin = Application.Current.Windows.OfType<WorkWindow>().FirstOrDefault(w => w.DataContext == vm && w.IsVisible)
                    ?? new WorkWindow { DataContext = vm, ShowInTaskbar = false, ShowActivated = false };
                if (!workWin.IsVisible) workWin.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                workWin.UpdateLayout();
                await Task.Delay(100);
                var workRoot = (FrameworkElement)workWin.Content;
                Assert.InRange(workWin.ActualWidth, 639, 641);
                Assert.True(workRoot.ActualHeight >= 55);
                string workPath = SaveWpfCapture(workRoot, captureDir, "work-bar.png");
                Console.WriteLine($"Captured WorkWindow: {workPath} ({new FileInfo(workPath).Length} bytes, {workRoot.ActualWidth}x{workRoot.ActualHeight})");
                workWin.Close();

                // 3. VoiceModeWindow (Minimal Floating Voice Presence with Native WPF Orb)
                var voiceWin = new VoiceModeWindow { DataContext = vm, ShowInTaskbar = false, ShowActivated = false };
                voiceWin.Show();
                try
                {
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    voiceWin.UpdateLayout();
                    await Task.Delay(150);
                    var voiceRoot = (FrameworkElement)voiceWin.Content;
                    Assert.InRange(voiceRoot.ActualWidth, 278, 282);
                    Assert.InRange(voiceRoot.ActualHeight, 99, 126);
                    string voicePath = SaveWpfCapture(voiceRoot, captureDir, "voice-mode-hud.png");
                    Console.WriteLine($"Captured VoiceModeWindow: {voicePath} ({new FileInfo(voicePath).Length} bytes, {voiceRoot.ActualWidth}x{voiceRoot.ActualHeight})");
                }
                finally
                {
                    voiceWin.Close();
                }
            }
            finally
            {
                mainWindow.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            app.SetDark(false);
            if (!keepCaptures && Directory.Exists(captureDir))
                Directory.Delete(captureDir, recursive: true);
            if (Directory.Exists(tempStoreRoot))
                Directory.Delete(tempStoreRoot, recursive: true);
        }
    }

    private static IEnumerable<MarkdownReply> FindMarkdownReplies(DependencyObject parent)
    {
        if (parent is MarkdownReply reply) yield return reply;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in FindMarkdownReplies(VisualTreeHelper.GetChild(parent, i)))
                yield return child;
    }

    private static byte[] BuildPreviewPixels(int width, int height)
    {
        byte[] buf = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                bool border = x < 3 || y < 3 || x >= width - 3 || y >= height - 3;
                bool grid = (x % 20 == 0) || (y % 20 == 0);
                buf[i + 0] = border ? (byte)255 : grid ? (byte)90 : (byte)24; // B
                buf[i + 1] = border ? (byte)229 : grid ? (byte)70 : (byte)15; // G
                buf[i + 2] = border ? (byte)0 : grid ? (byte)20 : (byte)8;    // R
                buf[i + 3] = 255;                                              // A
            }
        }
        return buf;
    }

    private static string SaveWpfCapture(FrameworkElement root, string dir, string fileName)
    {
        int w = Math.Max(1, (int)Math.Round(root.ActualWidth));
        int h = Math.Max(1, (int)Math.Round(root.ActualHeight));
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        string path = Path.Combine(dir, fileName);
        using var fs = File.Create(path);
        encoder.Save(fs);
        return path;
    }

    private static string GetDesktopName(nint desktop, bool closeHandle)
    {
        if (desktop == 0) return "<null>";
        try
        {
            var sb = new StringBuilder(64);
            return GetUserObjectInformationW(desktop, 2, sb, sb.Capacity * sizeof(char), out _)
                ? sb.ToString()
                : "<unknown>";
        }
        finally
        {
            if (closeHandle) CloseDesktop(desktop);
        }
    }

    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint threadId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformationW(nint handle, int index, StringBuilder name, int length, out int needed);
}
