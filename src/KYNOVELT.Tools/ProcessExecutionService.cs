using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

public sealed record ProcessCommandOutcome(
    Guid AuraProcessId,
    int ProcessId,
    int ExitCode,
    long DurationMs,
    string Stdout,
    string Stderr,
    long StdoutBytes,
    long StderrBytes,
    bool StdoutTruncated,
    bool StderrTruncated,
    string ExecutableSha256,
    bool InJobObject,
    bool OutputRedacted,
    bool TimedOut,
    string OutcomeDetail);

public sealed record ApplicationLaunchOutcome(
    Guid AuraProcessId,
    string AppId,
    string Outcome,
    int? ProcessId,
    string? WindowTitle,
    bool InJobObject,
    bool ExitedCleanly,
    int? ExitCode,
    string ExecutableSha256);

public sealed record ProcessStatusOutcome(
    Guid AuraProcessId,
    int ProcessId,
    string LifecycleState,
    int? ExitCode,
    long DurationMs,
    long StdoutBytes,
    long StderrBytes,
    bool InJobObject,
    string? WindowTitle,
    string OutcomeDetail);

public sealed record ProcessOutputOutcome(
    Guid AuraProcessId,
    string Stream,
    int StartLine,
    int LineCount,
    string Content,
    long ReturnedBytes,
    bool Truncated,
    bool Redacted);

public sealed record ProcessStopOutcome(
    Guid AuraProcessId,
    int ProcessId,
    string Outcome,
    bool Terminated);

public sealed record ApplicationWindowOutcome(
    Guid AuraProcessId,
    int ProcessId,
    string Outcome,
    long WindowHandle,
    bool ForegroundVerified,
    string? WindowTitle);

public sealed record ApplicationCloseOutcome(
    Guid AuraProcessId,
    int ProcessId,
    string Outcome,
    bool Exited);

public sealed partial class ProcessExecutionService
{
    private static readonly Encoding LossyUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly ProcessSessionRegistry registry;
    private readonly Func<string, bool> knownCredential;

    public ProcessExecutionService(ProcessSessionRegistry registry, Func<string, bool>? knownCredential = null)
    {
        this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
        this.knownCredential = knownCredential ?? (_ => false);
    }

    public void EmergencyStop() => registry.EmergencyStop();

    internal static string ResolveCommandDirectory(CommandCatalogEntry command, string? requested, string? workspaceRoot) =>
        command.UseInstallationDirectory ? InstallationDirectory(command.ExecutablePath, requested) : ValidateWorkingDirectory(requested, workspaceRoot);

    internal static string ApplicationDirectory(ApprovedApplicationEntry app, string? requested)
    {
        if (app.ShortcutDirectory is not { } directory)
            return InstallationDirectory(app.ExecutablePath, requested);
        string installation = Path.GetDirectoryName(app.ExecutablePath)!;
        if (requested != null && !requested.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
            !AuthorizedWorkspace.Within(directory, installation) || !Directory.Exists(directory))
            throw new RejectedRequest("The shortcut working directory no longer matches the reviewed installation.");
        CommandCatalog.EnsureNoReparseSegments(directory);
        return directory;
    }

    internal static string InstallationDirectory(string executablePath, string? requested)
    {
        string installation = Path.GetDirectoryName(executablePath)!;
        if (!string.IsNullOrWhiteSpace(requested) && !requested.Equals(installation, StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("This executable runs only from its verified installation directory.");
        return installation;
    }

    public static string ValidateWorkingDirectory(string? requestedWorkingDirectory, string? workingDirectoryRoot)
    {
        if (string.IsNullOrWhiteSpace(workingDirectoryRoot))
        {
            if (!string.IsNullOrWhiteSpace(requestedWorkingDirectory))
                throw new RejectedRequest("Custom working directories require an authorized workspace root.");
            return Environment.SystemDirectory;
        }

        var workspace = AuthorizedWorkspace.Open(workingDirectoryRoot, writable: false);
        string resolved;
        if (string.IsNullOrWhiteSpace(requestedWorkingDirectory) || requestedWorkingDirectory.Trim() == ".")
        {
            resolved = workspace.Root;
        }
        else
        {
            string trimmed = requestedWorkingDirectory.Trim().Replace('/', '\\');
            if (Path.IsPathFullyQualified(trimmed))
            {
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
                if (!AuthorizedWorkspace.Within(full, workspace.Root))
                    throw new RejectedRequest("Working directory must remain inside the authorized workspace root.");
                string rel = Path.GetRelativePath(workspace.Root, full);
                resolved = rel == "." ? workspace.Root : workspace.Resolve(rel, allowRoot: true);
            }
            else
            {
                resolved = workspace.Resolve(trimmed, allowRoot: true);
            }
        }

        if (!Directory.Exists(resolved))
            throw new RejectedRequest("Working directory does not exist.");

        using var lease = new EntryLease();
        lease.AbsoluteDirectory(resolved);
        return resolved;
    }

    public static (string Scrubbed, bool Redacted) ScrubOutput(string? text, Func<string, bool>? knownCredential = null)
    {
        if (string.IsNullOrEmpty(text))
            return ("", false);

        string scrubbed = text;
        bool redacted = false;

        string Replace(Regex regex, string replacement)
        {
            string next = regex.Replace(scrubbed, replacement);
            if (!string.Equals(next, scrubbed, StringComparison.Ordinal))
            {
                redacted = true;
                scrubbed = next;
            }
            return scrubbed;
        }

        Replace(PrivateKeyRegex(), "[REDACTED_PRIVATE_KEY]");
        Replace(BearerRegex(), "Bearer [REDACTED]");
        Replace(TokenPrefixRegex(), "[REDACTED_TOKEN]");
        Replace(JwtRegex(), "[REDACTED_JWT]");
        Replace(KeyValueSecretRegex(), "$1$2 [REDACTED]");

        if (knownCredential != null && knownCredential(scrubbed))
        {
            redacted = true;
            var lines = scrubbed.ReplaceLineEndings("\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (knownCredential(lines[i]))
                    lines[i] = "[REDACTED_SESSION_CREDENTIAL]";
            }
            scrubbed = string.Join('\n', lines);
            if (knownCredential(scrubbed))
                scrubbed = "[Output withheld: matched session credential.]";
        }

        if (EntryContent.LooksSecret(scrubbed))
        {
            redacted = true;
            var lines = scrubbed.ReplaceLineEndings("\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (EntryContent.LooksSecret(lines[i]))
                    lines[i] = "[REDACTED_SECRET_LINE]";
            }
            scrubbed = string.Join('\n', lines);
            if (EntryContent.LooksSecret(scrubbed))
                scrubbed = "[Output withheld: suspected credential pattern detected.]";
        }

        return (scrubbed, redacted);
    }

    internal async Task<ProcessCommandOutcome> RunTerminalCommandAsync(
        CommandCatalogEntry entry,
        IReadOnlyList<string>? extraArguments,
        string? workingDirectory,
        string? workingDirectoryRoot,
        int? timeoutSeconds,
        CancellationToken cancellation,
        string? expectedExecutableSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        cancellation.ThrowIfCancellationRequested();

        IReadOnlyList<string> fullArgs = CommandCatalog.ValidateArguments(entry, extraArguments);
        string resolvedWorkingDir = ResolveCommandDirectory(entry, workingDirectory, workingDirectoryRoot);
        PinnedExecutable pinned = CommandCatalog.PinExecutable(entry.ExecutablePath);
        CommandCatalog.VerifyPinned(pinned);
        VerifyExpectedExecutableSha256(pinned, expectedExecutableSha256);

        int effectiveTimeout = timeoutSeconds.HasValue
            ? Math.Clamp(timeoutSeconds.Value, 1, entry.MaxTimeoutSeconds)
            : entry.DefaultTimeoutSeconds;

        SafeJobHandle jobHandle = registry.AcquireJobHandle();
        Guid auraId = Guid.NewGuid();
        string argsText = WindowsProcessNative.BuildCommandLine(pinned.Path, fullArgs);

        var launched = WindowsProcessNative.LaunchPinnedProcess(
            pinned,
            fullArgs,
            resolvedWorkingDir,
            jobHandle,
            createNoWindow: true,
            redirectStreams: true,
            cancellation: cancellation);

        var record = new TrackedProcessRecord(
            auraId,
            entry.Id,
            entry.DisplayName,
            pinned.Path,
            pinned.Sha256,
            argsText,
            resolvedWorkingDir,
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
                TimeSpan.FromSeconds(effectiveTimeout),
                cancellation).ConfigureAwait(false);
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

        StreamCapture stdoutCapture = stdoutTask.IsCompletedSuccessfully
            ? await stdoutTask.ConfigureAwait(false)
            : new StreamCapture("", 0, false);
        StreamCapture stderrCapture = stderrTask.IsCompletedSuccessfully
            ? await stderrTask.ConfigureAwait(false)
            : new StreamCapture("", 0, false);

        var (scrubbedStdout, stdoutRedacted) = ScrubOutput(stdoutCapture.Text, knownCredential);
        var (scrubbedStderr, stderrRedacted) = ScrubOutput(stderrCapture.Text, knownCredential);
        bool anyRedacted = stdoutRedacted || stderrRedacted;

        bool exited = WindowsProcessNative.TryGetExitCode(launched.ProcessHandle, out int exitCode);
        if (!exited) exitCode = -1;

        long durationMs = Math.Max(0, stopwatch.ElapsedMilliseconds);
        string lifecycle = cancelled
            ? "Stopped"
            : !completedWithinTimeout
                ? "TimedOut"
                : "Exited";
        string detail = cancelled
            ? exited ? "Process exit verified after cancellation or emergency stop." : "Cancellation requested. Process exit could not be verified."
            : !completedWithinTimeout
                ? exited ? $"Command exceeded the {effectiveTimeout}s timeout. Process exit verified." : $"Command exceeded the {effectiveTimeout}s timeout. Process exit could not be verified."
                : $"Exited with code {exitCode}.";

        registry.Update(auraId, r =>
        {
            r.LifecycleState = lifecycle;
            r.ExitCode = exitCode;
            r.DurationMs = durationMs;
            r.Stdout = scrubbedStdout;
            r.Stderr = scrubbedStderr;
            r.StdoutBytes = stdoutCapture.TotalBytes;
            r.StderrBytes = stderrCapture.TotalBytes;
            r.StdoutTruncated = stdoutCapture.Truncated;
            r.StderrTruncated = stderrCapture.Truncated;
            r.OutputRedacted = anyRedacted;
            r.OutcomeDetail = detail;
        });

        if (cancelled)
            cancellation.ThrowIfCancellationRequested();

        return new ProcessCommandOutcome(
            auraId,
            launched.ProcessId,
            exitCode,
            durationMs,
            scrubbedStdout,
            scrubbedStderr,
            stdoutCapture.TotalBytes,
            stderrCapture.TotalBytes,
            stdoutCapture.Truncated,
            stderrCapture.Truncated,
            pinned.Sha256,
            launched.InJobObject,
            anyRedacted,
            !completedWithinTimeout,
            detail);
    }

    public async Task<ApplicationLaunchOutcome> LaunchApplicationAsync(
        ApprovedApplicationEntry app,
        IReadOnlyList<string>? extraArguments,
        string? workingDirectory,
        string? workingDirectoryRoot,
        CancellationToken cancellation,
        string? expectedExecutableSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        cancellation.ThrowIfCancellationRequested();

        if (!app.Available)
            throw new RejectedRequest($"Application '{app.DisplayName}' is not available on this system.");

        if (!app.ApprovedByUser)
            throw new RejectedRequest($"Application '{app.DisplayName}' has not been approved by the user for launching.");

        IReadOnlyList<string> args = ChromeProfiles.Arguments(app, extraArguments ?? []);
        if (app.Shortcut is { } link)
        {
            if (link.Scheme != Uri.UriSchemeHttps || link.UserInfo.Length != 0 || args.Count != 0 ||
                Path.GetFileName(app.ExecutablePath).ToLowerInvariant() is not ("chrome.exe" or "msedge.exe"))
                throw new RejectedRequest("Invalid web shortcut.");
            args = [link.AbsoluteUri];
        }

        string resolvedWorkingDir = ApplicationDirectory(app, workingDirectory);
        PinnedExecutable pinned = CommandCatalog.PinExecutable(app.ExecutablePath);
        CommandCatalog.VerifyPinned(pinned);
        VerifyExpectedExecutableSha256(pinned, expectedExecutableSha256);
        if (!string.IsNullOrWhiteSpace(app.Sha256) &&
            !string.Equals(pinned.Sha256, app.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new RejectedRequest($"Application executable '{app.ExecutablePath}' changed on disk since approval.");
        }

        SafeJobHandle jobHandle = registry.AcquireJobHandle();
        Guid auraId = Guid.NewGuid();
        string argsText = WindowsProcessNative.BuildCommandLine(pinned.Path, args);

        var launched = WindowsProcessNative.LaunchPinnedProcess(
            pinned,
            args,
            resolvedWorkingDir,
            jobHandle,
            createNoWindow: false,
            redirectStreams: false,
            cancellation: cancellation,
            createNewConsole: app.Kind == ApplicationKind.Console);

        var record = new TrackedProcessRecord(
            auraId,
            app.Id,
            app.DisplayName,
            pinned.Path,
            pinned.Sha256,
            argsText,
            resolvedWorkingDir,
            launched.ProcessId,
            launched.ProcessHandle,
            launched.CreatedUtc,
            DateTimeOffset.UtcNow,
            launched.InJobObject,
            isApplication: true);

        registry.Add(record);

        string? windowTitle = null;
        bool exited = false;
        int? exitCode = null;

        for (int attempt = 0; attempt < 20; attempt++)
        {
            cancellation.ThrowIfCancellationRequested();

            if (WindowsProcessNative.TryGetExitCode(launched.ProcessHandle, out int code))
            {
                exited = true;
                exitCode = code;
                break;
            }

            var windows = WindowsProcessNative.EnumerateWindowsForProcess(launched.ProcessId);
            var primary = PickPrimaryWindow(windows);
            if (primary != null)
            {
                windowTitle = ScrubTitle(primary.Title);
                break;
            }

            await Task.Delay(100, cancellation).ConfigureAwait(false);
        }

        if (!exited && WindowsProcessNative.TryGetExitCode(launched.ProcessHandle, out int finalCode))
        {
            exited = true;
            exitCode = finalCode;
        }

        bool inJob = launched.InJobObject;
        if (!exited)
        {
            try { inJob = WindowsProcessNative.IsProcessInJob(launched.ProcessHandle, jobHandle); }
            catch { }
        }

        string outcome;
        string lifecycle;
        if (exited)
        {
            lifecycle = exitCode == 0 ? "Exited" : "Failed";
            outcome = exitCode == 0
                ? "Application launcher exited cleanly (0); window may be hosted separately by Windows."
                : $"Application exited unexpectedly during startup (code {exitCode}).";
        }
        else
        {
            lifecycle = "Running";
            outcome = windowTitle != null
                ? $"Launched and observed window '{windowTitle}'."
                : "Launched and running inside the session Job Object.";
        }

        registry.Update(auraId, r =>
        {
            r.LifecycleState = lifecycle;
            r.ExitCode = exitCode;
            r.InJobObject = inJob;
            r.WindowTitle = windowTitle;
            r.DurationMs = Math.Max(0, (long)(DateTimeOffset.UtcNow - r.CreatedAtUtc).TotalMilliseconds);
            r.OutcomeDetail = outcome;
        });

        return new ApplicationLaunchOutcome(
            auraId,
            app.Id,
            outcome,
            launched.ProcessId,
            windowTitle,
            inJob,
            exited && exitCode == 0,
            exitCode,
            pinned.Sha256);
    }

    public Task<ProcessStatusOutcome> QueryStatusAsync(Guid auraProcessId, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();

        var checkedState = registry.Read(auraProcessId, r =>
        {
            bool identityValid = WindowsProcessNative.VerifyProcessIdentity(
                r.ProcessHandle, r.OsCreatedAtUtc, r.ExecutablePath);
            if (!identityValid)
                throw new RejectedRequest($"Process identity check failed for '{auraProcessId}'.");

            bool exited = WindowsProcessNative.TryGetExitCode(r.ProcessHandle, out int code);
            bool inJob = r.InJobObject;
            if (!exited && registry.CurrentJobHandle is { IsInvalid: false, IsClosed: false } job)
            {
                try { inJob = WindowsProcessNative.IsProcessInJob(r.ProcessHandle, job); }
                catch { }
            }

            string? windowTitle = r.WindowTitle;
            if (!exited)
            {
                var primary = PickPrimaryWindow(WindowsProcessNative.EnumerateWindowsForProcess(r.ProcessId));
                if (primary != null)
                    windowTitle = ScrubTitle(primary.Title);
            }

            bool newlyObservedExit = exited && r.LifecycleState == "Running";
            string lifecycle = exited
                ? (r.LifecycleState is "Stopped" or "TimedOut" or "Closed" or "Failed" ? r.LifecycleState : "Exited")
                : "Running";
            long durationMs = exited
                ? (newlyObservedExit
                    ? (WindowsProcessNative.TryGetProcessDurationMs(r.ProcessHandle, out long osDurationMs)
                        ? osDurationMs
                        : Math.Max(r.DurationMs, (long)(DateTimeOffset.UtcNow - r.CreatedAtUtc).TotalMilliseconds))
                    : r.DurationMs)
                : Math.Max(0, (long)(DateTimeOffset.UtcNow - r.CreatedAtUtc).TotalMilliseconds);
            string outcomeDetail = exited
                ? (newlyObservedExit ? $"Process exited with code {code}." : r.OutcomeDetail)
                : "Process verified running via OS handle and identity check.";

            return (
                r.ProcessId,
                lifecycle,
                exited ? (int?)code : null,
                durationMs,
                r.StdoutBytes,
                r.StderrBytes,
                inJob,
                windowTitle,
                outcomeDetail);
        });

        registry.Update(auraProcessId, r =>
        {
            r.LifecycleState = checkedState.lifecycle;
            r.ExitCode = checkedState.Item3;
            r.DurationMs = checkedState.durationMs;
            r.InJobObject = checkedState.inJob;
            r.WindowTitle = checkedState.windowTitle;
            r.OutcomeDetail = checkedState.Item9;
        });

        return Task.FromResult(new ProcessStatusOutcome(
            auraProcessId,
            checkedState.ProcessId,
            checkedState.lifecycle,
            checkedState.Item3,
            checkedState.durationMs,
            checkedState.StdoutBytes,
            checkedState.StderrBytes,
            checkedState.inJob,
            checkedState.windowTitle,
            checkedState.Item9));
    }

    public ProcessOutputOutcome ReadOutputPage(Guid auraProcessId, string stream, int startLine, int lineCount)
    {
        if (string.IsNullOrWhiteSpace(stream))
            throw new RejectedRequest("Stream name must be 'stdout' or 'stderr'.");

        string normalizedStream = stream.Trim().ToLowerInvariant();
        if (normalizedStream is not ("stdout" or "stderr"))
            throw new RejectedRequest("Stream name must be 'stdout' or 'stderr'.");

        if (startLine < 1 || startLine > 262144)
            throw new RejectedRequest("startLine must be between 1 and 262144.");
        if (lineCount < 1 || lineCount > 100)
            throw new RejectedRequest("lineCount must be between 1 and 100.");

        var snapshot = registry.Find(auraProcessId)
            ?? throw new RejectedRequest($"Tracked process '{auraProcessId}' was not found in this session.");

        string rawText = normalizedStream == "stdout" ? snapshot.Stdout : snapshot.Stderr;
        bool streamTruncated = normalizedStream == "stdout" ? snapshot.StdoutTruncated : snapshot.StderrTruncated;

        string[] lines = rawText.Length == 0 ? [] : rawText.ReplaceLineEndings("\n").Split('\n');
        string[] selected = lines.Skip(startLine - 1).Take(lineCount).ToArray();
        string joined = string.Join('\n', selected);

        bool charTruncated = false;
        if (joined.Length > 3000)
        {
            joined = joined[..3000] + "\n[truncated]";
            charTruncated = true;
        }

        var (scrubbed, newlyRedacted) = ScrubOutput(joined, knownCredential);
        long returnedBytes = Encoding.UTF8.GetByteCount(scrubbed);

        return new ProcessOutputOutcome(
            auraProcessId,
            normalizedStream,
            startLine,
            selected.Length,
            scrubbed,
            returnedBytes,
            streamTruncated || charTruncated || (startLine - 1 + selected.Length < lines.Length),
            snapshot.OutputRedacted || newlyRedacted);
    }

    public Task<ApplicationWindowOutcome> FocusApplicationAsync(Guid auraProcessId, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();

        var info = registry.Read(auraProcessId, r =>
        {
            if (!r.IsApplication)
                throw new RejectedRequest("Only tracked GUI applications can be focused.");
            if (WindowsProcessNative.IsProtectedTarget(r.ProcessId, r.ExecutablePath))
                throw new RejectedRequest("Protected Windows target cannot be manipulated.");
            if (!WindowsProcessNative.VerifyProcessIdentity(r.ProcessHandle, r.OsCreatedAtUtc, r.ExecutablePath))
                throw new RejectedRequest($"Process identity check failed for '{auraProcessId}'.");
            if (WindowsProcessNative.TryGetExitCode(r.ProcessHandle, out _))
                throw new RejectedRequest("Cannot focus an application that has already exited.");

            var windows = WindowsProcessNative.EnumerateWindowsForProcess(r.ProcessId);
            var primary = PickPrimaryWindow(windows)
                ?? throw new RejectedRequest("No visible top-level window was found for the tracked application.");
            return (r.ProcessId, primary);
        });

        WindowsProcessNative.FocusWindow(info.primary.Handle, out bool foregroundVerified);
        string? title = ScrubTitle(info.primary.Title);
        string outcome = foregroundVerified
            ? "Restored and verified foreground window."
            : "Restored window; Windows withheld foreground focus lock.";

        registry.Update(auraProcessId, r =>
        {
            r.WindowTitle = title;
            r.OutcomeDetail = outcome;
        });

        return Task.FromResult(new ApplicationWindowOutcome(
            auraProcessId,
            info.ProcessId,
            outcome,
            info.primary.Handle,
            foregroundVerified,
            title));
    }

    public async Task<ApplicationCloseOutcome> CloseApplicationAsync(Guid auraProcessId, int waitMs, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        int clampedWait = Math.Clamp(waitMs, 250, 10000);

        var info = registry.Read(auraProcessId, r =>
        {
            if (!r.IsApplication)
                throw new RejectedRequest("Only tracked GUI applications support graceful WM_CLOSE.");
            if (WindowsProcessNative.IsProtectedTarget(r.ProcessId, r.ExecutablePath))
                throw new RejectedRequest("Protected Windows target cannot be closed.");
            if (!WindowsProcessNative.VerifyProcessIdentity(r.ProcessHandle, r.OsCreatedAtUtc, r.ExecutablePath))
                throw new RejectedRequest($"Process identity check failed for '{auraProcessId}'.");

            bool alreadyExited = WindowsProcessNative.TryGetExitCode(r.ProcessHandle, out int code);
            var windows = alreadyExited ? [] : WindowsProcessNative.EnumerateWindowsForProcess(r.ProcessId);
            return (r.ProcessId, r.ProcessHandle, r.OsCreatedAtUtc, r.ExecutablePath, alreadyExited, code, windows);
        });

        if (info.alreadyExited)
        {
            registry.Update(auraProcessId, r =>
            {
                if (r.LifecycleState == "Running") r.LifecycleState = "Closed";
                r.ExitCode = info.code;
                r.OutcomeDetail = "Application had already exited.";
            });
            return new ApplicationCloseOutcome(auraProcessId, info.ProcessId, "Application had already exited.", Exited: true);
        }

        var closeTargets = info.windows.Where(w => w.Visible).ToList();
        if (closeTargets.Count == 0)
            closeTargets = info.windows.ToList();
        if (closeTargets.Count == 0)
            throw new RejectedRequest("No top-level window was found to deliver WM_CLOSE.");

        bool delivered = false;
        foreach (var win in closeTargets)
        {
            if (WindowsProcessNative.SendCloseMessage(win.Handle, 2000))
                delivered = true;
        }
        if (!delivered)
            throw new RejectedRequest("Application window did not respond to WM_CLOSE.");

        bool exited = false;
        try
        {
            exited = await WaitForExitAsync(info.ProcessHandle, TimeSpan.FromMilliseconds(clampedWait), cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        int finalCode = -1;
        bool confirmedExited = exited && WindowsProcessNative.TryGetExitCode(info.ProcessHandle, out finalCode);
        int? recordedCode = confirmedExited ? finalCode : null;
        string outcome = confirmedExited
            ? $"Application closed gracefully via WM_CLOSE (exit code {recordedCode})."
            : "WM_CLOSE was delivered, but the application remained open (for example, awaiting a confirmation prompt).";

        registry.Update(auraProcessId, r =>
        {
            if (confirmedExited)
            {
                r.LifecycleState = "Closed";
                r.ExitCode = recordedCode;
                r.DurationMs = Math.Max(0, (long)(DateTimeOffset.UtcNow - r.CreatedAtUtc).TotalMilliseconds);
            }
            r.OutcomeDetail = outcome;
        });

        return new ApplicationCloseOutcome(auraProcessId, info.ProcessId, outcome, confirmedExited);
    }

    public async Task<ProcessStopOutcome> StopProcessAsync(Guid auraProcessId, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();

        var info = registry.Read(auraProcessId, r =>
        {
            if (WindowsProcessNative.IsProtectedTarget(r.ProcessId, r.ExecutablePath))
                throw new RejectedRequest("Protected Windows target cannot be terminated.");
            if (!WindowsProcessNative.VerifyProcessIdentity(r.ProcessHandle, r.OsCreatedAtUtc, r.ExecutablePath))
                throw new RejectedRequest($"Process identity check failed for '{auraProcessId}'.");

            bool alreadyExited = WindowsProcessNative.TryGetExitCode(r.ProcessHandle, out int code);
            return (r.ProcessId, r.ProcessHandle, r.OsCreatedAtUtc, r.ExecutablePath, alreadyExited, code);
        });

        if (info.alreadyExited)
        {
            registry.Update(auraProcessId, r =>
            {
                if (r.LifecycleState == "Running") r.LifecycleState = "Exited";
                r.ExitCode = info.code;
                r.OutcomeDetail = "Process had already exited.";
            });
            return new ProcessStopOutcome(auraProcessId, info.ProcessId, "Process had already exited.", Terminated: false);
        }

        if (!WindowsProcessNative.Terminate(info.ProcessHandle, 1))
            throw new RejectedRequest("Windows refused to terminate the tracked process.");

        bool exited = await WaitForExitAsync(info.ProcessHandle, TimeSpan.FromSeconds(3), cancellation).ConfigureAwait(false);
        if (!exited || !WindowsProcessNative.TryGetExitCode(info.ProcessHandle, out int finalCode))
            throw new RejectedRequest("Process termination could not be verified within timeout.");

        registry.Update(auraProcessId, r =>
        {
            r.LifecycleState = "Stopped";
            r.ExitCode = finalCode;
            r.DurationMs = Math.Max(0, (long)(DateTimeOffset.UtcNow - r.CreatedAtUtc).TotalMilliseconds);
            r.OutcomeDetail = "Terminated and verified via OS process handle.";
        });

        return new ProcessStopOutcome(auraProcessId, info.ProcessId, "Process terminated and exit verified.", Terminated: true);
    }

    private static void VerifyExpectedExecutableSha256(PinnedExecutable pinned, string? expectedExecutableSha256)
    {
        if (!string.IsNullOrWhiteSpace(expectedExecutableSha256) &&
            !string.Equals(pinned.Sha256, expectedExecutableSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new RejectedRequest("Executable identity changed since approval.");
        }
    }

    private string? ScrubTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var (scrubbed, _) = ScrubOutput(title, knownCredential);
        return scrubbed.Length > 200 ? scrubbed[..200] : scrubbed;
    }

    private static WindowSummary? PickPrimaryWindow(IReadOnlyList<WindowSummary> windows) =>
        windows.FirstOrDefault(w => w.Visible && !string.IsNullOrWhiteSpace(w.Title))
        ?? windows.FirstOrDefault(w => w.Visible);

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

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----(?:[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----|[\s\S]*)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PrivateKeyRegex();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"(?:sk-[A-Za-z0-9_\-]{10,}|gh[pousr]_[A-Za-z0-9_]{10,}|github_pat_[A-Za-z0-9_]{10,}|AIza[A-Za-z0-9_\-]{10,}|xox[baprs]-[A-Za-z0-9\-]{10,})",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex TokenPrefixRegex();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_\-]{15,}\.[A-Za-z0-9_\-]{15,}\.[A-Za-z0-9_\-]{10,}",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"\b(api[_ -]?key|access[_ -]?token|refresh[_ -]?token|client[_ -]?secret|password|secret)\b\s*([:=])\s*[""']?([^\s""',;]{6,})[""']?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex KeyValueSecretRegex();
}
