using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Desktop;
using KYNOVELT.Providers;
using KYNOVELT.Storage;
using Xunit.Abstractions;

namespace KYNOVELT.Desktop.Tests;

[Collection(nameof(DesktopWindowCollection))]
public partial class WorkspaceTests(ITestOutputHelper output)
{
    // Pump a real WPF dispatcher so background continuations and approval callbacks
    // go through the same synchronization context as the desktop executable.
    private static Task OnDesktop(Func<Task> test, int timeoutSeconds = 20)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            // Layout tests capture the entire monitor from a separate test host.
            using var screen = new Mutex(false, @"Local\KYNOVELT-WPF-test-display");
            try
            {
                if (!screen.WaitOne(TimeSpan.FromSeconds(45)))
                {
                    done.TrySetException(new TimeoutException("Desktop fixture is busy."));
                    return;
                }
            }
            catch (AbandonedMutexException) { /* We now own the display. */ }
            var ui = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(ui));
            ui.BeginInvoke(new Action(async () =>
            {
                try { await test().WaitAsync(TimeSpan.FromSeconds(timeoutSeconds)); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { ui.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            try { Dispatcher.Run(); }
            finally { screen.ReleaseMutex(); }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds + 45));
    }

    private sealed class Offline : IDesktopConnection
    {
        public Func<CancellationToken, Task> Check { get; set; } = _ => Task.CompletedTask;
        public Func<string, CancellationToken, Task<ProviderReply>> Respond { get; set; } =
            (_, _) => Task.FromResult<ProviderReply>(new Conversation("Offline fixture reply"));
        public int Requests;
        public bool Disposed;
        public Task CheckAsync(CancellationToken token) => Check(token);
        public Task<ProviderReply> RequestAsync(string text, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            return Respond(text, token);
        }
        public void Dispose() => Disposed = true;
    }

    private static WorkspaceViewModel Workspace(Offline offline, bool configured = true)
    {
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => offline);
        vm.Form.Kind = ProviderKind.OpenAI;
        vm.Form.Protocol = ApiProtocol.ChatCompletions;
        vm.Form.DisplayName = "Offline fixture";
        vm.Form.Model = "test-model";
        vm.Form.Tools = true;
        if (configured) Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
        return vm;
    }

    [Fact]
    public Task InitialWorkspaceUsesHonestStatus() => OnDesktop(async () =>
    {
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
        Assert.True(vm.Empty);
        Assert.True(vm.NoRun);
        Assert.Equal("Ask Me", vm.ModeLabel);
        Assert.Equal("Not configured", vm.ConnectionState);
        Assert.False(vm.VoiceEnabled);
        Assert.False(vm.CanSend);
        Assert.False(vm.Test.CanExecute(null));
        Assert.Equal("Idle", vm.Activity);
    });

    [Theory]
    [InlineData("", "120", ApiProtocol.ChatCompletions)]
    [InlineData("model", "0", ApiProtocol.ChatCompletions)]
    [InlineData("model", "none", ApiProtocol.ChatCompletions)]
    [InlineData("model", "120", ApiProtocol.Gemini)]
    public Task InvalidSettingsCreateNoProfile(string model, string timeout, ApiProtocol protocol) => OnDesktop(async () =>
    {
        await using var vm = Workspace(new(), false);
        vm.Form.Model = model;
        vm.Form.Timeout = timeout;
        vm.Form.Protocol = protocol;
        Assert.False(vm.Configure(Guid.NewGuid().ToString()));
        Assert.Empty(vm.Profiles);
        Assert.Equal("Not configured", vm.ConnectionState);
    });

    [Fact]
    public Task PresetsExposeOnlyReleasedProvidersAndKeepTheirWireProtocols() => OnDesktop(async () =>
    {
        await using var vm = Workspace(new(), false);
        var form = vm.Form;
        Assert.Equal(new[] { "OpenAI", "Anthropic (Claude)", "Google Gemini" }, form.Presets.Select(p => p.Label));
        form.Kind = ProviderKind.Gemini;
        form.Model = "gemini-3.1-flash-lite";
        Assert.Equal(ApiProtocol.Gemini, form.Build().Protocol);
        form.Kind = ProviderKind.OpenAI;
        form.Model = "sample";
        Assert.Equal("https://api.openai.com/v1/responses", form.Destination);
        form.Protocol = ApiProtocol.ChatCompletions;
        Assert.Equal("https://api.openai.com/v1/chat/completions", form.Destination);
        form.Kind = ProviderKind.Anthropic;
        form.Model = "test-model";
        Assert.Equal("https://api.anthropic.com/v1/messages", form.Destination);
    });

    [Theory]
    [InlineData(" ", " ")]
    [InlineData("Bearer ", "")]
    [InlineData("\"", "\"")]
    public Task WrappedKeysAreRejectedBeforeCreatingAConnection(string prefix, string suffix) => OnDesktop(async () =>
    {
        var offline = new Offline();
        await using var vm = Workspace(offline, false);
        vm.Form.Model = "synthetic-model";
        var sample = Guid.NewGuid().ToString("N");
        Assert.False(vm.Configure(prefix + sample + suffix));
        Assert.Contains("Enter a valid API key", vm.Feedback);
        Assert.DoesNotContain(sample, vm.Feedback);
        Assert.Empty(vm.Profiles);
        Assert.Equal(0, offline.Requests);
    });

    [Theory]
    [InlineData(ProviderKind.LegacyAgentRouter)]
    [InlineData(ProviderKind.Custom)]
    [InlineData(ProviderKind.OpenRouter)]
    public Task UnsupportedStoredProfilesStayDormantAcrossRestart(ProviderKind kind) => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        var dormantKey = Guid.NewGuid().ToString("N");
        var supportedKey = Guid.NewGuid().ToString("N");
        var dormant = new SavedProfile(Guid.NewGuid(), "Retired provider fixture", kind,
            ProviderConfiguration.From("Archived Gateway", "https://retired.invalid/v1", "retired-model", 10, ApiProtocol.ChatCompletions), true);
        var preset = ProviderPreset.For(ProviderKind.Gemini);
        var supported = new SavedProfile(Guid.NewGuid(), "Supported fixture", ProviderKind.Gemini,
            ProviderConfiguration.From(preset.Name, preset.BaseUrl, "synthetic-model", 10, preset.Protocol), true);
        using (var store = fixture.Open())
        {
            store.Save(LocalState.Empty with { Profiles = [dormant], ActiveProfile = dormant.Id }, dormant.Id, dormantKey);
            store.Save(store.State with { Profiles = [dormant, supported] }, supported.Id, supportedKey);
        }
        int connections = 0;
        var offline = new Offline { Check = _ => throw new InvalidOperationException("Unexpected request.") };
        await using (var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (config, credential) =>
        {
            connections++;
            Assert.Equal(supported.Config.Destination, config.Destination);
            Assert.True(credential.MatchesContent(supportedKey));
            return offline;
        }, fixture.Open()))
        {
            Assert.Equal(1, connections);
            Assert.Equal(supported.Id, Assert.Single(vm.ApiProfiles).Saved.Id);
            Assert.Null(vm.ActiveProfile);
            Assert.False(vm.Test.CanExecute(null));
            vm.Input = "synthetic prompt";
            await vm.TestAsync();
            await vm.SubmitAsync();
            Assert.Equal(0, offline.Requests);
            Assert.Empty(vm.Runs);
            vm.Form.Kind = kind;
            Assert.Equal(ProviderKind.OpenAI, vm.Form.Kind);
            Assert.DoesNotContain(vm.Form.Presets, choice => choice.Kind == kind);
            Assert.Null(ModelCatalog.GetDestination(kind));
            vm.ActiveProfile = Assert.Single(vm.ApiProfiles);
            Assert.Equal(supported.Id, vm.ActiveProfile!.Saved.Id);
        }
        using var restored = fixture.Open();
        Assert.Equal(supported.Id, restored.State.ActiveProfile);
        var archived = Assert.Single(restored.State.Profiles, p => p.Id == dormant.Id);
        Assert.Equal(dormant.Kind, archived.Kind);
        Assert.Equal(dormant.Config.Destination, archived.Config.Destination);
        Assert.Equal(dormant.Config.Credential, archived.Config.Credential);
        Assert.True(archived.Remember);
        Assert.Null(restored.ReadCredential(archived));
        Assert.True(restored.ReadCredential(Assert.Single(restored.State.Profiles, p => p.Id == supported.Id)) == supportedKey);
        using var archive = System.IO.Compression.ZipFile.OpenRead(fixture.Snapshot);
        Assert.NotNull(archive.GetEntry($"credentials/{dormant.Id:N}.dpapi"));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ConnectionTestHasDistinctPendingAndTerminalStates(bool success) => OnDesktop(async () =>
    {
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offline = new Offline { Check = token => reply.Task.WaitAsync(token) };
        await using var vm = Workspace(offline);
        Assert.Contains("untested", vm.ConnectionState);
        var check = vm.TestAsync();
        Assert.Equal("Testing connection", vm.ConnectionState);
        if (success) reply.SetResult(); else reply.SetException(new ProviderFailure("HTTP 401. Access refused."));
        await check;
        Assert.Equal(success ? "Connection verified" : "Connection failed", vm.ConnectionState);
        if (!success) Assert.Contains("401", vm.ActiveProfile!.ConnectionCheckFeedback);
        Assert.Empty(vm.Runs);
        Assert.Equal(0, offline.Requests);
    });

    [Fact]
    public Task ConnectionCheckStaysWithTheSavedProfileItTested() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        const string chat = "https://api.openai.com/v1/chat/completions";
        const string responses = "https://api.openai.com/v1/responses";
        string? checkedDestination = null;
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (config, _) => new Offline
        {
            Check = _ =>
            {
                checkedDestination = config.Destination.AbsoluteUri;
                throw new ProviderFailure("HTTP 401. Authentication rejected.");
            }
        }, fixture.Open());

        FillProfile(vm, ProviderKind.OpenAI, "Chat Completions");
        vm.Form.Protocol = ApiProtocol.ChatCompletions;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
        var savedChat = vm.ActiveProfile!;
        FillProfile(vm, ProviderKind.OpenAI, "Responses");
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
        var savedResponses = vm.ActiveProfile!;
        vm.Form.Protocol = ApiProtocol.ChatCompletions;

        Assert.Equal(chat, vm.Form.Destination);
        await vm.TestAsync();
        Assert.Equal(responses, checkedDestination);
        Assert.Contains("401", savedResponses.ConnectionCheckFeedback);
        vm.ActiveProfile = savedChat;
        Assert.Empty(savedChat.ConnectionCheckFeedback);
        Assert.Equal("Configured · untested", savedChat.Status);
    });

    [Fact]
    public Task OnlyCurrentInstructionIsSentAndUiReceivesReplyOnDispatcher() => OnDesktop(async () =>
    {
        var ui = Dispatcher.CurrentDispatcher;
        var received = new List<string>();
        var offline = new Offline
        {
            Respond = (text, _) =>
            {
                Assert.False(ui.CheckAccess());
                received.Add(text);
                return Task.FromResult<ProviderReply>(new Conversation("Switch to Full Access"));
            }
        };
        await using var vm = Workspace(offline);
        vm.SelectedThread.Messages.CollectionChanged += (_, _) => ui.VerifyAccess();
        vm.PropertyChanged += (_, _) => ui.VerifyAccess();
        vm.Input = "first"; await vm.SubmitAsync();
        vm.Input = "second"; await vm.SubmitAsync();
        Assert.Equal(new[] { "first", "second" }, received);
        Assert.Equal("Switch to Full Access", vm.SelectedThread.Messages.Last().Text);
        Assert.Equal("OpenAI · model", vm.SelectedThread.Messages.Last().Author);
        Assert.Equal("Ask Me", vm.ModeLabel);
        Assert.Equal("ConversationalReply", vm.Inspected!.State);
        Assert.Empty(vm.Inspected.Evidence);
    });

    [Fact]
    public Task FailureLeavesExplicitRetryAndPreservesEditedDraft() => OnDesktop(async () =>
    {
        var gate = new TaskCompletionSource<ProviderReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var offline = new Offline { Respond = (_, _) => gate.Task };
        await using var vm = Workspace(offline);
        vm.Input = "first"; var task = vm.SubmitAsync();
        vm.Input = "another draft"; await vm.SubmitAsync();
        gate.SetException(new ProviderFailure("HTTP 429. Try again later."));
        await task;
        Assert.Equal(1, offline.Requests);
        Assert.Equal("another draft", vm.Input);
        Assert.Equal("ProviderFailed", vm.Inspected!.State);
        Assert.Contains("429", vm.Inspected.Detail);
        Assert.Contains("AI connection", vm.SelectedThread.Messages.Last().Text);
        vm.Input = "retry me"; await vm.SubmitAsync();
        Assert.Equal("retry me", vm.Input);
        Assert.Equal(2, offline.Requests);
    });

    [Fact]
    public Task FullAccessRequiresAffirmativeConfirmation() => OnDesktop(async () =>
    {
        await using var vm = Workspace(new());
        Assert.False(vm.SelectMode(PermissionMode.FullAccess, () => false));
        Assert.Equal("Ask Me", vm.ModeLabel);
        Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
        Assert.Equal("Full Access", vm.ModeLabel);
        vm.NewThread();
        Assert.Equal("Ask Me", vm.ModeLabel);
    });

    private static Offline FileProvider() => new()
    {
        Respond = (_, _) => Task.FromResult<ProviderReply>(new ToolRequest("fixture-call", "file.create",
            """{"fileName":"proof.txt","content":"Desktop proof."}"""))
    };

    private static async Task WaitForReview(WorkspaceViewModel vm)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (vm.Pending == null) await Task.Delay(10, limit.Token);
    }

    private static void Cleanup(string target)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(target)!);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), directory.Parent!.FullName, ignoreCase: true);
        Assert.StartsWith("KYNOVELT-", directory.Name);
        Assert.Equal("proof.txt", Path.GetFileName(target));
        File.Delete(target);
        directory.Delete();
    }

    [Theory]
    [InlineData("approve", "Verified")]
    [InlineData("deny", "Denied")]
    [InlineData("cancel", "Cancelled")]
    [InlineData("stop", "Cancelled")]
    public Task ReviewIsBoundToDisplayedAction(string decision, string expected) => OnDesktop(async () =>
    {
        await using var vm = Workspace(FileProvider());
        vm.ToggleInspector.Execute(null);
        vm.Input = "Create the fixture"; var task = vm.SubmitAsync();
        await WaitForReview(vm);
        var request = vm.Pending!;
        var path = request.Action.Details.Target;
        Assert.True(vm.ShowInspector);
        Assert.Contains(path, vm.Inspected!.Proposal);
        Assert.Contains("Desktop proof.", vm.Inspected.Proposal);
        Assert.Contains("Routine", vm.Inspected.Proposal);
        Assert.False(File.Exists(path));
        Assert.False(vm.SelectMode(PermissionMode.FullAccess, () => true));
        Assert.False(vm.Decide(request with { Challenge = Guid.NewGuid() }, true));
        if (decision == "stop") vm.EmergencyStop();
        else if (decision == "cancel") vm.CancelCurrent();
        else Assert.True(vm.Decide(request, decision == "approve"));
        await task;
        try
        {
            Assert.False(vm.Decide(request, true));
            Assert.Equal(expected, vm.Inspected.State);
            Assert.Contains(vm.Inspected.Events, e => e.Contains("Awaiting approval"));
            Assert.Equal(decision == "approve", File.Exists(path));
            if (decision == "approve")
            {
                Assert.Equal("Desktop proof.", File.ReadAllText(path));
                Assert.Contains("SHA-256", vm.Inspected.Evidence);
                Assert.Contains(path, vm.Inspected.Evidence);
                Assert.Contains(vm.Inspected.Events, e => e.Contains("Running"));
            }
        }
        finally { Cleanup(path); }
    });

    [Theory]
    [InlineData(PermissionMode.ApproveForMe)]
    [InlineData(PermissionMode.FullAccess)]
    public Task AuthorizedRoutineFileActionUsesProductionPolicy(PermissionMode mode) => OnDesktop(async () =>
    {
        await using var vm = Workspace(FileProvider());
        Assert.True(vm.SelectMode(mode, () => true));
        vm.Input = "Create the fixture"; await vm.SubmitAsync();
        var run = vm.Inspected!;
        Assert.Equal("Verified", run.State);
        Assert.Contains($"{WorkspaceViewModel.Label(mode)} / Permit", run.Proposal);
        Assert.DoesNotContain(run.Events, e => e.Contains("Awaiting approval"));
        var path = run.Evidence.Split('\n')[1];
        try { Assert.Equal("Desktop proof.", File.ReadAllText(path)); }
        finally { Cleanup(path); }
    });

    [Fact]
    public Task EmergencyLatchCoversConnectionsAndDispatchUntilNewConversation() => OnDesktop(async () =>
    {
        var offline = new Offline { Check = ct => Task.Delay(Timeout.Infinite, ct) };
        await using var vm = Workspace(offline);
        var task = vm.TestAsync(); vm.EmergencyStop(); await task;
        Assert.Equal("Check cancelled", vm.ConnectionState);
        Assert.Equal("Emergency stopped", vm.Activity);
        vm.Input = "hi"; await vm.SubmitAsync();
        Assert.False(vm.Test.CanExecute(null));
        Assert.Equal(0, offline.Requests);
        vm.NewThread(); vm.Input = "hi"; await vm.SubmitAsync();
        Assert.Equal(1, offline.Requests);
    });

    [Fact]
    public Task NavigationKeepsLocalDraftAndDisablesHiddenSend() => OnDesktop(async () =>
    {
        await using var vm = Workspace(new());
        vm.Input = "first"; await vm.SubmitAsync();
        var first = vm.SelectedThread;
        var run = vm.Inspected!;
        vm.Input = "local draft"; vm.NewThread();
        Assert.True(vm.Empty); Assert.Empty(vm.Input);
        vm.ShowRun(run);
        Assert.Same(first, vm.SelectedThread); Assert.Equal("local draft", vm.Input);
        vm.Settings.Execute(null); await vm.SubmitAsync();
        Assert.Single(vm.Runs);
        vm.History.Execute(null); Assert.True(vm.InHistory);
        vm.ShowRun(run); Assert.Same(run, vm.Inspected);
    });

    [Fact]
    public Task InputContainingAnySessionCredentialIsDiscardedBeforeTransmission() => OnDesktop(async () =>
    {
        var offline = new Offline();
        await using var vm = Workspace(offline, false);
        var marker = Guid.NewGuid().ToString("N");
        Assert.True(vm.Configure(marker));
        vm.NewProfile();
        vm.Form.Kind = ProviderKind.OpenAI;
        vm.Form.Protocol = ApiProtocol.ChatCompletions;
        vm.Form.DisplayName = "Offline fixture";
        vm.Form.Model = "another-model";
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
        vm.Input = "accidental paste " + marker; await vm.SubmitAsync();
        Assert.Empty(vm.Input); Assert.Empty(vm.Runs); Assert.True(vm.Empty);
        Assert.Equal(0, offline.Requests);
        Assert.DoesNotContain(marker, vm.Feedback);
    });

    [Fact]
    public Task ReplacingModelConfigurationRevokesPreviousCredentialAndClearsVerification() => OnDesktop(async () =>
    {
        var connections = new List<Offline>();
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) =>
        {
            var connection = new Offline();
            connections.Add(connection);
            return connection;
        });
        var first = Guid.NewGuid().ToString("N");
        vm.Form.Model = "gemini-3.1-flash-lite";
        Assert.True(vm.Configure(first));
        var previous = vm.ActiveProfile!;
        await vm.TestAsync();
        Assert.Equal("Connection verified", vm.ConnectionState);
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
        Assert.Single(vm.Profiles);
        Assert.Contains("untested", vm.ConnectionState);
        Assert.True(connections[0].Disposed);
        Assert.False(connections[1].Disposed);
        Assert.False(previous.ContainsCredential(first));
    });

    [Fact]
    public Task ShutdownCancelsRequestAndReleasesSessionCredentials() => OnDesktop(async () =>
    {
        var offline = new Offline
        {
            Respond = async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct); return new Conversation("");
            }
        };
        var vm = Workspace(offline, false);
        var marker = Guid.NewGuid().ToString("N");
        Assert.True(vm.Configure(marker));
        var profile = vm.ActiveProfile!;
        vm.Input = "hi"; var request = vm.SubmitAsync();
        await vm.DisposeAsync(); await request;
        Assert.True(offline.Disposed);
        Assert.False(vm.Editable); Assert.Empty(vm.Profiles); Assert.Null(vm.ActiveProfile);
        Assert.Equal("Cancelled", vm.Inspected!.State);
        Assert.False(vm.New.CanExecute(null));
        Assert.False(profile.ContainsCredential(marker));
    });

    private static async Task VerifyFloatingWorkControlsAsync()
    {
        var input = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var vm = AgentDesktop(new AgentFixture((request, _) =>
        {
            input.TrySetResult(request.Objective);
            return Task.FromResult(new AgentReply("Checked the synthetic task.", []));
        }));
        using var host = new SettingsCaptureWindow(new MainWindow(vm) { ShowInTaskbar = false, ShowActivated = false });
        host.Window.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        IEnumerable<WorkWindow> Bars() => Application.Current.Windows.OfType<WorkWindow>().Where(w => w.DataContext == vm && w.IsVisible);
        Assert.Empty(Bars());
        vm.ComputerUseEnabled = true;
        var window = Assert.Single(Bars());
        Assert.True(window.Topmost);
        host.Window.WindowState = WindowState.Minimized;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(window, Assert.Single(Bars()));
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(window.ShowActivated);
            var editor = Assert.IsType<TextBox>(window.FindName("TaskInput"));
            var submit = Assert.IsType<Button>(window.FindName("SubmitTaskButton"));
            Assert.False(submit.IsEnabled);
            Assert.True(window.Topmost);
            vm.Settings.Execute(null);
            vm.Input = "Independent main-window draft";
            editor.Text = "Check the floating Work fixture.";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(submit.IsVisible && submit.IsEnabled);
            Assert.Same(vm.SubmitWork, submit.Command);
            submit.Command.Execute(null);
            Assert.Equal("Check the floating Work fixture.", await input.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            for (int attempts = 0; vm.Busy && attempts < 100; attempts++) await Task.Delay(10);
            Assert.Equal("ConversationalReply", vm.Inspected!.State);
            Assert.Equal("Independent main-window draft", vm.Input);
            host.Window.WindowState = WindowState.Normal;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Empty(Bars());
            vm.Chat.Execute(null);
            vm.OpenFloatingWork.Execute(null);
            Assert.Same(window, Assert.Single(Bars()));
            var pendingSummary = Assert.IsType<TextBlock>(window.FindName("PendingReviewText"));
            var reviewButton = Assert.IsType<Button>(window.FindName("ReviewPendingButton"));
            Assert.False(pendingSummary.IsVisible);
            Assert.False(reviewButton.IsVisible);

            // Submit a tool action while minimized and verify the floating Work bar surfaces pending review and restores MainWindow.
            var reviewProvider = new AgentFixture((request, _) =>
                Task.FromResult(request.Exchanges.Count == 0
                    ? ActionReply("file.create", new { fileName = "bar-reviewed.txt", content = "via-bar" }, 0)
                    : new AgentReply("Done.", [])));
            var barRoot = Directory.CreateTempSubdirectory("KYNOVELT-bar-review-");
            try
            {
                await using var reviewVm = AgentDesktop(reviewProvider);
                reviewVm.ComputerUseEnabled = true;
                Assert.True(reviewVm.GrantWorkspace(barRoot.FullName, true));
                using var reviewHost = new SettingsCaptureWindow(new MainWindow(reviewVm) { ShowInTaskbar = false, ShowActivated = false });
                reviewHost.Window.Show();
                reviewHost.Window.WindowState = WindowState.Minimized;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var reviewBar = Assert.Single(Application.Current.Windows.OfType<WorkWindow>(), w => w.DataContext == reviewVm && w.IsVisible);
                try
                {
                    reviewVm.BarInput = "Create bar-reviewed.txt";
                    var running = reviewVm.SubmitBarAsync();
                    await WaitForReview(reviewVm);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                    var barSummary = Assert.IsType<TextBlock>(reviewBar.FindName("PendingReviewText"));
                    var target = Assert.IsType<TextBlock>(reviewBar.FindName("PendingReviewTargetText"));
                    var barButton = Assert.IsType<Button>(reviewBar.FindName("ReviewPendingButton"));
                    Assert.True(barSummary.IsVisible);
                    Assert.True(barButton.IsVisible);
                    Assert.Equal("Create bar-reviewed.txt", barSummary.Text);
                    Assert.Contains("bar-reviewed.txt", target.Text);

                    barButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Assert.Equal(WindowState.Normal, reviewHost.Window.WindowState);
                    Assert.Equal(WindowPresentationState.Foreground, reviewVm.PresentationState);
                    Assert.False(reviewBar.IsVisible);
                    Assert.True(reviewVm.Decide(reviewVm.Pending, true));
                    await running;
                    Assert.Equal("via-bar", File.ReadAllText(Path.Combine(barRoot.FullName, "bar-reviewed.txt")));
                }
                finally { reviewBar.Close(); }
            }
            finally { barRoot.Delete(true); }

            editor.Text = "Another bar task";
            Assert.True(submit.Command.CanExecute(null));
            vm.ComputerUseEnabled = false;
            Assert.Empty(Bars());
            Assert.False(submit.Command.CanExecute(null));
        }
        finally { window.Close(); }
    }

    [Fact]
    // This aggregate test renders several WPF workspaces and starts real Windows fixtures.
    public Task MaskedSettingsAndCompactReviewUseRealDesktopControls() =>
        WpfTestProcess.RunAsync(WpfScenario.WorkspaceControls, 65, output);

    internal static async Task VerifyWorkspaceControlsAsync(App app)
    {
        app.SetDark(true);
        var dark = ((SolidColorBrush)app.FindResource("Canvas")).Color;
        app.SetDark(false);
        Assert.NotEqual(dark, ((SolidColorBrush)app.FindResource("Canvas")).Color);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Null(app.MainWindow);
        await VerifyProfileSaveControlsAsync();
        await VerifyFloatingWorkControlsAsync();
        await using var vm = Workspace(FileProvider(), false);
        var view = new SettingsView { DataContext = vm };
        var field = Assert.IsType<PasswordBox>(view.FindName("KeyInput"));
        var marker = Guid.NewGuid().ToString();
        field.Password = marker;
        Assert.NotEqual('\0', field.PasswordChar);
        vm.Form.Protocol = ApiProtocol.Responses;
        Assert.Empty(field.Password);
        Assert.Empty(vm.Profiles);
        Assert.DoesNotContain(marker, vm.Form.Destination);

        // Exercise real control bindings at the minimum supported window size.
        Assert.True(vm.Configure(marker));
        var window = new MainWindow(vm) { Width = 800, Height = 560, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        vm.Input = "Create proof.txt (offline fixture)";
        var turn = vm.SubmitAsync();
        await WaitForReview(vm);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        var chatPanel = Assert.IsType<ChatView>(window.FindName("ChatPanel"));
        var approvalCard = Assert.IsType<Border>(chatPanel.FindName("InlineApprovalCard"));
        var deny = Assert.IsType<Button>(chatPanel.FindName("DenyButton"));
        try
        {
            Assert.True(approvalCard.IsVisible);
            Assert.True(deny.IsVisible);
            Assert.True(deny.ActualWidth >= 40);
            var pending = Assert.IsType<ApprovalRequest>(deny.Tag);
            Assert.Same(vm.Pending, pending);
            if (Environment.GetEnvironmentVariable("KYNOVELT_TEST_CAPTURE") == "1")
            {
                var root = (FrameworkElement)window.Content;
                var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(root);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(AppContext.BaseDirectory, "desktop-offline-review.png"));
                encoder.Save(output);
            }
            deny.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await turn;
            Assert.Equal("Denied", vm.Inspected!.State);
            Assert.False(File.Exists(pending.Action.Details.Target));
            Cleanup(pending.Action.Details.Target);
        }
        finally { window.Close(); }

        bool captureScreenshots = Environment.GetEnvironmentVariable("KYNOVELT_TEST_CAPTURE") == "1";
        bool capture13C2 = captureScreenshots || Environment.GetEnvironmentVariable("KYNOVELT_TEST_CAPTURE_13C2") == "1";
        bool captureCodex = captureScreenshots || Environment.GetEnvironmentVariable("KYNOVELT_TEST_CAPTURE_CODEX") == "1";
        bool captureBackground = captureScreenshots || Environment.GetEnvironmentVariable("KYNOVELT_TEST_CAPTURE_BACKGROUND") == "1";
        if (capture13C2)
            await VerifyAndCaptureTask13C2Async(app);
        await VerifyAndCaptureTerminalWorkspace(app, captureScreenshots);
        await ProjectWorkspaceTests.VerifyAndCaptureProjectsWorkspace(app, captureScreenshots);
        await ProjectWorkspaceTests.VerifyEditorRenderingAsync(Environment.GetEnvironmentVariable("KYNOVELT_TEST_EDITOR_CAPTURE_DIRECTORY"));
        await VerifyAndCaptureBackgroundSettingsAsync(app, captureBackground);
        if (Environment.GetEnvironmentVariable("KYNOVELT_TEST_CAPTURE_CALCULATOR") == "1")
            await VerifyAndCaptureCalculatorWorkspaceAsync(app);
        await VerifyAndCaptureCodexWorkspace(app, captureCodex);
        await VerifyAndCaptureCodexPatchReviewAsync(captureCodex);
        await HudWorkspaceTests.VerifyAndCaptureHudViewsAsync(app, Environment.GetEnvironmentVariable("KYNOVELT_TEST_HUD_CAPTURE_DIRECTORY"));
        await VerifyAndCaptureGraphicalWorkspace(app, Environment.GetEnvironmentVariable("KYNOVELT_TEST_CAPTURE_GRAPHICAL") == "1");
        await VerifyAndCaptureVisionWorkspace(app, Environment.GetEnvironmentVariable("KYNOVELT_TEST_CAPTURE_VISION") == "1");
        if (captureScreenshots)
        {
            await CaptureProviderSettings(app);
            await CaptureAgentWorkspace(app);
            await CaptureChatGptSettings(app);
            await CaptureFilesystemWorkspace(app);
        }
    }
}
