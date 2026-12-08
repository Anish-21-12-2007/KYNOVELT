using System.Text;
using System.Text.Json;
using System.Xml;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

/// <summary>
/// Broad categories for deterministic local project detection.
/// </summary>
public enum ProjectKind
{
    Unknown,
    Generic,
    DotNet,
    JavaScript,
    TypeScript,
    Python,
    Java,
    Cpp,
    Web
}

/// <summary>
/// Result of deterministic, non-executing local project detection.
/// </summary>
public sealed record ProjectDetectionResult(
    string WorkspaceRoot,
    string PrimaryKind,
    IReadOnlyList<string> Languages,
    IReadOnlyList<string> Frameworks,
    IReadOnlyList<string> Markers,
    IReadOnlyList<string> Warnings,
    BuildTestPolicyStatus BuildTestStatus);

/// <summary>
/// Result of exclusive starter project creation inside an authorized writable workspace.
/// </summary>
public sealed record StarterProjectResult(
    string FolderPath,
    string RelativePath,
    string TemplateKind,
    IReadOnlyList<string> CreatedFiles);

/// <summary>
/// Detects project ecosystems, frameworks, and safe manifests via <see cref="AuthorizedWorkspace"/>,
/// <see cref="EntryLease"/>, and <see cref="WindowsEntries"/> without executing any project scripts or plugins.
/// </summary>
public static class ProjectDetector
{
    public const string DisabledBuildTestSummary =
        "KYNOVELT verifies approved file changes by reading them back. Build and test execution are disabled.";

    private const int MaxDetectionEntries = 256;

    public static BuildTestPolicyStatus DefaultBuildTestPolicy { get; } =
        new(false, false, DisabledBuildTestSummary);

    private static readonly string[] KnownNodeFrameworks =
    [
        "react", "next", "vite", "typescript", "vue", "svelte", "express", "electron", "tailwindcss", "vitest", "jest", "playwright"
    ];

    private static readonly string[] KnownPythonFrameworks =
    [
        "django", "fastapi", "flask", "pytest", "pydantic", "numpy", "pandas"
    ];

    /// <summary>
    /// Converts a <see cref="ProjectKind"/> enum value to its display label.
    /// </summary>
    public static string KindLabel(ProjectKind kind) => kind switch
    {
        ProjectKind.DotNet => "C# / .NET",
        ProjectKind.TypeScript => "TypeScript",
        ProjectKind.JavaScript => "JavaScript",
        ProjectKind.Python => "Python",
        ProjectKind.Java => "Java",
        ProjectKind.Cpp => "C / C++",
        ProjectKind.Web => "HTML / CSS / Web",
        ProjectKind.Generic => "Generic",
        _ => "Unknown"
    };

    /// <summary>
    /// Runs bounded synchronous local project detection without executing any project commands.
    /// </summary>
    public static ProjectDetectionResult Detect(AuthorizedWorkspace scope, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return DetectCore(scope, gitStatus: null, token);
    }

    /// <summary>
    /// Runs bounded local project detection with optional hardened <see cref="ProjectGitService"/> verification.
    /// </summary>
    public static async Task<ProjectDetectionResult> DetectAsync(
        AuthorizedWorkspace scope,
        ProjectGitService? gitService = null,
        ProcessSessionRegistry? registry = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        GitStatusResult? gitStatus = null;
        if (gitService != null && registry != null)
        {
            gitStatus = await gitService.InspectStatusAsync(scope, registry, token).ConfigureAwait(false);
        }
        return DetectCore(scope, gitStatus, token);
    }

    /// <summary>
    /// Creates a safe starter subfolder and README/manifest inside an already-authorized writable parent workspace
    /// using exclusive no-overwrite <see cref="WindowsEntries"/> creation.
    /// </summary>
    public static StarterProjectResult CreateStarterProject(
        AuthorizedWorkspace writableParent,
        string folderName,
        string templateKind)
    {
        ArgumentNullException.ThrowIfNull(writableParent);
        if (!writableParent.Writable)
            throw new RejectedRequest("Creating a starter project requires a writable workspace.");

        if (string.IsNullOrWhiteSpace(folderName))
            throw new RejectedRequest("Project folder name is required.");

        string trimmedFolder = folderName.Trim();
        FileCreate.ValidateLeaf(trimmedFolder);
        AuthorizedWorkspace.CheckProtectedName(trimmedFolder);

        string normalizedTemplate = NormalizeTemplateKind(templateKind);
        var filesToCreate = BuildStarterFiles(trimmedFolder, normalizedTemplate);

        string folderPath = writableParent.Resolve(trimmedFolder);
        var createdFiles = new List<string>(filesToCreate.Count);

        using var lease = new EntryLease();
        var parentHandle = writableParent.Pin(lease);

        using (var existing = WindowsEntries.Open(parentHandle, trimmedFolder, WindowsEntries.Read, null, optional: true))
        {
            if (existing != null)
                throw new RejectedRequest("Destination project folder already exists.");
        }

        using var folderHandle = WindowsEntries.Open(
            parentHandle,
            trimmedFolder,
            WindowsEntries.Read,
            directory: true,
            create: true,
            share: FileShare.Read)!;
        EntryLease.Check(folderHandle, folderPath, true);

        foreach (var (leaf, content) in filesToCreate)
        {
            FileCreate.ValidateLeaf(leaf);
            AuthorizedWorkspace.CheckProtectedName(leaf);
            string filePath = writableParent.Resolve(Path.Combine(trimmedFolder, leaf));
            byte[] utf8 = Encoding.UTF8.GetBytes(content);
            if (utf8.Length > FileCreate.MaxContentBytes)
                throw new RejectedRequest("Starter file exceeds the 16 KiB creation bound.");

            using var fileHandle = WindowsEntries.Open(
                folderHandle,
                leaf,
                WindowsEntries.Write,
                directory: false,
                create: true,
                share: FileShare.Read)!;
            EntryLease.Check(fileHandle, filePath, false);
            EntryContent.Write(fileHandle, utf8, CancellationToken.None);
            createdFiles.Add(Path.GetRelativePath(writableParent.Root, filePath));
        }

        return new StarterProjectResult(folderPath, trimmedFolder, normalizedTemplate, createdFiles.AsReadOnly());
    }

    private static ProjectDetectionResult DetectCore(
        AuthorizedWorkspace scope,
        GitStatusResult? gitStatus,
        CancellationToken token)
    {
        var languages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var frameworks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var markers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();

        var foundKinds = new List<(ProjectKind Kind, int Depth)>();
        bool anyWorkspaceEntry = false;

        using var lease = new EntryLease();
        var rootHandle = scope.Pin(lease);

        if (gitStatus != null)
        {
            if (gitStatus.IsRepository && gitStatus.RootVerified)
                markers.Add("git");
            else if (gitStatus.IsRepository && !gitStatus.RootVerified)
                warnings.Add("Git repository root does not match the authorized workspace root.");
        }
        else
        {
            try
            {
                using var gitProbe = WindowsEntries.Open(rootHandle, ".git", WindowsEntries.Read, null, optional: true);
                if (gitProbe != null)
                {
                    EntryLease.Check(gitProbe, Path.Combine(scope.Root, ".git"));
                    markers.Add("git");
                    anyWorkspaceEntry = true;
                }
            }
            catch (Exception ex) when (ex is IOException or RejectedRequest)
            {
                warnings.Add("Skipped unreadable or reparse .git entry.");
            }
        }

        int inspected = 0;
        ScanDirectory(rootHandle, scope.Root, depth: 1);

        void ScanDirectory(SafeFileHandle dirHandle, string dirPath, int depth)
        {
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(dirPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }

            foreach (string entryPath in entries)
            {
                token.ThrowIfCancellationRequested();
                if (++inspected > MaxDetectionEntries)
                {
                    warnings.Add($"Detection scan capped at {MaxDetectionEntries} entries.");
                    return;
                }

                if (entryPath.Length > 240) continue;

                string name = Path.GetFileName(entryPath);
                string relative = Path.GetRelativePath(scope.Root, entryPath);
                if (ProjectIndexer.IsResearchPath(relative))
                    continue;

                try
                {
                    using var handle = WindowsEntries.Open(dirHandle, name, WindowsEntries.Read, null, optional: true);
                    if (handle == null) continue;
                    var info = EntryLease.Check(handle, entryPath);

                    if (info.Directory && ProjectIndexer.DefaultExcludedDirectories.Contains(name))
                        continue;

                    if (scope.Resolve(relative) != entryPath)
                        continue;

                    anyWorkspaceEntry = true;

                    if (info.Directory)
                    {
                        if (depth < 2)
                            ScanDirectory(handle, entryPath, depth + 1);
                        continue;
                    }

                    WindowsEntries.RequireDefaultStream(handle);
                    InspectFile(handle, name, relative, depth, info.Length);
                }
                catch (RejectedRequest) { }
                catch (IOException) { }
            }
        }

        void InspectFile(SafeFileHandle handle, string name, string relative, int depth, long length)
        {
            string ext = Path.GetExtension(name).ToLowerInvariant();
            string lower = name.ToLowerInvariant();

            if (lower.StartsWith("readme", StringComparison.Ordinal))
                markers.Add(relative);

            if (ext is ".sln" or ".slnx")
            {
                markers.Add(relative);
                languages.Add("C#");
                frameworks.Add(".NET");
                foundKinds.Add((ProjectKind.DotNet, depth));
                return;
            }

            if (ext == ".csproj")
            {
                markers.Add(relative);
                languages.Add("C#");
                frameworks.Add(".NET");
                foundKinds.Add((ProjectKind.DotNet, depth));
                ParseCsproj(handle, relative, length);
                return;
            }

            if (lower == "package.json")
            {
                markers.Add(relative);
                languages.Add("JavaScript");
                bool isTs = ParsePackageJson(handle, relative, length);
                foundKinds.Add((isTs ? ProjectKind.TypeScript : ProjectKind.JavaScript, depth));
                return;
            }

            if (lower == "tsconfig.json")
            {
                markers.Add(relative);
                languages.Add("TypeScript");
                frameworks.Add("TypeScript");
                ValidateJsonReadOnly(handle, relative, length, allowComments: true);
                foundKinds.Add((ProjectKind.TypeScript, depth));
                return;
            }

            if (lower is "pyproject.toml" or "requirements.txt")
            {
                markers.Add(relative);
                languages.Add("Python");
                ParsePythonManifest(handle, relative, length);
                foundKinds.Add((ProjectKind.Python, depth));
                return;
            }

            if (lower == "pom.xml")
            {
                markers.Add(relative);
                languages.Add("Java");
                ParsePomXml(handle, relative, length);
                foundKinds.Add((ProjectKind.Java, depth));
                return;
            }

            if (lower is "build.gradle" or "build.gradle.kts")
            {
                markers.Add(relative);
                languages.Add("Java");
                ParseGradle(handle, relative, length);
                foundKinds.Add((ProjectKind.Java, depth));
                return;
            }

            if (lower == "cmakelists.txt")
            {
                markers.Add(relative);
                languages.Add("C/C++");
                ParseCMake(handle, relative, length);
                foundKinds.Add((ProjectKind.Cpp, depth));
                return;
            }

            if (lower == "index.html" || ext is ".html" or ".htm")
            {
                if (lower == "index.html") markers.Add(relative);
                languages.Add("HTML");
                foundKinds.Add((ProjectKind.Web, depth + 2));
                return;
            }

            if (ext == ".css")
            {
                languages.Add("CSS");
                foundKinds.Add((ProjectKind.Web, depth + 2));
                return;
            }

            if (ext == ".cs") languages.Add("C#");
            else if (ext is ".ts" or ".tsx") { languages.Add("TypeScript"); foundKinds.Add((ProjectKind.TypeScript, depth + 3)); }
            else if (ext is ".js" or ".jsx" or ".mjs" or ".cjs") { languages.Add("JavaScript"); foundKinds.Add((ProjectKind.JavaScript, depth + 3)); }
            else if (ext == ".py") { languages.Add("Python"); foundKinds.Add((ProjectKind.Python, depth + 3)); }
            else if (ext == ".java") { languages.Add("Java"); foundKinds.Add((ProjectKind.Java, depth + 3)); }
            else if (ext is ".c" or ".cpp" or ".cc" or ".cxx" or ".h" or ".hpp") { languages.Add("C/C++"); foundKinds.Add((ProjectKind.Cpp, depth + 3)); }
        }

        string? TryReadManifestText(SafeFileHandle handle, string relative, long length)
        {
            if (length > EntryContent.MaxTextFile)
            {
                warnings.Add($"Manifest '{relative}' exceeds 256 KiB and was not parsed.");
                return null;
            }
            try
            {
                byte[] bytes = EntryContent.Read(handle, EntryContent.MaxTextFile, token);
                return EntryContent.Decode(bytes).Text;
            }
            catch (RejectedRequest)
            {
                warnings.Add($"Manifest '{relative}' could not be decoded as plain text.");
                return null;
            }
        }

        void ParseCsproj(SafeFileHandle handle, string relative, long length)
        {
            string? xml = TryReadManifestText(handle, relative, length);
            if (xml == null) return;

            try
            {
                using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = EntryContent.MaxTextFile
                });

                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element) continue;

                    if (reader.Name.Equals("Project", StringComparison.OrdinalIgnoreCase))
                    {
                        string? sdk = reader.GetAttribute("Sdk");
                        if (!string.IsNullOrWhiteSpace(sdk))
                        {
                            frameworks.Add(sdk);
                            if (sdk.Contains("Web", StringComparison.OrdinalIgnoreCase))
                                frameworks.Add("ASP.NET Core");
                        }
                    }
                    else if (reader.Name is "TargetFramework" or "TargetFrameworks")
                    {
                        string value = reader.ReadElementContentAsString();
                        foreach (string tfm in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            frameworks.Add(tfm);
                    }
                    else if (reader.Name == "UseWPF" &&
                             reader.ReadElementContentAsString().Equals("true", StringComparison.OrdinalIgnoreCase))
                    {
                        frameworks.Add("WPF");
                    }
                    else if (reader.Name == "UseWindowsForms" &&
                             reader.ReadElementContentAsString().Equals("true", StringComparison.OrdinalIgnoreCase))
                    {
                        frameworks.Add("Windows Forms");
                    }
                    else if (reader.Name == "PackageReference")
                    {
                        string? pkg = reader.GetAttribute("Include");
                        if (!string.IsNullOrWhiteSpace(pkg))
                        {
                            if (pkg.StartsWith("xunit", StringComparison.OrdinalIgnoreCase)) frameworks.Add("xUnit");
                            else if (pkg.StartsWith("NUnit", StringComparison.OrdinalIgnoreCase)) frameworks.Add("NUnit");
                            else if (pkg.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase)) frameworks.Add("MSTest");
                            else if (pkg.Contains("AspNetCore", StringComparison.OrdinalIgnoreCase)) frameworks.Add("ASP.NET Core");
                        }
                    }
                }
            }
            catch (XmlException)
            {
                warnings.Add($"Malformed XML in '{relative}'.");
            }
        }

        bool ParsePackageJson(SafeFileHandle handle, string relative, long length)
        {
            string? json = TryReadManifestText(handle, relative, length);
            if (json == null) return false;

            bool hasTs = false;
            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;

                foreach (string section in new[] { "dependencies", "devDependencies", "peerDependencies" })
                {
                    if (!doc.RootElement.TryGetProperty(section, out var deps) || deps.ValueKind != JsonValueKind.Object)
                        continue;

                    foreach (var prop in deps.EnumerateObject())
                    {
                        if (prop.Name.Equals("typescript", StringComparison.OrdinalIgnoreCase))
                        {
                            hasTs = true;
                            languages.Add("TypeScript");
                            frameworks.Add("TypeScript");
                        }

                        foreach (string hint in KnownNodeFrameworks)
                        {
                            if (prop.Name.Equals(hint, StringComparison.OrdinalIgnoreCase) ||
                                prop.Name.Equals($"@{hint}/core", StringComparison.OrdinalIgnoreCase))
                            {
                                frameworks.Add(hint);
                            }
                        }
                    }
                }
            }
            catch (JsonException)
            {
                warnings.Add($"Malformed JSON in '{relative}'.");
            }

            return hasTs;
        }

        void ValidateJsonReadOnly(SafeFileHandle handle, string relative, long length, bool allowComments)
        {
            string? json = TryReadManifestText(handle, relative, length);
            if (json == null) return;
            try
            {
                using var _ = JsonDocument.Parse(json, new JsonDocumentOptions
                {
                    MaxDepth = 32,
                    AllowTrailingCommas = allowComments,
                    CommentHandling = allowComments ? JsonCommentHandling.Skip : JsonCommentHandling.Disallow
                });
            }
            catch (JsonException)
            {
                warnings.Add($"Malformed JSON in '{relative}'.");
            }
        }

        void ParsePythonManifest(SafeFileHandle handle, string relative, long length)
        {
            string? content = TryReadManifestText(handle, relative, length);
            if (content == null) return;
            foreach (string hint in KnownPythonFrameworks)
            {
                if (content.Contains(hint, StringComparison.OrdinalIgnoreCase))
                    frameworks.Add(hint);
            }
        }

        void ParsePomXml(SafeFileHandle handle, string relative, long length)
        {
            string? xml = TryReadManifestText(handle, relative, length);
            if (xml == null) return;
            try
            {
                using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = EntryContent.MaxTextFile
                });
                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element) continue;
                    if (reader.Name is "artifactId" or "groupId")
                    {
                        string val = reader.ReadElementContentAsString();
                        if (val.Contains("spring-boot", StringComparison.OrdinalIgnoreCase))
                            frameworks.Add("Spring Boot");
                        else if (val.Contains("junit", StringComparison.OrdinalIgnoreCase))
                            frameworks.Add("JUnit");
                    }
                }
            }
            catch (XmlException)
            {
                warnings.Add($"Malformed XML in '{relative}'.");
            }
        }

        void ParseGradle(SafeFileHandle handle, string relative, long length)
        {
            string? content = TryReadManifestText(handle, relative, length);
            if (content == null) return;
            if (content.Contains("org.springframework.boot", StringComparison.OrdinalIgnoreCase))
                frameworks.Add("Spring Boot");
            if (content.Contains("junit", StringComparison.OrdinalIgnoreCase))
                frameworks.Add("JUnit");
        }

        void ParseCMake(SafeFileHandle handle, string relative, long length)
        {
            string? content = TryReadManifestText(handle, relative, length);
            if (content == null) return;
            if (content.Contains("cmake_minimum_required", StringComparison.OrdinalIgnoreCase) ||
                content.Contains("project(", StringComparison.OrdinalIgnoreCase))
            {
                frameworks.Add("CMake");
            }
        }

        ProjectKind primary = PickPrimaryKind(foundKinds, anyWorkspaceEntry, markers.Count > 0);

        return new ProjectDetectionResult(
            scope.Root,
            KindLabel(primary),
            languages.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            frameworks.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            markers.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            warnings.AsReadOnly(),
            DefaultBuildTestPolicy);
    }

    private static ProjectKind PickPrimaryKind(
        List<(ProjectKind Kind, int Depth)> foundKinds,
        bool anyWorkspaceEntry,
        bool hasMarkers)
    {
        if (foundKinds.Count > 0)
        {
            return foundKinds
                .OrderBy(k => k.Depth)
                .ThenBy(k => Priority(k.Kind))
                .First().Kind;
        }

        return anyWorkspaceEntry && hasMarkers ? ProjectKind.Generic :
               anyWorkspaceEntry ? ProjectKind.Generic : ProjectKind.Unknown;

        static int Priority(ProjectKind kind) => kind switch
        {
            ProjectKind.DotNet => 1,
            ProjectKind.TypeScript => 2,
            ProjectKind.JavaScript => 3,
            ProjectKind.Python => 4,
            ProjectKind.Java => 5,
            ProjectKind.Cpp => 6,
            ProjectKind.Web => 7,
            ProjectKind.Generic => 8,
            _ => 9
        };
    }

    private static string NormalizeTemplateKind(string templateKind)
    {
        if (string.IsNullOrWhiteSpace(templateKind))
            return "generic";

        return templateKind.Trim().ToLowerInvariant() switch
        {
            "dotnet" or "csharp" or "c#" or ".net" => "dotnet",
            "javascript" or "js" or "node" => "javascript",
            "typescript" or "ts" => "typescript",
            "python" or "py" => "python",
            "web" or "html" => "web",
            "generic" => "generic",
            _ => throw new RejectedRequest($"Unsupported starter project template '{templateKind}'.")
        };
    }

    public static IReadOnlyList<(string Leaf, string Content)> BuildStarterFiles(string folderName, string templateKind)
    {
        string readme = $"# {folderName}\n\nCreated inside an authorized KYNOVELT workspace.\n";
        string safePackage = folderName.ToLowerInvariant().Replace(' ', '-');

        return templateKind switch
        {
            "dotnet" =>
            [
                ("README.md", readme),
                ($"{folderName}.csproj",
                    "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n    <TargetFramework>net10.0</TargetFramework>\n    <ImplicitUsings>enable</ImplicitUsings>\n    <Nullable>enable</Nullable>\n  </PropertyGroup>\n</Project>\n"),
                ("Program.cs", $"Console.WriteLine(\"Hello from {folderName}\");\n")
            ],
            "javascript" =>
            [
                ("README.md", readme),
                ("package.json",
                    $"{{\n  \"name\": \"{safePackage}\",\n  \"version\": \"0.1.0\",\n  \"private\": true,\n  \"type\": \"module\"\n}}\n"),
                ("index.js", $"console.log('Hello from {folderName}');\n")
            ],
            "typescript" =>
            [
                ("README.md", readme),
                ("package.json",
                    $"{{\n  \"name\": \"{safePackage}\",\n  \"version\": \"0.1.0\",\n  \"private\": true,\n  \"devDependencies\": {{\n    \"typescript\": \"^5.0.0\"\n  }}\n}}\n"),
                ("tsconfig.json",
                    "{\n  \"compilerOptions\": {\n    \"target\": \"ES2022\",\n    \"module\": \"ESNext\",\n    \"strict\": true\n  }\n}\n")
            ],
            "python" =>
            [
                ("README.md", readme),
                ("pyproject.toml",
                    $"[project]\nname = \"{safePackage}\"\nversion = \"0.1.0\"\nrequires-python = \">=3.11\"\n")
            ],
            "web" =>
            [
                ("README.md", readme),
                ("index.html",
                    $"<!doctype html>\n<html lang=\"en\">\n<head>\n  <meta charset=\"utf-8\" />\n  <title>{folderName}</title>\n</head>\n<body>\n  <h1>{folderName}</h1>\n</body>\n</html>\n")
            ],
            _ => [("README.md", readme)]
        };
    }
}
