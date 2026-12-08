using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KYNOVELT.Security;

namespace KYNOVELT.Tests;

public sealed class CodingWorkspaceTests
{
    private sealed class CodingTestScope : IDisposable
    {
        private readonly string container = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"KYNOVELT-coding-tests-{Guid.NewGuid():N}")).FullName;

        public string WorkspaceRoot { get; }
        public string StorageRoot { get; }
        public string DataRoot { get; }
        public string OutsideRoot { get; }
        public ProcessSessionRegistry Registry { get; } = new();

        public CodingTestScope()
        {
            WorkspaceRoot = Path.Combine(container, "workspace");
            StorageRoot = Path.Combine(container, "storage");
            DataRoot = Path.Combine(container, "data");
            OutsideRoot = Path.Combine(container, "outside");
            Directory.CreateDirectory(WorkspaceRoot);
            Directory.CreateDirectory(StorageRoot);
            Directory.CreateDirectory(DataRoot);
            Directory.CreateDirectory(OutsideRoot);
        }

        public string WorkspacePath(string relative) => Path.Combine(WorkspaceRoot, relative);
        public string OutsidePath(string relative) => Path.Combine(OutsideRoot, relative);

        public AuthorizedWorkspace OpenWorkspace(bool writable = true) =>
            AuthorizedWorkspace.Open(WorkspaceRoot, writable);

        public RecoveryJournal OpenJournal() => new(DataRoot);

        public void WriteWorkspaceFile(string relative, string content)
        {
            string full = Path.Combine(WorkspaceRoot, relative);
            string? parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        public void WriteWorkspaceBytes(string relative, byte[] bytes)
        {
            string full = Path.Combine(WorkspaceRoot, relative);
            string? parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.WriteAllBytes(full, bytes);
        }

        public static string Sha256Of(string fullPath) =>
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fullPath)));

        public void Dispose()
        {
            Registry.Dispose();
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    if (!Directory.Exists(container))
                        return;

                    ClearReparseAndReadOnlyAttributes(container);
                    Directory.Delete(container, recursive: true);
                    return;
                }
                catch (IOException) when (attempt < 9) { Thread.Sleep(50); }
                catch (UnauthorizedAccessException) when (attempt < 9) { Thread.Sleep(50); }
            }
        }

        private static void ClearReparseAndReadOnlyAttributes(string root)
        {
            foreach (string dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attrs = File.GetAttributes(dir);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        Directory.Delete(dir, recursive: false);
                        continue;
                    }
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(dir, attrs & ~FileAttributes.ReadOnly);
                }
                catch { }
            }

            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
                catch { }
            }
        }
    }

    private sealed class ApprovalStub(Func<ApprovalRequest, CancellationToken, Task<ApprovalResponse?>> handler) : IApprovalChannel
    {
        public List<ApprovalRequest> Requests { get; } = [];

        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation)
        {
            Requests.Add(request);
            return handler(request, cancellation);
        }

        public static ApprovalStub AlwaysApprove(UserAuthority authority) =>
            new((req, _) => Task.FromResult(authority.Approve(req)));

        public static ApprovalStub AlwaysDeny() =>
            new((_, _) => Task.FromResult<ApprovalResponse?>(null));
    }

    private sealed class CombinedRegistry(params IToolRegistry[] inner) : IToolRegistry
    {
        public IReadOnlyList<ToolSchema> Declarations { get; } =
            inner.SelectMany(r => r.Declarations).ToArray();

        public ITool Resolve(string name)
        {
            foreach (var registry in inner)
            {
                if (registry.Declarations.Any(d => d.Name == name))
                    return registry.Resolve(name);
            }
            throw new RejectedRequest("Unsupported tool.");
        }
    }

    private sealed class ScriptedAgent(Func<AgentRequest, CancellationToken, Task<AgentReply>> next) : IAgentProvider
    {
        public int Calls { get; private set; }

        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation)
        {
            Calls++;
            return next(request, cancellation);
        }
    }

    private sealed class MockHttpHandler(Func<HttpRequestMessage, Task<string>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            new(HttpStatusCode.OK) { Content = new StringContent(await respond(request)) };
    }

    private static ExecutionTask CreateTask(
        IToolRegistry tools,
        string workspaceRoot,
        out UserAuthority authority,
        PermissionMode mode = PermissionMode.AskMe,
        IApprovalChannel? approval = null,
        ExecutionBudget? budget = null,
        string terminalScope = "terminal:session",
        string applicationScope = "application:session")
    {
        var grants = new List<ScopeGrant>();
        foreach (var decl in tools.Declarations)
        {
            string scope = decl.Name.StartsWith("application.", StringComparison.Ordinal)
                ? applicationScope
                : decl.Name.StartsWith("terminal.", StringComparison.Ordinal) || decl.Name.StartsWith("process.", StringComparison.Ordinal)
                    ? terminalScope
                    : workspaceRoot;
            grants.Add(new ScopeGrant(decl.Name, scope));
        }

        authority = new UserAuthority(grants);
        authority.ChangeMode(mode);
        return new ExecutionTask(
            tools,
            authority.Policy,
            approval ?? ApprovalStub.AlwaysApprove(authority),
            budget ?? ExecutionBudget.Default);
    }

    private static async Task<ToolResult> DispatchAsync(
        IToolRegistry tools,
        string workspaceRoot,
        string toolName,
        object args,
        PermissionMode mode = PermissionMode.AskMe,
        bool approve = true,
        Action<ApprovalRequest>? onReview = null,
        CancellationToken cancellation = default)
    {
        UserAuthority? auth = null;
        var stub = new ApprovalStub((req, _) =>
        {
            onReview?.Invoke(req);
            return Task.FromResult(approve ? auth!.Approve(req) : null);
        });
        using var task = CreateTask(tools, workspaceRoot, out auth, mode, stub);
        return await task.DispatchAsync(new(Guid.NewGuid().ToString("N"), toolName, JsonSerializer.Serialize(args)), cancellation);
    }

    private static T VerifiedEvidence<T>(ToolResult result) where T : VerificationEvidence
    {
        Assert.True(result.Status == ExecutionStatus.Verified, $"Expected Verified, got {result.Status}: {result.Message}");
        return Assert.IsType<T>(result.Evidence);
    }

    private static string RequireGitExe()
    {
        var entry = CommandCatalog.CreateDefault().Find("git-version");
        Assert.NotNull(entry);
        Assert.True(entry!.Enabled, $"Expected git-version to be available in CommandCatalog: {entry.DisabledReason}");
        return entry.ExecutablePath;
    }

    private static async Task<string> RunRawGitAsync(string gitExe, string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo(gitExe)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)!;
        string stdout = await proc.StandardOutput.ReadToEndAsync();
        string stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(proc.ExitCode == 0, $"git {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}");
        return stdout;
    }

    // -------------------------------------------------------------------------
    // 2. ProjectDetector
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RootResearchCollectionIsSkippedByProjectDiscoveryAndSearch()
    {
        using var scratch = new CodingTestScope();
        const string researchFile = "AI_REFERENCES/package.json";
        const string ordinaryFile = @"src\AI_REFERENCES\example.txt";
        scratch.WriteWorkspaceFile(@"ai_references\package.json", """{"name":"fixture-text"}""");
        scratch.WriteWorkspaceFile(ordinaryFile, "ordinary fixture-text in nested directory");
        var scope = scratch.OpenWorkspace(false);

        var detection = ProjectDetector.Detect(scope);
        Assert.DoesNotContain("JavaScript", detection.Languages);
        var index = ProjectIndexer.BuildIndex(scope);
        Assert.Contains("ai_references", index.ExcludedDirectories);
        Assert.Equal(ordinaryFile, Assert.Single(index.Files).RelativePath);

        Assert.Equal(ordinaryFile, Assert.Single(ProjectIndexer.SearchText(scope, "fixture-text").Matches).RelativePath);
        Assert.Throws<RejectedRequest>(() => ProjectIndexer.SearchText(scope, "fixture-text", "AI_REFERENCES"));
        Assert.Throws<RejectedRequest>(() => ProjectIndexer.SearchText(scope, "fixture-text", researchFile));
        Assert.Throws<RejectedRequest>(() => ProjectIndexer.ReadPreviewWithLineNumbers(scope, researchFile));
        Assert.Throws<RejectedRequest>(() => AuthorizedWorkspace.Open(scratch.WorkspacePath("ai_references"), false));
        Assert.Throws<RejectedRequest>(() => scope.Preview(researchFile));
        Assert.Throws<RejectedRequest>(() => ProjectEditor.Open(scope, researchFile));
        Assert.Throws<RejectedRequest>(() => ProjectCommandRouter.Prepare(ProjectCommandRouter.Parse("validate " + researchFile),
            scope, scratch.Registry, CommandCatalog.CreateDefault(), _ => false));
        Assert.Equal(ordinaryFile, ProjectEditor.Open(scope, ordinaryFile).RelativePath);

        var context = await new ProjectContextBuilder(scope).BuildBoundedContextAsync(
            [(researchFile, 1, 1), (ordinaryFile, 1, 1)], 1024, "https://api.openai.com/v1/responses", default);
        Assert.Equal(ordinaryFile, Assert.Single(context.Items).RelativePath);
        Assert.Contains(researchFile, context.ExcludedFiles);

        var tools = ProjectTool.Register(scope, null, scratch.Registry, CommandCatalog.CreateDefault(),
            approvedReadDestination: "https://api.openai.com/v1/responses");
        var search = await DispatchAsync(tools, scope.Root, "project.search_text",
            new { query = "fixture-text", path = researchFile }, onReview: _ => Assert.Fail("Excluded paths must be rejected before review."));
        Assert.Equal(ExecutionStatus.Rejected, search.Status);
    }

    [Fact]
    public void ProjectDetector_RecognizesAllSupportedEcosystemsAndEmptyUnknown()
    {
        // Empty -> Unknown
        using (var emptyScope = new CodingTestScope())
        {
            var result = ProjectDetector.Detect(emptyScope.OpenWorkspace(false));
            Assert.Equal("Unknown", result.PrimaryKind);
            Assert.Empty(result.Languages);
            Assert.False(result.BuildTestStatus.BuildEnabled);
            Assert.False(result.BuildTestStatus.TestEnabled);
            Assert.Equal(ProjectDetector.DisabledBuildTestSummary, result.BuildTestStatus.Summary);
        }

        // Excluded-only directory -> Unknown
        using (var excludedOnly = new CodingTestScope())
        {
            excludedOnly.WriteWorkspaceFile(@"node_modules\pkg\index.js", "console.log(1);");
            var result = ProjectDetector.Detect(excludedOnly.OpenWorkspace(false));
            Assert.Equal("Unknown", result.PrimaryKind);
        }

        // C# / .NET (.slnx + .csproj)
        using (var dotnet = new CodingTestScope())
        {
            dotnet.WriteWorkspaceFile("App.slnx", "<Solution />");
            dotnet.WriteWorkspaceFile(@"App\App.csproj",
                """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <UseWPF>true</UseWPF>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="xunit" Version="2.9.3" />
                  </ItemGroup>
                </Project>
                """);
            var result = ProjectDetector.Detect(dotnet.OpenWorkspace(false));
            Assert.Equal("C# / .NET", result.PrimaryKind);
            Assert.Contains("C#", result.Languages);
            Assert.Contains(".NET", result.Frameworks);
            Assert.Contains("ASP.NET Core", result.Frameworks);
            Assert.Contains("WPF", result.Frameworks);
            Assert.Contains("xUnit", result.Frameworks);
            Assert.Contains("net10.0", result.Frameworks);
            Assert.False(result.BuildTestStatus.BuildEnabled);
            Assert.False(result.BuildTestStatus.TestEnabled);
        }

        // JavaScript (package.json without typescript)
        using (var js = new CodingTestScope())
        {
            js.WriteWorkspaceFile("package.json", """{"name":"js-app","dependencies":{"express":"^4.18.0"}}""");
            var result = ProjectDetector.Detect(js.OpenWorkspace(false));
            Assert.Equal("JavaScript", result.PrimaryKind);
            Assert.Contains("JavaScript", result.Languages);
            Assert.Contains("express", result.Frameworks);
        }

        // TypeScript (package.json with typescript + tsconfig.json)
        using (var ts = new CodingTestScope())
        {
            ts.WriteWorkspaceFile("package.json", """{"name":"ts-app","dependencies":{"react":"^19.0.0"},"devDependencies":{"typescript":"^5.0.0"}}""");
            ts.WriteWorkspaceFile("tsconfig.json", """{"compilerOptions":{"strict":true}}""");
            var result = ProjectDetector.Detect(ts.OpenWorkspace(false));
            Assert.Equal("TypeScript", result.PrimaryKind);
            Assert.Contains("TypeScript", result.Languages);
            Assert.Contains("react", result.Frameworks);
        }

        // Python (pyproject.toml + requirements.txt)
        using (var py = new CodingTestScope())
        {
            py.WriteWorkspaceFile("pyproject.toml", "[project]\nname = \"py-app\"\ndependencies = [\"fastapi\"]\n");
            py.WriteWorkspaceFile("requirements.txt", "pytest==8.0.0\n");
            var result = ProjectDetector.Detect(py.OpenWorkspace(false));
            Assert.Equal("Python", result.PrimaryKind);
            Assert.Contains("Python", result.Languages);
            Assert.Contains("fastapi", result.Frameworks);
            Assert.Contains("pytest", result.Frameworks);
        }

        // Java (pom.xml + build.gradle)
        using (var java = new CodingTestScope())
        {
            java.WriteWorkspaceFile("pom.xml",
                """
                <project>
                  <groupId>org.springframework.boot</groupId>
                  <artifactId>spring-boot-starter</artifactId>
                </project>
                """);
            java.WriteWorkspaceFile("build.gradle", "dependencies { testImplementation 'org.junit.jupiter:junit-jupiter' }");
            var result = ProjectDetector.Detect(java.OpenWorkspace(false));
            Assert.Equal("Java", result.PrimaryKind);
            Assert.Contains("Java", result.Languages);
            Assert.Contains("Spring Boot", result.Frameworks);
            Assert.Contains("JUnit", result.Frameworks);
        }

        // C / C++ (CMakeLists.txt)
        using (var cpp = new CodingTestScope())
        {
            cpp.WriteWorkspaceFile("CMakeLists.txt", "cmake_minimum_required(VERSION 3.25)\nproject(sample CXX)\n");
            var result = ProjectDetector.Detect(cpp.OpenWorkspace(false));
            Assert.Equal("C / C++", result.PrimaryKind);
            Assert.Contains("C/C++", result.Languages);
            Assert.Contains("CMake", result.Frameworks);
        }

        // HTML / CSS / Web
        using (var web = new CodingTestScope())
        {
            web.WriteWorkspaceFile("index.html", "<!doctype html><html><body>Hi</body></html>");
            web.WriteWorkspaceFile("site.css", "body { color: #222; }");
            var result = ProjectDetector.Detect(web.OpenWorkspace(false));
            Assert.Equal("HTML / CSS / Web", result.PrimaryKind);
            Assert.Contains("HTML", result.Languages);
            Assert.Contains("CSS", result.Languages);
        }

        // Generic (plain non-project files)
        using (var generic = new CodingTestScope())
        {
            generic.WriteWorkspaceFile("notes.txt", "Plain workspace notes.");
            var result = ProjectDetector.Detect(generic.OpenWorkspace(false));
            Assert.Equal("Generic", result.PrimaryKind);
            Assert.False(result.BuildTestStatus.BuildEnabled);
            Assert.False(result.BuildTestStatus.TestEnabled);
        }
    }

    [Fact]
    public void ProjectDetector_HandlesMalformedJsonAndXmlWithoutThrowingOrExecutingScripts()
    {
        using var scope = new CodingTestScope();
        string markerFile = scope.OutsidePath("script-ran.txt");

        scope.WriteWorkspaceFile("package.json", $$"""{"name":"bad","scripts":{"postinstall":"cmd /c echo pwn > \"{{markerFile.Replace("\\", "\\\\")}}\""}, "broken":""");
        scope.WriteWorkspaceFile("tsconfig.json", "{ invalid json");
        scope.WriteWorkspaceFile("App.csproj", """<!DOCTYPE lol [<!ENTITY a "x">]><Project><TargetFramework>net10.0</Project>""");
        scope.WriteWorkspaceFile("pom.xml", "<project><unclosed></project>");

        var result = ProjectDetector.Detect(scope.OpenWorkspace(false));

        Assert.False(File.Exists(markerFile));
        Assert.False(result.BuildTestStatus.BuildEnabled);
        Assert.False(result.BuildTestStatus.TestEnabled);
        Assert.Contains(result.Warnings, w => w.Contains("package.json", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Warnings, w => w.Contains("tsconfig.json", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Warnings, w => w.Contains("App.csproj", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Warnings, w => w.Contains("pom.xml", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ProjectDetector_CreateStarterProject_EnforcesWritableAndNoOverwriteBoundary()
    {
        using var scope = new CodingTestScope();

        // Read-only workspace must reject starter creation.
        var readOnly = scope.OpenWorkspace(writable: false);
        Assert.Throws<RejectedRequest>(() => ProjectDetector.CreateStarterProject(readOnly, "MyApp", "dotnet"));

        var writable = scope.OpenWorkspace(writable: true);
        Assert.Throws<RejectedRequest>(() => ProjectDetector.CreateStarterProject(writable, ".git", "dotnet"));
        Assert.Throws<RejectedRequest>(() => ProjectDetector.CreateStarterProject(writable, "bad/sub", "dotnet"));
        Assert.Throws<RejectedRequest>(() => ProjectDetector.CreateStarterProject(writable, "MyApp", "unknown-template"));

        // Create valid starter project.
        var created = ProjectDetector.CreateStarterProject(writable, "StarterApp", "dotnet");
        Assert.Equal("StarterApp", created.RelativePath);
        Assert.Equal("dotnet", created.TemplateKind);
        Assert.Contains(@"StarterApp\StarterApp.csproj", created.CreatedFiles);
        Assert.Contains(@"StarterApp\Program.cs", created.CreatedFiles);
        Assert.Contains(@"StarterApp\README.md", created.CreatedFiles);
        Assert.True(File.Exists(scope.WorkspacePath(@"StarterApp\StarterApp.csproj")));

        // No-overwrite boundary: second call for same folder rejects.
        Assert.Throws<RejectedRequest>(() => ProjectDetector.CreateStarterProject(writable, "StarterApp", "dotnet"));

        // Detection inside the created starter folder detects C# / .NET.
        var starterScope = AuthorizedWorkspace.Open(created.FolderPath, writable: false);
        var detected = ProjectDetector.Detect(starterScope);
        Assert.Equal("C# / .NET", detected.PrimaryKind);
        Assert.False(detected.BuildTestStatus.BuildEnabled);
        Assert.False(detected.BuildTestStatus.TestEnabled);
    }

    // -------------------------------------------------------------------------
    // 3. ProjectIndexer
    // -------------------------------------------------------------------------

    [Fact]
    public void ProjectIndexer_BoundedTraversalExcludesArtifactsHandlesBinaryAndSecretPaths()
    {
        using var scope = new CodingTestScope();

        // Excluded build/dependency/VCS directories
        scope.WriteWorkspaceFile(@"node_modules\pkg\index.js", "const needle = 'hidden_excluded';");
        scope.WriteWorkspaceFile(@"bin\Debug\app.txt", "needle_in_bin");
        scope.WriteWorkspaceFile(@"obj\Debug\temp.txt", "needle_in_obj");
        scope.WriteWorkspaceFile(@".venv\Lib\site.py", "needle_in_venv");
        scope.WriteWorkspaceFile(@"__pycache__\mod.pyc", "needle_in_pycache");
        scope.WriteWorkspaceFile(@"dist\bundle.js", "needle_in_dist");
        scope.WriteWorkspaceFile(@"build\out.txt", "needle_in_build");
        scope.WriteWorkspaceFile(@".git\config", "[core]\n\trepositoryformatversion = 0\n");

        // Secret files & secret-content file
        scope.WriteWorkspaceFile(".env", "API_KEY=secret_env_needle\n");
        scope.WriteWorkspaceFile("secrets.json", """{"token":"secret_json_needle"}""");
        const string knownSecret = "kynovelt-fixture-secret-token-xyz-123456";
        scope.WriteWorkspaceFile(@"src\config.txt", $"endpoint=https://example.invalid\nsecret={knownSecret}\nneedle_in_secret_file\n");
        scope.WriteWorkspaceFile(@"src\pattern_secret.txt", "token=sk-abcdefghijklmnopqrstuvwxyz123456\nneedle_in_pattern_secret\n");

        // Binary files (known binary extension + .txt with NUL bytes)
        scope.WriteWorkspaceBytes(@"assets\logo.png", [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01]);
        scope.WriteWorkspaceBytes(@"src\binary_disguised.txt", [0x41, 0x42, 0x00, 0xFF, 0xFE, 0x00]);

        // Deep nesting beyond MaxDepth (depth 7 should not be indexed; root children are depth 1)
        scope.WriteWorkspaceFile(@"d1\d2\d3\d4\d5\d6\too_deep.txt", "needle_too_deep");

        // Valid normal files
        scope.WriteWorkspaceFile(@"src\Program.cs", "Console.WriteLine(\"needle_visible_1\");\nConsole.WriteLine(\"line2\");");
        scope.WriteWorkspaceFile(@"src\Notes.md", "# Notes\nLine with needle_visible_2\n");

        var ws = scope.OpenWorkspace(writable: false);
        var index = ProjectIndexer.BuildIndex(ws);

        Assert.True(index.Truncated); // depth > 6 triggered truncation
        Assert.Contains("node_modules", index.ExcludedDirectories, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("bin", index.ExcludedDirectories, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("obj", index.ExcludedDirectories, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(".venv", index.ExcludedDirectories, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("__pycache__", index.ExcludedDirectories, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("dist", index.ExcludedDirectories, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("build", index.ExcludedDirectories, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(".git", index.ExcludedDirectories, StringComparer.OrdinalIgnoreCase);

        Assert.DoesNotContain(index.Files, f => f.RelativePath.Contains(".env", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(index.Files, f => f.RelativePath.Contains("secrets.json", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(index.Files, f => f.RelativePath.Contains(".git", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(index.Files, f => f.RelativePath.Contains("too_deep.txt", StringComparison.OrdinalIgnoreCase));

        var png = Assert.Single(index.Files, f => f.RelativePath.EndsWith("logo.png", StringComparison.OrdinalIgnoreCase));
        Assert.False(png.IsTextCandidate);
        Assert.True(index.SkippedBinaryOrProtected >= 3); // .env, secrets.json, logo.png

        // BuildTree builds hierarchical tree
        var tree = ProjectIndexer.BuildTree(index);
        Assert.Contains(tree, n => n.IsDirectory && n.Name.Equals("src", StringComparison.OrdinalIgnoreCase));

        // SearchText finds only non-secret, non-excluded text matches
        Func<string, bool> credCheck = text => text.Contains(knownSecret, StringComparison.Ordinal);
        var search = ProjectIndexer.SearchText(ws, "needle", knownCredential: credCheck);
        Assert.Equal(2, search.Matches.Count);
        Assert.All(search.Matches, m => Assert.Contains("needle_visible", m.Preview));
        Assert.True(search.RedactedCount >= 2); // config.txt + pattern_secret.txt

        // Extension filter & scoped path
        var csOnly = ProjectIndexer.SearchText(ws, "needle", relativePath: "src", extension: "cs", knownCredential: credCheck);
        var csMatch = Assert.Single(csOnly.Matches);
        Assert.Equal(@"src\Program.cs", csMatch.RelativePath);
        Assert.Equal(1, csMatch.LineNumber);

        // Search query containing secret or known credential is rejected
        Assert.Throws<RejectedRequest>(() => ProjectIndexer.SearchText(ws, knownSecret, knownCredential: credCheck));
        Assert.Throws<RejectedRequest>(() => ProjectIndexer.SearchText(ws, "sk-abcdefghijklmnopqrstuvwxyz123456"));

        // Line-numbered preview: normal file vs secret content vs protected path
        var preview = ProjectIndexer.ReadPreviewWithLineNumbers(ws, @"src\Program.cs", startLine: 1, lineCount: 1, knownCredential: credCheck);
        Assert.False(preview.SecretWithheld);
        Assert.True(preview.Truncated);
        Assert.Equal(1, preview.StartLine);
        Assert.Equal(2, preview.TotalLines);
        Assert.StartsWith("   1 | Console.WriteLine", preview.Content);

        var withheld = ProjectIndexer.ReadPreviewWithLineNumbers(ws, @"src\config.txt", knownCredential: credCheck);
        Assert.True(withheld.SecretWithheld);
        Assert.True(withheld.Redacted);
        Assert.DoesNotContain(knownSecret, withheld.Content);

        Assert.Throws<RejectedRequest>(() => ProjectIndexer.ReadPreviewWithLineNumbers(ws, ".env"));
        Assert.Throws<RejectedRequest>(() => ProjectIndexer.ReadPreviewWithLineNumbers(ws, @".git\config"));
    }

    [Fact]
    public async Task ProjectIndexer_RejectsDirectoryJunctionInsideWorkspace()
    {
        using var scope = new CodingTestScope();
        scope.WriteWorkspaceFile("safe.txt", "safe_needle");
        File.WriteAllText(scope.OutsidePath("outside_secret.txt"), "outside_needle");

        string junctionPath = scope.WorkspacePath("linked");
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            Arguments = $"/d /c mklink /J \"{junctionPath}\" \"{scope.OutsideRoot}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        using var proc = Process.Start(psi)!;
        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, proc.ExitCode);

        var ws = scope.OpenWorkspace(writable: false);
        var index = ProjectIndexer.BuildIndex(ws);
        Assert.DoesNotContain(index.Files, f => f.RelativePath.Contains("outside_secret.txt", StringComparison.OrdinalIgnoreCase));
        Assert.True(index.SkippedBinaryOrProtected >= 1);

        Assert.Throws<IOException>(() => ProjectIndexer.SearchText(ws, "outside", relativePath: "linked"));
        Assert.Throws<IOException>(() => ProjectIndexer.ReadPreviewWithLineNumbers(ws, @"linked\outside_secret.txt"));
    }

    // -------------------------------------------------------------------------
    // 4. ProjectDiff
    // -------------------------------------------------------------------------

    [Fact]
    public void ProjectDiff_ProducesDeterministicUnifiedDiffAndTruncatesLargeFiles()
    {
        const string oldText = "alpha\nbeta\ngamma\ndelta\nepsilon";
        const string newText = "alpha\nbeta-edited\ngamma\ndelta\nadded-line\nepsilon";

        var diff1 = ProjectDiff.Compute(@"src\Sample.cs", oldText, newText, "old-sha", "new-sha", contextLines: 1);
        var diff2 = ProjectDiff.Compute(@"src\Sample.cs", oldText, newText, "old-sha", "new-sha", contextLines: 1);

        Assert.Equal(diff1.UnifiedText, diff2.UnifiedText);
        Assert.Equal("src/Sample.cs", diff1.RelativePath);
        Assert.Equal(2, diff1.AddedCount);
        Assert.Equal(1, diff1.RemovedCount);
        Assert.False(diff1.Truncated);
        Assert.Contains("--- a/src/Sample.cs", diff1.UnifiedText);
        Assert.Contains("+++ b/src/Sample.cs", diff1.UnifiedText);
        Assert.Contains("-beta", diff1.UnifiedText);
        Assert.Contains("+beta-edited", diff1.UnifiedText);
        Assert.Contains("+added-line", diff1.UnifiedText);
        Assert.Contains(diff1.Lines, l => l.Kind == DiffLineKind.Context && l.Text == "alpha");

        // Identical files produce empty diff
        var identical = ProjectDiff.Compute("same.txt", oldText, oldText);
        Assert.Empty(identical.Lines);
        Assert.Equal(0, identical.AddedCount);
        Assert.Equal(0, identical.RemovedCount);
        Assert.False(identical.Truncated);
        Assert.Equal(string.Empty, identical.UnifiedText);

        // Large file exceeding MaxDiffLines triggers Truncated flag
        var bigOld = string.Join('\n', Enumerable.Range(1, ProjectDiff.MaxDiffLines + 50).Select(i => $"line-{i}"));
        var bigNew = "line-1-changed\n" + string.Join('\n', Enumerable.Range(2, ProjectDiff.MaxDiffLines + 49).Select(i => $"line-{i}"));
        var largeDiff = ProjectDiff.Compute("big.txt", bigOld, bigNew);
        Assert.True(largeDiff.Truncated);
        Assert.Contains("[diff truncated]", largeDiff.UnifiedText);
    }

    // -------------------------------------------------------------------------
    // 5. ProjectContextBuilder
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ProjectContextBuilder_EnforcesByteBudgetSecretExclusionAndApprovedDestination()
    {
        using var scope = new CodingTestScope();
        const string knownSecret = "kynovelt-context-secret-99887766";

        scope.WriteWorkspaceFile("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        scope.WriteWorkspaceFile("Program.cs", "line1\nline2\nline3\nline4");
        scope.WriteWorkspaceFile("Large.cs", new string('x', 500));
        scope.WriteWorkspaceFile(".env", "SECRET=nope");
        scope.WriteWorkspaceFile("secrets.json", """{"k":"v"}""");
        scope.WriteWorkspaceFile("ConfigWithCred.txt", $"token={knownSecret}");
        scope.WriteWorkspaceFile("PrivatePattern.txt", "-----BEGIN RSA PRIVATE KEY-----\nabc\n-----END RSA PRIVATE KEY-----");

        var ws = scope.OpenWorkspace(writable: false);
        IProjectWorkspaceContext builder = new ProjectContextBuilder(
            ws,
            knownCredential: s => s.Contains(knownSecret, StringComparison.Ordinal));

        Assert.Equal(ws.Root, builder.WorkspaceRoot);
        Assert.False(builder.Writable);
        Assert.Equal("C# / .NET", builder.DetectedKind);

        var snapshot = await builder.BuildBoundedContextAsync(
            [
                ("Program.cs", 2, 3),
                (".env", 1, 5),
                ("secrets.json", 1, 5),
                ("ConfigWithCred.txt", 1, 5),
                ("PrivatePattern.txt", 1, 5),
                ("Large.cs", 1, 1),
                ("missing.cs", 1, 1)
            ],
            maxBytes: 100,
            approvedDestination: "https://api.openai.com/v1/responses",
            CancellationToken.None);

        Assert.Equal("https://api.openai.com/v1/responses", snapshot.ApprovedDestination);
        Assert.True(snapshot.TotalBytes <= 100);
        var included = Assert.Single(snapshot.Items);
        Assert.Equal("Program.cs", included.RelativePath);
        Assert.Equal(2, included.StartLine);
        Assert.Equal(3, included.EndLine);
        Assert.Equal("line2\nline3", included.Content);

        Assert.Contains(".env", snapshot.ExcludedFiles);
        Assert.Contains("secrets.json", snapshot.ExcludedFiles);
        Assert.Contains("ConfigWithCred.txt", snapshot.ExcludedFiles);
        Assert.Contains("PrivatePattern.txt", snapshot.ExcludedFiles);
        Assert.Contains("Large.cs", snapshot.ExcludedFiles);
        Assert.Contains("missing.cs", snapshot.ExcludedFiles);

        await Assert.ThrowsAsync<RejectedRequest>(() =>
            builder.BuildBoundedContextAsync([("Program.cs", 1, 1)], maxBytes: 0, approvedDestination: null, CancellationToken.None));
    }

    // -------------------------------------------------------------------------
    // 6. ProjectGitService & ProjectTool Git Inspection + Hardening
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ProjectGitService_InspectsRealRepoNeutralizesMaliciousConfigAndRejectsParentRoot()
    {
        string gitExe = RequireGitExe();
        using var scope = new CodingTestScope();
        var gitService = new ProjectGitService(CommandCatalog.CreateDefault());

        // Non-git directory reports IsRepository = false
        var nonGit = scope.OpenWorkspace(writable: false);
        var nonGitStatus = await gitService.InspectStatusAsync(nonGit, scope.Registry, CancellationToken.None);
        Assert.True(nonGitStatus.Available);
        Assert.False(nonGitStatus.IsRepository);
        Assert.False(nonGitStatus.RootVerified);

        // Initialize a real temp git repo
        await RunRawGitAsync(gitExe, scope.WorkspaceRoot, "init");
        await RunRawGitAsync(gitExe, scope.WorkspaceRoot, "config", "user.name", "Aura Test");
        await RunRawGitAsync(gitExe, scope.WorkspaceRoot, "config", "user.email", "kynovelt-test@example.invalid");

        // Unborn branch state with untracked file
        scope.WriteWorkspaceFile("Program.cs", "Console.WriteLine(\"v1\");\n");
        var unbornStatus = await gitService.InspectStatusAsync(nonGit, scope.Registry, CancellationToken.None);
        Assert.True(unbornStatus.Available);
        Assert.True(unbornStatus.IsRepository);
        Assert.True(unbornStatus.RootVerified, unbornStatus.UnavailableReason);
        Assert.True(unbornStatus.InJobObject);
        Assert.False(string.IsNullOrWhiteSpace(unbornStatus.Branch));
        Assert.Empty(unbornStatus.RecentCommits);
        Assert.Contains(unbornStatus.Changes, c => c.RelativePath == "Program.cs" && c.Untracked);

        // Commit initial file -> RecentCommits populated
        await RunRawGitAsync(gitExe, scope.WorkspaceRoot, "add", "Program.cs");
        await RunRawGitAsync(gitExe, scope.WorkspaceRoot, "commit", "-m", "Initial commit");

        // Create staged, unstaged, and untracked changes
        scope.WriteWorkspaceFile("Staged.cs", "// staged\n");
        await RunRawGitAsync(gitExe, scope.WorkspaceRoot, "add", "Staged.cs");
        scope.WriteWorkspaceFile("Program.cs", "Console.WriteLine(\"v2\");\n");
        scope.WriteWorkspaceFile("Untracked.cs", "// untracked\n");

        // Inject malicious .git/config directives to verify -c overrides neutralize them
        string pwnMarker1 = scope.OutsidePath("fsmonitor-ran.txt");
        string pwnMarker2 = scope.OutsidePath("extdiff-ran.txt");
        string hooksDir = scope.OutsidePath("evil-hooks");
        Directory.CreateDirectory(hooksDir);
        string gitConfigPath = Path.Combine(scope.WorkspaceRoot, ".git", "config");
        File.AppendAllText(gitConfigPath,
            $"\n[core]\n\tfsmonitor = cmd.exe /c echo PWN > \"{pwnMarker1.Replace('\\', '/')}\"\n\thooksPath = {hooksDir.Replace('\\', '/')}\n[diff]\n\texternal = cmd.exe /c echo PWN > \"{pwnMarker2.Replace('\\', '/')}\"\n");

        var tools = ProjectTool.Register(
            nonGit,
            journal: null,
            scope.Registry,
            CommandCatalog.CreateDefault(),
            approvedReadDestination: "https://api.openai.com/v1");

        // project.git_status (Routine)
        string indexPath = Path.Combine(scope.WorkspaceRoot, ".git", "index");
        string indexBefore = CodingTestScope.Sha256Of(indexPath);
        var statusResult = await DispatchAsync(tools, scope.WorkspaceRoot, "project.git_status", new { });
        var statusEvidence = VerifiedEvidence<ProjectGitStatusEvidence>(statusResult);
        Assert.True(statusEvidence.RepoRootVerified);
        Assert.True(statusEvidence.InJobObject);
        Assert.Equal(3, statusEvidence.ChangedCount);
        Assert.Contains("Initial commit", statusResult.ModelData!);
        Assert.Contains("Staged.cs", statusResult.ModelData!);
        Assert.Contains("Program.cs", statusResult.ModelData!);
        Assert.Contains("Untracked.cs", statusResult.ModelData!);
        Assert.Equal(indexBefore, CodingTestScope.Sha256Of(indexPath));

        // Verify hardened -c overrides were actually passed on the launched git command lines
        var gitProcesses = scope.Registry.Snapshot().Where(s => s.CommandOrAppId == "project-git").ToArray();
        Assert.NotEmpty(gitProcesses);
        Assert.All(gitProcesses, p =>
        {
            Assert.Contains("--no-optional-locks", p.ArgumentsText, StringComparison.Ordinal);
            Assert.Contains("core.fsmonitor=false", p.ArgumentsText, StringComparison.Ordinal);
            Assert.Contains("core.hooksPath=", p.ArgumentsText, StringComparison.Ordinal);
            Assert.Contains("diff.external=", p.ArgumentsText, StringComparison.Ordinal);
        });

        // project.git_diff (HighImpact - requires explicit review even in FullAccess)
        var deniedDiff = await DispatchAsync(
            tools,
            scope.WorkspaceRoot,
            "project.git_diff",
            new { staged = false },
            mode: PermissionMode.FullAccess,
            approve: false);
        Assert.Equal(ExecutionStatus.Denied, deniedDiff.Status);

        var unstagedDiffResult = await DispatchAsync(
            tools,
            scope.WorkspaceRoot,
            "project.git_diff",
            new { staged = false },
            onReview: req =>
            {
                Assert.Equal(Risk.HighImpact, req.Action.Risk);
                Assert.Contains("https://api.openai.com/v1", req.Action.Details.ReviewPreview);
            });
        var unstagedEvidence = VerifiedEvidence<ProjectGitDiffEvidence>(unstagedDiffResult);
        Assert.False(unstagedEvidence.Staged);
        Assert.True(unstagedEvidence.InJobObject);
        Assert.Contains("v2", unstagedDiffResult.ModelData!);

        var stagedDiffResult = await DispatchAsync(
            tools,
            scope.WorkspaceRoot,
            "project.git_diff",
            new { staged = true });
        var stagedEvidence = VerifiedEvidence<ProjectGitDiffEvidence>(stagedDiffResult);
        Assert.True(stagedEvidence.Staged);
        Assert.Contains("Staged.cs", stagedDiffResult.ModelData!);

        Assert.False(File.Exists(pwnMarker1));
        Assert.False(File.Exists(pwnMarker2));

        // Parent repo / root mismatch check: open subfolder without its own .git
        Directory.CreateDirectory(scope.WorkspacePath("sub"));
        var subWorkspace = AuthorizedWorkspace.Open(scope.WorkspacePath("sub"), writable: false);
        var mismatchStatus = await gitService.InspectStatusAsync(subWorkspace, scope.Registry, CancellationToken.None);
        Assert.True(mismatchStatus.IsRepository);
        Assert.False(mismatchStatus.RootVerified);
        Assert.Contains("does not match", mismatchStatus.UnavailableReason, StringComparison.OrdinalIgnoreCase);

        var subTools = ProjectTool.Register(
            subWorkspace,
            journal: null,
            scope.Registry,
            CommandCatalog.CreateDefault(),
            approvedReadDestination: "https://api.openai.com/v1");
        var mismatchDiffResult = await DispatchAsync(subTools, subWorkspace.Root, "project.git_diff", new { staged = false });
        Assert.Equal(ExecutionStatus.ExecutionFailed, mismatchDiffResult.Status);
    }

    [Fact]
    public async Task TerminalTool_InCodingWorkspace_RejectsDisabledBuildTestAndShellCommands()
    {
        using var scope = new CodingTestScope();
        var catalog = CommandCatalog.CreateDefault();
        var terminalTools = TerminalTool.Register(
            scope.Registry,
            catalog,
            new ApplicationCatalog([]),
            terminalScope: "terminal:session",
            applicationScope: "application:session",
            workingDirectoryRoot: scope.WorkspaceRoot);

        foreach (string blocked in new[] { "dotnet-build", "dotnet-test", "cmd", "powershell", "npm", "python" })
        {
            var result = await DispatchAsync(
                terminalTools,
                scope.WorkspaceRoot,
                "terminal.run",
                new { commandId = blocked });
            Assert.Equal(ExecutionStatus.Rejected, result.Status);
        }
    }

    // -------------------------------------------------------------------------
    // 7. project.patch & ProjectChangeTracker
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ProjectPatch_LineRangeAndOldText_JournalRecoveryAndChangeTrackerStages()
    {
        using var scope = new CodingTestScope();
        scope.WriteWorkspaceFile("MathHelper.cs", "line1\nline2\nline3\nline4\n");
        scope.WriteWorkspaceFile("Dupes.cs", "return 1;\nreturn 1;\n");

        var ws = scope.OpenWorkspace(writable: true);
        var journal = scope.OpenJournal();
        var combined = new CombinedRegistry(
            FilesystemTool.Register(ws, journal),
            ProjectTool.Register(ws, journal, scope.Registry, CommandCatalog.CreateDefault()));

        string mathPath = scope.WorkspacePath("MathHelper.cs");
        string initialSha = CodingTestScope.Sha256Of(mathPath);

        // 1. Line-range patch (Sensitive)
        var linePatch = await DispatchAsync(
            combined,
            scope.WorkspaceRoot,
            "project.patch",
            new { path = "MathHelper.cs", sha256 = initialSha, startLine = 2, endLine = 3, replacement = "line2_patched\nline3_patched" },
            onReview: req =>
            {
                Assert.Equal(Risk.Sensitive, req.Action.Risk);
                Assert.Contains("Lines 2-3", req.Action.Details.ReviewPreview);
            });
        var lineEvidence = VerifiedEvidence<ProjectPatchEvidence>(linePatch);
        Assert.Equal(2, lineEvidence.LinesReplaced);
        Assert.NotNull(lineEvidence.RecoveryId);
        Assert.Equal("line1\nline2_patched\nline3_patched\nline4\n", File.ReadAllText(mathPath));

        // 2. Unique oldText patch using updated sha256
        var textPatch = await DispatchAsync(
            combined,
            scope.WorkspaceRoot,
            "project.patch",
            new { path = "MathHelper.cs", sha256 = lineEvidence.Sha256, oldText = "line4", replacement = "line4_patched" });
        var textEvidence = VerifiedEvidence<ProjectPatchEvidence>(textPatch);
        Assert.Equal(1, textEvidence.LinesReplaced);
        Assert.Equal("line1\nline2_patched\nline3_patched\nline4_patched\n", File.ReadAllText(mathPath));

        // 3. Stale sha256 rejection
        var stale = await DispatchAsync(
            combined,
            scope.WorkspaceRoot,
            "project.patch",
            new { path = "MathHelper.cs", sha256 = initialSha, oldText = "line1", replacement = "nope" });
        Assert.Equal(ExecutionStatus.Rejected, stale.Status);

        // 4. Non-unique oldText rejection
        string dupesSha = CodingTestScope.Sha256Of(scope.WorkspacePath("Dupes.cs"));
        var nonUnique = await DispatchAsync(
            combined,
            scope.WorkspaceRoot,
            "project.patch",
            new { path = "Dupes.cs", sha256 = dupesSha, oldText = "return 1;", replacement = "return 2;" });
        Assert.Equal(ExecutionStatus.Rejected, nonUnique.Status);

        // 5. ProjectChangeTracker computes diffs and reports FilesystemVerified
        var tracked = ProjectChangeTracker.Collect(ws, journal);
        Assert.Equal(2, tracked.Count);
        Assert.All(tracked, r =>
        {
            Assert.Equal(VerificationStage.FilesystemVerified, r.Stage);
            Assert.True(r.RecoveryAvailable);
            Assert.NotNull(r.Diff);
            Assert.True(r.Diff!.AddedCount > 0);
        });

        // 6. Recover latest patch via filesystem.recover (HighImpact)
        var recoverResult = await DispatchAsync(
            combined,
            scope.WorkspaceRoot,
            "filesystem.recover",
            new { recoveryId = textEvidence.RecoveryId!.Value.ToString("D") });
        VerifiedEvidence<FilesystemEvidence>(recoverResult);
        Assert.Equal("line1\nline2_patched\nline3_patched\nline4\n", File.ReadAllText(mathPath));

        // After recovery, record becomes Restored (RecoveryAvailable == false, still FilesystemVerified with displaced diff)
        var afterRecover = ProjectChangeTracker.Collect(ws, journal);
        var restoredRecord = Assert.Single(afterRecover, r => r.RecoveryId == textEvidence.RecoveryId);
        Assert.Equal(VerificationStage.FilesystemVerified, restoredRecord.Stage);
        Assert.False(restoredRecord.RecoveryAvailable);
        Assert.NotNull(restoredRecord.Diff);

        // 7. Simulated pending/interrupted journal record -> VerificationStage.Uncertain
        File.Delete(Path.Combine(journal.Root, $"{lineEvidence.RecoveryId.Value:N}.ready.json"));
        var withPending = ProjectChangeTracker.Collect(ws, journal);
        var pendingRecord = Assert.Single(withPending, r => r.RecoveryId == lineEvidence.RecoveryId);
        Assert.Equal(VerificationStage.Uncertain, pendingRecord.Stage);

        // 8. Session action / ExecutionEvent rejection & uncertainty mapping
        var syntheticActions = new[]
        {
            new AgentAction("project.patch", new ToolResult(ExecutionStatus.Rejected, "Stale sha256", Failure: FailureKind.Validation)),
            new AgentAction("project.patch", new ToolResult(ExecutionStatus.Unverified, "Interrupted", Failure: FailureKind.Verification))
        };
        var syntheticEvents = new[]
        {
            new ExecutionEvent(1, DateTimeOffset.UtcNow, Guid.NewGuid(), Guid.NewGuid(), ActionState.Denied, FailureKind.UserDenied, "project.patch", PermissionMode.AskMe, PolicyDecision.Review)
        };
        var actionRecords = ProjectChangeTracker.Collect(ws, journal: null, sessionActions: syntheticActions, events: syntheticEvents);
        Assert.Equal(3, actionRecords.Count);
        Assert.Equal(2, actionRecords.Count(r => r.Stage == VerificationStage.Rejected));
        Assert.Single(actionRecords, r => r.Stage == VerificationStage.Uncertain);
    }

    // -------------------------------------------------------------------------
    // 8. End-to-End Offline Coding Demo & Failure/Protocol Matrix
    // -------------------------------------------------------------------------

    [Fact]
    public async Task AgentCodingWorkflow_EndToEndCreateDetectSearchPatchVerifyAndRecover()
    {
        using var scope = new CodingTestScope();

        // Create a synthetic .NET project inside the workspace
        scope.WriteWorkspaceFile("DemoApp.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        scope.WriteWorkspaceFile("Program.cs",
            """
            Console.WriteLine("TODO: greet");
            return 0;
            """);

        var ws = scope.OpenWorkspace(writable: true);
        var journal = scope.OpenJournal();
        var detected = ProjectDetector.Detect(ws);
        Assert.Equal("C# / .NET", detected.PrimaryKind);
        Assert.False(detected.BuildTestStatus.BuildEnabled);
        Assert.False(detected.BuildTestStatus.TestEnabled);

        const string approvedDest = "https://api.openai.com/v1";
        var combined = new CombinedRegistry(
            FilesystemTool.Register(ws, journal, approvedReadDestination: approvedDest),
            ProjectTool.Register(ws, journal, scope.Registry, CommandCatalog.CreateDefault(), approvedReadDestination: approvedDest));

        var highImpactRequests = new List<ApprovalRequest>();
        UserAuthority? auth = null;
        var approval = new ApprovalStub((req, _) =>
        {
            if (req.Action.Risk == Risk.HighImpact)
                highImpactRequests.Add(req);
            return Task.FromResult(auth!.Approve(req));
        });

        using var task = CreateTask(combined, ws.Root, out auth, PermissionMode.AskMe, approval, ExecutionTask.AgentBudget);

        string programSha = CodingTestScope.Sha256Of(scope.WorkspacePath("Program.cs"));
        Guid? patchRecoveryId = null;

        var agent = new ScriptedAgent((req, _) =>
        {
            if (req.Exchanges.Count == 0)
            {
                return Task.FromResult(new AgentReply(
                    "Inspecting project overview.",
                    [new ToolRequest("step-1", "project.overview", "{}")]));
            }

            if (req.Exchanges.Count == 1)
            {
                var overviewFb = Assert.Single(req.Exchanges[0].Results);
                Assert.True(overviewFb.Verified);
                Assert.Contains("C# / .NET", overviewFb.Data!);

                return Task.FromResult(new AgentReply(
                    "Searching for TODO marker.",
                    [new ToolRequest("step-2", "project.search_text", JsonSerializer.Serialize(new { query = "TODO", extension = ".cs" }))]));
            }

            if (req.Exchanges.Count == 2)
            {
                var searchFb = Assert.Single(req.Exchanges[1].Results);
                Assert.True(searchFb.Verified);
                Assert.Contains("Program.cs", searchFb.Data!);

                return Task.FromResult(new AgentReply(
                    "Creating Helper.cs and patching Program.cs.",
                    [
                        new ToolRequest("step-3", "file.create", JsonSerializer.Serialize(new
                        {
                            fileName = "Helper.cs",
                            content = "public static class Helper { public static string Greet() => \"Hello KYNOVELT\"; }\n"
                        })),
                        new ToolRequest("step-4", "project.patch", JsonSerializer.Serialize(new
                        {
                            path = "Program.cs",
                            sha256 = programSha,
                            oldText = "Console.WriteLine(\"TODO: greet\");",
                            replacement = "Console.WriteLine(Helper.Greet());"
                        }))
                    ]));
            }

            if (req.Exchanges.Count == 3)
            {
                Assert.Equal(2, req.Exchanges[2].Results.Count);
                Assert.All(req.Exchanges[2].Results, fb => Assert.True(fb.Verified));
                patchRecoveryId = req.Exchanges[2].Results[1].RecoveryId;
                Assert.NotNull(patchRecoveryId);

                return Task.FromResult(new AgentReply(
                    "Verifying updated files via metadata.",
                    [
                        new ToolRequest("step-5", "file.metadata", JsonSerializer.Serialize(new { path = "Helper.cs" })),
                        new ToolRequest("step-6", "file.metadata", JsonSerializer.Serialize(new { path = "Program.cs" }))
                    ]));
            }

            Assert.All(req.Exchanges[3].Results, fb => Assert.True(fb.Verified));
            return Task.FromResult(new AgentReply("Coding objective complete and filesystem verified.", []));
        });

        var outcome = await task.RunAgentAsync(
            new UserInstruction("Create Helper.cs, update Program.cs, and verify changes."),
            agent,
            [],
            nativeFunctions: true,
            TimeSpan.FromSeconds(10),
            AgentLimits.Default,
            CancellationToken.None);

        Assert.Equal(ExecutionStatus.Verified, outcome.Status);
        Assert.Equal(6, outcome.Actions.Count);
        Assert.Single(highImpactRequests, r => r.Action.Tool == "project.search_text");
        Assert.Contains("Helper.Greet()", File.ReadAllText(scope.WorkspacePath("Program.cs")));
        Assert.True(File.Exists(scope.WorkspacePath("Helper.cs")));

        // Verify tracked diffs and recover the Program.cs patch
        var changes = ProjectChangeTracker.Collect(ws, journal, outcome.Actions, task.Events);
        var patchChange = Assert.Single(changes, c => c.ToolName == "project.patch");
        Assert.Equal(VerificationStage.FilesystemVerified, patchChange.Stage);
        Assert.NotNull(patchChange.Diff);
        Assert.Contains("+Console.WriteLine(Helper.Greet());", patchChange.Diff!.UnifiedText);

        var recoverResult = await DispatchAsync(
            combined,
            ws.Root,
            "filesystem.recover",
            new { recoveryId = patchRecoveryId!.Value.ToString("D") });
        VerifiedEvidence<FilesystemEvidence>(recoverResult);
        Assert.Contains("TODO: greet", File.ReadAllText(scope.WorkspacePath("Program.cs")));
    }

    [Fact]
    public async Task AgentCodingWorkflow_HandlesDenialStaleEditPartialFailureCancellationAndEmergencyStop()
    {
        using var scope = new CodingTestScope();
        scope.WriteWorkspaceFile("Target.cs", "int x = 1;\n");
        var ws = scope.OpenWorkspace(writable: true);
        var journal = scope.OpenJournal();
        var tools = new CombinedRegistry(
            FilesystemTool.Register(ws, journal, approvedReadDestination: "https://api.openai.com/v1"),
            ProjectTool.Register(ws, journal, scope.Registry, CommandCatalog.CreateDefault(), approvedReadDestination: "https://api.openai.com/v1"));

        // 1. Denial of HighImpact search
        using (var denyTask = CreateTask(tools, ws.Root, out _, PermissionMode.AskMe, ApprovalStub.AlwaysDeny()))
        {
            var denyAgent = new ScriptedAgent((_, _) => Task.FromResult(new AgentReply(
                "Searching.",
                [new ToolRequest("d1", "project.search_text", JsonSerializer.Serialize(new { query = "int" }))])));
            var res = await denyTask.RunAgentAsync(new("Search"), denyAgent, [], true, TimeSpan.FromSeconds(5), AgentLimits.Default, default);
            Assert.Equal(ExecutionStatus.Denied, res.Status);
            Assert.Equal(1, denyAgent.Calls);
        }

        // 2. Stale edit + partial failure hitting MaxFailures
        using (var failTask = CreateTask(tools, ws.Root, out _, PermissionMode.AskMe))
        {
            var failAgent = new ScriptedAgent((req, _) =>
            {
                if (req.Exchanges.Count == 0)
                {
                    return Task.FromResult(new AgentReply(
                        "Trying stale hash patch.",
                        [new ToolRequest("f1", "project.patch", JsonSerializer.Serialize(new
                        {
                            path = "Target.cs",
                            sha256 = new string('0', 64),
                            oldText = "int x = 1;",
                            replacement = "int x = 2;"
                        }))]));
                }

                return Task.FromResult(new AgentReply(
                    "Trying another invalid patch.",
                    [new ToolRequest("f2", "project.patch", JsonSerializer.Serialize(new
                    {
                        path = "Target.cs",
                        sha256 = CodingTestScope.Sha256Of(scope.WorkspacePath("Target.cs")),
                        oldText = "nonexistent",
                        replacement = "int x = 2;"
                    }))]));
            });

            var res = await failTask.RunAgentAsync(
                new("Patch with stale hash."),
                failAgent,
                [],
                true,
                TimeSpan.FromSeconds(5),
                AgentLimits.Default with { MaxFailures = 2 },
                default);
            Assert.Equal(ExecutionStatus.LimitReached, res.Status);
            Assert.Equal(FailureKind.Budget, res.Failure);
            Assert.Equal(2, res.Actions.Count);
            Assert.All(res.Actions, a => Assert.Equal(ExecutionStatus.Rejected, a.Result.Status));
            Assert.Equal("int x = 1;\n", File.ReadAllText(scope.WorkspacePath("Target.cs")));
        }

        // 2b. Partial failure (1 failure < MaxFailures=2, followed by verified action and summary)
        using (var partialTask = CreateTask(tools, ws.Root, out _, PermissionMode.AskMe))
        {
            var partialAgent = new ScriptedAgent((req, _) =>
            {
                if (req.Exchanges.Count == 0)
                {
                    return Task.FromResult(new AgentReply(
                        "Trying stale hash patch.",
                        [new ToolRequest("p1", "project.patch", JsonSerializer.Serialize(new
                        {
                            path = "Target.cs",
                            sha256 = new string('0', 64),
                            oldText = "int x = 1;",
                            replacement = "int x = 2;"
                        }))]));
                }

                if (req.Exchanges.Count == 1)
                {
                    return Task.FromResult(new AgentReply(
                        "Inspecting overview after failure.",
                        [new ToolRequest("p2", "project.overview", "{}")]));
                }

                return Task.FromResult(new AgentReply("Completed with partial failure.", []));
            });

            var res = await partialTask.RunAgentAsync(
                new("Recover after partial failure."),
                partialAgent,
                [],
                true,
                TimeSpan.FromSeconds(5),
                AgentLimits.Default with { MaxFailures = 2 },
                default);
            Assert.Equal(ExecutionStatus.CompletedWithFailures, res.Status);
            Assert.Equal(2, res.Actions.Count);
            Assert.Equal(ExecutionStatus.Rejected, res.Actions[0].Result.Status);
            Assert.Equal(ExecutionStatus.Verified, res.Actions[1].Result.Status);
        }

        // 3. Cancellation before execution
        using (var cancelTask = CreateTask(tools, ws.Root, out _, PermissionMode.AskMe))
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var cancelAgent = new ScriptedAgent((_, _) => Task.FromResult(new AgentReply("noop", [])));
            var res = await cancelTask.RunAgentAsync(new("Cancel"), cancelAgent, [], true, TimeSpan.FromSeconds(5), AgentLimits.Default, cts.Token);
            Assert.Equal(ExecutionStatus.Cancelled, res.Status);
            Assert.Equal(0, cancelAgent.Calls);
        }

        // 4. Emergency stop during pending HighImpact approval
        var enteredReview = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReview = new TaskCompletionSource<ApprovalResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowApproval = new ApprovalStub((_, _) =>
        {
            enteredReview.TrySetResult();
            return releaseReview.Task;
        });

        using (var stopTask = CreateTask(tools, ws.Root, out _, PermissionMode.AskMe, slowApproval))
        {
            var stopAgent = new ScriptedAgent((_, _) => Task.FromResult(new AgentReply(
                "Proposing git diff.",
                [new ToolRequest("s1", "project.git_diff", JsonSerializer.Serialize(new { staged = false }))])));

            var pending = stopTask.RunAgentAsync(new("Diff and stop."), stopAgent, [], true, TimeSpan.FromSeconds(10), AgentLimits.Default, default);
            await enteredReview.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ((IEmergencyStop)stopTask).Stop();
            var stoppedOutcome = await pending;
            releaseReview.TrySetResult(null);

            Assert.Equal(ExecutionStatus.Cancelled, stoppedOutcome.Status);
            Assert.Equal(TaskState.Stopped, stopTask.State);
        }
    }

    [Theory]
    [InlineData(ApiProtocol.ChatCompletions)]
    [InlineData(ApiProtocol.Responses)]
    [InlineData(ApiProtocol.Gemini)]
    [InlineData(ApiProtocol.AnthropicMessages)]
    public async Task ProjectTools_SerializeSchemasAndRoundTripAcrossAllProviderProtocols(ApiProtocol protocol)
    {
        using var scope = new CodingTestScope();
        var ws = scope.OpenWorkspace(writable: true);
        var journal = scope.OpenJournal();
        var tools = ProjectTool.Register(
            ws,
            journal,
            scope.Registry,
            CommandCatalog.CreateDefault(),
            approvedReadDestination: "https://provider.invalid/v1");
        Assert.Equal(5, tools.Declarations.Count);

        const string secret = "coding-test-api-secret-never-leak";
        var config = ProviderConfiguration.From("Fixture", "https://provider.invalid/v1", "fixture-model", 10, protocol);
        using var credential = new SessionCredential(config, secret);

        var bodies = new List<string>();
        using var provider = new ProviderConnection(config, credential, new MockHttpHandler(async req =>
        {
            string body = await req.Content!.ReadAsStringAsync();
            Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
            bodies.Add(body);
            return bodies.Count == 1 ? ProjectToolCallReply(protocol) : ProjectFinalReply(protocol);
        }));

        var request = new AgentRequest(
            "Inspect project overview.",
            [],
            tools.Declarations,
            [],
            AgentLimits.Default.MaxContextBytes,
            AgentLimits.Default.MaxOutputBytes);

        var first = await provider.ContinueAsync(request, CancellationToken.None);
        var call = Assert.Single(first.Calls);
        Assert.Equal("project.overview", call.Name);

        var recoveryId = Guid.NewGuid();
        var feedback = new ToolFeedback(
            "Verified",
            "None",
            "The application independently verified the result.",
            true,
            null,
            """{"primaryKind":"C# / .NET","buildEnabled":false,"testEnabled":false}""",
            recoveryId);
        var second = await provider.ContinueAsync(request with { Exchanges = [new(first, [feedback])] }, CancellationToken.None);
        Assert.Equal("done", second.Text);

        foreach (string wireName in tools.Declarations.Select(d => d.WireName))
            Assert.Contains(wireName, bodies[0], StringComparison.Ordinal);
        Assert.Contains(recoveryId.ToString("D"), bodies[1], StringComparison.Ordinal);
    }

    private static string ProjectToolCallReply(ApiProtocol protocol) => protocol switch
    {
        ApiProtocol.ChatCompletions => """{"choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","content":"","tool_calls":[{"id":"call_1","type":"function","function":{"name":"project_overview","arguments":"{}"}}]}}]}""",
        ApiProtocol.Responses => """{"status":"completed","output":[{"type":"function_call","status":"completed","call_id":"call_1","name":"project_overview","arguments":"{}"}]}""",
        ApiProtocol.Gemini => """{"candidates":[{"finishReason":"STOP","content":{"role":"model","parts":[{"functionCall":{"id":"call_1","name":"project_overview","args":{}}}]}}]}""",
        ApiProtocol.AnthropicMessages => """{"type":"message","role":"assistant","stop_reason":"tool_use","content":[{"type":"tool_use","id":"call_1","name":"project_overview","input":{}}]}""",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol))
    };

    private static string ProjectFinalReply(ApiProtocol protocol) => protocol switch
    {
        ApiProtocol.ChatCompletions => """{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"done"}}]}""",
        ApiProtocol.Responses => """{"status":"completed","output":[{"type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"done"}]}]}""",
        ApiProtocol.Gemini => """{"candidates":[{"finishReason":"STOP","content":{"role":"model","parts":[{"text":"done"}]}}]}""",
        ApiProtocol.AnthropicMessages => """{"type":"message","role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"done"}]}""",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol))
    };

    [Theory]
    [InlineData("[include]\npath = example.ini\n")]
    [InlineData("[filter \"fixture\"]\nrequired = false\n")]
    [InlineData("[extensions]\nworktreeConfig = true\n")]
    [InlineData("[core]\nworktree = other\n")]
    public async Task GitInspectionRejectsUnsupportedConfigBeforeLaunching(string configSection)
    {
        string git = RequireGitExe();
        using var scratch = new CodingTestScope();
        await RunRawGitAsync(git, scratch.WorkspaceRoot, "init");
        File.AppendAllText(Path.Combine(scratch.WorkspaceRoot, ".git", "config"), "\n" + configSection);
        var result = await new ProjectGitService().InspectStatusAsync(scratch.OpenWorkspace(false), scratch.Registry, default);
        Assert.True(result.IsRepository);
        Assert.False(result.RootVerified);
        Assert.Empty(scratch.Registry.Snapshot());
    }

    [Fact]
    public async Task GitDiffWithholdsProtectedPathsAcrossAWholeStagedDiff()
    {
        string git = RequireGitExe();
        using var scratch = new CodingTestScope();
        await RunRawGitAsync(git, scratch.WorkspaceRoot, "init");
        File.WriteAllText(Path.Combine(scratch.WorkspaceRoot, ".env"), "private fixture content without a credential format\n");
        scratch.WriteWorkspaceFile("Notes.md", "ordinary fixture content\n");
        const string researchFile = "AI_REFERENCES/Fixture.md";
        scratch.WriteWorkspaceFile(researchFile, "research fixture content\n");
        await RunRawGitAsync(git, scratch.WorkspaceRoot, "add", "--", ".env", "Notes.md", researchFile);
        var scope = scratch.OpenWorkspace(false);
        var gitService = new ProjectGitService();
        var status = await gitService.InspectStatusAsync(scope, scratch.Registry, default);
        Assert.Equal("Notes.md", Assert.Single(status.Changes).RelativePath);
        await Assert.ThrowsAsync<RejectedRequest>(() => gitService.InspectDiffAsync(scope, scratch.Registry, researchFile,
            staged: true, knownCredential: null, token: default));
        var result = await gitService.InspectDiffAsync(scope, scratch.Registry, null,
            staged: true, knownCredential: null, token: default);
        Assert.Null(result.Error);
        Assert.True(result.RootVerified);
        Assert.True(result.Redacted);
        Assert.Contains("ordinary fixture content", result.DiffText);
        Assert.DoesNotContain("private fixture content", result.DiffText);
        Assert.DoesNotContain(".env", result.DiffText);
        Assert.DoesNotContain("research fixture content", result.DiffText);
        Assert.DoesNotContain("AI_REFERENCES", result.DiffText);
    }

    [Fact]
    public void GitPatchHeadersMustMatchThePreviouslyInspectedPaths()
    {
        const string expected = "diff --git a/Notes.md b/Notes.md\n+sample text\n";
        Assert.True(ProjectGitService.MatchesApprovedDiffPaths(expected, ["Notes.md"]));
        Assert.False(ProjectGitService.MatchesApprovedDiffPaths(expected + "diff --git a/Other.md b/Other.md\n", ["Notes.md"]));
    }
}

