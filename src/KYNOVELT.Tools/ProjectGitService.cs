using System.Diagnostics;
using System.Text;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

/// <summary>
/// Represents a changed file observed via hardened local Git status inspection.
/// </summary>
public sealed record GitFileChange(
    string RelativePath,
    string StatusCode,
    string StatusLabel,
    bool Staged,
    bool Unstaged,
    bool Untracked);

/// <summary>
/// Summary of a recent local commit.
/// </summary>
public sealed record GitCommitSummary(
    string Hash,
    string ShortHash,
    string Subject,
    string Timestamp);

/// <summary>
/// Result of bounded local Git repository status inspection.
/// </summary>
public sealed record GitStatusResult(
    bool Available,
    bool IsRepository,
    bool RootVerified,
    string Branch,
    bool DetachedHead,
    IReadOnlyList<GitFileChange> Changes,
    IReadOnlyList<GitCommitSummary> RecentCommits,
    bool InJobObject,
    string? UnavailableReason);

/// <summary>
/// Result of bounded local Git diff inspection.
/// </summary>
public sealed record GitDiffResult(
    bool Available,
    bool RootVerified,
    string DiffText,
    long Bytes,
    bool Truncated,
    bool Redacted,
    bool InJobObject,
    string? Error);

/// <summary>
/// Performs hardened, read-only local Git inspection using pinned executables, strict -c overrides,
/// sanitized environment variables, Job Object containment, and non-reparse root verification.
/// </summary>
public sealed class ProjectGitService
{
    private const int DefaultTimeoutSeconds = 10;
    private const int MaxDiffChars = 24 * 1024;
    private const int MaxStatusChanges = 200;
    private const int MaxLogCommits = 10;
    private const string LogFormatArg = "--format=%H%x1f%h%x1f%s%x1f%cI";

    private static readonly IReadOnlyDictionary<string, string> GitSafeEnvironment =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_GLOBAL"] = "/dev/null",
            ["GIT_ATTR_NOSYSTEM"] = "1",
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_ASKPASS"] = "",
            ["SSH_ASKPASS"] = "",
            ["GCM_INTERACTIVE"] = "never",
            ["GIT_PAGER"] = "cat"
        };

    private static readonly HashSet<string> AllowedSubcommands = new(StringComparer.Ordinal)
    {
        "rev-parse",
        "status",
        "diff",
        "log"
    };

    private static readonly Encoding LossyUtf8 = new UTF8Encoding(false, false);

    private readonly CommandCatalog? commands;
    private readonly Func<string, bool> knownCredential;

    public ProjectGitService(CommandCatalog? commands = null, Func<string, bool>? knownCredential = null)
    {
        this.commands = commands;
        this.knownCredential = knownCredential ?? (_ => false);
    }

    /// <summary>
    /// Inspects local Git branch, changed files, and recent commits for an authorized workspace.
    /// </summary>
    public async Task<GitStatusResult> InspectStatusAsync(
        AuthorizedWorkspace scope,
        ProcessSessionRegistry registry,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(registry);
        token.ThrowIfCancellationRequested();

        if (!TryPinGit(out PinnedExecutable? pinned, out string? unavailable))
        {
            return new GitStatusResult(
                Available: false,
                IsRepository: false,
                RootVerified: false,
                Branch: "",
                DetachedHead: false,
                Changes: [],
                RecentCommits: [],
                InJobObject: false,
                UnavailableReason: unavailable);
        }

        var rootCheck = await VerifyRepositoryRootAsync(scope, registry, pinned!, token).ConfigureAwait(false);
        if (!rootCheck.IsRepository)
        {
            return new GitStatusResult(
                Available: true,
                IsRepository: false,
                RootVerified: false,
                Branch: "",
                DetachedHead: false,
                Changes: [],
                RecentCommits: [],
                InJobObject: rootCheck.InJobObject,
                UnavailableReason: rootCheck.Error);
        }

        if (!rootCheck.RootVerified)
        {
            return new GitStatusResult(
                Available: true,
                IsRepository: true,
                RootVerified: false,
                Branch: "",
                DetachedHead: false,
                Changes: [],
                RecentCommits: [],
                InJobObject: rootCheck.InJobObject,
                UnavailableReason: rootCheck.Error);
        }

        var statusExec = await RunGitAsync(
            scope,
            registry,
            pinned!,
            ["status", "--porcelain=v1", "--branch", "--ignore-submodules=all", "-z"],
            token).ConfigureAwait(false);

        if (statusExec.TimedOut || statusExec.ExitCode != 0)
        {
            string reason = statusExec.TimedOut
                ? "Git status timed out."
                : "Git status inspection failed.";
            return new GitStatusResult(
                Available: true,
                IsRepository: true,
                RootVerified: true,
                Branch: "",
                DetachedHead: false,
                Changes: [],
                RecentCommits: [],
                InJobObject: statusExec.InJobObject,
                UnavailableReason: reason);
        }

        var (branch, detached, unborn, changes) = ParsePorcelainV1Z(statusExec.Stdout, knownCredential);
        changes = changes.Where(change => ShareablePath(scope, change.RelativePath, knownCredential)).ToArray();
        if (knownCredential(branch) || EntryContent.LooksSecret(branch)) branch = "[Branch withheld]";

        IReadOnlyList<GitCommitSummary> commits = [];
        bool inJob = statusExec.InJobObject;
        if (!unborn)
        {
            var logExec = await RunGitAsync(
                scope,
                registry,
                pinned!,
                ["log", "-n", MaxLogCommits.ToString(), "--no-color", LogFormatArg],
                token).ConfigureAwait(false);

            inJob = inJob && logExec.InJobObject;
            if (!logExec.TimedOut && logExec.ExitCode == 0)
                commits = ParseCommits(logExec.Stdout, knownCredential);
        }

        return new GitStatusResult(
            Available: true,
            IsRepository: true,
            RootVerified: true,
            Branch: branch,
            DetachedHead: detached,
            Changes: changes,
            RecentCommits: commits,
            InJobObject: inJob,
            UnavailableReason: null);
    }

    /// <summary>
    /// Inspects a bounded, scrubbed local Git diff for the workspace or one validated relative path.
    /// </summary>
    public async Task<GitDiffResult> InspectDiffAsync(
        AuthorizedWorkspace scope,
        ProcessSessionRegistry registry,
        string? relativePath,
        bool staged,
        Func<string, bool>? knownCredential,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(registry);
        token.ThrowIfCancellationRequested();

        Func<string, bool> credentialFilter = knownCredential ?? this.knownCredential;

        string? normalizedRelative = null;
        if (!string.IsNullOrWhiteSpace(relativePath) && relativePath.Trim() != ".")
        {
            string resolved = ProjectIndexer.ResolveProjectPath(scope, relativePath.Trim());
            normalizedRelative = Path.GetRelativePath(scope.Root, resolved).Replace('\\', '/');
            if (!ShareablePath(scope, normalizedRelative, credentialFilter))
                throw new RejectedRequest("The selected Git path is outside the shareable project surface.");
            if (normalizedRelative.Split('/').Any(s => s.StartsWith('-')))
                throw new RejectedRequest("Git diff path segments cannot begin with '-'.");
            CommandCatalog.ValidateSingleArgument(normalizedRelative);
        }

        if (!TryPinGit(out PinnedExecutable? pinned, out string? unavailable))
        {
            return new GitDiffResult(
                Available: false,
                RootVerified: false,
                DiffText: "",
                Bytes: 0,
                Truncated: false,
                Redacted: false,
                InJobObject: false,
                Error: unavailable);
        }

        var rootCheck = await VerifyRepositoryRootAsync(scope, registry, pinned!, token).ConfigureAwait(false);
        if (!rootCheck.IsRepository || !rootCheck.RootVerified)
        {
            return new GitDiffResult(
                Available: true,
                RootVerified: false,
                DiffText: "",
                Bytes: 0,
                Truncated: false,
                Redacted: false,
                InJobObject: rootCheck.InJobObject,
                Error: rootCheck.Error ?? "Git repository root could not be verified.");
        }

        var args = new List<string> { "diff", "--no-ext-diff", "--no-textconv", "--no-color", "--ignore-submodules=all", "--no-renames",
            "--src-prefix=a/", "--dst-prefix=b/" };
        if (staged) args.Add("--staged");
        var paths = new List<string>(args) { "--name-only", "-z", "--" };
        if (normalizedRelative != null) paths.Add(normalizedRelative);
        var changedPaths = await RunGitAsync(scope, registry, pinned!, paths, token).ConfigureAwait(false);
        if (changedPaths.ExitCode != 0 || changedPaths.StdoutTruncated || changedPaths.TimedOut ||
            changedPaths.Stdout.Length > 0 && !changedPaths.Stdout.EndsWith('\0'))
            return new(true, true, "", 0, changedPaths.StdoutTruncated, false, changedPaths.InJobObject, "Git could not verify the changed paths.");
        var candidates = changedPaths.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (candidates.Length > 32)
            return new(true, true, "", 0, true, false, changedPaths.InJobObject, "Select a specific diff path. The changed-file limit is 32.");
        var permitted = candidates.Where(path => ShareablePath(scope, path, credentialFilter)).ToArray();
        bool pathsWithheld = permitted.Length != candidates.Length;
        if (permitted.Length == 0)
        {
            string empty = pathsWithheld ? "[Diff withheld for protected paths.]" : "";
            return new(true, true, empty, 0, false, pathsWithheld, changedPaths.InJobObject, null);
        }
        args.Add("--");
        args.AddRange(permitted);

        var diffExec = await RunGitAsync(scope, registry, pinned!, args, token).ConfigureAwait(false);
        if (diffExec.TimedOut || diffExec.ExitCode is not (0 or 1))
        {
            return new GitDiffResult(
                Available: true,
                RootVerified: true,
                DiffText: "",
                Bytes: 0,
                Truncated: diffExec.StdoutTruncated,
                Redacted: false,
                InJobObject: diffExec.InJobObject,
                Error: diffExec.TimedOut ? "Git diff timed out." : "Git diff inspection failed.");
        }

        if (!MatchesApprovedDiffPaths(diffExec.Stdout, permitted))
            return new(true, true, "[Diff withheld because the output paths could not be verified.]", diffExec.StdoutBytes,
                diffExec.StdoutTruncated, true, diffExec.InJobObject, null);

        var (scrubbed, redacted) = ProcessExecutionService.ScrubOutput(diffExec.Stdout, credentialFilter);
        bool withheld = scrubbed.StartsWith("[Output withheld:", StringComparison.Ordinal) ||
                        credentialFilter(scrubbed) ||
                        EntryContent.LooksSecret(scrubbed);

        bool truncated = diffExec.StdoutTruncated;
        string finalDiff;
        if (withheld)
        {
            redacted = true;
            finalDiff = "[Diff withheld because a sensitive credential pattern matched.]";
        }
        else if (scrubbed.Length > MaxDiffChars)
        {
            truncated = true;
            finalDiff = scrubbed[..MaxDiffChars] + "\n[diff truncated]";
        }
        else
        {
            finalDiff = scrubbed;
        }

        return new GitDiffResult(
            Available: true,
            RootVerified: true,
            DiffText: finalDiff,
            Bytes: diffExec.StdoutBytes,
            Truncated: truncated,
            Redacted: redacted || pathsWithheld,
            InJobObject: diffExec.InJobObject,
            Error: null);
    }

    internal static bool MatchesApprovedDiffPaths(string output, IReadOnlyList<string> paths)
    {
        if (output.Length == 0) return true;
        var expected = paths.Select(path => $"diff --git a/{path} b/{path}").ToHashSet(StringComparer.Ordinal);
        using var reader = new StringReader(output);
        string? line = reader.ReadLine();
        if (line == null || !expected.Contains(line)) return false;
        while ((line = reader.ReadLine()) != null)
            if (line.StartsWith("diff --git ", StringComparison.Ordinal) && !expected.Contains(line)) return false;
        return true;
    }

    private static bool ShareablePath(AuthorizedWorkspace scope, string path, Func<string, bool> credentialFilter)
    {
        if (path.Contains('\uFFFD') || ProjectIndexer.IsSecretFileName(path) || credentialFilter(path) || EntryContent.LooksSecret(path)) return false;
        try
        {
            ProjectIndexer.ResolveProjectPath(scope, path);
            CommandCatalog.ValidateSingleArgument(path);
            return true;
        }
        catch (RejectedRequest) { return false; }
    }

    private bool TryPinGit(out PinnedExecutable? pinned, out string? error)
    {
        var catalog = commands ?? CommandCatalog.CreateDefault();
        var entry = catalog.Find("git-version");
        if (entry == null || !entry.Enabled || string.IsNullOrWhiteSpace(entry.ExecutablePath))
        {
            pinned = null;
            error = entry?.DisabledReason ?? "Git executable is not available in the command catalog.";
            return false;
        }

        try
        {
            pinned = CommandCatalog.PinExecutable(entry.ExecutablePath);
            CommandCatalog.VerifyPinned(pinned);
            error = null;
            return true;
        }
        catch (RejectedRequest ex)
        {
            pinned = null;
            error = ex.Message;
            return false;
        }
    }

    private sealed record RootVerification(bool IsRepository, bool RootVerified, bool InJobObject, string? Error);

    private async Task<RootVerification> VerifyRepositoryRootAsync(
        AuthorizedWorkspace scope,
        ProcessSessionRegistry registry,
        PinnedExecutable pinned,
        CancellationToken token)
    {
        string metadata = Path.Combine(scope.Root, ".git");
        if (!Directory.Exists(metadata))
        {
            if (File.Exists(metadata)) return new(true, false, false, "Git indirection files are outside the inspection boundary.");
            for (string? parent = Path.GetDirectoryName(scope.Root); parent != null; parent = Path.GetDirectoryName(parent))
            {
                string candidate = Path.Combine(parent, ".git");
                if (Directory.Exists(candidate) || File.Exists(candidate))
                    return new(true, false, false, "Git repository root does not match the authorized workspace root.");
            }
            return new(false, false, false, "The selected folder is not a Git repository.");
        }

        GitExecutionResult revParse;
        try { revParse = await RunGitAsync(scope, registry, pinned, ["rev-parse", "--show-toplevel"], token).ConfigureAwait(false); }
        catch (RejectedRequest e) { return new(true, false, false, e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return new(true, false, false, "Git metadata did not pass the local inspection boundary."); }

        if (revParse.TimedOut)
            return new(false, false, revParse.InJobObject, "Git repository check timed out.");

        if (revParse.ExitCode != 0)
            return new(false, false, revParse.InJobObject, "The selected folder is not a Git repository.");

        string rawTop = revParse.Stdout.Trim();
        if (string.IsNullOrWhiteSpace(rawTop))
            return new(false, false, revParse.InJobObject, "Git did not report a repository root.");

        string normalizedTop;
        try
        {
            normalizedTop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawTop.Replace('/', '\\')));
        }
        catch
        {
            return new(true, false, revParse.InJobObject, "Git reported an invalid repository root.");
        }

        if (!string.Equals(normalizedTop, scope.Root, StringComparison.OrdinalIgnoreCase))
        {
            return new(true, false, revParse.InJobObject,
                "Git repository root does not match the authorized workspace root.");
        }

        return new(true, true, revParse.InJobObject, null);
    }

    private sealed record GitExecutionResult(
        int ExitCode,
        string Stdout,
        string Stderr,
        long StdoutBytes,
        bool StdoutTruncated,
        bool TimedOut,
        bool InJobObject);

    private static async Task<GitExecutionResult> RunGitAsync(
        AuthorizedWorkspace scope,
        ProcessSessionRegistry registry,
        PinnedExecutable pinned,
        IReadOnlyList<string> subcommandArgs,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (subcommandArgs.Count == 0 || !AllowedSubcommands.Contains(subcommandArgs[0]))
            throw new RejectedRequest("Requested Git operation is outside the read-only inspection allowlist.");

        using var lease = new EntryLease();
        using var config = GitInspectionBoundary.PinConfiguration(scope, lease, token);

        var fullArgs = BuildHardenedGitArguments(scope.Root, subcommandArgs);
        foreach (string arg in fullArgs)
        {
            if (arg is null)
                throw new RejectedRequest("Arguments cannot be null.");

            if (arg.Any(c => char.IsControl(c) || c is '\r' or '\n' or '\0'))
                throw new RejectedRequest("Argument contains disallowed control characters.");

            // Only the exact compile-time LogFormatArg constant needs '%' placeholders for git log.
            if (!ReferenceEquals(arg, LogFormatArg))
                CommandCatalog.ValidateSingleArgument(arg);
        }

        SafeJobHandle jobHandle = registry.AcquireJobHandle();
        Guid auraId = Guid.NewGuid();
        string argsText = WindowsProcessNative.BuildCommandLine(pinned.Path, fullArgs);

        var launched = WindowsProcessNative.LaunchPinnedProcess(
            pinned,
            fullArgs,
            Path.GetDirectoryName(pinned.Path)!,
            jobHandle,
            createNoWindow: true,
            redirectStreams: true,
            extraSafeVars: GitSafeEnvironment,
            cancellation: token);

        var record = new TrackedProcessRecord(
            auraId,
            "project-git",
            $"Git {subcommandArgs[0]}",
            pinned.Path,
            pinned.Sha256,
            argsText,
            Path.GetDirectoryName(pinned.Path)!,
            launched.ProcessId,
            launched.ProcessHandle,
            launched.CreatedUtc,
            DateTimeOffset.UtcNow,
            launched.InJobObject,
            isApplication: false);

        registry.Add(record);

        var stdoutTask = CaptureStreamAsync(launched.StdoutRead!);
        var stderrTask = CaptureStreamAsync(launched.StderrRead!);
        var stopwatch = Stopwatch.StartNew();

        bool completedWithinTimeout = false;
        bool cancelled = false;
        try
        {
            completedWithinTimeout = await WaitForExitAsync(
                launched.ProcessHandle,
                TimeSpan.FromSeconds(DefaultTimeoutSeconds),
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        if (!completedWithinTimeout || cancelled)
        {
            try
            {
                if (WindowsProcessNative.VerifyProcessIdentity(launched.ProcessHandle, launched.CreatedUtc, pinned.Path) &&
                    !WindowsProcessNative.IsProtectedTarget(launched.ProcessId, pinned.Path))
                {
                    WindowsProcessNative.Terminate(launched.ProcessHandle, 1);
                    WindowsProcessNative.WaitForProcessExit(launched.ProcessHandle, 1000);
                }
            }
            catch { }
        }

        stopwatch.Stop();

        var drainTask = Task.WhenAll(stdoutTask, stderrTask);
        await Task.WhenAny(drainTask, Task.Delay(1500, CancellationToken.None)).ConfigureAwait(false);

        var stdoutCapture = stdoutTask.IsCompletedSuccessfully
            ? await stdoutTask.ConfigureAwait(false)
            : new StreamCapture("", 0, false);
        var stderrCapture = stderrTask.IsCompletedSuccessfully
            ? await stderrTask.ConfigureAwait(false)
            : new StreamCapture("", 0, false);

        bool exited = WindowsProcessNative.TryGetExitCode(launched.ProcessHandle, out int exitCode);
        if (!exited) exitCode = -1;

        long durationMs = Math.Max(0, stopwatch.ElapsedMilliseconds);
        string lifecycle = cancelled ? "Stopped" : !completedWithinTimeout ? "TimedOut" : "Exited";
        string detail = cancelled
            ? "Terminated on cancellation or emergency stop."
            : !completedWithinTimeout
                ? $"Git inspection exceeded {DefaultTimeoutSeconds}s timeout."
                : $"Exited with code {exitCode}.";

        registry.Update(auraId, r =>
        {
            r.LifecycleState = lifecycle;
            r.ExitCode = exitCode;
            r.DurationMs = durationMs;
            r.StdoutBytes = stdoutCapture.TotalBytes;
            r.StderrBytes = stderrCapture.TotalBytes;
            r.StdoutTruncated = stdoutCapture.Truncated;
            r.StderrTruncated = stderrCapture.Truncated;
            r.OutcomeDetail = detail;
        });

        if (cancelled)
            token.ThrowIfCancellationRequested();

        return new GitExecutionResult(
            exitCode,
            stdoutCapture.Text,
            stderrCapture.Text,
            stdoutCapture.TotalBytes,
            stdoutCapture.Truncated,
            !completedWithinTimeout,
            launched.InJobObject);
    }

    internal static IReadOnlyList<string> BuildHardenedGitArguments(string canonicalScopeRoot, IReadOnlyList<string> subcommandArgs)
    {
        var args = new List<string>(28 + subcommandArgs.Count)
        {
            "--no-optional-locks", "--no-pager", "--no-lazy-fetch", "--no-replace-objects", "--literal-pathspecs",
            $"--git-dir={Path.Combine(canonicalScopeRoot, ".git")}", $"--work-tree={canonicalScopeRoot}",
            "-c", "core.fsmonitor=false",
            "-c", "core.hooksPath=",
            "-c", "diff.external=",
            "-c", "core.pager=",
            "-c", "core.editor=",
            "-c", "core.askPass=",
            "-c", "core.attributesFile=/dev/null",
            "-c", "core.excludesFile=/dev/null",
            "-c", "core.quotepath=false",
            "-c", "submodule.recurse=false",
            "-c", "credential.helper=",
            "-c", "core.sshCommand=",
            "-c", "protocol.allow=never",
            "-c", "protocol.ext.allow=never",
            "-c", "core.alternateRefsCommand=",
            "-c", "diff.guitool=",
            "-c", "merge.guitool=",
            "-c", $"safe.directory={canonicalScopeRoot}"
        };
        args.AddRange(subcommandArgs);
        return args;
    }

    private static (string Branch, bool Detached, bool Unborn, IReadOnlyList<GitFileChange> Changes) ParsePorcelainV1Z(
        string raw,
        Func<string, bool> credentialFilter)
    {
        string branch = "";
        bool detached = false;
        bool unborn = false;
        var changes = new List<GitFileChange>();

        if (string.IsNullOrEmpty(raw))
            return (branch, detached, unborn, changes);

        string[] tokens = raw.Split('\0');
        int i = 0;
        if (tokens.Length > 0 && tokens[0].StartsWith("## ", StringComparison.Ordinal))
        {
            string header = tokens[0][3..];
            i = 1;
            if (header.StartsWith("HEAD (no branch)", StringComparison.Ordinal))
            {
                branch = "HEAD (detached)";
                detached = true;
            }
            else if (header.StartsWith("No commits yet on ", StringComparison.Ordinal))
            {
                branch = header["No commits yet on ".Length..].Trim();
                unborn = true;
            }
            else if (header.StartsWith("Initial commit on ", StringComparison.Ordinal))
            {
                branch = header["Initial commit on ".Length..].Trim();
                unborn = true;
            }
            else
            {
                int dots = header.IndexOf("...", StringComparison.Ordinal);
                if (dots >= 0)
                {
                    branch = header[..dots].Trim();
                }
                else
                {
                    int bracket = header.IndexOf(" [", StringComparison.Ordinal);
                    branch = (bracket >= 0 ? header[..bracket] : header).Trim();
                }
            }
        }

        while (i < tokens.Length && changes.Count < MaxStatusChanges)
        {
            string entry = tokens[i++];
            if (entry.Length < 4 || entry[2] != ' ')
                continue;

            char x = entry[0];
            char y = entry[1];
            string code = entry[..2];
            string path = entry[3..];

            if (x is 'R' or 'C' && i < tokens.Length)
                i++; // Consume original path token for renames/copies.

            if (credentialFilter(path))
                path = "[REDACTED_PATH]";

            bool untracked = x == '?' && y == '?';
            bool staged = !untracked && x != ' ' && x != '?';
            bool unstaged = !untracked && y != ' ' && y != '?';
            string label = DescribeStatus(x, y);

            changes.Add(new GitFileChange(path.Replace('/', '\\'), code, label, staged, unstaged, untracked));
        }

        return (branch, detached, unborn, changes.AsReadOnly());
    }

    private static string DescribeStatus(char x, char y)
    {
        if (x == '?' && y == '?') return "Untracked";
        if (x == 'U' || y == 'U' || (x == 'A' && y == 'A') || (x == 'D' && y == 'D')) return "Conflict";
        char primary = x != ' ' ? x : y;
        return primary switch
        {
            'M' => "Modified",
            'A' => "Added",
            'D' => "Deleted",
            'R' => "Renamed",
            'C' => "Copied",
            'T' => "TypeChanged",
            _ => "Changed"
        };
    }

    private static IReadOnlyList<GitCommitSummary> ParseCommits(string raw, Func<string, bool> credentialFilter)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        var commits = new List<GitCommitSummary>();
        foreach (string line in raw.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split('\x1f');
            if (parts.Length < 4) continue;
            var (subject, _) = ProcessExecutionService.ScrubOutput(parts[2], credentialFilter);
            commits.Add(new GitCommitSummary(parts[0].Trim(), parts[1].Trim(), subject, parts[3].Trim()));
            if (commits.Count >= MaxLogCommits) break;
        }
        return commits.AsReadOnly();
    }

    private sealed record StreamCapture(string Text, long TotalBytes, bool Truncated);

    private static Task<StreamCapture> CaptureStreamAsync(SafeFileHandle readHandle) =>
        Task.Run(() =>
        {
            using var stream = new FileStream(readHandle, FileAccess.Read, 4096, isAsync: false);
            byte[] buffer = new byte[4096];
            using var captured = new MemoryStream();
            long totalBytes = 0;
            bool truncated = false;

            while (true)
            {
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                totalBytes += read;
                int remaining = ProcessSessionRegistry.MaxCapturedStreamBytes - (int)captured.Length;
                if (remaining > 0)
                {
                    int toCopy = Math.Min(read, remaining);
                    captured.Write(buffer, 0, toCopy);
                    if (toCopy < read) truncated = true;
                }
                else
                {
                    truncated = true;
                }
            }

            string decoded = LossyUtf8.GetString(captured.GetBuffer(), 0, (int)captured.Length);
            return new StreamCapture(decoded, totalBytes, truncated);
        });

    private static async Task<bool> WaitForExitAsync(SafeProcessHandle handle, TimeSpan timeout, CancellationToken cancellation)
    {
        if (WindowsProcessNative.TryGetExitCode(handle, out _))
            return true;

        bool addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            using var waitHandle = new ManualResetEvent(false);
            waitHandle.SetSafeWaitHandle(new SafeWaitHandle(handle.DangerousGetHandle(), ownsHandle: false));
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            RegisteredWaitHandle? reg = null;
            CancellationTokenRegistration ctr = default;
            try
            {
                reg = ThreadPool.RegisterWaitForSingleObject(
                    waitHandle,
                    static (state, timedOut) => ((TaskCompletionSource<bool>)state!).TrySetResult(!timedOut),
                    tcs,
                    timeout,
                    executeOnlyOnce: true);
                ctr = cancellation.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetCanceled(), tcs);
                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                ctr.Dispose();
                reg?.Unregister(null);
            }
        }
        finally
        {
            if (addedRef) handle.DangerousRelease();
        }
    }
}
