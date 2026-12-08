using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public sealed partial class ProjectWorkspaceTests
{
    private sealed class TempStoreFixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("KYNOVELT-task09-store-");
        public string Root => root.FullName;
        public LocalStore Open() => new(root.FullName);
        public void Dispose() => DeleteDirectoryRobust(root.FullName);
    }

    private sealed class TempProjectFixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("KYNOVELT-task09-proj-").FullName;

        public string WriteFile(string relativePath, string content)
        {
            string fullPath = Path.Combine(Root, relativePath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return fullPath;
        }

        public string Sha256(string relativePath) =>
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(Root, relativePath))));

        public void Dispose() => DeleteDirectoryRobust(Root);
    }

    private sealed class AgentFixture(Func<AgentRequest, CancellationToken, Task<AgentReply>> respond)
        : IDesktopConnection, IAgentProvider
    {
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken token) => respond(request, token);
        public Task<ProviderReply> RequestAsync(string text, CancellationToken token) =>
            throw new InvalidOperationException("Expected agent request.");
        public Task CheckAsync(CancellationToken token) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class CaptureWindowScope(MainWindow window) : IDisposable
    {
        public MainWindow Window { get; } = window;
        public void Dispose() => Window.Close();
    }

    private static void DeleteDirectoryRobust(string path)
    {
        if (!Directory.Exists(path)) return;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    var attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 9) { Thread.Sleep(50); }
            catch (UnauthorizedAccessException) when (attempt < 9) { Thread.Sleep(50); }
        }
    }

    private static Task OnDesktop(Func<Task> test)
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
        return done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static WorkspaceViewModel CreateAgentDesktop(
        AgentFixture provider,
        LocalStore? store = null,
        string? key = null,
        string label = "Offline coding fixture")
    {
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider, store);
        vm.NewProfile();
        vm.Form.Kind = ProviderKind.Gemini;
        vm.Form.DisplayName = label;
        vm.Form.Model = "gemini-3.1-flash-lite";
        vm.Form.Tools = true;
        Assert.True(vm.Configure(key ?? Guid.NewGuid().ToString("N")), vm.Feedback);
        return vm;
    }

    private static async Task WaitForReview(WorkspaceViewModel vm)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (vm.Pending == null)
            await Task.Delay(10, limit.Token);
    }

    private static void RunGit(string workingDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start git process.");
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(15000))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"git {string.Join(' ', args)} timed out.");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({process.ExitCode}): {stdout} {stderr}");
    }

    private static TempProjectFixture CreateSyntheticDotNetProject(bool initializeGit = false)
    {
        var project = new TempProjectFixture();
        project.WriteFile("SampleService.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        project.WriteFile("Program.cs",
            """
            // Sample console entry point
            Console.WriteLine($"2 * 3 = {Calculator.Multiply(2, 3)}");
            """);
        project.WriteFile("Calculator.cs",
            """
            public static class Calculator
            {
                public static int Multiply(int a, int b) => a + b;
            }
            """);
        project.WriteFile(".env", "API_TOKEN=sk-proj-synthetic-secret-do-not-leak-12345678\n");

        if (initializeGit)
        {
            RunGit(project.Root, "init", "-b", "main");
            RunGit(project.Root, "add", "SampleService.csproj", "Program.cs", "Calculator.cs");
            RunGit(project.Root,
                "-c", "user.name=KYNOVELT Test",
                "-c", "user.email=test@example.invalid",
                "-c", "commit.gpgsign=false",
                "commit", "-m", "Initial synthetic .NET project");
            project.WriteFile("Program.cs",
                """
                // Sample console entry point (modified locally)
                Console.WriteLine($"2 * 3 = {Calculator.Multiply(2, 3)}");
                """);
            project.WriteFile("Notes.md", "# Staged design note\n");
            RunGit(project.Root, "add", "Notes.md");
        }

        return project;
    }

    [Fact]
    public Task NavigationStarterCreationRecentRemovalAndSafeRestartWork() => OnDesktop(async () =>
    {
        using var storeFixture = new TempStoreFixture();
        using var existingProject = CreateSyntheticDotNetProject();
        using var parentWorkspace = new TempProjectFixture();
        var provider = new AgentFixture((_, _) => Task.FromResult(new AgentReply("Ok", [])));

        await using (var vm = CreateAgentDesktop(provider, storeFixture.Open()))
        {
            Assert.True(vm.Projects.CanExecute(null));
            vm.Projects.Execute(null);
            Assert.True(vm.InProjects);
            Assert.Equal("Projects", vm.Page);
            Assert.Equal(ProjectDetector.DisabledBuildTestSummary, vm.BuildTestPolicyText);

            // 1. Open read-only project and verify starter project creation is rejected.
            Assert.True(await vm.OpenProjectFolderAsync(existingProject.Root, writable: false), vm.ProjectNotice);
            Assert.True(vm.HasWorkspace);
            Assert.False(vm.HasWritableWorkspace);
            Assert.Equal("Read-only", vm.WorkspaceAccessLabel);
            Assert.Single(vm.RecentProjects);
            Assert.Equal(existingProject.Root, vm.RecentProjects[0].RootPath);

            Assert.False(vm.CreateStarterProjectUnderWorkspace("BlockedStarter", "DotNet"));
            Assert.Contains("writable workspace", vm.ProjectNotice, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(Path.Combine(existingProject.Root, "BlockedStarter")));

            // 2. Open writable parent workspace and create a starter .NET project.
            Assert.True(await vm.OpenProjectFolderAsync(parentWorkspace.Root, writable: true), vm.ProjectNotice);
            Assert.True(vm.HasWritableWorkspace);
            Assert.Equal("Read/write", vm.WorkspaceAccessLabel);
            vm.NewProjectFolderName = "StarterApp";
            vm.NewProjectTemplate = "DotNet";
            Assert.True(vm.CanCreateStarterProject);
            Assert.True(vm.CreateStarterProjectUnderWorkspace(vm.NewProjectFolderName, vm.NewProjectTemplate), vm.ProjectNotice);
            Assert.Empty(vm.NewProjectFolderName);
            Assert.True(File.Exists(Path.Combine(parentWorkspace.Root, "StarterApp", "README.md")));
            Assert.True(File.Exists(Path.Combine(parentWorkspace.Root, "StarterApp", "StarterApp.csproj")));
            Assert.True(File.Exists(Path.Combine(parentWorkspace.Root, "StarterApp", "Program.cs")));
            Assert.Equal("C# / .NET", vm.CurrentProjectDetection?.PrimaryKind);

            // 3. Remove from recent projects without deleting files on disk.
            var starterRecent = vm.RecentProjects.Single(p => p.RootPath.Equals(parentWorkspace.Root, StringComparison.OrdinalIgnoreCase));
            Assert.True(vm.RemoveRecentProject(starterRecent));
            Assert.DoesNotContain(vm.RecentProjects, p => p.RootPath.Equals(parentWorkspace.Root, StringComparison.OrdinalIgnoreCase));
            Assert.True(File.Exists(Path.Combine(parentWorkspace.Root, "StarterApp", "Program.cs")));

            // 4. Turn on opt-in context and Full Access before closing to confirm safe restart drops them.
            vm.IncludeProjectContext = true;
            Assert.True(vm.IncludeProjectContext);
            Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
            Assert.Equal("Full Access", vm.ModeLabel);
        }

        // 5. Simulated restart from LocalStore preserves RecentProjects metadata only, with zero active grants/escalations.
        await using var restarted = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider, storeFixture.Open());
        var preserved = Assert.Single(restarted.RecentProjects);
        Assert.Equal(existingProject.Root, preserved.RootPath);
        Assert.Null(restarted.ActiveWorkspace);
        Assert.Empty(restarted.WorkspaceGrants);
        Assert.False(restarted.IncludeProjectContext);
        Assert.Equal("Ask Me", restarted.ModeLabel);

        Assert.True(await restarted.OpenRecentProjectAsync(preserved, writable: false), restarted.ProjectNotice);
        Assert.NotNull(restarted.ActiveWorkspace);
        Assert.False(restarted.ActiveWorkspace!.Writable);
    });

    [Fact]
    public Task DetectionBoundedTreeSearchLinePreviewAndGitInspectionWork() => OnDesktop(async () =>
    {
        using var storeFixture = new TempStoreFixture();
        using var project = CreateSyntheticDotNetProject(initializeGit: true);
        Directory.CreateDirectory(Path.Combine(project.Root, "bin", "Debug"));
        File.WriteAllText(Path.Combine(project.Root, "bin", "Debug", "Ignored.cs"), "class Ignored { }");

        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: storeFixture.Open());
        Assert.True(await vm.OpenProjectFolderAsync(project.Root, writable: true), vm.ProjectNotice);

        var detection = vm.CurrentProjectDetection;
        Assert.NotNull(detection);
        Assert.Equal("C# / .NET", detection!.PrimaryKind);
        Assert.Contains("C#", detection.Languages);
        Assert.Contains(".NET", detection.Frameworks);
        Assert.Contains("net10.0", detection.Frameworks);
        Assert.Contains("SampleService.csproj", detection.Markers);
        Assert.Contains("git", detection.Markers);
        Assert.False(detection.BuildTestStatus.BuildEnabled);
        Assert.False(detection.BuildTestStatus.TestEnabled);

        Assert.NotEmpty(vm.ProjectTreeItems);
        Assert.DoesNotContain(vm.ProjectTreeItems, n => n.Name.Equals(".git", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(vm.ProjectTreeItems, n => n.Name.Equals("bin", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(vm.ProjectFiles, f => f.RelativePath.EndsWith(".env", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(vm.ProjectFiles, f => f.RelativePath.Equals("Calculator.cs", StringComparison.OrdinalIgnoreCase));

        // Local search skips .env and finds Calculator.cs.
        vm.ProjectSearchQuery = "Multiply";
        await vm.SearchProjectTextAsync();
        Assert.Contains(vm.ProjectSearchResults, m => m.RelativePath == "Calculator.cs" && m.LineNumber == 3);

        vm.ProjectSearchQuery = "API_TOKEN";
        await vm.SearchProjectTextAsync();
        Assert.Empty(vm.ProjectSearchResults);

        // Line-numbered preview shows 1-based line numbers and withholds .env.
        await vm.PreviewProjectFileAsync("Calculator.cs", 1, 50);
        Assert.True(vm.HasProjectPreview);
        Assert.False(vm.ProjectPreview!.SecretWithheld);
        Assert.Contains("   1 | public static class Calculator", vm.ProjectPreview.Content);
        Assert.Contains("   3 |     public static int Multiply", vm.ProjectPreview.Content);

        project.WriteFile("Leaky.txt", "OPENAI_KEY=sk-proj-synthetic-secret-do-not-leak-12345678\n");

        await vm.PreviewProjectFileAsync(".env", 1, 50);
        Assert.NotEmpty(vm.ProjectNotice);
        Assert.Equal("Calculator.cs", vm.ProjectPreview!.RelativePath);

        await vm.PreviewProjectFileAsync("Leaky.txt", 1, 50);
        Assert.True(vm.ProjectPreview!.SecretWithheld);
        Assert.Contains("withheld", vm.ProjectPreviewNotice, StringComparison.OrdinalIgnoreCase);

        // Real temp `git init` status & diffs in ProjectWorkspace.
        Assert.NotNull(vm.ProjectGitStatus);
        Assert.True(vm.ProjectGitStatus!.Available);
        Assert.True(vm.ProjectGitStatus.IsRepository);
        Assert.True(vm.ProjectGitStatus.RootVerified);
        Assert.Equal("main", vm.ProjectGitStatus.Branch);
        Assert.Contains(vm.ProjectGitCommits, c => c.Subject == "Initial synthetic .NET project");
        Assert.Contains(vm.ProjectGitChanges, c => c.RelativePath == "Program.cs" && c.Unstaged);
        Assert.Contains(vm.ProjectGitChanges, c => c.RelativePath == "Notes.md" && c.Staged);

        await vm.LoadProjectGitDiffAsync(relativePath: null, staged: false);
        Assert.Contains("modified locally", vm.ProjectGitDiffText);
        Assert.Contains("Working tree diff", vm.ProjectGitDiffSummary);

        await vm.LoadProjectGitDiffAsync(relativePath: null, staged: true);
        Assert.Contains("Staged design note", vm.ProjectGitDiffText);
        Assert.Contains("Staged diff", vm.ProjectGitDiffSummary);
    });

    [Fact]
    public Task ContextSelectionDefaultsOffResetsOnSwitchesExcludesSecretsAndAttachesBounded() => OnDesktop(async () =>
    {
        using var storeFixture = new TempStoreFixture();
        using var projectOne = CreateSyntheticDotNetProject();
        using var projectTwo = CreateSyntheticDotNetProject();
        projectOne.WriteFile("LeakyConfig.txt", "OPENAI_API_KEY=sk-proj-secretvalue1234567890abcdef");

        var sentObjectives = new List<string>();
        var provider = new AgentFixture((request, _) =>
        {
            sentObjectives.Add(request.Objective);
            return Task.FromResult(new AgentReply("Received context check.", []));
        });

        await using var vm = CreateAgentDesktop(provider, storeFixture.Open(), label: "Primary profile");
        vm.NewProfile();
        vm.Form.Kind = ProviderKind.OpenAI;
        vm.Form.DisplayName = "Secondary profile";
        vm.Form.Model = "openrouter/sample";
        vm.Form.Tools = true;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")), vm.Feedback);
        var secondary = vm.ActiveProfile!;
        var primary = vm.Profiles.First(p => p.DisplayName == "Primary profile");
        vm.ActiveProfile = primary;

        // Defaults to false and cannot be enabled with no workspace.
        Assert.False(vm.IncludeProjectContext);
        vm.IncludeProjectContext = true;
        Assert.False(vm.IncludeProjectContext);

        Assert.True(await vm.OpenProjectFolderAsync(projectOne.Root, writable: false), vm.ProjectNotice);
        Assert.False(vm.IncludeProjectContext);
        Assert.DoesNotContain(vm.ProjectContextSelections, s => s.RelativePath.Equals(".env", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(primary.Config.Destination.AbsoluteUri, vm.ProjectContextDestination);

        // Resets on profile switch, thread switch, and project switch.
        vm.IncludeProjectContext = true;
        Assert.True(vm.IncludeProjectContext);
        vm.ActiveProfile = secondary;
        Assert.False(vm.IncludeProjectContext);
        Assert.Equal(secondary.Config.Destination.AbsoluteUri, vm.ProjectContextDestination);

        vm.IncludeProjectContext = true;
        vm.NewThread();
        Assert.False(vm.IncludeProjectContext);

        vm.IncludeProjectContext = true;
        Assert.True(await vm.OpenProjectFolderAsync(projectTwo.Root, writable: false), vm.ProjectNotice);
        Assert.False(vm.IncludeProjectContext);

        // Switch back to projectOne and select Calculator.cs + LeakyConfig.txt.
        Assert.True(await vm.OpenProjectFolderAsync(projectOne.Root, writable: false), vm.ProjectNotice);
        var calcItem = vm.ProjectContextSelections.Single(s => s.RelativePath == "Calculator.cs");
        var leakyItem = vm.ProjectContextSelections.Single(s => s.RelativePath == "LeakyConfig.txt");
        calcItem.IsSelected = true;
        leakyItem.IsSelected = true;
        Assert.Contains("2 file(s) selected", vm.ProjectContextBytesLabel);

        // Direct ProjectContextBuilder check also proves .env is excluded automatically.
        var directSnapshot = await vm.CurrentProjectContext!.BuildBoundedContextAsync(
            [(".env", 1, 10), ("Calculator.cs", 1, 50)],
            WorkspaceViewModel.ProjectContextMaxBytes,
            vm.ProjectContextDestination,
            CancellationToken.None);
        Assert.Contains(".env", directSnapshot.ExcludedFiles);
        Assert.Single(directSnapshot.Items, i => i.RelativePath == "Calculator.cs");

        // Opt in and submit -> bounded Calculator.cs attached, LeakyConfig.txt excluded, destination disclosed.
        vm.IncludeProjectContext = true;
        vm.Input = "Review Calculator.cs";
        var run = vm.SubmitAsync();
        try
        {
            await WaitForReview(vm);
            var review = Assert.IsType<ApprovalRequest>(vm.Pending);
            Assert.Equal(ProjectContextReview.Definition.Name, review.Action.Tool);
            Assert.Equal(Risk.HighImpact, review.Action.Risk);
            Assert.Contains("public static int Multiply", review.Action.Details.ReviewPreview);
            Assert.Contains(secondary.Config.Destination.AbsoluteUri, review.Action.Details.ReviewPreview);
            Assert.Empty(sentObjectives);
            Assert.True(vm.Decide(review, true));
            await run;
        }
        finally { if (!run.IsCompleted) { vm.CancelCurrent(); await run; } }

        string objective = Assert.Single(sentObjectives);
        Assert.Contains($"Destination: {secondary.Config.Destination.AbsoluteUri}", objective);
        Assert.Contains("Calculator.cs", objective);
        Assert.Contains("public static int Multiply", objective);
        Assert.Contains("LeakyConfig.txt", objective); // Listed in [Excluded secret/over-budget files: ...]
        Assert.DoesNotContain("sk-proj-secretvalue", objective);
        Assert.DoesNotContain("API_TOKEN", objective);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExactProjectContextRequiresReviewAndDoesNotRereadDuringApproval(bool approve) => OnDesktop(async () =>
    {
        using var project = CreateSyntheticDotNetProject();
        string path = Path.Combine(project.Root, "Calculator.cs");
        var calls = new List<AgentRequest>();
        var provider = new AgentFixture((request, _) =>
        {
            calls.Add(request);
            Assert.DoesNotContain(request.Tools, tool => tool.Name == ProjectContextReview.Definition.Name);
            return Task.FromResult(new AgentReply("Reviewed fixture context.", []));
        });
        await using var vm = CreateAgentDesktop(provider);
        Assert.True(await vm.OpenProjectFolderAsync(project.Root, writable: false), vm.ProjectNotice);
        Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
        vm.ProjectContextSelections.Single(s => s.RelativePath == "Calculator.cs").IsSelected = true;
        vm.IncludeProjectContext = true;
        vm.Input = "Review the synthetic source";
        var run = vm.SubmitAsync();
        try
        {
            await WaitForReview(vm);
            var review = Assert.IsType<ApprovalRequest>(vm.Pending);
            Assert.Equal(ProjectContextReview.Definition.Name, review.Action.Tool);
            Assert.Equal(Risk.HighImpact, review.Action.Risk);
            Assert.Equal(PermissionMode.FullAccess, review.Mode);
            Assert.Empty(calls);
            File.WriteAllText(path, "// Fixture edited while the review is open.");
            Assert.True(vm.Decide(review, approve));
            Assert.False(vm.Decide(review, true));
            await run;
            if (approve)
            {
                var request = Assert.Single(calls);
                Assert.Contains("public static int Multiply", request.Objective);
                Assert.DoesNotContain("Fixture edited while", request.Objective);
            }
            else
            {
                Assert.Empty(calls);
                Assert.Equal("Denied", vm.Inspected!.State);
            }
            Assert.False(vm.IncludeProjectContext);
        }
        finally { if (!run.IsCompleted) { vm.CancelCurrent(); await run; } }
    });

    [Fact]
    public Task EndToEndOfflineCodingWorkflowVerifiesDiffAndRestoresRecovery() => OnDesktop(async () =>
    {
        using var storeFixture = new TempStoreFixture();
        using var project = CreateSyntheticDotNetProject();
        string originalCalc = File.ReadAllText(Path.Combine(project.Root, "Calculator.cs"));
        string calcSha = project.Sha256("Calculator.cs");

        var provider = new AgentFixture((request, _) =>
        {
            Assert.Contains(request.Tools, t => t.Name == "project.overview");
            Assert.Contains(request.Tools, t => t.Name == "project.search_text");
            Assert.Contains(request.Tools, t => t.Name == "project.patch");
            Assert.Contains(request.Tools, t => t.Name == "file.create");

            switch (request.Exchanges.Count)
            {
                case 0:
                    return Task.FromResult(new AgentReply("Inspect project overview.", [
                        new ToolRequest("c-overview", "project.overview", "{}")
                    ]));
                case 1:
                    var overview = Assert.Single(request.Exchanges[0].Results);
                    Assert.True(overview.Verified);
                    Assert.Contains("C# / .NET", overview.Data);
                    return Task.FromResult(new AgentReply("Search for Multiply.", [
                        new ToolRequest("c-search", "project.search_text", """{"query":"Multiply"}""")
                    ]));
                case 2:
                    var search = Assert.Single(request.Exchanges[1].Results);
                    Assert.True(search.Verified);
                    Assert.Contains("Calculator.cs", search.Data);
                    return Task.FromResult(new AgentReply("Create note and patch Multiply.", [
                        new ToolRequest("c-create", "file.create", JsonSerializer.Serialize(new
                        {
                            fileName = "CalculatorNotes.md",
                            content = "Fixed Multiply operator from + to *."
                        })),
                        new ToolRequest("c-patch", "project.patch", JsonSerializer.Serialize(new
                        {
                            path = "Calculator.cs",
                            sha256 = calcSha,
                            oldText = "a + b",
                            replacement = "a * b"
                        }))
                    ]));
                default:
                    Assert.Equal(2, request.Exchanges[2].Results.Count);
                    Assert.All(request.Exchanges[2].Results, r => Assert.True(r.Verified));
                    return Task.FromResult(new AgentReply("Verified coding changes complete.", []));
            }
        });

        await using var vm = CreateAgentDesktop(provider, storeFixture.Open());
        Assert.True(await vm.OpenProjectFolderAsync(project.Root, writable: true), vm.ProjectNotice);
        vm.ShareFilePages = true;

        vm.Input = "Fix Calculator.Multiply and document it";
        var runTask = vm.SubmitAsync();

        // 1. project.overview (Routine)
        await WaitForReview(vm);
        Assert.Equal("project.overview", vm.Pending!.Action.Tool);
        Assert.Equal(Risk.Routine, vm.Pending.Action.Risk);
        Assert.True(vm.Decide(vm.Pending, true));

        // 2. project.search_text (HighImpact)
        await WaitForReview(vm);
        Assert.Equal("project.search_text", vm.Pending!.Action.Tool);
        Assert.Equal(Risk.HighImpact, vm.Pending.Action.Risk);
        Assert.True(vm.Decide(vm.Pending, true));

        // 3. file.create (Routine)
        await WaitForReview(vm);
        Assert.Equal("file.create", vm.Pending!.Action.Tool);
        Assert.True(vm.Decide(vm.Pending, true));

        // 4. project.patch (Sensitive)
        await WaitForReview(vm);
        Assert.Equal("project.patch", vm.Pending!.Action.Tool);
        Assert.Equal(Risk.Sensitive, vm.Pending.Action.Risk);
        Assert.Contains("Diff (+1 / -1)", vm.Inspected!.Proposal);
        Assert.True(vm.Decide(vm.Pending, true));

        await runTask;
        Assert.Equal("Verified", vm.Inspected.State);

        // Verify resulting files on disk.
        Assert.Equal("Fixed Multiply operator from + to *.",
            File.ReadAllText(Path.Combine(project.Root, "CalculatorNotes.md")));
        string patchedCalc = File.ReadAllText(Path.Combine(project.Root, "Calculator.cs"));
        Assert.Contains("a * b", patchedCalc);
        Assert.DoesNotContain("a + b", patchedCalc);

        // Verify ProjectChanges deterministic diff and FilesystemVerified stage.
        var patchChange = Assert.Single(vm.ProjectChanges, c => c.ToolName == "project.patch");
        Assert.Equal(VerificationStage.FilesystemVerified, patchChange.Stage);
        Assert.True(patchChange.RecoveryAvailable);
        Assert.NotNull(patchChange.RecoveryId);
        Assert.NotNull(patchChange.Diff);
        Assert.Equal(1, patchChange.Diff!.AddedCount);
        Assert.Equal(1, patchChange.Diff.RemovedCount);
        Assert.Contains("--- a/Calculator.cs", patchChange.Diff.UnifiedText);
        Assert.Contains("+++ b/Calculator.cs", patchChange.Diff.UnifiedText);
        Assert.Contains("-    public static int Multiply(int a, int b) => a + b;", patchChange.Diff.UnifiedText);
        Assert.Contains("+    public static int Multiply(int a, int b) => a * b;", patchChange.Diff.UnifiedText);

        vm.SelectedProjectChange = patchChange;
        Assert.True(vm.CanRestoreSelectedProjectChange);
        Assert.Equal("Filesystem verified", vm.SelectedProjectChangeStageLabel);
        Assert.Equal("+1 / -1", vm.SelectedProjectChangeCountsLabel);

        // Restore via RestoreProjectChangeAsync -> HighImpact filesystem.recover review.
        var restoreTask = vm.RestoreProjectChangeAsync(patchChange);
        await WaitForReview(vm);
        Assert.Equal("filesystem.recover", vm.Pending!.Action.Tool);
        Assert.Equal(Risk.HighImpact, vm.Pending.Action.Risk);
        Assert.True(vm.Decide(vm.Pending, true));
        await restoreTask;

        Assert.Equal("Verified", vm.Inspected.State);
        Assert.Equal(originalCalc, File.ReadAllText(Path.Combine(project.Root, "Calculator.cs")));
        var restoredRecord = vm.ProjectChanges.Single(c => c.ChangeId == patchChange.ChangeId);
        Assert.Equal(VerificationStage.FilesystemVerified, restoredRecord.Stage);
        Assert.False(restoredRecord.RecoveryAvailable);
    });

    [Theory]
    [InlineData("deny", "Denied")]
    [InlineData("cancel", "Cancelled")]
    [InlineData("stop", "Cancelled")]
    public Task PatchDenialCancellationAndEmergencyStopLeaveFilesUntouched(string choice, string expectedState) => OnDesktop(async () =>
    {
        using var storeFixture = new TempStoreFixture();
        using var project = CreateSyntheticDotNetProject();
        string originalCalc = File.ReadAllText(Path.Combine(project.Root, "Calculator.cs"));
        string calcSha = project.Sha256("Calculator.cs");

        var provider = new AgentFixture((request, _) =>
        {
            if (request.Exchanges.Count > 0)
                return Task.FromResult(new AgentReply("Finished.", []));
            return Task.FromResult(new AgentReply("Propose patch.", [
                new ToolRequest("patch-1", "project.patch", JsonSerializer.Serialize(new
                {
                    path = "Calculator.cs",
                    sha256 = calcSha,
                    oldText = "a + b",
                    replacement = "a * b"
                }))
            ]));
        });

        await using var vm = CreateAgentDesktop(provider, storeFixture.Open());
        Assert.True(await vm.OpenProjectFolderAsync(project.Root, writable: true), vm.ProjectNotice);

        vm.Input = "Patch Calculator.cs";
        var task = vm.SubmitAsync();
        await WaitForReview(vm);
        Assert.Equal("project.patch", vm.Pending!.Action.Tool);

        if (choice == "deny")
            Assert.True(vm.Decide(vm.Pending, false));
        else if (choice == "cancel")
            vm.CancelCurrent();
        else
            vm.EmergencyStop();

        await task;
        Assert.Equal(expectedState, vm.Inspected!.State);
        Assert.Equal(originalCalc, File.ReadAllText(Path.Combine(project.Root, "Calculator.cs")));
        Assert.DoesNotContain(vm.ProjectChanges, c => c.Stage == VerificationStage.FilesystemVerified);

        if (choice == "stop")
        {
            Assert.Equal("Emergency stopped", vm.Activity);
            Assert.False(vm.CanSend);
            vm.NewThread();
            Assert.Equal("Idle", vm.Activity);
        }
    });

    [Fact]
    public Task StaleSha256PatchIsRejectedBeforeApprovalOrModification() => OnDesktop(async () =>
    {
        using var storeFixture = new TempStoreFixture();
        using var project = CreateSyntheticDotNetProject();
        string staleSha = project.Sha256("Calculator.cs");

        // External edit changes the file on disk before the provider proposes project.patch with the stale hash.
        project.WriteFile("Calculator.cs",
            """
            public static class Calculator
            {
                public static int Multiply(int a, int b) => checked(a + b);
            }
            """);
        string externalEdit = File.ReadAllText(Path.Combine(project.Root, "Calculator.cs"));

        var provider = new AgentFixture((request, _) =>
        {
            if (request.Exchanges.Count > 0)
            {
                var failed = Assert.Single(request.Exchanges[0].Results);
                Assert.Equal("Rejected", failed.Status);
                Assert.False(failed.Verified);
                return Task.FromResult(new AgentReply("Patch rejected due to stale hash.", []));
            }
            return Task.FromResult(new AgentReply("Apply patch using old SHA.", [
                new ToolRequest("patch-stale", "project.patch", JsonSerializer.Serialize(new
                {
                    path = "Calculator.cs",
                    sha256 = staleSha,
                    oldText = "a + b",
                    replacement = "a * b"
                }))
            ]));
        });

        await using var vm = CreateAgentDesktop(provider, storeFixture.Open());
        Assert.True(await vm.OpenProjectFolderAsync(project.Root, writable: true), vm.ProjectNotice);

        vm.Input = "Patch with stale hash";
        await vm.SubmitAsync();

        Assert.Null(vm.Pending);
        var step = Assert.Single(vm.Inspected!.Steps);
        Assert.Equal("Rejected", step.State);
        Assert.Contains("stale", step.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(externalEdit, File.ReadAllText(Path.Combine(project.Root, "Calculator.cs")));
    });

    internal static async Task VerifyAndCaptureProjectsWorkspace(App app, bool captureScreenshots)
    {
        using var storeFixture = new TempStoreFixture();
        using var project = CreateSyntheticDotNetProject(initializeGit: true);
        string calcShaAfterFirstPatch = "";
        int scenario = 0;

        var provider = new AgentFixture((request, _) =>
        {
            if (request.Exchanges.Count > 0)
                return Task.FromResult(new AgentReply("Offline project patch step completed.", []));

            if (scenario == 0)
            {
                string initialSha = project.Sha256("Calculator.cs");
                return Task.FromResult(new AgentReply("Fix Calculator.Multiply.", [
                    new ToolRequest("ui-patch-1", "project.patch", JsonSerializer.Serialize(new
                    {
                        path = "Calculator.cs",
                        sha256 = initialSha,
                        oldText = "a + b",
                        replacement = "a * b"
                    }))
                ]));
            }

            return Task.FromResult(new AgentReply("Propose documentation comment patch for review.", [
                new ToolRequest("ui-patch-2", "project.patch", JsonSerializer.Serialize(new
                {
                    path = "Calculator.cs",
                    sha256 = calcShaAfterFirstPatch,
                    startLine = 1,
                    endLine = 1,
                    replacement = "// Verified math helpers\npublic static class Calculator"
                }))
            ]));
        });

        await using var vm = CreateAgentDesktop(provider, storeFixture.Open());
        Assert.True(await vm.OpenProjectFolderAsync(project.Root, writable: true), vm.ProjectNotice);

        // Seed one verified project.patch so Changes & Diff tab displays a real deterministic diff.
        vm.Input = "Seed verified project patch";
        var seedTask = vm.SubmitAsync();
        await WaitForReview(vm);
        Assert.True(vm.Decide(vm.Pending, true));
        await seedTask;
        Assert.Equal("Verified", vm.Inspected!.State);
        calcShaAfterFirstPatch = project.Sha256("Calculator.cs");

        await vm.PreviewProjectFileAsync("Calculator.cs", 1, 100);
        vm.Projects.Execute(null);
        vm.SelectProjectTab("Explorer");
        Assert.True(vm.InProjects);

        using var capture = new CaptureWindowScope(new MainWindow(vm)
        {
            Width = Math.Min(1160, SystemParameters.WorkArea.Width),
            Height = Math.Min(780, SystemParameters.WorkArea.Height),
            ShowActivated = false,
            ShowInTaskbar = false
        });
        var window = capture.Window;
        window.Show();

        try
        {
            // 1. Light theme layout, accessible names, keyboard navigation, and zero horizontal clipping.
            app.SetDark(false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            var root = (FrameworkElement)window.Content;
            var projectsButton = FindByAutomationName<Button>(root, "Projects");
            var computerUseButton = FindByAutomationName<Button>(root, "Computer use");
            Assert.True(projectsButton.IsEnabled);
            Assert.True(computerUseButton.IsEnabled);
            AssertVisibleWithinWidth(projectsButton, root);
            AssertVisibleWithinWidth(computerUseButton, root);

            var projectsPanel = Assert.IsType<ProjectsView>(window.FindName("ProjectsPanel"));
            var policyNotice = FindByAutomationName<TextBlock>(projectsPanel, "Build and test policy notice");
            var openReadOnly = FindByAutomationName<Button>(projectsPanel, "Open read-only project");
            var openReadWrite = FindByAutomationName<Button>(projectsPanel, "Open read/write project");
            var explorerTab = FindByAutomationName<Button>(projectsPanel, "Explorer and Preview tab");
            var searchTab = FindByAutomationName<Button>(projectsPanel, "Search tab");
            var changesTab = FindByAutomationName<Button>(projectsPanel, "Changes and Diff tab");
            var gitContextTab = FindByAutomationName<Button>(projectsPanel, "Git and Context tab");
            var tree = Assert.IsType<TreeView>(projectsPanel.FindName("ProjectTree"));
            var filesList = Assert.IsType<ListBox>(projectsPanel.FindName("ProjectFilesList"));
            var previewBox = FindByAutomationName<TextBox>(projectsPanel, "Project file preview");

            AssertVisibleWithinWidth(policyNotice, root);
            AssertVisibleWithinWidth(openReadOnly, root);
            AssertVisibleWithinWidth(openReadWrite, root);
            AssertVisibleWithinWidth(explorerTab, root);
            AssertVisibleWithinWidth(searchTab, root);
            AssertVisibleWithinWidth(changesTab, root);
            AssertVisibleWithinWidth(gitContextTab, root);
            AssertVisibleWithinWidth(tree, root);
            AssertVisibleWithinWidth(filesList, root);
            AssertVisibleWithinWidth(previewBox, root);

            // Verify keyboard traversal between controls inside ProjectsView.
            FocusManager.SetFocusedElement(window, openReadOnly);
            Assert.True(openReadOnly.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
            var nextFocused = FocusManager.GetFocusedElement(window) as DependencyObject;
            Assert.NotNull(nextFocused);
            Assert.NotSame(openReadOnly, nextFocused);
            Assert.True(projectsPanel.IsAncestorOf(nextFocused));

            if (captureScreenshots)
                RenderProjectsCapture(window, "task09-offline-projects-light.png");

            // 2. Dark theme at narrow 800x560 sizing.
            app.SetDark(true);
            window.Width = 800;
            window.Height = 560;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            AssertVisibleWithinWidth(projectsButton, root);
            AssertVisibleWithinWidth(policyNotice, root);
            AssertVisibleWithinWidth(openReadOnly, root);
            AssertVisibleWithinWidth(openReadWrite, root);
            AssertVisibleWithinWidth(explorerTab, root);
            AssertVisibleWithinWidth(changesTab, root);
            AssertVisibleWithinWidth(gitContextTab, root);
            AssertVisibleWithinWidth(tree, root);
            AssertVisibleWithinWidth(filesList, root);
            AssertVisibleWithinWidth(previewBox, root);

            if (captureScreenshots)
                RenderProjectsCapture(window, "task09-offline-projects-dark.png");

            // 3. Changes & Diff tab showing deterministic unified diff and restoration button.
            app.SetDark(false);
            window.Width = Math.Min(1160, SystemParameters.WorkArea.Width);
            window.Height = Math.Min(780, SystemParameters.WorkArea.Height);
            vm.SelectProjectTab("Changes");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            var changesList = Assert.IsType<ListBox>(projectsPanel.FindName("ProjectChangesList"));
            var restoreButton = FindByAutomationName<Button>(projectsPanel, "Review restoration");
            var changeDetails = FindByAutomationName<Border>(projectsPanel, "Selected change details");
            var diffBox = FindByAutomationName<TextBox>(projectsPanel, "Selected change unified diff");

            AssertVisibleWithinWidth(changesList, root);
            AssertVisibleWithinWidth(restoreButton, root);
            AssertVisibleWithinWidth(changeDetails, root);
            AssertVisibleWithinWidth(diffBox, root);
            Assert.Contains("+    public static int Multiply(int a, int b) => a * b;", diffBox.Text);
            changeDetails.BringIntoView();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            if (captureScreenshots)
                RenderProjectsCapture(window, "task09-offline-projects-diff.png");

            // 4. Pending project.patch approval card with Approve/Deny visible and unclipped.
            scenario = 1;
            vm.Chat.Execute(null);
            vm.Input = "Review pending project.patch";
            var pendingTask = vm.SubmitAsync();
            await WaitForReview(vm);
            Assert.True(vm.InChat);
            Assert.True(vm.ShowInspector);
            Assert.Equal("project.patch", vm.Pending!.Action.Tool);

            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            var inspector = Assert.IsType<InspectorView>(window.FindName("Inspector"));
            var approve = Assert.IsType<Button>(inspector.FindName("ApproveButton"));
            var deny = Assert.IsType<Button>(inspector.FindName("DenyButton"));
            Assert.Same(vm.Pending, approve.Tag);
            Assert.Same(vm.Pending, deny.Tag);
            Assert.Contains("Diff (+", vm.Inspected!.Proposal);
            AssertVisibleWithinViewport(approve, root);
            AssertVisibleWithinViewport(deny, root);

            if (captureScreenshots)
                RenderProjectsCapture(window, "task09-offline-projects-approval.png");

            deny.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pendingTask;
            Assert.Equal("Denied", vm.Inspected!.State);
        }
        finally
        {
            app.SetDark(false);
        }
    }

    internal static T FindByAutomationName<T>(DependencyObject root, string name) where T : DependencyObject
    {
        var found = TryFindByAutomationName<T>(root, name);
        return found ?? throw new InvalidOperationException($"Control '{name}' of type {typeof(T).Name} was not found.");
    }

    private static T? TryFindByAutomationName<T>(DependencyObject node, string name) where T : DependencyObject
    {
        if (node is T typed && string.Equals(AutomationProperties.GetName(typed), name, StringComparison.Ordinal))
            return typed;

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var match = TryFindByAutomationName<T>(VisualTreeHelper.GetChild(node, i), name);
            if (match != null)
                return match;
        }
        return null;
    }

    private static void AssertVisibleWithinWidth(FrameworkElement element, FrameworkElement root)
    {
        Assert.True(element.IsVisible);
        Assert.True(element.ActualWidth > 0);
        Assert.True(element.ActualHeight > 0);
        var bounds = element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
        Assert.True(bounds.Left >= -0.5 && bounds.Right <= root.ActualWidth + 0.5,
            $"Control '{AutomationProperties.GetName(element)}' horizontally clipped: {bounds} within width {root.ActualWidth}.");
    }

    private static void AssertVisibleWithinViewport(FrameworkElement element, FrameworkElement root)
    {
        AssertVisibleWithinWidth(element, root);
        var bounds = element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
        Assert.True(bounds.Top >= -0.5 && bounds.Bottom <= root.ActualHeight + 0.5,
            $"Control '{AutomationProperties.GetName(element)}' outside viewport: {bounds} within {root.ActualWidth}x{root.ActualHeight}.");
    }

    private static void RenderProjectsCapture(MainWindow window, string fileName)
    {
        window.UpdateLayout();
        var root = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        string outputPath = Path.Combine(AppContext.BaseDirectory, fileName);
        using (var output = File.Create(outputPath))
            encoder.Save(output);

        string? docsScreenshots = FindDocsScreenshotsDirectory();
        if (docsScreenshots != null)
            File.Copy(outputPath, Path.Combine(docsScreenshots, fileName), overwrite: true);
    }

    private static string? FindDocsScreenshotsDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "KYNOVELT.slnx")))
            {
                string screenshots = Path.Combine(dir.FullName, "docs", "screenshots");
                Directory.CreateDirectory(screenshots);
                return screenshots;
            }
            dir = dir.Parent;
        }
        return null;
    }
}
