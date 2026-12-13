using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Text.Json;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public Task ComputerUseGeneralContinuesAcrossEdgeVsCodeAndCopilotAfterAPrematureReply() => OnDesktop(async () =>
    {
        using var fixture = new TerminalFixtureScope();
        var edge = InstallObjectiveFixture(fixture, "edge-fixture", "Microsoft Edge", "");
        var code = InstallObjectiveFixture(fixture, "code-fixture", "Visual Studio Code", "desktop-code");
        int turn = 0;
        Exception? providerError = null;
        string edgeTarget = "", codeTarget = "";
        var provider = new AgentFixture((request, _) =>
        {
            turn++;
            Assert.Contains(request.Tools, schema => schema.Name == "desktop.verify");
            return FixtureReply(() => turn switch
            {
                1 => ActionReply("application.launch", new { appId = edge.Id }, turn),
                2 => RememberEdgeAndStop(request),
                3 => ResumeWithCode(request),
                4 => ActionReply("window.observe", new { target = codeTarget = LastData(request).GetProperty("target").GetString()! }, turn),
                5 => ActionReply("window.invoke", new { element = Control(LastData(request), "Open Copilot Chat", "Button") }, turn),
                6 => ActionReply("window.observe", new { target = codeTarget }, turn),
                7 => ActionReply("desktop.verify", new
                {
                    checks = new object[]
                    {
                        new { kind = "windowOpen", reference = edgeTarget },
                        new { kind = "windowOpen", reference = codeTarget },
                        new { kind = "controlState", reference = Control(LastData(request), "Copilot Chat panel"), expected = "name=Copilot Chat panel" }
                    }
                }, turn),
                _ => new AgentReply("Opened Edge, opened Visual Studio Code, and opened Copilot Chat.", [])
            }, error => providerError = error);
        });
        await using var vm = ObjectiveFixtureWorkspace(new ApplicationCatalog([edge, code]), provider, vision: false);
        vm.Input = "Open Edge, then VS Code, then Copilot.";
        var reviews = await RunObjectiveFixture(vm);
        Assert.True(providerError == null, providerError + "\n" + WindowRunSummary(vm));
        Assert.True(turn == 8, WindowRunSummary(vm));
        Assert.NotEqual(edgeTarget, codeTarget);
        Assert.Equal(ObjectiveState.Completed, vm.Inspected!.ObjectiveStatus);
        Assert.Equal(2, vm.Inspected.Steps.Count(step => step.Name == "application.launch" && step.IsVerified));
        Assert.Contains(vm.Inspected.Steps, step => step.Name == "window.invoke" && step.IsVerified);
        Assert.Contains(reviews, review => review.Action.Tool == "desktop.verify" && review.Action.Risk == Risk.HighImpact);

        AgentReply RememberEdgeAndStop(AgentRequest request)
        {
            edgeTarget = LastData(request).GetProperty("target").GetString()!;
            return new("Opened Edge.", []);
        }
        AgentReply ResumeWithCode(AgentRequest request)
        {
            Assert.StartsWith("Open Edge, then VS Code, then Copilot.", request.Objective);
            Assert.Contains("finish any remaining sub-goals", request.Objective);
            return ActionReply("application.launch", new { appId = code.Id }, turn);
        }
    }, timeoutSeconds: 55);

    [Fact]
    public Task DesktopObjectiveVisionTests_AutoAttachesMaskedMonitorAndVerifiesChromeSearchResults() => OnDesktop(async () =>
    {
        using var fixture = new TerminalFixtureScope();
        var chrome = InstallObjectiveFixture(fixture, "chrome-fixture", "Google Chrome fixture", "desktop-chrome");
        string target = "", profile = "", search = "";
        int turn = 0;
        Exception? providerError = null;
        var provider = new AgentFixture((request, _) =>
        {
            turn++;
            Assert.Contains(request.Tools, schema => schema.Name == "desktop.capture_screen");
            return FixtureReply(() => turn switch
            {
                1 => ActionReply("application.launch", new { appId = chrome.Id }, turn),
                2 => ActionReply("window.observe", new { target = target = LastData(request).GetProperty("target").GetString()! }, turn),
                3 => RequestStaleClick(request),
                4 => ObserveAfterRecovery(request),
                5 => ActionReply("window.invoke", new { element = Control(LastData(request), "Perplexity profile", "Button") }, turn),
                6 => ActionReply("window.observe", new { target }, turn),
                7 => ActionReply("window.invoke", new { element = Control(LastData(request), "Search codex", "Button") }, turn),
                8 => ActionReply("window.observe", new { target }, turn),
                9 => CaptureResults(request),
                10 => VerifyResults(request),
                _ => new AgentReply("Selected the Perplexity profile and verified the codex search results.", [])
            }, error => providerError = error);
        });
        await using var vm = ObjectiveFixtureWorkspace(new ApplicationCatalog([chrome]), provider, vision: true);
        vm.Input = "Open Chrome, then select the Perplexity profile, then search codex.";
        var reviews = await RunObjectiveFixture(vm);
        Assert.True(providerError == null, providerError + "\n" + WindowRunSummary(vm));
        Assert.True(turn == 11, WindowRunSummary(vm));
        Assert.Equal(ObjectiveState.Completed, vm.Inspected!.ObjectiveStatus);
        Assert.Equal(2, vm.Inspected.Steps.Count(step => step.Name == "desktop.capture_screen" && step.IsVerified));
        Assert.False(Assert.Single(vm.Inspected.Steps, step => step.Name == "desktop.click").IsVerified);
        Assert.DoesNotContain(reviews, approval => approval.Action.Tool == "vision.authorize_image");
        Assert.Equal(2, vm.Inspected.Steps.Count(step => step.Name == "vision.authorize_image" && step.IsVerified));
        var reply = Assert.Single(vm.SelectedThread.Messages, message => message.IsAssistant);
        Assert.Contains("codex search results", reply.Text);

        AgentReply RequestStaleClick(AgentRequest request)
        {
            Assert.Equal(target, LastData(request).GetProperty("target").GetString());
            return ActionReply("desktop.click", new { obs = Guid.NewGuid(), imageX = 10, imageY = 10, imageWidth = 1280, imageHeight = 720 }, turn);
        }

        AgentReply ObserveAfterRecovery(AgentRequest request)
        {
            var feedback = Assert.Single(request.Exchanges.Last().Results);
            Assert.False(feedback.Verified);
            Assert.Contains("recapture_desktop", feedback.Recovery);
            Assert.True(request.Image != null, request.Objective);
            var image = request.Image;
            Assert.Contains(image.ObservationId.ToString(), request.Objective);
            return ActionReply("window.observe", new { target }, turn);
        }

        AgentReply CaptureResults(AgentRequest request)
        {
            var data = LastData(request);
            profile = Control(data, "Perplexity profile active");
            search = Control(data, "Search results for codex");
            return ActionReply("desktop.capture_screen", new { }, turn);
        }

        AgentReply VerifyResults(AgentRequest request)
        {
            var data = LastData(request);
            var image = Assert.IsType<ApprovedAgentImage>(request.Image);
            Assert.Equal(data.GetProperty("obs").GetGuid(), image.ObservationId);
            Assert.InRange(data.GetProperty("imageWidth").GetInt32(), 1, 1280);
            Assert.Equal(target, data.GetProperty("target").GetString());
            return ActionReply("desktop.verify", new
            {
                checks = new object[]
                {
                    new { kind = "windowOpen", reference = target },
                    new { kind = "controlState", reference = profile, expected = "name=Perplexity profile active" },
                    new { kind = "controlState", reference = search, expected = "name=Search results for codex" },
                    new { kind = "titleContains", reference = target, expected = "codex search results", observation = image.ObservationId }
                }
            }, turn);
        }
    }, timeoutSeconds: 55);

    [Fact]
    public void DesktopMonitorVisionTests_SavesExactPngWithoutOverwritingAnExistingCapture()
    {
        using var fixture = new TerminalFixtureScope();
        var png = VisionImageEncoder.EncodeMaskedMonitor(new(2, 1, 96, [0, 0, 0, 0, 255, 255, 255, 0]), default);
        var first = DesktopMonitorCapture.SaveScreenshot(png, fixture.WorkspaceRoot, default);
        var second = DesktopMonitorCapture.SaveScreenshot(png, fixture.WorkspaceRoot, default);
        Assert.NotEqual(first, second);
        Assert.Equal("KYNOVELT Screenshots", Path.GetDirectoryName(first));
        Assert.Equal(png.CopyBytes(), File.ReadAllBytes(Path.Combine(fixture.WorkspaceRoot, first)));
        Assert.Equal(png.CopyBytes(), File.ReadAllBytes(Path.Combine(fixture.WorkspaceRoot, second)));
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int OverlayStyle(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetOverlayStyle(nint hwnd, int index, int style);
    [DllImport("user32.dll", EntryPoint = "SetWindowPos")]
    private static extern bool TopmostFixture(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);

    [Fact]
    public Task DesktopObjectiveVisionTests_FullCapturesThroughOverlayClicksUnenrolledPickerAndClosesWithoutReview() => OnDesktop(async () =>
    {
        using var fixture = new TerminalFixtureScope();
        var chrome = InstallObjectiveFixture(fixture, "chrome-fixture", "Profile picker fixture", "desktop-chrome");
        using var app = Process.Start(new ProcessStartInfo(chrome.ExecutablePath) { UseShellExecute = false })!;
        var overlay = new System.Windows.Window
        {
            WindowStyle = System.Windows.WindowStyle.None, AllowsTransparency = true, ShowActivated = false,
            Background = System.Windows.Media.Brushes.Transparent, IsHitTestVisible = false, Topmost = true,
            ShowInTaskbar = false, Left = System.Windows.SystemParameters.VirtualScreenLeft,
            Top = System.Windows.SystemParameters.VirtualScreenTop, Width = System.Windows.SystemParameters.VirtualScreenWidth,
            Height = System.Windows.SystemParameters.VirtualScreenHeight
        };
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (app.MainWindowHandle == 0)
            {
                await Task.Delay(80, deadline.Token);
                app.Refresh();
            }
            var hwnd = app.MainWindowHandle;
            Assert.True(TopmostFixture(hwnd, -1, 0, 0, 0, 0, 0x13));
            var handle = new WindowInteropHelper(overlay).EnsureHandle();
            SetOverlayStyle(handle, -20, OverlayStyle(handle, -20) | 0x08000020);
            overlay.Show();
            await Task.Delay(450, deadline.Token);
            Assert.True(DesktopMonitorCapture.IsPassiveOverlay(OverlayStyle(handle, -20), false, 255, 0));
            var button = AutomationElement.FromHandle(hwnd).FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.NameProperty, "Perplexity profile"));
            var rect = button.Current.BoundingRectangle;
            Assert.False(rect.IsEmpty);
            int turn = 0;
            Exception? error = null;
            using var store = new LocalStoreTests.Fixture();
            Seed(store, FixtureAccount());
            var plan = new ChatGptPlanClient(new ChatGptTransport(Respond));
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: store.Open(),
                chatGptPlan: plan, automaticAppDiscovery: _ => new ApplicationCatalog([chrome]));
            await vm.RefreshChatGptModelsAsync();
            Assert.Equal("gpt-6-luna", vm.ChatGptSelectedModel?.Slug);
            vm.EnableChatGptTools = true;
            vm.UseChatGpt();
            vm.ComputerUseEnabled = true;
            Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
            vm.Input = "Click the Perplexity profile in the active Chrome fixture, search codex and close that window.";
            var approvals = await RunObjectiveFixture(vm);
            Assert.True(error == null, error + "\n" + WindowRunSummary(vm));
            Assert.Empty(approvals);
            Assert.True(vm.Inspected!.Steps.Count(s => s.Name == "keyboard.act" && s.IsVerified) == 3, WindowRunSummary(vm));
            foreach (string tool in new[] { "desktop.capture_screen", "vision.authorize_image", "desktop.click", "desktop.close_window" })
                Assert.True(vm.Inspected!.Steps.Any(s => s.Name == tool && s.IsVerified), WindowRunSummary(vm));
            Assert.False(IsFixtureWindow(hwnd));

            async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken token)
            {
                if (request.Method == HttpMethod.Get) return ModelResponse();
                try
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
                    Assert.Equal("gpt-6-luna", body.RootElement.GetProperty("model").GetString());
                    var items = body.RootElement.GetProperty("input").EnumerateArray().ToArray();
                    switch (++turn)
                    {
                        case 1: return Call("desktop_capture_screen", new { });
                        case 2:
                            using (var result = JsonDocument.Parse(items[^2].GetProperty("output").GetString()!))
                            using (var data = JsonDocument.Parse(result.RootElement.GetProperty("data").GetString()!))
                            {
                                var image = items[^1].GetProperty("content")[1];
                                Assert.Equal("input_image", image.GetProperty("type").GetString());
                                string url = image.GetProperty("image_url").GetString()!;
                                string prefix = url.StartsWith("data:image/jpeg;", StringComparison.Ordinal)
                                    ? "data:image/jpeg;base64," : "data:image/png;base64,";
                                Assert.StartsWith(prefix, url);
                                using var bytes = new MemoryStream(Convert.FromBase64String(url[prefix.Length..]));
                                Assert.True(bytes.Length > 1024);
                                var frame = System.Windows.Media.Imaging.BitmapFrame.Create(bytes,
                                    System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                                    System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                                Assert.Equal(data.RootElement.GetProperty("imageWidth").GetInt32(), frame.PixelWidth);
                                Assert.Equal(data.RootElement.GetProperty("imageHeight").GetInt32(), frame.PixelHeight);
                                return Click(data.RootElement, frame);
                            }
                        case 3:
                            app.Refresh();
                            Assert.Equal("Perplexity browser fixture", app.MainWindowTitle);
                            return Call("desktop_capture_screen", new { });
                        case 4:
                        case 5:
                        case 6:
                            if (turn == 4) Assert.Equal("input_image", items[^1].GetProperty("content")[1].GetProperty("type").GetString());
                            using (var feedback = JsonDocument.Parse(items[turn == 4 ? ^2 : ^1].GetProperty("output").GetString()!))
                            using (var data = JsonDocument.Parse(feedback.RootElement.GetProperty("data").GetString()!))
                            {
                                var target = data.RootElement.GetProperty("target").GetString();
                                var obs = data.RootElement.GetProperty("obs").GetString();
                                Assert.Equal(hwnd, GetForegroundWindow());
                                return turn switch
                                {
                                    4 => Call("keyboard_act", new { target, obs, op = "shortcut", modifiers = new[] { "Ctrl" }, key = "L" }),
                                    5 => Call("keyboard_act", new { target, obs, op = "type", text = "codex" }),
                                    _ => Call("keyboard_act", new { target, obs, op = "key", key = "Enter" })
                                };
                            }
                        case 7:
                            app.Refresh();
                            Assert.Equal("codex search results · Perplexity fixture", app.MainWindowTitle);
                            return Call("desktop_close_window", new { nameOrHandle = hwnd.ToString() });
                        default: return ChatGptEvent(Greeting);
                    }
                }
                catch (Exception ex) { error = ex; throw; }
            }

            HttpResponseMessage Call(string name, object args) => ChatGptEvent(JsonSerializer.Serialize(new
            {
                type = "response.completed",
                response = new { status = "completed", output = new[] {
                    new { type = "function_call", status = "completed", @namespace = "kynovelt", name,
                        call_id = $"fixture-{turn}", arguments = JsonSerializer.Serialize(args) }
                } }
            }));

            HttpResponseMessage Click(JsonElement data, System.Windows.Media.Imaging.BitmapSource frame)
            {
                var monitor = data.GetProperty("monitor");
                int left = monitor.GetProperty("left").GetInt32(), top = monitor.GetProperty("top").GetInt32();
                int imageWidth = data.GetProperty("imageWidth").GetInt32(), imageHeight = data.GetProperty("imageHeight").GetInt32();
                int imageX = (int)((rect.Left + rect.Width / 2 - left) * imageWidth / (monitor.GetProperty("right").GetInt32() - left));
                int imageY = (int)((rect.Top + rect.Height / 2 - top) * imageHeight / (monitor.GetProperty("bottom").GetInt32() - top));
                // The card itself must contain visible detail, not just have valid PNG dimensions.
                var preview = new System.Windows.Media.Imaging.FormatConvertedBitmap(frame,
                    System.Windows.Media.PixelFormats.Bgr32, null, 0);
                byte[] center = new byte[24 * 12 * 4];
                preview.CopyPixels(new System.Windows.Int32Rect(imageX - 12, imageY - 6, 24, 12), center, 96, 0);
                Assert.True(GraphicalWindows.HasColorVariation(center), "The profile label was blank or masked.");
                Assert.Equal(app.Id, button.Current.ProcessId);
                return Call("desktop_click", new { obs = data.GetProperty("obs").GetGuid(), imageX, imageY, imageWidth, imageHeight });
            }
        }
        finally
        {
            overlay.Close();
            if (!app.HasExited) app.Kill();
            await app.WaitForExitAsync();
        }
    }, timeoutSeconds: 55);

    [Fact]
    public Task DesktopObjectiveVisionTests_FullClosesAppWithoutApprovalAndVerifiesTheWindowIsGone() => OnDesktop(async () =>
    {
        using var fixture = new TerminalFixtureScope();
        var app = InstallObjectiveFixture(fixture, "lenovo-fixture", "Lenovo Vantage fixture", "desktop-code");
        int turn = 0;
        Exception? providerError = null;
        long hwnd = 0;
        const string reply = "Closed Lenovo Vantage. Windows confirmed the fixture window is gone.";
        var provider = new AgentFixture((request, _) => FixtureReply(() => ++turn switch
        {
            1 => ActionReply("application.launch", new { appId = app.Id }, turn),
            2 => CloseApp(request),
            3 => Finish(request),
            _ => throw new InvalidOperationException("Expected one launch and one close.")
        }, error => providerError = error));
        await using var vm = ObjectiveFixtureWorkspace(new ApplicationCatalog([app]), provider, vision: false);
        vm.Work.Execute(null);
        vm.Input = "Close Lenovo Vantage after opening the fixture.";
        var reviews = await RunObjectiveFixture(vm);

        Assert.True(providerError == null, providerError + "\n" + WindowRunSummary(vm));
        var close = Assert.Single(vm.Inspected!.Steps, step => step.Name == "desktop.close_app");
        Assert.True(close.IsVerified, WindowRunSummary(vm));
        Assert.False(IsFixtureWindow(new nint(hwnd)));
        Assert.DoesNotContain(reviews, review => review.Action.Tool == "desktop.close_app");
        Assert.Equal(reply, Assert.Single(vm.SelectedThread.Messages, message => message.IsAssistant).DisplayText);

        AgentReply CloseApp(AgentRequest request)
        {
            hwnd = LastData(request).GetProperty("windowHandle").GetInt64();
            Assert.True(IsFixtureWindow(new nint(hwnd)));
            return ActionReply("desktop.close_app", new { nameOrHandle = "Lenovo Vantage" }, turn);
        }

        AgentReply Finish(AgentRequest request)
        {
            var closed = LastData(request);
            Assert.Equal(1, closed.GetProperty("closed").GetInt32());
            Assert.Equal(1, closed.GetProperty("requested").GetInt32());
            return new AgentReply(reply, []);
        }
    }, timeoutSeconds: 55);

    [Theory]
    [InlineData("desktop-tab-dialog", true)]
    [InlineData("desktop-save-dialog", false)]
    public Task DesktopObjectiveVisionTests_OnlyConfirmsUnambiguousOwnedTabDialog(string scenario, bool shouldClose) => OnDesktop(async () =>
    {
        using var fixture = new TerminalFixtureScope();
        var entry = InstallObjectiveFixture(fixture, "tab-fixture", "Tab dialog fixture", scenario);
        using var process = Process.Start(new ProcessStartInfo(entry.ExecutablePath) { UseShellExecute = false })!;
        try
        {
            var candidate = await FindWindow(window => window.Pid == process.Id);
            using var target = DesktopTarget.Enroll(candidate, []);
            await WaitForSettledGeometry(target);
            var worker = new GraphicalWorker();
            var desktop = new DesktopOperations([target], worker, "offline fixture", _ => false, allowRoutineFullAccess: true);
            Assert.True(process.CloseMainWindow());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            nint dialog = 0;
            while (dialog == 0)
            {
                await Task.Delay(60, timeout.Token);
                try { dialog = target.Require().ActivePopupHandle; }
                catch (RejectedRequest) { }
            }
            await Task.Delay(600, timeout.Token);
            await worker.RunAsync(ct =>
            {
                DesktopWindowNavigation.ConfirmTabClose(target, dialog, desktop, ct);
                return true;
            }, timeout.Token);
            if (shouldClose) await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(shouldClose, process.HasExited);
            Assert.Equal(!shouldClose, IsFixtureWindow(dialog));
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
        }
    });

    [Theory]
    [InlineData("windowOpened")]
    [InlineData("windowOpen")]
    public Task DesktopObjectiveVisionTests_VerifiedLaunchSurvivesLaterClose(string firstCheck) => OnDesktop(async () =>
    {
        using var fixture = new TerminalFixtureScope();
        var edge = InstallObjectiveFixture(fixture, "edge-fixture", "Microsoft Edge", "");
        var code = InstallObjectiveFixture(fixture, "code-fixture", "Visual Studio Code", "desktop-code");
        string edgeId = "", codeId = "";
        int turn = 0;
        Exception? error = null;
        var provider = new AgentFixture((request, _) => FixtureReply(() =>
        {
            switch (++turn)
            {
                case 1: return ActionReply("application.list", new { }, turn);
                case 2:
                    Assert.All(LastData(request).EnumerateArray(), app => Assert.True(app.GetProperty("canLaunchWithoutReview").GetBoolean()));
                    return ActionReply("application.launch", new { appId = edge.Id }, turn);
                case 3:
                    edgeId = LastData(request).GetProperty("target").GetString()!;
                    return ActionReply("application.launch", new { appId = code.Id }, turn);
                case 4:
                    codeId = LastData(request).GetProperty("target").GetString()!;
                    return ActionReply("desktop.close_app", new { nameOrHandle = edgeId }, turn);
                case 5:
                    Assert.Equal(1, LastData(request).GetProperty("closed").GetInt32());
                    return ActionReply("desktop.verify", new { checks = new[] {
                        new { kind = firstCheck, reference = edgeId },
                        new { kind = "windowOpen", reference = codeId },
                        new { kind = "windowClosed", reference = edgeId }
                    } }, turn);
                default:
                    Assert.All(LastData(request).EnumerateArray(), row => Assert.Equal("Verified", row.GetProperty("outcome").GetString()));
                    return new AgentReply("Because Edge was already closed, I couldn't independently verify its earlier open state.", []);
            }
        }, ex => error = ex));
        await using var vm = ObjectiveFixtureWorkspace(new ApplicationCatalog([edge, code]), provider, vision: false);
        vm.Input = "Open Microsoft Edge, then open VS Code, then close Microsoft Edge";
        var reviews = await RunObjectiveFixture(vm);
        Assert.True(error == null, error + "\n" + WindowRunSummary(vm));
        Assert.Empty(reviews);
        Assert.Equal(ObjectiveState.Completed, vm.Inspected!.ObjectiveStatus);
        Assert.Equal("Opened Microsoft Edge and Visual Studio Code, then closed Microsoft Edge.",
            Assert.Single(vm.SelectedThread.Messages, m => m.IsAssistant).DisplayText);
    }, timeoutSeconds: 55);

    [Fact]
    public Task DesktopObjectiveVisionTests_WorkVoiceKeepsTheModelReplyAfterListingWindows() => OnDesktop(async () =>
    {
        const string natural = "Listed 3 open Windows applications. Which one would you like to use?";
        int turn = 0;
        var provider = new AgentFixture((_, _) => Task.FromResult(++turn == 1
            ? ActionReply("desktop.list_windows", new { }, turn)
            : new AgentReply(natural, [])));
        await using var vm = ObjectiveFixtureWorkspace(new ApplicationCatalog([]), provider, vision: false);
        vm.VoiceModeActive = true;
        vm.Work.Execute(null);
        vm.VoiceConversationEnabled = true;
        Assert.True(vm.VoiceConversationEnabled);

        string? spoken = await vm.SubmitVoiceTranscriptAsync("List open windows", CancellationToken.None);

        Assert.Equal(2, turn);
        Assert.Contains(vm.Inspected!.Steps, step => step.Name == "desktop.list_windows" && step.IsVerified);
        Assert.Equal(natural, Assert.Single(vm.SelectedThread.Messages, message => message.IsAssistant).DisplayText);
        Assert.Equal(natural, spoken);
    });

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "IsWindow", ExactSpelling = true)]
    private static extern bool IsFixtureWindow(nint hwnd);

    private static WorkspaceViewModel ObjectiveFixtureWorkspace(ApplicationCatalog catalog, AgentFixture provider, bool vision,
        string? userFolder = null)
    {
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider, automaticAppDiscovery: _ => catalog)
        {
            ChromeLocalState = userFolder == null ? null : Path.Combine(userFolder, "Local State"),
            UserFolderResolver = userFolder == null ? null : _ => userFolder,
            PicturesDirectory = userFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        };
        FillProfile(vm, ProviderKind.OpenAI, "Offline desktop objective fixture");
        vm.Form.Model = "gpt-6-luna";
        vm.Form.Tools = true;
        vm.Form.Vision = vision;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")), vm.Feedback);
        vm.ComputerUseEnabled = true;
        Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
        return vm;
    }

    private static ApprovedApplicationEntry InstallObjectiveFixture(TerminalFixtureScope fixture, string id, string name, string scenario)
    {
        string install = Directory.CreateDirectory(Path.Combine(fixture.WorkspaceRoot, id)).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(fixture.FixtureExePath)!, "ProcessFixture.*"))
            File.Copy(file, Path.Combine(install, Path.GetFileName(file)));
        File.WriteAllText(Path.Combine(install, "launch-window.fixture"), scenario);
        var path = Path.Combine(install, "ProcessFixture.exe");
        return new(id, name, path, CommandCatalog.PinExecutable(path).Sha256, false, "Offline fixture", true);
    }

    private static async Task<IReadOnlyList<ApprovalRequest>> RunObjectiveFixture(WorkspaceViewModel vm)
    {
        var reviews = new List<ApprovalRequest>();
        var run = vm.SubmitComposerAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(38));
        try
        {
            while (!run.IsCompleted)
            {
                if (vm.Pending is { } approval)
                {
                    reviews.Add(approval);
                    Assert.True(vm.Decide(approval, true), WindowRunSummary(vm));
                }
                await Task.Delay(15, timeout.Token);
            }
            await run;
        }
        finally
        {
            if (!run.IsCompleted) { vm.CancelCurrent(); await run; }
        }
        return reviews;
    }

    private static JsonElement LastData(AgentRequest request)
    {
        var feedback = Assert.Single(request.Exchanges.Last().Results);
        Assert.True(feedback.Verified, feedback.Summary + " " + feedback.Recovery);
        using var data = JsonDocument.Parse(feedback.Data!);
        return data.RootElement.Clone();
    }

    private static string Control(JsonElement data, string name, string role = "Text") =>
        data.GetProperty("controls").EnumerateArray().SingleOrDefault(row =>
            row.GetProperty("label").GetString() == name && row.GetProperty("role").GetString() == role)
            is { ValueKind: JsonValueKind.Object } result
            ? result.GetProperty("element").GetString()!
            : throw new InvalidOperationException($"'{name}' was missing from the fixture controls: {data}");

    private static Task<AgentReply> FixtureReply(Func<AgentReply> reply, Action<Exception> fail)
    {
        try { return Task.FromResult(reply()); }
        catch (Exception error) { fail(error); throw; }
    }
}
