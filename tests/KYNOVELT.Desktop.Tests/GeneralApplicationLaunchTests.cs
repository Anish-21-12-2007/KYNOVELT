using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Security;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

[Collection(nameof(DesktopWindowCollection))]
public sealed class GeneralApplicationLaunchTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public Task FreshConnectionSendsDesktopToolsAndVerifiesAnApprovedLaunch(bool plan, bool work) =>
        WorkspaceTests.VerifyGeneralApplicationWireLaunchAsync(plan, work);

    [Theory]
    [InlineData(ProviderKind.OpenAI)]
    [InlineData(ProviderKind.Anthropic)]
    [InlineData(ProviderKind.Gemini)]
    public void ApiKeyProfileDefaultsToNativeFunctions(ProviderKind kind)
    {
        var form = new ProviderForm { Kind = kind, Model = "fixture-model" };
        Assert.True(form.Build().Capabilities.NativeFunctions);
    }

    [Theory]
    [InlineData(ProviderKind.OpenAI, "gpt-4.1", true)]
    [InlineData(ProviderKind.OpenAI, "gpt-4o-mini-transcribe", false)]
    [InlineData(ProviderKind.Anthropic, "claude-sonnet-4-6", true)]
    [InlineData(ProviderKind.Gemini, "gemini-2.5-flash", true)]
    [InlineData(ProviderKind.Gemini, "gemini-2.5-flash-tts", false)]
    public void ApiKeyVisionDefaultsToKnownModelCapability(ProviderKind kind, string model, bool vision)
    {
        var form = new ProviderForm { Kind = kind, Model = model };
        Assert.Equal(vision, form.Build().Capabilities.Vision);
        form.Vision = false;
        Assert.False(form.Build().Capabilities.Vision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SearchCodexAfterOpeningEdgeDiscoversAndFocusesTheBrowserWithoutAnotherLaunch(bool plan) =>
        WorkspaceTests.VerifyGeneralApplicationWireLaunchAsync(plan, work: false, followUp: true);

    [Fact]
    public void HostedPackageCanMatchTheForegroundContentProcessInsteadOfTheActivationPid()
    {
        const string package = "Discovery.WhatsApp_123456789abcd";
        var app = new ApprovedApplicationEntry("whatsapp", "WhatsApp", "", "", false, "Offline fixture", true,
            Kind: ApplicationKind.Packaged, AppUserModelId: package + "!App");
        var window = new DesktopCandidate(100, 300, DateTime.UnixEpoch, @"C:\WindowsApps\WhatsApp.exe", "WhatsApp",
            "ApplicationFrameWindow", "WhatsApp", false, HostPid: 200, ContentHandle: 101, PackageFamily: package);
        Assert.True(DesktopWindowNavigation.IsLaunchWindow(app, window, 42, foreground: true, [window]));
        Assert.True(DesktopWindowNavigation.IsLaunchWindow(app, window, 42, foreground: false, []));
        Assert.False(DesktopWindowNavigation.IsLaunchWindow(app, window, 42, foreground: false, [window]));
        Assert.False(DesktopWindowNavigation.IsLaunchWindow(app, window with { PackageFamily = "Other" }, 300, foreground: true, []));
        Assert.False(DesktopWindowNavigation.IsLaunchWindow(app, window with { AppUserModelId = package + "!DifferentApp" }, 300, foreground: true, []));
    }

    [Fact]
    public void FollowRequiresDistinctWindowAndTheOriginalProcessIdentity()
    {
        var source = new DesktopCandidate(1, 7, DateTime.UnixEpoch, @"C:\Chrome\chrome.exe", "Google Chrome",
            "Chrome_WidgetWin_1", "Profile picker", false);
        var successor = source with { Handle = 2, Title = "Browser" };
        Assert.True(DesktopWindowNavigation.IsSameProcessSuccessor(source, successor));
        Assert.False(DesktopWindowNavigation.IsSameProcessSuccessor(source, source));
        Assert.False(DesktopWindowNavigation.IsSameProcessSuccessor(source, successor with { Pid = 8 }));
        Assert.False(DesktopWindowNavigation.IsSameProcessSuccessor(source, successor with { Started = source.Started.AddSeconds(1) }));
        Assert.False(DesktopWindowNavigation.IsSameProcessSuccessor(source, successor with { Image = @"C:\other\chrome.exe" }));
    }

    [Fact]
    public void ChromePickerCanHandOffToTheSameInstallationInADifferentProcess()
    {
        var picker = new DesktopCandidate(10, 17, DateTime.UnixEpoch, @"C:\Chrome\chrome.exe", "Google Chrome",
            "Chrome_WidgetWin_1", "Who’s using Chrome?", false);
        var browser = picker with { Handle = 11, Pid = 24, Started = picker.Started.AddSeconds(1), Title = "Google Chrome" };
        Assert.True(DesktopWindowNavigation.IsWindowSuccessor(picker, browser));
        Assert.False(DesktopWindowNavigation.IsWindowSuccessor(picker, browser with { Image = @"C:\Different\chrome.exe" }));
        Assert.False(DesktopWindowNavigation.IsWindowSuccessor(picker, browser with { WindowClass = "OtherClass" }));
        Assert.False(DesktopWindowNavigation.IsWindowSuccessor(picker, browser with { Handle = picker.Handle }));
        Assert.False(DesktopWindowNavigation.IsWindowSuccessor(picker with { Title = "An ordinary tab" }, browser));
    }

    [Theory]
    [InlineData("1 action(s) independently verified. Whole-objective verification is outstanding.")]
    [InlineData("Listed 0 open Windows applications.")]
    [InlineData("Re-observed 46 controls. Input may have reached the target. Window changed, closed, became protected or requires human attention.")]
    [InlineData("Cancelled. Earlier verified actions: 1.")]
    [InlineData("LaunchedAndFocused")]
    public void AssistantReplyRemovesInternalStatusAndKeepsThePlainSentence(string boilerplate)
    {
        Assert.Equal("", AssistantReply.Clean(boilerplate));
        Assert.Equal("Opened Chrome.", AssistantReply.Clean($"Opened Chrome. {boilerplate}"));
    }

    [Fact]
    public void OldAssistantSummaryRendersPlainTextAndKeepsTheExecutionDetails()
    {
        const string original = "Re-observed 8 controls. Cancelled. Earlier verified actions: 3.";
        var savedAssistant = new Message("KYNOVELT", original);
        var activity = new Message("Execution", original);

        Assert.Equal("Stopped.", savedAssistant.DisplayText);
        Assert.Equal("Stopped.", Assert.Single(savedAssistant.ReplyParts).FirstParagraph);
        Assert.Equal("Stopped.", savedAssistant.ToString());
        Assert.Equal(original, savedAssistant.Text);
        Assert.Equal(original, activity.DisplayText);
    }

    [Theory]
    [InlineData("application.list", "catalog:application", "List apps")]
    [InlineData("application.launch", "WhatsApp", "Opened WhatsApp")]
    [InlineData("desktop.focus_window", "Edge", "Focus Edge")]
    [InlineData("window.list", "window.list", "List windows")]
    [InlineData("desktop.focus_window", "desktop.focus_window", "Focus window")]
    [InlineData("window.observe", "window.observe", "Observe window")]
    [InlineData("screen.observe", "Google Chrome", "Capture Google Chrome")]
    public void ToolCardsDisplayOneHumanReadableLabel(string name, string target, string expected)
    {
        var card = new ActionCard(Guid.NewGuid(), name) { Target = target, State = "Verified" };
        Assert.Equal(expected, card.CompactSummary);
    }

    [Theory]
    [InlineData("ms-settings:", "Settings")]
    [InlineData("calc.exe", "Calculator")]
    [InlineData("explorer.exe", "File Explorer")]
    [InlineData("notepda", "Notepad")]
    public void LaunchNamesResolveToCatalogIdentities(string query, string name)
    {
        var catalog = new ApplicationCatalog(new[] { "Settings", "Calculator", "File Explorer", "Notepad" }
            .Select(app => new ApprovedApplicationEntry(app.Replace(" ", ""), app, "", "", false, "Offline fixture", true,
                Kind: ApplicationKind.Packaged, AppUserModelId: $"Discovery.{app.Replace(" ", "")}_123456789abcd!App")));
        Assert.Equal(name, catalog.Find(query)!.DisplayName);
        Assert.Null(catalog.Find("ms-settings:windowsupdate"));
        Assert.Null(catalog.Find("cmd.exe"));
    }

    [Fact]
    public Task UpgradingDefaultsOldProfilesOnAndPreservesNewExplicitOptOut() => WorkspaceTests.VerifyNativeFunctionProfileUpgradeAsync();
}

public partial class WorkspaceTests
{
    internal static Task VerifyNativeFunctionProfileUpgradeAsync() => OnDesktop(async () =>
    {
        using var storage = new LocalStoreTests.Fixture();
        var config = ProviderConfiguration.From("OpenAI", ProviderPreset.For(ProviderKind.OpenAI).BaseUrl,
            "fixture-model", 120, ApiProtocol.Responses) with { Capabilities = new(true, false, []) };
        using (var seed = storage.Open())
            seed.Save(LocalState.Empty with { Profiles = [
                new(Guid.NewGuid(), "Old default", ProviderKind.OpenAI, config, false),
                new(Guid.NewGuid(), "Explicit opt-out", ProviderKind.OpenAI,
                    config with { Credential = new(Guid.NewGuid()) }, false) { NativeFunctionsConfigured = true }
            ] });
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: storage.Open());
        Assert.True(vm.ApiProfiles.Single(p => p.Saved.DisplayName == "Old default").Config.Capabilities.NativeFunctions);
        Assert.False(vm.ApiProfiles.Single(p => p.Saved.DisplayName == "Explicit opt-out").Config.Capabilities.NativeFunctions);
    });

    internal static Task VerifyGeneralApplicationWireLaunchAsync(bool usePlan, bool work, bool followUp = false) => OnDesktop(async () =>
    {
        using var fixture = new TerminalFixtureScope();
        string storage = Path.Combine(Path.GetDirectoryName(fixture.WorkspaceRoot)!, "profile");
        var installation = Directory.CreateDirectory(Path.Combine(fixture.WorkspaceRoot, "installation")).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(fixture.FixtureExePath)!, "ProcessFixture.*"))
            File.Copy(file, Path.Combine(installation, Path.GetFileName(file)));
        File.WriteAllText(Path.Combine(installation, "launch-window.fixture"), "");
        var exe = Path.Combine(installation, "ProcessFixture.exe");
        var app = new ApprovedApplicationEntry("fixture-desk", followUp ? "Microsoft Edge" : "Fixture Desk", exe, CommandCatalog.PinExecutable(exe).Sha256,
            false, "Offline test fixture", true);
        var catalog = new ApplicationCatalog([app,
            new("fixture-player", "Fixture Player", "", "", false, "Offline test fixture", true,
                Kind: ApplicationKind.Packaged, AppUserModelId: "Discovery.FixturePlayer_123456789abcd!App")]);
        if (usePlan)
        {
            using var seed = new LocalStore(storage);
            seed.SaveChatGpt(new(Guid.NewGuid(), [FixtureAccount()]));
        }
        int posts = 0;
        var plan = new ChatGptPlanClient(new ChatGptTransport(Respond));
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher,
            (config, credential) => new DesktopConnection(new ProviderConnection(config, credential, new ChatGptTransport(Respond))),
            new LocalStore(storage), listModels: (_, _, _, _) => Task.FromResult<IReadOnlyList<CatalogModel>>([new("fixture-model", null)]),
            chatGptPlan: plan, automaticAppDiscovery: _ => catalog);

        if (usePlan)
        {
            await vm.RefreshChatGptModelsAsync();
            vm.UseChatGpt();
            Assert.True(vm.UsingChatGpt);
        }
        else
        {
            FillProfile(vm, ProviderKind.OpenAI, "Offline BYOK fixture");
            vm.Form.Protocol = ApiProtocol.Responses;
            var key = Guid.NewGuid().ToString("N");
            await vm.RefreshModelsAsync(key);
            vm.PickModel(Assert.Single(vm.ModelChoices));
            Assert.True(vm.Configure(key), vm.Feedback);
        }

        Assert.True(vm.GrantWorkspace(fixture.WorkspaceRoot, writable: true));
        if (work) vm.Work.Execute(null);
        else vm.Chat.Execute(null);
        Assert.Equal(work, vm.InWorkMode);
        vm.Input = "Open " + app.DisplayName;
        var objective = vm.SubmitComposerAsync();
        try
        {
            await WaitForReview(vm);
            var approval = Assert.IsType<ApprovalRequest>(vm.Pending);
            Assert.Equal("application.launch", approval.Action.Tool);
            Assert.Contains(exe, approval.Action.Details.ReviewPreview);
            Assert.Empty(vm.TrackedProcesses);
            Assert.True(vm.Decide(approval, true));
            await objective;
            Assert.Equal(followUp ? 2 : 3, posts);
            Assert.Contains(vm.Inspected!.Steps, step => step.Name == "application.launch" && step.State == "Verified" &&
                step.Evidence.Contains("HWND", StringComparison.Ordinal));
        }
        finally
        {
            if (!objective.IsCompleted) { vm.CancelCurrent(); await objective; }
        }

        if (followUp)
        {
            Assert.True(vm.IncludeContext);
            vm.Input = "Search codex";
            var follow = vm.SubmitComposerAsync();
            try
            {
                await WaitForReview(vm);
                var list = Assert.IsType<ApprovalRequest>(vm.Pending);
                Assert.Equal("desktop.list_windows", list.Action.Tool);
                Assert.True(vm.Decide(list, true));
                await WaitForReview(vm);
                var focus = Assert.IsType<ApprovalRequest>(vm.Pending);
                Assert.Equal("desktop.focus_window", focus.Action.Tool);
                Assert.Equal("Microsoft Edge", focus.Action.Details.Target);
                Assert.True(vm.Decide(focus, false));
                await follow;
                Assert.Equal(4, posts);
                Assert.DoesNotContain(vm.Inspected!.Steps, step => step.Name == "application.launch");
                Assert.Contains(vm.Inspected.Steps, step => step.Name == "desktop.list_windows" && step.IsVerified);
            }
            finally
            {
                if (!follow.IsCompleted) { vm.CancelCurrent(); await follow; }
            }
        }

        async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get) return ModelResponse();
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var payload = json.RootElement;
            var wireTools = payload.GetProperty("tools");
            if (usePlan)
            {
                var toolNamespace = Assert.Single(wireTools.EnumerateArray());
                Assert.Equal("kynovelt", toolNamespace.GetProperty("name").GetString());
                wireTools = toolNamespace.GetProperty("tools");
            }
            var names = wireTools.EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
            foreach (var name in new[] { "application_launch", "application_list", "desktop_list_windows", "desktop_focus_window", "file_metadata" })
                Assert.Contains(name, names);
            Assert.Contains("Windows desktop AI agent", payload.GetProperty("instructions").GetString());
            int turn = Interlocked.Increment(ref posts);
            if (turn == 1) return LaunchCall("ambiguous", followUp ? "fixture-desk" : "Fixture");
            if (turn == 3 && followUp)
            {
                string[] messages = payload.GetProperty("input").EnumerateArray().Select(item =>
                    item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String ? content.GetString()! : "").ToArray();
                Assert.Contains("Open Microsoft Edge", messages);
                Assert.Contains(messages, m => m.Contains("Opened Microsoft Edge.", StringComparison.Ordinal));
                Assert.Contains("Search codex", messages);
                Assert.Contains("X is the search query", payload.GetProperty("instructions").GetString());
                Assert.Contains("Ctrl+L", payload.GetProperty("instructions").GetString());
                Assert.Contains("keyboard_act", names);
                return Call("list-edge", "desktop_list_windows", new { query = "Microsoft Edge" });
            }
            var result = payload.GetProperty("input").EnumerateArray().Last(item =>
                item.TryGetProperty("type", out var type) && type.GetString() == "function_call_output");
            string feedback = result.GetProperty("output").GetString()!;
            if (turn == 2 && followUp) return ChatGptEvent(Greeting);
            if (turn == 2)
            {
                Assert.Contains("ambiguous_app", feedback);
                Assert.Contains("fixture-desk", feedback);
                Assert.Contains("fixture-player", feedback);
                Assert.DoesNotContain(exe, feedback);
                return LaunchCall("open-desk", "fixture-desk");
            }
            if (turn == 4)
            {
                using var envelope = JsonDocument.Parse(feedback);
                using var data = JsonDocument.Parse(envelope.RootElement.GetProperty("data").GetString()!);
                var edge = Assert.Single(data.RootElement.GetProperty("windows").EnumerateArray());
                return Call("focus-edge", "desktop_focus_window", new { window = edge.GetProperty("window").GetString() });
            }
            Assert.Contains("Verified", feedback);
            Assert.Contains("windowHandle", feedback);
            return ChatGptEvent(Greeting);
        }

        HttpResponseMessage LaunchCall(string callId, string name) => Call(callId, "application_launch", new { appId = name });

        HttpResponseMessage Call(string callId, string name, object arguments)
        {
            var function = new Dictionary<string, object>
            {
                ["type"] = "function_call", ["status"] = "completed", ["name"] = name,
                ["call_id"] = callId, ["arguments"] = JsonSerializer.Serialize(arguments)
            };
            if (usePlan) function["namespace"] = "kynovelt";
            return ChatGptEvent(JsonSerializer.Serialize(new { type = "response.completed",
                response = new { status = "completed", output = new[] { function } } }));
        }
    }, timeoutSeconds: 40);

    [Fact]
    public void DiscoveryIndexesEveryPackageAndFindsAUniqueOrdinaryName()
    {
        var catalog = WindowsAppDiscovery.Discover(default, (add, _) =>
        {
            for (int index = 0; index < 300; index++)
                add($"Discovery fixture {index:D3}", $"Discovery.Fixture{index}_123456789abcd!App");
        });

        Assert.Equal(300, catalog.Entries.Count(a => a.DisplayName.StartsWith("Discovery fixture ")));
        Assert.Equal("Discovery.Fixture299_123456789abcd!App", catalog.Find("fixture 299")!.AppUserModelId);
        Assert.Equal("Discovery.Fixture299_123456789abcd!App", catalog.Find("discovrey fixture 299")!.AppUserModelId);
        Assert.Throws<RejectedRequest>(() => catalog.Find("Discovery fixture"));
        Assert.Equal(300, catalog.Search("discovery-fixture").Count);
    }

    [Fact]
    public Task RegularChatDeclaresApplicationsAndPromptsForExactLaunchWithoutPreapproval() => OnDesktop(async () =>
    {
        const string aumid = "Discovery.ChatFixture_123456789abcd!App";
        var catalog = new ApplicationCatalog([new("fixture-app", "Fixture Desk", "", "", false, "Offline fixture", true,
            Kind: ApplicationKind.Packaged, AppUserModelId: aumid)]);
        var provider = new AgentFixture((request, _) =>
        {
            if (request.Exchanges.Count != 0)
                return Task.FromResult(new AgentReply("The fixture received a decision.", []));
            Assert.Contains(request.Tools, t => t.Name == "application.list");
            Assert.Contains(request.Tools, t => t.Name == "application.launch");
            Assert.Contains(request.Tools, t => t.Name == "desktop.list_windows");
            Assert.Contains(request.Tools, t => t.Name == "desktop.focus_window");
            Assert.Contains(request.Tools, t => t.Name == "window.enter_text");
            Assert.DoesNotContain(request.Tools, t => t.Name == "terminal.run");
            return Task.FromResult(new AgentReply("", [new("open", "application.launch", """{"appId":"Fixture Desk"}""")]));
        });
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider,
            automaticAppDiscovery: _ => catalog);
        FillProfile(vm, ProviderKind.Gemini, "Offline desktop launch fixture");
        vm.Form.Tools = true;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
        vm.Input = "Open Fixture Desk";
        var task = vm.SubmitComposerAsync();
        await WaitForReview(vm);
        var review = Assert.IsType<ApprovalRequest>(vm.Pending);
        Assert.Equal("application.launch", review.Action.Tool);
        Assert.Equal(aumid, review.Action.Details.Target);
        Assert.Contains("Fixture Desk", review.Action.Details.ReviewPreview);
        Assert.True(vm.CanAlwaysAllowApplication);
        Assert.True(vm.Decide(review, false));
        await task;
        Assert.Empty(vm.TrackedProcesses);
        Assert.Equal("Denied", Assert.Single(vm.Inspected!.Steps).State);
    });

    [Fact]
    public void AlwaysAllowBindsOnlyTheReviewedRoutineLaunchAndStillRequiresAScopeGrant()
    {
        var remembered = new SessionApplicationApprovals();
        const string scope = "applications://fixture";
        var grant = new ScopeGrant("application.launch", scope);
        var owner = new UserAuthority([grant], applicationApprovals: remembered);
        var launch = new ActionBinding(Guid.NewGuid(), Guid.NewGuid(), grant.Tool, Risk.Routine,
            new(scope, "actual AUMID", "validated launch plan"));
        var review = owner.Policy.Evaluate(launch, TimeSpan.FromMinutes(1));
        Assert.Equal(PolicyDecision.Review, review.Decision);
        Assert.True(owner.Policy.Consume(review, launch, owner.ApproveApplicationForSession(review)));

        var later = new UserAuthority([grant], applicationApprovals: remembered);
        var repeat = launch with { TaskId = Guid.NewGuid(), ActionId = Guid.NewGuid() };
        Assert.Equal(PolicyDecision.Permit, later.Policy.Evaluate(repeat, TimeSpan.FromMinutes(1)).Decision);
        Assert.Equal(PolicyDecision.Review, later.Policy.Evaluate(repeat with
        {
            Details = repeat.Details with { Payload = "different executable digest" }
        }, TimeSpan.FromMinutes(1)).Decision);
        later.ChangeMode(PermissionMode.FullAccess);
        Assert.Equal(PolicyDecision.Review, later.Policy.Evaluate(repeat with { Risk = Risk.HighImpact }, TimeSpan.FromMinutes(1)).Decision);
        later.Revoke(grant);
        Assert.Equal(PolicyDecision.Deny, later.Policy.Evaluate(repeat, TimeSpan.FromMinutes(1)).Decision);
    }

    [Fact]
    public async Task LaunchHandoffIndependentlyVerifiesTheOwnedFixtureWindowAndRejectsMissingWindows()
    {
        using var scope = new TerminalFixtureScope();
        using var registry = new ProcessSessionRegistry();
        var catalog = scope.CreateApplicationCatalog(approved: true);
        var app = catalog.Find("fixture-app")!;
        var worker = new GraphicalWorker();
        var desktop = new DesktopOperations([], worker, "https://fixture.invalid/", _ => false, automaticTargets: true);
        var navigation = new DesktopWindowNavigation(desktop, worker, catalog, _ => false);
        var service = new ProcessExecutionService(registry);
        var details = new ActionDetails("applications://fixture", app.Id, "{}");
        string title = "KYNOVELT launch verification " + Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var launched = await navigation.LaunchAsync(details, app, async ct =>
            {
                var activated = await service.LaunchApplicationAsync(app, ["--window", title], null, null, ct);
                return new(activated.ProcessId, activated.AuraProcessId, activated.InJobObject, null);
            }, deadline.Token);
            Assert.Equal(ExecutionStatus.Verified, launched.Status);
            var evidence = Assert.IsType<ApplicationLaunchEvidence>(launched.Evidence);
            Assert.Contains(evidence.Outcome, new[] { "LaunchedAndFocused", "LaunchedBackground" });
            Assert.Equal(title, evidence.WindowTitle);
            var target = Assert.Single(desktop.Targets);
            Assert.Equal(target.Identity.Handle.ToInt64(), evidence.WindowHandle);
            Assert.Equal(target.Identity.Pid, evidence.ProcessId);
            using var handoff = JsonDocument.Parse(launched.ModelData!);
            Assert.Equal(target.Id, handoff.RootElement.GetProperty("target").GetString());

            var missing = app with { ExecutablePath = app.ExecutablePath + ".missing.exe" };
            var unverified = await navigation.LaunchAsync(details, missing, _ =>
                Task.FromResult(new ApplicationActivation(evidence.ProcessId, null, false, null)), deadline.Token);
            Assert.Equal(ExecutionStatus.Unverified, unverified.Status);
            Assert.Equal("Failed", Assert.IsType<ApplicationLaunchEvidence>(unverified.Evidence).Outcome);
            Assert.Single(desktop.Targets);
        }
        finally { desktop.Revoke(); }
    }
}
