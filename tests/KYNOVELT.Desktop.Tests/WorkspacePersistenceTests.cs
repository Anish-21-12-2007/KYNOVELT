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
    private static async Task VerifyProfileSaveControlsAsync()
    {
        using var fixture = new LocalStoreTests.Fixture();
        const string destination = "https://api.anthropic.com/v1/messages";
        const string model = "synthetic-model";
        const string name = "Offline Anthropic fixture";
        var chatKey = Guid.NewGuid().ToString("N");
        var responsesKey = Guid.NewGuid().ToString("N");
        var newKey = Guid.NewGuid().ToString("N");
        SavedProfile chat;
        SavedProfile responses;
        SavedProfile created;

        await using (var vm = Stored(fixture, new()))
        {
            FillProfile(vm, ProviderKind.OpenAI, "OpenAI fixture");
            vm.Form.Protocol = ApiProtocol.Responses;
            vm.Form.Model = model;
            vm.Form.Remember = true;
            Assert.True(vm.Configure(responsesKey), vm.Feedback);
            responses = vm.ActiveProfile!.Saved;

            FillProfile(vm, ProviderKind.OpenAI, "OpenAI fixture");
            vm.Form.Protocol = ApiProtocol.ChatCompletions;
            vm.Form.Model = model;
            vm.Form.Remember = true;
            Assert.True(vm.Configure(chatKey), vm.Feedback);
            chat = vm.ActiveProfile!.Saved;

            vm.Settings.Execute(null);
            using var window = new SettingsCaptureWindow(new MainWindow(vm)
                { Width = 960, Height = 790, ShowActivated = false, ShowInTaskbar = false });
            window.Window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var settings = FindSettings((FrameworkElement)window.Window.Content)!;
            var picker = Assert.IsType<ComboBox>(settings.FindName("ActiveProfilePicker"));
            var save = Assert.IsType<Button>(settings.FindName("SaveProfileButton"));
            var key = Assert.IsType<PasswordBox>(settings.FindName("KeyInput"));
            var feedback = Assert.IsType<TextBlock>(settings.FindName("ProfileEditorFeedback"));
            Assert.Equal(chat, Assert.IsType<SessionProfile>(picker.SelectedItem).Saved);

            var newProfile = settings.FindName("NewProfileButton") as Button;
            Assert.NotNull(newProfile);
            newProfile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var preset = ProjectWorkspaceTests.FindByAutomationName<ComboBox>(settings, "Provider preset");
            Assert.Equal(ProviderPreset.Choices, preset.Items.Cast<ProviderChoice>());
            preset.SetCurrentValue(ComboBox.SelectedValueProperty, ProviderKind.Anthropic);
            var displayName = ProjectWorkspaceTests.FindByAutomationName<TextBox>(settings, "Profile name");
            displayName.SetCurrentValue(TextBox.TextProperty, name);
            var modelInput = ProjectWorkspaceTests.FindByAutomationName<TextBox>(settings, "Exact model identifier");
            modelInput.SetCurrentValue(TextBox.TextProperty, model);
            var remember = Assert.IsType<CheckBox>(settings.FindName("RememberApiKey"));
            remember.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(destination, vm.Form.Destination);
            Assert.Equal("Save new profile", save.Content);

            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("Profile was not saved. Enter a key", feedback.Text);
            Assert.Equal(chat, vm.ActiveProfile!.Saved);
            Assert.Equal(2, picker.Items.Count);

            key.Password = newKey;
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Empty(key.Password);
            Assert.Equal(3, picker.Items.Count);
            created = Assert.IsType<SessionProfile>(picker.SelectedItem).Saved;
            Assert.Equal(created, vm.ActiveProfile!.Saved);
            Assert.Equal(name, created.DisplayName);
            Assert.Equal(destination, created.Config.Destination.AbsoluteUri);
            Assert.Equal(ApiProtocol.AnthropicMessages, created.Config.Protocol);
            Assert.Equal(model, created.Config.Model);
            Assert.True(created.Remember);
            Assert.Equal("Save changes", save.Content);
            Assert.Contains($"Created and selected “{name}”", feedback.Text);
            Assert.Contains(destination, feedback.Text);
            Assert.Contains("API key remembered on this PC.", feedback.Text);
            Assert.DoesNotContain(newKey, feedback.Text);
            Assert.Contains(vm.Profiles, p => p.Saved == chat && p.ContainsCredential(chatKey));
            Assert.Contains(vm.Profiles, p => p.Saved == responses && p.ContainsCredential(responsesKey));

            displayName.SetCurrentValue(TextBox.TextProperty, "Unsaved rename");
            using (File.Open(fixture.Snapshot, FileMode.Open, FileAccess.Read, FileShare.None))
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("Profile was not saved.", feedback.Text);
            Assert.Contains("Local storage could not be updated.", feedback.Text);
            Assert.Equal(created, vm.ActiveProfile!.Saved);
            Assert.Equal(created, Assert.IsType<SessionProfile>(picker.SelectedItem).Saved);
        }

        using (var persisted = fixture.Open())
        {
            Assert.Equal(created.Id, persisted.State.ActiveProfile);
            Assert.Equal(3, persisted.State.Profiles.Length);
            var savedProfile = persisted.State.Profiles.Single(p => p.Id == created.Id);
            Assert.Equal(destination, savedProfile.Config.Destination.AbsoluteUri);
            Assert.Equal(ApiProtocol.AnthropicMessages, savedProfile.Config.Protocol);
            Assert.Equal(model, savedProfile.Config.Model);
            Assert.True(persisted.ReadCredential(savedProfile) == newKey);
            Assert.True(persisted.ReadCredential(persisted.State.Profiles.Single(p => p.Id == chat.Id)) == chatKey);
            Assert.True(persisted.ReadCredential(persisted.State.Profiles.Single(p => p.Id == responses.Id)) == responsesKey);
            Assert.Null(persisted.ReadCredential(savedProfile with { Config = chat.Config }));
            Assert.Null(persisted.ReadCredential(savedProfile with { Config = savedProfile.Config with { Protocol = ApiProtocol.Responses } }));
            Assert.Null(persisted.ReadCredential(savedProfile with { Config = savedProfile.Config with { Model = "different-synthetic-model" } }));
        }

        await using var restored = Stored(fixture, new());
        Assert.Equal(created.Id, restored.ActiveProfile!.Saved.Id);
        Assert.Equal(destination, restored.ActiveProfile.Config.Destination.AbsoluteUri);
        Assert.Equal("Remembered on this PC", restored.ActiveProfile.CredentialStatus);
        Assert.True(restored.ActiveProfile.ContainsCredential(newKey));
    }

    private static async Task CaptureProviderSettings(App app)
    {
        using var fixture = new LocalStoreTests.Fixture();
        await using var vm = Stored(fixture, new());
        FillProfile(vm, ProviderKind.Anthropic, "Offline Claude profile");
        vm.Form.Remember = true;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
        FillProfile(vm, ProviderKind.OpenAI, "Offline OpenAI profile");
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
        vm.ActiveProfile = vm.Profiles[0];
        vm.Settings.Execute(null);
        vm.NewProfile();
        vm.Form.Kind = ProviderKind.OpenAI;
        vm.Form.DisplayName = "Offline fixture";
        vm.Form.Model = "fixture-model";
        vm.SetTheme(true);
        using var window = new SettingsCaptureWindow(new MainWindow(vm)
            { Width = 960, Height = 790, ShowActivated = false, ShowInTaskbar = false });
        window.Window.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var root = (FrameworkElement)window.Window.Content;
        var settings = FindSettings(root) ?? throw new InvalidOperationException("Missing settings view.");
        Assert.Equal(2, ((ComboBox)settings.FindName("ActiveProfilePicker")).Items.Count);
        var field = (PasswordBox)settings.FindName("KeyInput");
        field.Password = Guid.NewGuid().ToString("N")[..16];
        window.Window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(AppContext.BaseDirectory, "task05-offline-profiles.png"));
        encoder.Save(output);
        field.Clear();
        window.Window.Width = 800;
        window.Window.Height = 560;
        window.Window.UpdateLayout();
        var save = (Button)settings.FindName("SaveProfileButton");
        var bounds = save.TransformToAncestor(root).TransformBounds(new Rect(save.RenderSize));
        Assert.True(bounds.Left >= 0 && bounds.Right <= root.ActualWidth && bounds.Bottom <= root.ActualHeight);
        app.SetDark(false);
    }

    private static SettingsView? FindSettings(DependencyObject node)
    {
        if (node is SettingsView settings) return settings;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindSettings(VisualTreeHelper.GetChild(node, i)) is { } item) return item;
        return null;
    }

    private sealed class SettingsCaptureWindow(MainWindow window) : IDisposable
    {
        public MainWindow Window { get; } = window;
        public void Dispose() => Window.Close();
    }

    private static WorkspaceViewModel Stored(LocalStoreTests.Fixture fixture, Offline offline) =>
        new(Dispatcher.CurrentDispatcher, (_, _) => offline, fixture.Open());

    private static void FillProfile(WorkspaceViewModel vm, ProviderKind kind, string label)
    {
        vm.NewProfile();
        vm.Form.Kind = kind;
        vm.Form.DisplayName = label;
        vm.Form.Model = kind == ProviderKind.Gemini ? "gemini-3.1-flash-lite" : "fixture-model";
    }

    [Fact]
    public Task SavedProfilesRestoreButOnlyOptedInKeysReconnect() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        var savedKey = Guid.NewGuid().ToString("N");
        var sessionKey = Guid.NewGuid().ToString("N");
        Guid activeId;
        await using (var first = Stored(fixture, new()))
        {
            FillProfile(first, ProviderKind.Gemini, "Work");
            first.Form.Remember = true;
            Assert.True(first.Configure(savedKey), first.StorageStatus);
            var selected = first.ActiveProfile!;
            activeId = selected.Saved.Id;
            FillProfile(first, ProviderKind.OpenAI, "Personal");
            Assert.True(first.Configure(sessionKey), first.Feedback);
            first.ActiveProfile = selected;
            await first.TestAsync();
            Assert.Equal("Connection verified", first.ConnectionState);
        }
        var offline = new Offline();
        await using var vm = Stored(fixture, offline);
        Assert.Equal(2, vm.Profiles.Count);
        Assert.Equal(activeId, vm.ActiveProfile!.Saved.Id);
        Assert.Contains("untested", vm.ConnectionState);
        Assert.True(vm.ActiveProfile.ContainsCredential(savedKey));
        Assert.DoesNotContain(vm.Profiles, p => p.ContainsCredential(sessionKey));
        vm.ActiveProfile = vm.Profiles.Single(p => p.DisplayName == "Personal");
        Assert.Equal("API key required", vm.ConnectionState);
        Assert.Equal(0, offline.Requests);
    });

    [Fact]
    public Task EditingProtocolRequiresNewKeyAndInvalidatesConnectionCheck() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        await using var vm = Stored(fixture, new());
        FillProfile(vm, ProviderKind.OpenAI, "Fixture");
        vm.Form.Protocol = ApiProtocol.ChatCompletions;
        vm.Form.Remember = true;
        var old = Guid.NewGuid().ToString("N");
        Assert.True(vm.Configure(old));
        var selected = vm.ActiveProfile!;
        await vm.TestAsync();
        vm.EditActive();
        vm.Form.DisplayName = "Renamed";
        Assert.True(vm.Configure(""));
        Assert.Equal("Renamed", vm.ActiveProfile!.DisplayName);
        Assert.Equal(selected.Saved.Id, vm.ActiveProfile.Saved.Id);
        vm.Form.Protocol = ApiProtocol.Responses;
        Assert.False(vm.Configure(""));
        Assert.Equal("https://api.openai.com/v1/chat/completions", vm.ActiveProfile.Config.Destination.AbsoluteUri);
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
        Assert.Equal(selected.Saved.Id, vm.ActiveProfile!.Saved.Id);
        Assert.Contains("untested", vm.ConnectionState);
        Assert.False(vm.ActiveProfile.ContainsCredential(old));
    });

    [Fact]
    public Task RemoveKeyDeleteProfileAndClearLocalAreDurable() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        await using (var vm = Stored(fixture, new()))
        {
            FillProfile(vm, ProviderKind.Anthropic, "Fixture");
            vm.Form.Remember = true;
            Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
            Assert.True(vm.RemoveCredential());
            Assert.Null(vm.ActiveProfile!.Connection);
            Assert.False(vm.ActiveProfile.Saved.Remember);
            Assert.True(vm.DeleteProfile());
            Assert.Empty(vm.Profiles);
            Assert.True(vm.SetTheme(true));
            Assert.True(vm.ClearLocal());
            Assert.False(vm.Dark);
            Assert.False(File.Exists(fixture.Snapshot));
        }
        using var restored = fixture.Open();
        Assert.Empty(restored.State.Profiles);
        Assert.False(restored.State.Dark);
    });

    [Fact]
    public Task HistoryAndThemeRestoreWithoutPermissionsTasksOrProviderRequests() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        await using (var vm = Stored(fixture, new()))
        {
            FillProfile(vm, ProviderKind.Gemini, "Fixture");
            vm.Form.Remember = true;
            Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
            Assert.True(vm.SetTheme(true));
            vm.Input = "first"; await vm.SubmitAsync();
            vm.NewThread();
            vm.Input = "second"; await vm.SubmitAsync();
            Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
            vm.Input = "draft stays local";
        }
        var offline = new Offline();
        await using (var vm = Stored(fixture, offline))
        {
            Assert.True(vm.Dark);
            Assert.Equal("Ask Me", vm.ModeLabel);
            Assert.False(vm.Busy);
            Assert.Null(vm.Pending);
            Assert.False(vm.VoiceEnabled);
            Assert.Equal(0, offline.Requests);
            Assert.Empty(vm.Input);
            Assert.Equal("second", vm.SelectedThread.Title);
            Assert.Equal(2, vm.SelectedThread.Messages.Count);
            Assert.Equal(2, vm.Runs.Count);
            Assert.True(vm.DeleteHistory(false));
            Assert.Equal("first", vm.SelectedThread.Title);
            Assert.Single(vm.Runs);
        }
        await using (var vm = Stored(fixture, offline))
        {
            Assert.Single(vm.Threads);
            Assert.Equal("first", vm.SelectedThread.Title);
            Assert.True(vm.DeleteHistory(true));
        }
        using var final = fixture.Open();
        Assert.Empty(final.State.Conversations);
    });

    [Fact]
    public Task DeletingAnUnselectedConversationPreservesTheActiveDraftAndSurvivesRestart() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        await using (var vm = Stored(fixture, new()))
        {
            FillProfile(vm, ProviderKind.Gemini, "Fixture");
            Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
            vm.Input = "delete this synthetic conversation";
            await vm.SubmitAsync();
            var old = vm.SelectedThread;
            vm.NewThread();
            vm.Input = "keep this synthetic conversation";
            await vm.SubmitAsync();
            var active = vm.SelectedThread;
            var inspected = vm.Inspected;
            vm.Input = "unsent draft";
            Assert.True(vm.DeleteConversation(old));
            Assert.False(vm.DeleteConversation(old));
            Assert.Same(active, Assert.Single(vm.Threads));
            Assert.Same(active, vm.SelectedThread);
            Assert.Same(inspected, vm.Inspected);
            Assert.Single(vm.Runs);
            Assert.Equal("unsent draft", vm.Input);
        }
        await using var restored = Stored(fixture, new());
        Assert.Equal("keep this synthetic conversation", Assert.Single(restored.Threads).Title);
        Assert.Single(restored.Runs);
    });

    [Fact]
    public Task RefreshIsExplicitAndSelectionUsesCatalogCapabilities() => OnDesktop(async () =>
    {
        int calls = 0;
        var marker = Guid.NewGuid().ToString("N");
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => new Offline(),
            listModels: (kind, key, _, _) =>
            {
                Interlocked.Increment(ref calls);
                Assert.Equal(ProviderKind.OpenAI, kind);
                Assert.True(marker == key);
                return Task.FromResult<IReadOnlyList<CatalogModel>>([new("fixture/text", false), new("fixture/tools", true)]);
            });
        FillProfile(vm, ProviderKind.OpenAI, "Fixture");
        vm.Form.Model = "";
        Assert.Equal("https://api.openai.com/v1/models", vm.Form.ModelCatalogDestination);
        Assert.Equal(0, calls);
        await vm.RefreshModelsAsync(marker);
        Assert.Equal(1, calls);
        vm.PickModel(vm.ModelChoices[1]);
        Assert.Equal("fixture/tools", vm.Form.Model);
        Assert.True(vm.Form.Tools);
        vm.PickModel(vm.ModelChoices[0]);
        Assert.False(vm.Form.Tools);
        Assert.Empty(vm.Runs);
        Assert.Empty(vm.Profiles);
        vm.Form.Kind = ProviderKind.Gemini;
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models", vm.Form.ModelCatalogDestination);
    });

    [Fact]
    public Task OtherProfileCredentialCannotEnterToolOrPersistentConversation() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        var marker = Guid.NewGuid().ToString("N");
        var offline = new Offline
        {
            Respond = (_, _) => Task.FromResult<ProviderReply>(new ToolRequest("fixture", "file.create",
                JsonSerializer.Serialize(new { fileName = "blocked.txt", content = marker })))
        };
        await using var vm = Stored(fixture, offline);
        FillProfile(vm, ProviderKind.Gemini, "First");
        Assert.True(vm.Configure(marker));
        FillProfile(vm, ProviderKind.OpenAI, "Second");
        vm.Form.Tools = true;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
        vm.Input = "Try the offline fixture";
        await vm.SubmitAsync();
        Assert.Equal("ProviderFailed", vm.Inspected!.State);
        Assert.Null(vm.Pending);
        Assert.Empty(vm.Inspected.Proposal);
        Assert.DoesNotContain(vm.SelectedThread.Messages, m => m.Text.Contains(marker));
        using var archive = System.IO.Compression.ZipFile.OpenRead(fixture.Snapshot);
        using var reader = new StreamReader(archive.GetEntry("state.json")!.Open());
        Assert.DoesNotContain(marker, reader.ReadToEnd());
    });
}
