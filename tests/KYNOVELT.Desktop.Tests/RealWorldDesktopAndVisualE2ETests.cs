using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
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

public sealed class RealWorldDesktopAndVisualE2ETests(ITestOutputHelper output)
{
    private static Task OnDesktop(Func<Task> test, int timeoutSeconds = 45)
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
    public Task CaptureAndVerifyAllThreeInterfaces_MainWindow_WorkWindow_VoiceModeWindow() => OnDesktop(async () =>
    {
        string? envDir = Environment.GetEnvironmentVariable("KYNOVELT_E2E_CAPTURE_DIR");
        bool keepCaptures = !string.IsNullOrWhiteSpace(envDir);
        string captureDir = keepCaptures
            ? envDir!
            : Path.Combine(Path.GetTempPath(), $"kynovelt-e2e-visual-{Guid.NewGuid():N}");
        string tempStoreRoot = Path.Combine(Path.GetTempPath(), $"kynovelt-e2e-ui-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(captureDir);
        Directory.CreateDirectory(tempStoreRoot);

        var app = new App(launchWorkspace: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var resource in new[] { "Light", "Controls" })
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/KYNOVELT.Desktop;component/Themes/{resource}.xaml", UriKind.Relative)
            });
        }
        app.SetDark(true);

        try
        {
            var conn = new ScriptedAgentConnection((_, _) => new AgentReply("All local systems nominal. Preview server and Edge CDP verified.", []));
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => conn);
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
            mainWindow.Show();
            try
            {
                var pages = new (string FileName, Action Navigate)[]
                {
                    ("main-command-center.png", () => vm.CommandCenter.Execute(null)),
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
                    string saved = SaveWpfCapture(content, captureDir, fileName);
                    output.WriteLine($"Captured MainWindow view: {saved} ({new FileInfo(saved).Length} bytes)");
                }

                // Return to Command Center & check WebGL 3D AI Core Orb initialization
                vm.CommandCenter.Execute(null);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (mainWindow.FindName("WorkbenchOrb") is AiCoreOrbControl orb)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(6);
                    while (DateTime.UtcNow < deadline && orb.OrbWebView.Visibility != Visibility.Visible)
                    {
                        await Task.Delay(100);
                        await Dispatcher.Yield(DispatcherPriority.Background);
                    }

                    if (orb.OrbWebView.Visibility == Visibility.Visible && orb.OrbWebView.CoreWebView2 != null)
                    {
                        await Task.Delay(350); // allow Three.js WebGL frames to render
                        string orbPngPath = Path.Combine(captureDir, "ai-core-webgl.png");
                        await using var fs = File.Create(orbPngPath);
                        await orb.OrbWebView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                        await fs.FlushAsync();
                        output.WriteLine($"Captured WebGL 3D AI Core Orb: {orbPngPath} ({new FileInfo(orbPngPath).Length} bytes)");
                    }
                    else
                    {
                        output.WriteLine($"WebGL AI Core Orb stayed on WPF fallback (OrbWebView.Visibility={orb.OrbWebView.Visibility}, CoreReady={orb.OrbWebView.CoreWebView2 != null}).");
                    }
                }

                // 2. WorkWindow (Floating Work Bar)
                vm.ComputerUseEnabled = true;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var workWin = Application.Current.Windows.OfType<WorkWindow>().FirstOrDefault(w => w.DataContext == vm && w.IsVisible)
                    ?? new WorkWindow { DataContext = vm, ShowInTaskbar = false, ShowActivated = false };
                if (!workWin.IsVisible) workWin.Show();
                workWin.Width = 610;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                workWin.UpdateLayout();
                await Task.Delay(100);
                var workRoot = (FrameworkElement)workWin.Content;
                Assert.True(workRoot.ActualWidth >= 400);
                Assert.True(workRoot.ActualHeight >= 150);
                string workPath = SaveWpfCapture(workRoot, captureDir, "work-bar.png");
                output.WriteLine($"Captured WorkWindow: {workPath} ({new FileInfo(workPath).Length} bytes, {workRoot.ActualWidth}x{workRoot.ActualHeight})");
                workWin.Close();

                // 3. VoiceModeWindow (Voice Mode HUD)
                var voiceWin = new VoiceModeWindow { DataContext = vm, ShowInTaskbar = false, ShowActivated = false };
                voiceWin.Show();
                try
                {
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    voiceWin.UpdateLayout();
                    await Task.Delay(150);
                    var voiceRoot = (FrameworkElement)voiceWin.Content;
                    Assert.True(voiceRoot.ActualWidth >= 680);
                    Assert.True(voiceRoot.ActualHeight >= 540);
                    string voicePath = SaveWpfCapture(voiceRoot, captureDir, "voice-mode-hud.png");
                    output.WriteLine($"Captured VoiceModeWindow: {voicePath} ({new FileInfo(voicePath).Length} bytes, {voiceRoot.ActualWidth}x{voiceRoot.ActualHeight})");
                }
                finally
                {
                    voiceWin.Close();
                }
            }
            finally
            {
                mainWindow.Close();
            }
        }
        finally
        {
            app.SetDark(false);
            app.Shutdown();
            if (!keepCaptures && Directory.Exists(captureDir))
                Directory.Delete(captureDir, recursive: true);
            if (Directory.Exists(tempStoreRoot))
                Directory.Delete(tempStoreRoot, recursive: true);
        }
    });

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
