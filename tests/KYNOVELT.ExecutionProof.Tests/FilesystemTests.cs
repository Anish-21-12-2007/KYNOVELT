using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Security;
using KYNOVELT.Tools;

namespace KYNOVELT.Tests;

public sealed class FilesystemTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly string container = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"KYNOVELT-filesystem-{Guid.NewGuid():N}")).FullName;
        public string Root => Path.Combine(container, "workspace");
        public string Data => Path.Combine(container, "data");
        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(Data);
        }
        public string PathTo(string relative) => Path.Combine(Root, relative);
        public AuthorizedWorkspace Scope(bool writable = true) => AuthorizedWorkspace.Open(Root, writable);
        public RecoveryJournal Journal() => new(Data);
        public void Dispose() => Directory.Delete(container, true);
    }

    private sealed class Review(UserAuthority owner, bool allow = true, Action<ApprovalRequest>? before = null) : IApprovalChannel
    {
        public int Calls { get; private set; }
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token)
        {
            Calls++;
            before?.Invoke(request);
            return Task.FromResult(allow ? owner.Approve(request) : null);
        }
    }

    private static async Task<ToolResult> Run(AuthorizedWorkspace scope, RegisteredTools tools, string tool, object args,
        bool approve = true, Action<ApprovalRequest>? review = null, PermissionMode mode = PermissionMode.AskMe)
    {
        var owner = new UserAuthority(tools.Declarations.Select(s => new ScopeGrant(s.Name, scope.Root)));
        owner.ChangeMode(mode);
        using var run = new ExecutionTask(tools, owner.Policy, new Review(owner, approve, review), ExecutionBudget.Default);
        return await run.DispatchAsync(new("fixture-call", tool, JsonSerializer.Serialize(args)), default);
    }

    [Theory]
    [InlineData("package.json", "{\"name\":\"private-fixture-marker\"}", true)]
    [InlineData("package.json", "{\"private-fixture-marker\":}", false)]
    [InlineData("example.csproj", "<Project Sdk='Example'><Import Project='unused.targets'/></Project>", true)]
    [InlineData("example.props", "<!DOCTYPE x [<!ENTITY probe SYSTEM 'file:///private-fixture-marker'>]><Project>&probe;</Project>", false)]
    [InlineData("example.targets", "<PrivateRoot/>", false)]
    [InlineData("example.txt", "{}", false)]
    public async Task ManifestSyntaxChecksBoundedLocalDataWithoutExport(string name, string data, bool valid)
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.PathTo(name), data);
        var scope = fixture.Scope(writable: false);
        const string tool = "file.validate_manifest";
        Assert.DoesNotContain(FilesystemTool.Register(scope).Declarations, d => d.Name == tool);
        var tools = FilesystemTool.Register(scope, includeManifestValidation: true);
        var result = await Run(scope, tools, tool, new { path = name });
        Assert.Equal(valid, result.Status == ExecutionStatus.Verified);
        if (valid) Assert.NotNull(Verified(result).Fingerprint);
        Assert.Null(result.ModelData);
        Assert.DoesNotContain("private-fixture-marker", result.Message);
    }

    [Fact]
    public async Task ManifestValidationRejectsOutOfScopeOversizedAndChangedFiles()
    {
        using var fixture = new Fixture();
        var scope = fixture.Scope();
        var tools = FilesystemTool.Register(scope, includeManifestValidation: true);
        var path = fixture.PathTo("package.json");
        File.WriteAllText(path, new string(' ', 256 * 1024 + 1));
        const string tool = "file.validate_manifest";
        Assert.Equal(ExecutionStatus.Rejected, (await Run(scope, tools, tool, new { path = "package.json" })).Status);
        Assert.Equal(ExecutionStatus.Rejected, (await Run(scope, tools, tool, new { path = "../escape.json" })).Status);
        File.WriteAllText(path, "{\"v\":1}");
        var changed = await Run(scope, tools, tool, new { path = "package.json" }, review: _ => File.WriteAllText(path, "{\"v\":2}"));
        Assert.NotEqual(ExecutionStatus.Verified, changed.Status);
    }

    [Fact]
    public async Task ZipRoundTripAndWorkspaceCopyHaveIndependentEvidence()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(fixture.PathTo("source/nested/empty"));
        Directory.CreateDirectory(fixture.PathTo("copies"));
        File.WriteAllText(fixture.PathTo("source/nested/demo.txt"), "synthetic ZIP payload");
        var scope = fixture.Scope();
        var tools = FilesystemTool.Register(scope, includeArchives: true);
        Assert.DoesNotContain(FilesystemTool.Register(scope).Declarations, tool => tool.Name.StartsWith("archive."));
        var zipped = Verified(await Run(scope, tools, "archive.create", new { path = "source", destination = "demo.zip" }));
        Assert.Equal(fixture.PathTo("demo.zip"), zipped.Target);
        using (var archive = ZipFile.OpenRead(fixture.PathTo("demo.zip")))
        {
            Assert.NotNull(archive.GetEntry("nested/empty/"));
            using var reader = new StreamReader(archive.GetEntry("nested/demo.txt")!.Open());
            Assert.Equal("synthetic ZIP payload", reader.ReadToEnd());
        }
        var listed = await Run(scope, tools, "archive.inspect", new { path = "demo.zip" });
        Assert.Contains("demo.txt", listed.ModelData);
        Assert.Equal(zipped.Fingerprint, Verified(listed).Fingerprint);
        Verified(await Run(scope, tools, "file.copy", new { path = "demo.zip", destination = @"copies\demo.zip" }));
        Assert.Equal(File.ReadAllBytes(fixture.PathTo("demo.zip")), File.ReadAllBytes(fixture.PathTo("copies/demo.zip")));
        Verified(await Run(scope, tools, "archive.extract", new { path = "demo.zip", destination = "expanded" }));
        Assert.True(Directory.Exists(fixture.PathTo("expanded/nested/empty")));
        Assert.Equal("synthetic ZIP payload", File.ReadAllText(fixture.PathTo("expanded/nested/demo.txt")));
        Assert.Equal(ExecutionStatus.Rejected, (await Run(scope, tools, "archive.extract",
            new { path = "demo.zip", destination = "expanded" })).Status);
    }

    [Theory]
    [InlineData("traversal")]
    [InlineData("drive")]
    [InlineData("case collision")]
    [InlineData("link")]
    [InlineData("expansion")]
    [InlineData("corrupt")]
    public async Task UnsafeZipCannotReachReviewOrCreateDestination(string scenario)
    {
        using var fixture = new Fixture();
        string input = fixture.PathTo("unsafe.zip");
        var scope = fixture.Scope();
        using (var archive = ZipFile.Open(input, ZipArchiveMode.Create))
        {
            switch (scenario)
            {
                case "traversal": archive.CreateEntry("../escaped.txt"); break;
                case "drive": archive.CreateEntry("C:/outside.txt"); break;
                case "case collision":
                    archive.CreateEntry("Test.txt");
                    archive.CreateEntry("test.txt");
                    break;
                case "link": archive.CreateEntry("link").ExternalAttributes = unchecked((int)0xa0000000); break;
                case "expansion":
                    using (var output = archive.CreateEntry("large.txt").Open()) output.Write(new byte[8 * 1024 * 1024 + 1]);
                    break;
                case "corrupt":
                    using (var output = archive.CreateEntry("plain.txt", CompressionLevel.NoCompression).Open())
                        output.Write("ZIP CRC fixture"u8);
                    break;
            }
        }
        if (scenario == "corrupt")
        {
            var bytes = File.ReadAllBytes(input);
            int location = bytes.AsSpan().IndexOf("ZIP CRC fixture"u8);
            Assert.True(location > 0);
            bytes[location] ^= 1;
            File.WriteAllBytes(input, bytes);
        }
        var tools = FilesystemTool.Register(scope, includeArchives: true);
        var result = await Run(scope, tools, "archive.extract", new { path = "unsafe.zip", destination = "expanded" },
            review: _ => throw new InvalidOperationException("Unsafe archive reached review."));
        Assert.Equal(ExecutionStatus.Rejected, result.Status);
        Assert.False(Directory.Exists(fixture.PathTo("expanded")));
    }

    [Fact]
    public async Task ZipExtractionRequiresReviewAndRejectsConflictingDestinationAfterReview()
    {
        using var fixture = new Fixture();
        using (var archive = ZipFile.Open(fixture.PathTo("sample.zip"), ZipArchiveMode.Create))
            archive.CreateEntry("sample.txt");
        var scope = fixture.Scope();
        var tools = FilesystemTool.Register(scope, includeArchives: true);
        var args = new { path = "sample.zip", destination = "expanded" };
        Assert.Equal(ExecutionStatus.Denied, (await Run(scope, tools, "archive.extract", args, approve: false)).Status);
        Assert.False(Directory.Exists(fixture.PathTo("expanded")));
        var changed = await Run(scope, tools, "archive.extract", args, review: _ =>
        {
            Directory.CreateDirectory(fixture.PathTo("expanded"));
            File.WriteAllText(fixture.PathTo("expanded/existing.txt"), "existing");
        });
        Assert.NotEqual(ExecutionStatus.Verified, changed.Status);
        Assert.Equal("existing", File.ReadAllText(fixture.PathTo("expanded/existing.txt")));
        Assert.False(File.Exists(fixture.PathTo("expanded/sample.txt")));
    }

    [Fact]
    public async Task RestorationCannotUseADifferentWorkspaceWithTheSamePath()
    {
        using var fixture = new Fixture();
        var old = fixture.Scope();
        var journal = fixture.Journal();
        File.WriteAllText(fixture.PathTo("file.txt"), "protected original");
        var trash = Verified(await Run(old, FilesystemTool.Register(old, journal), "file.trash", new { path = "file.txt" }));
        Directory.Move(fixture.Root, fixture.Root + "-old");
        Directory.CreateDirectory(fixture.Root);
        var replacement = fixture.Scope();
        Assert.Equal(ExecutionStatus.Rejected, (await Run(replacement, FilesystemTool.Register(replacement, journal),
            "filesystem.recover", new { recoveryId = trash.RecoveryId })).Status);
        Assert.False(File.Exists(fixture.PathTo("file.txt")));
        Assert.Equal(RecoveryState.Available, Assert.Single(journal.History()).State);
    }

    [Fact]
    public async Task InterruptedTrashCanBeRestoredOnlyAfterRecheckingItsOriginalObject()
    {
        using var fixture = new Fixture();
        var scope = fixture.Scope();
        var journal = fixture.Journal();
        var tools = FilesystemTool.Register(scope, journal);
        File.WriteAllText(fixture.PathTo("file.txt"), "recoverable");
        Guid id = Verified(await Run(scope, tools, "file.trash", new { path = "file.txt" })).RecoveryId!.Value;
        // Simulate interruption after the no-replace rename, before verified state was published.
        File.Delete(Path.Combine(journal.Root, $"{id:N}.ready.json"));
        Assert.Equal(RecoveryState.Pending, Assert.Single(journal.History()).State);
        Assert.Equal(0, journal.ClearRestoredHistory(scope));
        Assert.Equal(ExecutionStatus.Denied,
            (await Run(scope, tools, "filesystem.recover", new { recoveryId = id }, false)).Status);
        Assert.False(File.Exists(fixture.PathTo("file.txt")));
        Verified(await Run(scope, tools, "filesystem.recover", new { recoveryId = id }));
        Assert.Equal("recoverable", File.ReadAllText(fixture.PathTo("file.txt")));
        Assert.Equal(RecoveryState.Restored, Assert.Single(journal.History()).State);
    }

    [Fact]
    public async Task CancellationDuringDirectoryCopyReportsPartialEffectsWithoutVerifiedEvidence()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(fixture.PathTo("source"));
        foreach (int number in Enumerable.Range(0, 128))
            File.WriteAllBytes(fixture.PathTo($"source\\file-{number:D3}.bin"), new byte[65536]);
        var scope = fixture.Scope();
        var registry = FilesystemTool.Register(scope);
        var owner = new UserAuthority([new ScopeGrant("directory.copy", scope.Root)]);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var watcher = new FileSystemWatcher(fixture.Root, "destination")
            { NotifyFilter = NotifyFilters.DirectoryName, EnableRaisingEvents = true };
        watcher.Created += (_, _) => cancellation.Cancel();
        using var task = new ExecutionTask(registry, owner.Policy, new Review(owner), ExecutionBudget.Default);
        var result = await task.DispatchAsync(new("copy", "directory.copy",
            """{"path":"source","destination":"destination"}"""), cancellation.Token);
        Assert.Equal(ExecutionStatus.Unverified, result.Status);
        Assert.Null(result.Evidence);
        Assert.True(Directory.Exists(fixture.PathTo("destination")));
        Assert.True(Directory.GetFiles(fixture.PathTo("destination")).Length < 128);
        Assert.Equal(128, Directory.GetFiles(fixture.PathTo("source")).Length);
    }

    private static FilesystemEvidence Verified(ToolResult result)
    {
        Assert.True(result.Status == ExecutionStatus.Verified, $"{result.Status}: {result.Message}");
        return Assert.IsType<FilesystemEvidence>(result.Evidence);
    }

    [Theory]
    [InlineData("C:\\Windows\\Temp\\test.txt")]
    [InlineData("..\\test.txt")]
    [InlineData("a\\..\\test.txt")]
    [InlineData("file.txt:stream")]
    [InlineData("CON.txt")]
    [InlineData("name. ")]
    [InlineData("\\\\server\\share\\file.txt")]
    [InlineData("\\\\?\\C:\\test.txt")]
    [InlineData("\\\\.\\PhysicalDrive0")]
    [InlineData("auth.json")]
    [InlineData("private.pem")]
    [InlineData(".env")]
    [InlineData("sub/.ssh/id_rsa")]
    public void UnsupportedRelativePathsFailClosed(string path)
    {
        using var fixture = new Fixture();
        Assert.Throws<RejectedRequest>(() => fixture.Scope().Resolve(path));
    }

    [Fact]
    public void RootAndRecoveryStoreAreOutsideTheToolSurface()
    {
        Assert.Throws<RejectedRequest>(() => AuthorizedWorkspace.Open(Path.GetPathRoot(Path.GetTempPath())!, true));
        Assert.Throws<RejectedRequest>(() => AuthorizedWorkspace.Open(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), true));
        Assert.Throws<RejectedRequest>(() => AuthorizedWorkspace.Open(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KYNOVELT", "recovery"), true));
        Assert.Throws<RejectedRequest>(() => AuthorizedWorkspace.Open(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AURA", "recovery"), true));
        using var fixture = new Fixture();
        Assert.Throws<IOException>(() => fixture.Scope().Preview("unknown.txt"));
    }

    [Fact]
    public async Task ReadOnlyRegistryAndReceiptProtectReadsAndTransfersInAllModes()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.PathTo("file.txt"), "one\ntwo\nthree");
        var scope = fixture.Scope(false);
        var tools = FilesystemTool.Register(scope, fixture.Journal(), "https://example.test/v1");
        Assert.DoesNotContain(tools.Declarations, t => t.Name == "file.create");
        Assert.DoesNotContain(FilesystemTool.Register(scope).Declarations, t => t.Name == "file.read");
        Assert.Equal(ExecutionStatus.Denied, (await Run(scope, tools, "file.metadata", new { path = "FILE.txt" }, false)).Status);
        var refused = await Run(scope, tools, "file.read", new { path = "file.txt" }, false, mode: PermissionMode.FullAccess);
        Assert.Equal(ExecutionStatus.Denied, refused.Status);
        Assert.Null(refused.ModelData);
        var read = await Run(scope, tools, "file.read", new { path = "FILE.txt", startLine = 2, lineCount = 1 },
            review: a => Assert.Contains("https://example.test/v1", a.Action.Details.ReviewPreview));
        Verified(read);
        Assert.Equal("two", read.ModelData);
    }

    [Fact]
    public async Task MetadataEditAndRestoreUseIndependentContentChecks()
    {
        using var fixture = new Fixture();
        var scope = fixture.Scope();
        var journal = fixture.Journal();
        var tools = FilesystemTool.Register(scope, journal);
        Verified(await Run(scope, tools, "file.create", new { fileName = "file.txt", content = "old" }));
        var metadata = Verified(await Run(scope, tools, "file.metadata", new { path = "file.txt" }));
        var edit = await Run(scope, tools, "file.edit", new
        {
            path = "file.txt", sha256 = metadata.Fingerprint, mode = "append", content = " new"
        }, review: review => Assert.Contains("old new", review.Action.Details.ReviewPreview));
        var evidence = Verified(edit);
        Assert.Equal("old new", File.ReadAllText(fixture.PathTo("file.txt")));
        var record = Assert.Single(fixture.Journal().History());
        Assert.Equal(RecoveryState.Available, record.State);
        Assert.Equal(evidence.RecoveryId, record.Id);
        Assert.Equal(ExecutionStatus.Denied,
            (await Run(scope, tools, "filesystem.recover", new { recoveryId = record.Id }, false)).Status);
        Verified(await Run(scope, tools, "filesystem.recover", new { recoveryId = record.Id }));
        Assert.Equal("old", File.ReadAllText(fixture.PathTo("file.txt")));
        Assert.Equal(RecoveryState.Restored, Assert.Single(fixture.Journal().History()).State);
        Assert.Equal(1, journal.ClearRestoredHistory(scope));
        Assert.Empty(journal.History());
    }

    [Fact]
    public async Task EditRejectsStaleHashAndChangesAfterReview()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.PathTo("file.txt"), "old");
        var scope = fixture.Scope();
        var tools = FilesystemTool.Register(scope, fixture.Journal());
        var metadata = Verified(await Run(scope, tools, "file.metadata", new { path = "file.txt" }));
        Assert.Equal(ExecutionStatus.Rejected, (await Run(scope, tools, "file.edit", new
        { path = "file.txt", sha256 = "incorrect", mode = "append", content = " new" })).Status);
        var edited = await Run(scope, tools, "file.edit", new
        { path = "file.txt", sha256 = metadata.Fingerprint, mode = "append", content = " new" },
            review: _ => File.WriteAllText(fixture.PathTo("file.txt"), "external change"));
        Assert.Equal(ExecutionStatus.FileFailed, edited.Status);
        Assert.Equal("external change", File.ReadAllText(fixture.PathTo("file.txt")));
    }

    [Fact]
    public async Task FileCopyMoveRenameTrashAndRecoveryRejectCollisions()
    {
        using var fixture = new Fixture();
        var scope = fixture.Scope();
        var journal = fixture.Journal();
        var tools = FilesystemTool.Register(scope, journal);
        File.WriteAllText(fixture.PathTo("source.txt"), "fixture");
        Verified(await Run(scope, tools, "file.copy", new { path = "source.txt", destination = "copy.txt" }));
        Assert.Equal(ExecutionStatus.Rejected,
            (await Run(scope, tools, "file.copy", new { path = "source.txt", destination = "copy.txt" })).Status);
        Verified(await Run(scope, tools, "directory.create", new { path = "group" }));
        Verified(await Run(scope, tools, "file.move", new { path = "copy.txt", destination = "group\\copy.txt" }));
        Verified(await Run(scope, tools, "file.rename", new { path = "group\\copy.txt", destination = "group\\name.txt" }));
        var trashed = Verified(await Run(scope, tools, "file.trash", new { path = "group\\name.txt" }));
        Assert.False(File.Exists(fixture.PathTo("group\\name.txt")));
        File.WriteAllText(fixture.PathTo("group\\name.txt"), "collision");
        Assert.Equal(ExecutionStatus.Rejected, (await Run(scope, tools, "filesystem.recover", new { recoveryId = trashed.RecoveryId })).Status);
        Assert.Equal("collision", File.ReadAllText(fixture.PathTo("group\\name.txt")));
        File.Delete(fixture.PathTo("group\\name.txt"));
        Verified(await Run(scope, tools, "filesystem.recover", new { recoveryId = trashed.RecoveryId }));
        Assert.Equal("fixture", File.ReadAllText(fixture.PathTo("group\\name.txt")));
    }

    [Fact]
    public async Task DirectoryCopyMoveRenameAndTrashVerifyTreeContents()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(fixture.PathTo("source\\child"));
        Directory.CreateDirectory(fixture.PathTo("group"));
        File.WriteAllText(fixture.PathTo("source\\child\\file.txt"), "fixture");
        var scope = fixture.Scope();
        var tools = FilesystemTool.Register(scope, fixture.Journal());
        Assert.Equal(ExecutionStatus.Rejected, (await Run(scope, tools, "directory.copy",
            new { path = "source", destination = "source\\child\\descendant" })).Status);
        Verified(await Run(scope, tools, "directory.copy", new { path = "source", destination = "copy" }));
        Verified(await Run(scope, tools, "directory.move", new { path = "copy", destination = "group\\copy" }));
        Verified(await Run(scope, tools, "directory.rename", new { path = "group\\copy", destination = "group\\name" }));
        var trash = Verified(await Run(scope, tools, "directory.trash", new { path = "group\\name" }));
        Verified(await Run(scope, tools, "filesystem.recover", new { recoveryId = trash.RecoveryId }));
        Assert.Equal("fixture", File.ReadAllText(fixture.PathTo("group\\name\\child\\file.txt")));
    }

    [Fact]
    public async Task SearchIsBoundedAndReadRejectsBinaryAndSuspectedSecrets()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(fixture.PathTo("a\\b"));
        File.WriteAllText(fixture.PathTo("a\\one.txt"), "visible");
        File.WriteAllText(fixture.PathTo("a\\b\\too-deep.txt"), "not listed at this depth");
        File.WriteAllText(fixture.PathTo("a\\secret-look.txt"), "api_key = synthetic-value-fixture");
        File.WriteAllBytes(fixture.PathTo("binary.bin"), [0, 255, 0]);
        var scope = fixture.Scope();
        var tools = FilesystemTool.Register(scope, approvedReadDestination: "https://example.test");
        var list = await Run(scope, tools, "directory.list", new { path = ".", limit = 1 });
        Verified(list);
        using var rows = JsonDocument.Parse(list.ModelData!);
        Assert.Single(rows.RootElement.EnumerateArray());
        var search = await Run(scope, tools, "file.search", new { path = ".", name = "one", extension = ".txt", depth = 2, minBytes = 4 });
        Verified(search);
        Assert.Contains("one.txt", search.ModelData);
        Assert.DoesNotContain("too-deep", search.ModelData);
        Assert.Equal(ExecutionStatus.FileFailed, (await Run(scope, tools, "file.read", new { path = "binary.bin" })).Status);
        Assert.Equal(ExecutionStatus.FileFailed, (await Run(scope, tools, "file.read", new { path = "a\\secret-look.txt" })).Status);
    }

    [Fact]
    public async Task HardLinksAndStreamsCannotBeOpenedThroughOrdinaryPath()
    {
        using var fixture = new Fixture();
        var original = fixture.PathTo("file.txt");
        File.WriteAllText(original, "fixture");
        Assert.True(CreateHardLinkW(fixture.PathTo("alias.txt"), original, 0));
        var scope = fixture.Scope();
        var tools = FilesystemTool.Register(scope);
        Assert.Equal(ExecutionStatus.FileFailed, (await Run(scope, tools, "file.metadata", new { path = "alias.txt" })).Status);
        File.Delete(fixture.PathTo("alias.txt"));
        File.WriteAllText(original + ":alternate", "unapproved stream");
        Assert.Equal(ExecutionStatus.FileFailed, (await Run(scope, tools, "file.metadata", new { path = "file.txt" })).Status);
    }

    [Fact]
    public async Task ReplacementOfDestinationParentDuringReviewStopsCreation()
    {
        using var fixture = new Fixture();
        var scope = fixture.Scope();
        Directory.CreateDirectory(fixture.PathTo("sub"));
        var result = await Run(scope, FilesystemTool.Register(scope), "file.create", new { fileName = "sub\\fresh.txt", content = "fixture" },
            review: _ =>
            {
                Directory.Move(fixture.PathTo("sub"), fixture.PathTo("previous"));
                Directory.CreateDirectory(fixture.PathTo("sub"));
            });
        Assert.Equal(ExecutionStatus.FileFailed, result.Status);
        Assert.False(File.Exists(fixture.PathTo("sub\\fresh.txt")));
        Directory.Move(fixture.Root, fixture.Root + "-replaced");
        Directory.CreateDirectory(fixture.Root);
        Assert.Throws<RejectedRequest>(() => scope.Browse("."));
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string name, string original, nint reserved);
}
