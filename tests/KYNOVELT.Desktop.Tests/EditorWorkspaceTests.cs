using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public sealed partial class ProjectWorkspaceTests
{
    [Fact]
    public Task EditorSaveNeedsExactReviewAndPreservesUtf16CrLfAndRecovery() => OnDesktop(async () =>
    {
        using var store = new TempStoreFixture();
        using var project = new TempProjectFixture();
        string file = Path.Combine(project.Root, "Service.cs");
        const string original = "class Service\r\n{\r\n    int Count = 1;\r\n}\r\n";
        File.WriteAllText(file, original, Encoding.Unicode);
        byte[] before = File.ReadAllBytes(file);
        project.WriteFile("Other.cs", "class Other {}\n");

        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: store.Open());
        Assert.True(await vm.OpenProjectFolderAsync(project.Root, writable: true));
        vm.Editor.Execute(null);
        var tab = Assert.IsType<EditorTab>(await vm.OpenEditorFileAsync("Service.cs"));
        var other = Assert.IsType<EditorTab>(await vm.OpenEditorFileAsync("Other.cs"));
        Assert.Equal(other, vm.SelectedEditorTab);
        vm.SelectedEditorTab = tab;
        tab.Buffer.Text = original.Replace("1", "42", StringComparison.Ordinal).ReplaceLineEndings("\n");
        Assert.True(tab.IsDirty);
        Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
        await vm.PreviewEditorSaveAsync(tab);
        Assert.Contains(tab.DiffRows, row => row.Contains("+    int Count = 42;", StringComparison.Ordinal));
        Assert.Equal(before, File.ReadAllBytes(file));
        var saving = vm.SaveEditorAsync(tab);
        await WaitForReview(vm);
        var review = Assert.IsType<ApprovalRequest>(vm.Pending);
        Assert.Equal(Risk.HighImpact, review.Action.Risk);
        Assert.Equal("editor.save", review.Action.Tool);
        Assert.Contains(tab.Prepared!.Diff.UnifiedText, review.Action.Details.ReviewPreview);
        Assert.True(vm.InEditor);
        Assert.True(vm.Decide(review, true));
        await saving;

        string expected = original.Replace("1", "42", StringComparison.Ordinal);
        Assert.Equal(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(expected)).ToArray(), File.ReadAllBytes(file));
        Assert.False(tab.IsDirty);
        Assert.Null(tab.Prepared);
        var change = Assert.Single(vm.ProjectChanges, item => item.ToolName == "editor.save");
        Assert.Equal(VerificationStage.FilesystemVerified, change.Stage);
        Assert.NotNull(change.RecoveryId);
        Assert.Empty(vm.SelectedThread.Messages);

        var recovery = vm.RestoreProjectChangeAsync(change);
        await WaitForReview(vm);
        Assert.True(vm.Decide(vm.Pending, true));
        await recovery;
        Assert.Equal(before, File.ReadAllBytes(file));
        await vm.CheckEditorDiskAsync(tab);
        Assert.True(tab.Conflict);
    });

    [Fact]
    public Task EditorRejectsAnExternalEditAfterReviewAndRetainsDraft() => OnDesktop(async () =>
    {
        using var store = new TempStoreFixture();
        using var project = new TempProjectFixture();
        string file = project.WriteFile("sample.txt", "original\n");
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: store.Open());
        Assert.True(vm.OpenProjectFolder(project.Root, writable: true));
        vm.Editor.Execute(null);
        var tab = Assert.IsType<EditorTab>(await vm.OpenEditorFileAsync("sample.txt"));
        tab.Buffer.Text = "my draft\n";
        await vm.PreviewEditorSaveAsync(tab);
        var saving = vm.SaveEditorAsync(tab);
        await WaitForReview(vm);
        File.WriteAllText(file, "from another editor\n");
        Assert.True(vm.Decide(vm.Pending, true));
        await saving;
        Assert.Equal("from another editor\n", File.ReadAllText(file));
        Assert.Equal("my draft\n", tab.Buffer.Text);
        Assert.True(tab.IsDirty && tab.Conflict);
        Assert.Null(tab.Prepared);
        Assert.Contains(vm.ProjectChanges, change => change.Stage == VerificationStage.Rejected || change.Stage == VerificationStage.Uncertain);

        await vm.CheckEditorDiskAsync(tab, reload: true);
        Assert.Equal("my draft\n", tab.Buffer.Text);
        await vm.CheckEditorDiskAsync(tab, reload: true, discard: true);
        Assert.Equal("from another editor\n", tab.Buffer.Text);
        Assert.False(tab.IsDirty || tab.Conflict);
    });

    [Fact]
    public Task DirtyDraftsRequireDiscardAndReadOnlyOrProtectedSourcesCannotBeSaved() => OnDesktop(async () =>
    {
        using var store = new TempStoreFixture();
        using var project = new TempProjectFixture();
        using var other = new TempProjectFixture();
        project.WriteFile("active.txt", "visible source");
        project.WriteFile("mixed.txt", "first\r\nsecond\nthird");
        project.WriteFile(@"AI_REFERENCES\private.txt", "excluded synthetic source");
        project.WriteFile("binary.txt", "\0binary");
        project.WriteFile("large.txt", new string('z', ProjectIndexer.MaxFileBytes + 1));
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: store.Open());
        Assert.True(vm.OpenProjectFolder(project.Root, writable: false));
        var tab = Assert.IsType<EditorTab>(await vm.OpenEditorFileAsync("active.txt"));
        Assert.False(vm.CanWriteEditor);
        var foreignGrant = AuthorizedWorkspace.Open(project.Root, writable: true);
        Assert.Throws<RejectedRequest>(() => new ProjectEditorSave(foreignGrant,
            new RecoveryJournal(store.Root), tab.Original, "other"));
        Assert.Null(await vm.OpenEditorFileAsync(@"AI_REFERENCES\private.txt"));
        Assert.Null(await vm.OpenEditorFileAsync(@"..\outside.txt"));
        Assert.Null(await vm.OpenEditorFileAsync("binary.txt"));
        Assert.Null(await vm.OpenEditorFileAsync("large.txt"));
        var mixed = Assert.IsType<EditorTab>(await vm.OpenEditorFileAsync("mixed.txt"));
        Assert.False(mixed.Original.CanEditFormat);

        Assert.True(vm.OpenProjectFolder(project.Root, writable: true));
        tab = Assert.IsType<EditorTab>(await vm.OpenEditorFileAsync("active.txt"));
        tab.Buffer.Text = "unsaved";
        vm.CloseEditorTab(tab, discard: false);
        Assert.Contains(tab, vm.EditorTabs);
        Assert.False(vm.OpenProjectFolder(other.Root, writable: true));
        var conversation = vm.SelectedThread;
        vm.NewThread();
        Assert.Same(conversation, vm.SelectedThread);
        vm.CloseEditorTab(tab, discard: true);
        Assert.True(vm.OpenProjectFolder(other.Root, writable: false));
        Assert.Empty(vm.EditorTabs);
        Assert.Equal("visible source", File.ReadAllText(Path.Combine(project.Root, "active.txt")));
    });

    [Fact]
    public Task TypedCommandsReviewLocalReadsCancelAndRenderStructuredOutput() => OnDesktop(async () =>
    {
        using var store = new TempStoreFixture();
        using var project = new TempProjectFixture();
        project.WriteFile(@"src\one.cs", "class First { }\n// shared label\n");
        project.WriteFile(@"src\two.cs", "// shared label\nclass Second { }\n");
        project.WriteFile("package.json", """{"name":"sample"}""");
        project.WriteFile("invalid.json", "{");
        project.WriteFile(@"AI_REFERENCES\shadow.cs", "// shared label");
        RunGit(project.Root, "init", "--quiet");
        RunGit(project.Root, "add", "src/one.cs");
        RunGit(project.Root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.test", "commit", "--quiet", "-m", "Synthetic baseline");
        project.WriteFile(@"src\one.cs", "class First { }\n// shared label changed\n");
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: store.Open());
        Assert.True(await vm.OpenProjectFolderAsync(project.Root, writable: false));
        Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
        vm.Editor.Execute(null);

        vm.CliInput = "search shared label";
        var search = vm.RunProjectCliAsync();
        await WaitForReview(vm);
        Assert.Contains("nothing is sent to a model", vm.Pending!.Action.Details.ReviewPreview);
        Assert.True(vm.Decide(vm.Pending, true));
        await search;
        string matches = vm.SelectedCliEntry!.Output;
        Assert.Contains(@"src\one.cs:2", matches);
        Assert.Contains(@"src\two.cs:1", matches);
        Assert.DoesNotContain("shadow", matches);

        vm.CliInput = "git-status";
        await vm.RunProjectCliAsync();
        Assert.Contains("Verified", vm.SelectedCliEntry!.Label);
        Assert.Contains("branch", vm.SelectedCliEntry.Output, StringComparison.OrdinalIgnoreCase);

        vm.CliInput = "git-diff src/one.cs";
        var diff = vm.RunProjectCliAsync();
        await WaitForReview(vm);
        Assert.True(vm.Decide(vm.Pending, true));
        await diff;
        Assert.Contains("+// shared label changed", vm.SelectedCliEntry!.Output);

        vm.CliInput = "validate package.json";
        await vm.RunProjectCliAsync();
        Assert.Contains("Verified", vm.SelectedCliEntry!.Label);
        vm.CliInput = "validate invalid.json";
        await vm.RunProjectCliAsync();
        Assert.DoesNotContain("Verified", vm.SelectedCliEntry!.Label);

        vm.CliInput = "git-diff";
        var pending = vm.RunProjectCliAsync();
        await WaitForReview(vm);
        var canceled = vm.Pending;
        vm.CancelCurrent();
        await pending;
        Assert.False(vm.Decide(canceled, true));
        Assert.Contains("Cancelled", vm.SelectedCliEntry!.Label);
        int count = vm.CliHistory.Count;
        vm.CliInput = "powershell Get-ChildItem";
        await vm.RunProjectCliAsync();
        vm.CliInput = @"validate AI_REFERENCES\shadow.cs";
        await vm.RunProjectCliAsync();
        Assert.Equal(count, vm.CliHistory.Count);
        Assert.Empty(vm.SelectedThread.Messages);
    });

    [Fact]
    public Task EditorUsesExistingWorkAndKeepsSelectedContextLocalUntilOptIn() => OnDesktop(async () =>
    {
        using var store = new TempStoreFixture();
        using var project = new TempProjectFixture();
        project.WriteFile("code.cs", "class First {}\nclass Second {}\nclass Third {}\n");
        int calls = 0;
        var provider = new AgentFixture((request, _) =>
        {
            calls++;
            Assert.Contains(request.Tools, tool => tool.Name == "project.patch");
            Assert.DoesNotContain(request.Tools, tool => tool.Name is "editor.save" or "terminal.run" or "screen.observe");
            Assert.DoesNotContain("class Second", request.Objective);
            return Task.FromResult(new AgentReply("Offline coding objective.", []));
        });
        await using var vm = CreateAgentDesktop(provider, store.Open());
        Assert.True(await vm.OpenProjectFolderAsync(project.Root, writable: true));
        vm.Editor.Execute(null);
        var tab = Assert.IsType<EditorTab>(await vm.OpenEditorFileAsync("code.cs"));
        vm.SelectEditorContext(tab, 2, 2);
        await vm.RefreshProjectWorkspaceAsync();
        var item = Assert.Single(vm.ProjectContextSelections, selection => selection.IsSelected);
        Assert.Equal((2, 2), (item.StartLine, item.EndLine));
        Assert.False(vm.IncludeProjectContext);
        Assert.False(vm.ComputerUseEnabled);
        vm.Work.Execute(null);
        Assert.True(vm.InWorkMode);
        Assert.False(vm.WorkBarAvailable);
        vm.Input = "Review how the project types are organized.";
        await vm.SubmitComposerAsync();
        Assert.Equal(1, calls);
    });

    [Fact]
    public Task LargeSyntheticProjectKeepsTypedInspectionAndSourceReadsBounded() => OnDesktop(async () =>
    {
        using var project = new TempProjectFixture();
        for (int index = 0; index < 320; index++)
            project.WriteFile($@"lib{index % 16}\source{index}.cs", new string('x', 1024));
        project.WriteFile("last.cs", "// bounded marker\n" + new string(' ', 192 * 1024));
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
        var timer = Stopwatch.StartNew();
        Assert.True(await vm.OpenProjectFolderAsync(project.Root, writable: false));
        long load = timer.ElapsedMilliseconds;
        Assert.Equal(321, vm.ProjectFiles.Count);
        timer.Restart();
        vm.ProjectSearchQuery = "bounded marker";
        await vm.SearchProjectTextAsync();
        long search = timer.ElapsedMilliseconds;
        Assert.Single(vm.ProjectSearchResults);
        timer.Restart();
        var tab = Assert.IsType<EditorTab>(await vm.OpenEditorFileAsync("last.cs"));
        Assert.InRange(tab.Original.Bytes, 192 * 1024, ProjectIndexer.MaxFileBytes);
        Console.WriteLine($"18D.1 synthetic 321-file project: open/index + Git probe {load} ms, bounded search {search} ms, 192 KiB source open {timer.ElapsedMilliseconds} ms.");
    });

    internal static async Task VerifyEditorRenderingAsync(string? captureDirectory)
    {
        using var store = new TempStoreFixture();
        using var project = new TempProjectFixture();
        project.WriteFile(@"src\Speed.cs", "namespace Fixture;\n\npublic sealed class Speed\n{\n    public int Limit => 25;\n}\n");
        project.WriteFile("README.md", "# Synthetic editor layout fixture\n");
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: store.Open());
        Assert.True(await vm.OpenProjectFolderAsync(project.Root, writable: true));
        vm.Editor.Execute(null);
        var tab = Assert.IsType<EditorTab>(await vm.OpenEditorFileAsync(@"src\Speed.cs"));
        tab.Buffer.Text = tab.Buffer.Text.Replace("25", "42", StringComparison.Ordinal);
        await vm.PreviewEditorSaveAsync(tab);
        using var capture = new CaptureWindowScope(new MainWindow(vm) { Width = 1140, Height = 740, WindowStartupLocation = WindowStartupLocation.CenterScreen });
        var window = capture.Window;
        window.Show();
        try
        {
            var panel = Assert.IsType<EditorView>(window.FindName("EditorPanel"));
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            var source = Assert.IsType<ICSharpCode.AvalonEdit.TextEditor>(panel.FindName("Source"));
            Assert.True(source.IsVisible && source.ActualWidth > 250 && source.ActualHeight > 85);
            Assert.True(source.ShowLineNumbers);
            if (!SystemParameters.HighContrast) Assert.NotNull(source.SyntaxHighlighting);
            Assert.Same(tab.Buffer, source.Document);
            Assert.True(Assert.IsType<Button>(panel.FindName("SaveButton")).IsEnabled);
            Render("editor");

            var saving = vm.SaveEditorAsync(tab);
            await WaitForReview(vm);
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Assert.Contains("+    public int Limit => 42;", vm.Inspected!.Proposal);
            Render("review");
            vm.CancelCurrent();
            await saving;
            Assert.True(tab.IsDirty);

            var workspaceTabs = Assert.IsType<TabControl>(panel.FindName("WorkspaceTabs"));
            workspaceTabs.SelectedIndex = 1;
            Assert.True(vm.SelectMode(PermissionMode.ApproveForMe, () => true));
            vm.CliInput = "overview";
            await vm.RunProjectCliAsync();
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Assert.Contains("indexedFileCount", vm.SelectedCliEntry!.Output);
            Assert.True(Assert.IsType<TextBox>(panel.FindName("CliCommandInput")).IsVisible);
            Render("cli");
        }
        finally { vm.CloseEditorTab(tab, discard: true); }

        void Render(string name)
        {
            if (string.IsNullOrWhiteSpace(captureDirectory)) return;
            Directory.CreateDirectory(captureDirectory);
            var root = (FrameworkElement)window.Content;
            var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(captureDirectory, name + ".png"));
            encoder.Save(output);
        }
    }
}
