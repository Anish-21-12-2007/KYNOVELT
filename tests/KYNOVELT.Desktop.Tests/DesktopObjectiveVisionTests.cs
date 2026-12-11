using System.IO;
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
    public Task DesktopObjectiveVisionTests_CloseAppUsesOneReviewedActionAndVerifiesTheWindowIsGone() => OnDesktop(async () =>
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
        Assert.Contains(reviews, review => review.Action.Tool == "desktop.close_app" && review.Action.Risk == Risk.HighImpact);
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

    private static WorkspaceViewModel ObjectiveFixtureWorkspace(ApplicationCatalog catalog, AgentFixture provider, bool vision)
    {
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider, automaticAppDiscovery: _ => catalog);
        FillProfile(vm, ProviderKind.OpenAI, "Offline desktop objective fixture");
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
