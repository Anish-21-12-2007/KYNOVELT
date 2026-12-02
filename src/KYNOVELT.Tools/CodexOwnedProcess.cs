using KYNOVELT.Core;

namespace KYNOVELT.Tools;

internal sealed class CodexOwnedProcess : IAsyncDisposable
{
    private readonly SafeJobHandle job;
    private readonly LaunchedProcess child;
    private readonly string directory;
    private readonly Task drain;
    private int disposed;

    private CodexOwnedProcess(SafeJobHandle job, LaunchedProcess child, string directory, string home)
    {
        this.job = job;
        this.child = child;
        this.directory = directory;
        Home = home;
        Input = new FileStream(child.StdinWrite!, FileAccess.Write, bufferSize: 1, isAsync: false);
        Output = new FileStream(child.StdoutRead!, FileAccess.Read, bufferSize: 1, isAsync: false);
        drain = Task.Run(async () =>
        {
            using var errors = new FileStream(child.StderrRead!, FileAccess.Read, bufferSize: 1, isAsync: false);
            try { await errors.CopyToAsync(Stream.Null).ConfigureAwait(false); }
            catch (IOException) { }
        });
    }

    internal string Home { get; }
    internal Stream Input { get; }
    internal Stream Output { get; }

    internal static CodexOwnedProcess Start(PinnedExecutable executable, string dataRoot, IReadOnlyList<string> arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lease = new EntryLease();
        lease.AbsoluteDirectory(dataRoot);
        lease.AbsoluteDirectory(Path.GetDirectoryName(executable.Path)!);
        using var binary = File.OpenHandle(executable.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        EntryLease.Check(binary, executable.Path, directory: false);
        CommandCatalog.VerifyPinned(executable);
        token.ThrowIfCancellationRequested();

        string directory = Path.Combine(dataRoot, $"codex-session-{Guid.NewGuid():N}");
        SafeJobHandle? job = null;
        LaunchedProcess? child = null;
        try
        {
            string home = Directory.CreateDirectory(Path.Combine(directory, "home")).FullName;
            string profile = Directory.CreateDirectory(Path.Combine(directory, "profile")).FullName;
            string cwd = Directory.CreateDirectory(Path.Combine(directory, "cwd")).FullName;
            string temp = Directory.CreateDirectory(Path.Combine(directory, "temp")).FullName;
            lease.AbsoluteDirectory(home);
            lease.AbsoluteDirectory(profile);
            lease.AbsoluteDirectory(cwd);
            lease.AbsoluteDirectory(temp);
            job = WindowsProcessNative.CreateSessionJobObject(activeProcessLimit: 1);
            child = WindowsProcessNative.LaunchProcess(executable.Path, arguments, cwd, job,
                createNoWindow: true, redirectStreams: true, extraSafeVars: new Dictionary<string, string>
                {
                    ["CODEX_HOME"] = home,
                    ["HOME"] = profile,
                    ["USERPROFILE"] = profile,
                    ["APPDATA"] = profile,
                    ["LOCALAPPDATA"] = profile,
                    ["TEMP"] = temp,
                    ["TMP"] = temp
                }, keepStdin: true, requireRequestedImage: true, cancellation: token);
            return new CodexOwnedProcess(job, child, directory, home);
        }
        catch
        {
            job?.Dispose();
            child?.ProcessHandle.Dispose();
            child?.StdinWrite?.Dispose();
            child?.StdoutRead?.Dispose();
            child?.StderrRead?.Dispose();
            lease.Dispose();
            DeleteSession(directory);
            throw;
        }
    }

    internal void Abort()
    {
        if (Volatile.Read(ref disposed) == 0) job.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try
        {
            await Task.Run(() =>
            {
                Input.Dispose();
                _ = WindowsProcessNative.WaitForProcessExit(child.ProcessHandle, 1000);
            }).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException) { }
        finally
        {
            job.Dispose();
            _ = await Task.Run(() => WindowsProcessNative.WaitForProcessExit(child.ProcessHandle, 1000)).ConfigureAwait(false);
            child.ProcessHandle.Dispose();
            Output.Dispose();
            try { await drain.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (TimeoutException) { child.StderrRead?.Dispose(); }
            DeleteSession(directory);
        }
    }

    private static void DeleteSession(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(directory, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
