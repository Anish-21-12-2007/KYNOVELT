using System.Diagnostics;
using System.Text;
using System.Text.Json;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

internal sealed record CliEvidence(string Command, string Handle, int Pid, int? ExitCode, long ElapsedMs,
    string Stdout, string Stderr, bool TimedOut, bool Running)
    : VerificationEvidence("Windows process handle, Job Object and redirected pipes", Command)
{
    internal string DisplayOutput => (Stdout + (Stderr.Length == 0 ? "" : "\n[stderr]\n" + Stderr)).Trim();
}

internal sealed class CliSession : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, Job> jobs = [];
    private bool disposed;

    internal Job Start(string command, DeveloperCommand plan, string cwd, int timeout, Func<string, bool> sensitive,
        CancellationToken token)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            token.ThrowIfCancellationRequested();
            if (jobs.Count >= 8)
                foreach (var id in jobs.Where(pair => pair.Value.Completion.IsCompleted).Select(p => p.Key).ToArray())
                    jobs.Remove(id);
            if (jobs.Count >= 8) throw new RejectedRequest("Stop an existing background job first.");
            var job = new Job(command, plan, cwd, timeout, sensitive, token);
            jobs.Add(job.Id, job);
            return job;
        }
    }

    internal Job Get(string id)
    {
        lock (gate) return jobs.TryGetValue(id, out var job) ? job : throw new RejectedRequest("Unknown session job.");
    }

    internal void Forget(string id) { lock (gate) jobs.Remove(id); }
    internal void StopAll()
    {
        lock (gate)
        {
            foreach (var job in jobs.Values) job.Stop();
            jobs.Clear();
        }
    }
    public void Dispose() { lock (gate) { disposed = true; StopAll(); } }

    internal sealed class Job
    {
        private readonly object sync = new();
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private readonly StringBuilder stdout = new(), stderr = new();
        private readonly SafeJobHandle group;
        private readonly LaunchedProcess launched;
        private readonly Func<string, bool> sensitive;
        private bool timedOut;
        private int? exit;
        internal string Id { get; } = Guid.NewGuid().ToString("N");
        internal Task Completion { get; }

        internal Job(string command, DeveloperCommand plan, string cwd, int timeout, Func<string, bool> sensitive, CancellationToken token)
        {
            this.sensitive = sensitive;
            group = WindowsProcessNative.CreateSessionJobObject(96);
            try
            {
                launched = WindowsProcessNative.LaunchPinnedProcess(plan.Shell, plan.Arguments, cwd, group, true, true, token,
                    new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0", ["PYTHONUNBUFFERED"] = "1",
                        ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0", ["MSBUILDDISABLENODEREUSE"] = "1" });
                Completion = ObserveAsync(timeout);
            }
            catch { group.Dispose(); throw; }
        }

        private async Task ObserveAsync(int timeout)
        {
            Task output = Pump(launched.StdoutRead!, stdout), error = Pump(launched.StderrRead!, stderr);
            try
            {
                while (!WindowsProcessNative.WaitForProcessExit(launched.ProcessHandle, 0))
                {
                    if (elapsed.Elapsed.TotalSeconds >= timeout)
                    {
                        lock (sync) timedOut = true;
                        Stop();
                    }
                    await Task.Delay(35).ConfigureAwait(false);
                }
                if (WindowsProcessNative.TryGetExitCode(launched.ProcessHandle, out int code))
                    lock (sync) exit = code;
            }
            finally
            {
                elapsed.Stop();
                // Closing the per-command job also reaps descendants that kept a pipe open.
                Stop();
                launched.ProcessHandle.Dispose();
                await Task.WhenAll(output, error).ConfigureAwait(false);
            }
        }

        private Task Pump(SafeFileHandle handle, StringBuilder buffer) => Task.Run(() =>
        {
            using var stream = new FileStream(handle, FileAccess.Read);
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            var block = new char[2048];
            try
            {
                while (reader.Read(block, 0, block.Length) is int count && count > 0)
                    lock (sync)
                    {
                        buffer.Append(block, 0, count);
                        if (buffer.Length > 12000) buffer.Remove(1600, buffer.Length - 8000);
                    }
            }
            catch (IOException) { /* Windows closes the pipe when the last writer exits. */ }
        });

        internal void Stop() { lock (sync) group.Dispose(); }

        internal CliEvidence Read(string label)
        {
            string Bound(StringBuilder stream)
            {
                var value = ProcessExecutionService.ScrubOutput(stream.ToString(), sensitive).Scrubbed;
                return value.Length <= 3600 ? value : value[..900] + "\n[truncated]\n" + value[^2650..];
            }
            lock (sync)
                return new(label, Id, launched.ProcessId, exit, elapsed.ElapsedMilliseconds,
                    Bound(stdout), Bound(stderr), timedOut, exit == null && !group.IsClosed);
        }
    }
}

internal sealed class CliTool(ToolSchema schema, DeveloperPaths paths, Func<string, bool> sensitive,
    CliSession session, RecoveryJournal? journal) : DeveloperTool(schema, paths, sensitive)
{
    private static readonly ToolSchema[] Definitions =
    [
        Declare("cli.run", "Run one developer command or literal PowerShell built-in. cwd defaults to workspace or home. Returns bounded stdout, stderr, elapsedMs and exitCode. No shell expansion or pipes. Use elevated only for an explicit administrator request.", "command cwd? timeoutSeconds? shell? elevated?"),
        Declare("cli.background_start", "Start a session job such as a loopback development server. Returns a jobId. Inspect logs and verify readiness separately.", "command cwd? timeoutSeconds? shell?", false),
        Declare("cli.background_logs", "Read the current bounded output and status of an owned background job.", "jobId"),
        Declare("cli.background_stop", "Stop an owned background job and its child tree.", "jobId", false)
    ];

    internal static RegisteredTools Register(DeveloperPaths paths, Func<string, bool> sensitive, CliSession session, RecoveryJournal? journal) =>
        new(Definitions.Select(s => (s, (Func<ITool>)(() => new CliTool(s, paths, sensitive, session, journal)))).ToArray());

    private DeveloperCommand? plan;
    private CliSession.Job? job;
    private string target = "", cwd = "", directoryIdentity = "";
    private int timeout;
    private bool elevated;
    private ITool? file;
    private ActionDetails? fileAction;

    protected override ActionDetails Prepare(CancellationToken token)
    {
        Risk = Paths.FullAccess ? Risk.Sensitive : Risk.HighImpact;
        file = null;
        fileAction = null;
        if (Schema.Name is "cli.background_logs" or "cli.background_stop")
        {
            job = session.Get(Text("jobId"));
            target = Schema.Name == "cli.background_stop" ? "Stop background job" : "Background output";
            return new(Paths.Scope, target, job.Id, target + " · " + job.Id);
        }
        target = Text("command").Trim();
        timeout = Number("timeoutSeconds", Schema.Name == "cli.run" ? 120 : 3600);
        if (timeout is < 1 or > 86400) throw new RejectedRequest("Specify a timeout from 1 to 86400 seconds.");
        var directory = Paths.Resolve(Text("cwd", "."), true);
        cwd = directory.Absolute;
        using var lease = new EntryLease();
        directoryIdentity = WindowsEntries.Inspect(directory.Root.Directory(lease, cwd)).Identity;
        elevated = Flag("elevated");
        if (elevated && !Paths.ElevationRequested) throw new RejectedRequest("Administrator access was not requested.");
        if (!elevated && Schema.Name == "cli.run" && FileAlias(token))
            return new(Paths.Scope, target, fileAction!.Payload, fileAction.ReviewPreview);
        plan = DeveloperCommand.Prepare(Paths, target, cwd, Text("shell"));
        if (plan.Review || elevated) Risk = Risk.HighImpact;
        return new(Paths.Scope, target, JsonSerializer.Serialize(new { target, cwd, directoryIdentity, timeout, elevated,
            executable = plan.Shell.Sha256, plan.Arguments }),
            (elevated ? "Run as administrator. Windows may prompt. A separate elevated process has no redirected output or job control.\n" : "") +
            $"{target}\nFolder: {cwd}\nTimeout: {timeout}s\nRuns as your user. Output is shared with the selected provider.");
    }

    private bool FileAlias(CancellationToken token)
    {
        var words = System.Text.RegularExpressions.Regex.Matches(target, """(?:"[^"]*"|'[^']*'|\S+)""")
            .Select(m => m.Value.Trim('"', '\'')).ToArray();
        if (words.Length == 0) return false;
        string? tool = words[0].ToLowerInvariant() switch
        {
            "mkdir" or "md" => "fs.mkdir", "copy" or "cp" => "fs.copy", "move" or "mv" => "fs.move",
            "cat" or "type" or "get-content" => "fs.read", "ls" or "dir" or "get-childitem" => "fs.list", _ => null
        };
        if (tool == null) return false;
        if (words.Length == 1 && tool == "fs.list") words = [words[0], "."];
        if (words.Length != (tool is "fs.move" or "fs.copy" ? 3 : 2))
            throw new RejectedRequest("Use literal paths without shell flags.");
        string PathArg(string input) => !Args.TryGetProperty("cwd", out _) || Path.IsPathFullyQualified(input) || input.StartsWith('~')
            ? input : Path.Combine(cwd, input);
        var args = new Dictionary<string, string> { ["path"] = PathArg(words[1]) };
        if (words.Length == 3) args.Add("destination", PathArg(words[2]));
        file = UnifiedFiles.Register(Paths, Sensitive, journal).Resolve(tool);
        fileAction = file.Validate(JsonSerializer.Serialize(args), token);
        return true;
    }

    protected override async Task<ToolResult> RunAsync(ActionExecutionContext context)
    {
        var token = context.Cancellation;
        if (file != null)
        {
            var timer = Stopwatch.StartNew();
            var result = await file.ExecuteAsync(fileAction!, context).ConfigureAwait(false);
            if (result.Status != ExecutionStatus.Verified) return result;
            return Result(new(target, "", 0, 0, timer.ElapsedMilliseconds, result.ModelData ?? result.Message, "", false, false));
        }
        if (Schema.Name is "cli.run" or "cli.background_start")
        {
            using var lease = new EntryLease();
            if (WindowsEntries.Inspect(lease.AbsoluteDirectory(cwd)).Identity != directoryIdentity)
                throw new RejectedRequest("Working directory changed.");
            if (elevated && !WindowsElevation.IsAdministrator)
            {
                var timer = Stopwatch.StartNew();
                try
                {
                    using var process = WindowsElevation.Request(plan!.Shell, plan.Arguments, cwd, token);
                    try { await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(timeout), token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
                    {
                        return new(ExecutionStatus.Unverified, "Stopped waiting. The administrator process may still be running.", Failure: FailureKind.Verification);
                    }
                    return Result(new(target, "", process.Id, process.ExitCode, timer.ElapsedMilliseconds,
                        "Windows elevation provides exit status only.", "", false, false));
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    return new(ExecutionStatus.ExecutionFailed, "Click Yes in the Windows UAC prompt to run as administrator.", Failure: FailureKind.Execution);
                }
            }
            job = session.Start(target, plan!, cwd, timeout, Sensitive, token);
            using var cancel = token.Register(job.Stop);
            if (Schema.Name == "cli.run")
            {
                try
                {
                    while (Paths.ReportOutput != null && !job.Completion.IsCompleted)
                    {
                        await Task.WhenAny(job.Completion, Task.Delay(300)).ConfigureAwait(false);
                        if (job.Completion.IsCompleted) break;
                        var live = job.Read(target);
                        Paths.ReportOutput(context.Identity.ActionId, live.DisplayOutput);
                    }
                    await job.Completion.ConfigureAwait(false);
                }
                finally { session.Forget(job.Id); }
            }
            else await Task.WhenAny(job.Completion, Task.Delay(180, token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        if (Schema.Name == "cli.background_stop")
        {
            job!.Stop();
            await job.Completion.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            session.Forget(job.Id);
        }
        return Result(job!.Read(target));
    }

    private ToolResult Result(CliEvidence result)
    {
        bool ok = Schema.Name switch
        {
            "cli.background_stop" => !result.Running,
            "cli.background_logs" => true,
            "cli.background_start" => result.Running,
            _ => !result.TimedOut && result.ExitCode == 0
        };
        string data = JsonSerializer.Serialize(new { jobId = result.Handle, pid = result.Pid, stdout = result.Stdout,
            stderr = result.Stderr, exitCode = result.ExitCode, elapsedMs = result.ElapsedMs, timedOut = result.TimedOut, running = result.Running });
        return new(ok ? ExecutionStatus.Verified : ExecutionStatus.ExecutionFailed,
            result.TimedOut ? "Command timed out." : result.Running ? "Job running." : $"Process exited with code {result.ExitCode}.",
            result, ok ? FailureKind.None : FailureKind.Execution, ModelData: data);
    }
}
