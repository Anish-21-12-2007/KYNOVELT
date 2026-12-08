using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

public sealed record ConPtyLaunchOptions(
    string? WorkingDirectory = null,
    string ShellKind = "powershell",
    short Cols = 120,
    short Rows = 32);

public sealed record ConPtySessionInfo(
    Guid SessionId,
    string Title,
    string WorkingDirectory,
    int ProcessId,
    bool IsRunning,
    int? ExitCode,
    DateTimeOffset CreatedAtUtc);

public sealed class ConPtySession : IDisposable
{
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateSuspended = 0x00000004;
    private const uint StartfUseStdHandles = 0x00000100;
    private static readonly nint ProcThreadAttributePseudoConsole = 0x00020016;

    private readonly object gate = new();
    private readonly SafeJobHandle jobHandle;
    private readonly SafeProcessHandle processHandle;
    private readonly SafeFileHandle inputWrite;
    private readonly SafeFileHandle outputRead;
    private readonly FileStream inputStream;
    private readonly nint pseudoConsoleHandle;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Channel<InputWrite> input = Channel.CreateBounded<InputWrite>(
        new BoundedChannelOptions(128) { SingleReader = true });
    private sealed record InputWrite(byte[] Bytes, CancellationToken Cancellation, TaskCompletionSource Completion);
    private int? exitCode;
    private bool disposed;

    public Guid SessionId { get; }
    public string Title { get; }
    public string WorkingDirectory { get; }
    public int ProcessId { get; }
    public DateTimeOffset CreatedAtUtc { get; }

    public bool IsRunning
    {
        get
        {
            lock (gate)
            {
                if (disposed || exitCode.HasValue) return false;
                if (WindowsProcessNative.TryGetExitCode(processHandle, out int code))
                {
                    exitCode = code;
                    return false;
                }
                return true;
            }
        }
    }

    public int? ExitCode
    {
        get
        {
            lock (gate)
            {
                if (!exitCode.HasValue && !processHandle.IsInvalid && !processHandle.IsClosed &&
                    WindowsProcessNative.TryGetExitCode(processHandle, out int code))
                {
                    exitCode = code;
                }
                return exitCode;
            }
        }
    }

    public event Action<string>? OutputReceived;
    public event Action<int?>? Exited;

    private ConPtySession(
        Guid sessionId,
        string title,
        string workingDirectory,
        int processId,
        SafeJobHandle jobHandle,
        SafeProcessHandle processHandle,
        SafeFileHandle inputWrite,
        SafeFileHandle outputRead,
        nint pseudoConsoleHandle)
    {
        SessionId = sessionId;
        Title = title;
        WorkingDirectory = workingDirectory;
        ProcessId = processId;
        CreatedAtUtc = DateTimeOffset.UtcNow;
        this.jobHandle = jobHandle;
        this.processHandle = processHandle;
        this.inputWrite = inputWrite;
        this.outputRead = outputRead;
        this.pseudoConsoleHandle = pseudoConsoleHandle;
        inputStream = new FileStream(inputWrite, FileAccess.Write, bufferSize: 4096, isAsync: false);
    }

    internal void StartIo()
    {
        _ = Task.Run(WriteLoopAsync);
        _ = Task.Factory.StartNew(ReadLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal static unsafe ConPtySession Launch(
        string executablePath,
        IReadOnlyList<string> arguments,
        string title,
        string workingDirectory,
        short cols,
        short rows)
    {
        var pinned = CommandCatalog.PinExecutable(executablePath);
        CommandCatalog.VerifyPinned(pinned);

        cols = Math.Clamp(cols, (short)20, (short)320);
        rows = Math.Clamp(rows, (short)6, (short)160);

        SafeFileHandle? inRead = null, inWrite = null;
        SafeFileHandle? outRead = null, outWrite = null;
        nint hPC = 0;
        nint attrList = 0;
        SafeJobHandle? job = null;
        SafeProcessHandle? proc = null;
        SafeThreadHandle? thread = null;

        try
        {
            var sa = new SecurityAttributes { nLength = (uint)Marshal.SizeOf<SecurityAttributes>() };
            if (!CreatePipe(out inRead, out inWrite, ref sa, 0) ||
                !CreatePipe(out outRead, out outWrite, ref sa, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create ConPTY pipes.");
            }

            int hr = CreatePseudoConsole(
                new Coord(cols, rows),
                inRead.DangerousGetHandle(),
                outWrite.DangerousGetHandle(),
                0,
                out hPC);
            GC.KeepAlive(inRead);
            GC.KeepAlive(outWrite);
            if (hr != 0 || hPC == 0)
                throw new Win32Exception(hr, $"CreatePseudoConsole failed (0x{hr:X8}).");

            nint listSize = 0;
            InitializeProcThreadAttributeList(0, 1, 0, ref listSize);
            attrList = Marshal.AllocHGlobal(listSize);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref listSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to initialize ConPTY attribute list.");

            if (!UpdateProcThreadAttribute(
                    attrList,
                    0,
                    ProcThreadAttributePseudoConsole,
                    hPC,
                    (nint)nint.Size,
                    0,
                    0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to attach pseudo console attribute.");
            }

            var siEx = new StartupInfoExW();
            siEx.StartupInfo.cb = (uint)Marshal.SizeOf<StartupInfoExW>();
            siEx.StartupInfo.dwFlags = StartfUseStdHandles;
            siEx.lpAttributeList = attrList;

            string commandLine = WindowsProcessNative.BuildCommandLine(pinned.Path, arguments);
            var extraEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["TERM"] = "xterm-256color",
                ["COLORTERM"] = "truecolor"
            };
            string envBlock = BuildTerminalEnvironmentBlock(pinned.Path, extraEnv);

            char[] cmdBuf = new char[commandLine.Length + 1];
            commandLine.CopyTo(0, cmdBuf, 0, commandLine.Length);

            ProcessInformation pi;
            fixed (char* cmdPtr = cmdBuf)
            fixed (char* envPtr = envBlock)
            {
                if (!CreateProcessW(
                        pinned.Path,
                        cmdPtr,
                        0,
                        0,
                        false,
                        ExtendedStartupInfoPresent | CreateUnicodeEnvironment | CreateSuspended,
                        (nint)envPtr,
                        workingDirectory,
                        ref siEx,
                        out pi))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows failed to start ConPTY terminal process.");
                }
            }

            proc = new SafeProcessHandle(pi.hProcess, ownsHandle: true);
            thread = new SafeThreadHandle();
            Marshal.InitHandle(thread, pi.hThread);

            job = WindowsProcessNative.CreateSessionJobObject(activeProcessLimit: 16);
            if (!AssignProcessToJobObject(job, proc))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to assign ConPTY process to Job Object.");

            if (ResumeThread(thread) == unchecked((uint)-1))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to resume ConPTY terminal process.");

            // ConPTY duplicates the input-read and output-write ends internally.
            inRead.Dispose();
            inRead = null;
            outWrite.Dispose();
            outWrite = null;

            var session = new ConPtySession(
                Guid.NewGuid(),
                title,
                workingDirectory,
                (int)pi.dwProcessId,
                job,
                proc,
                inWrite,
                outRead,
                hPC);

            job = null;
            proc = null;
            inWrite = null;
            outRead = null;
            hPC = 0;
            return session;
        }
        catch
        {
            if (proc != null && !proc.IsInvalid && !proc.IsClosed)
            {
                try { TerminateProcess(proc, 1); } catch { }
            }
            proc?.Dispose();
            job?.Dispose();
            if (hPC != 0) ClosePseudoConsole(hPC);
            throw;
        }
        finally
        {
            thread?.Dispose();
            inRead?.Dispose();
            inWrite?.Dispose();
            outRead?.Dispose();
            outWrite?.Dispose();
            if (attrList != 0)
            {
                DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
            }
        }
    }

    public ConPtySessionInfo ToInfo() =>
        new(SessionId, Title, WorkingDirectory, ProcessId, IsRunning, ExitCode, CreatedAtUtc);

    public Task WriteInputAsync(string text, CancellationToken cancellation = default)
    {
        if (string.IsNullOrEmpty(text)) return Task.CompletedTask;
        if (text.Length > 32_768) throw new RejectedRequest("The terminal paste exceeds the input limit.", FailureKind.Budget);
        cancellation.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!input.Writer.TryWrite(new(Encoding.UTF8.GetBytes(text), cancellation, completion)))
            throw new RejectedRequest("The terminal input queue is full or closed.", FailureKind.Budget);
        return completion.Task;
    }

    private async Task WriteLoopAsync()
    {
        await foreach (var request in input.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                request.Cancellation.ThrowIfCancellationRequested();
                if (lifetime.IsCancellationRequested) throw new OperationCanceledException();
                inputStream.Write(request.Bytes, 0, request.Bytes.Length);
                inputStream.Flush();
                request.Completion.TrySetResult();
            }
            catch (OperationCanceledException)
            {
                request.Completion.TrySetCanceled();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                request.Completion.TrySetException(ex);
            }
        }
    }

    public void Resize(short cols, short rows)
    {
        cols = Math.Clamp(cols, (short)20, (short)320);
        rows = Math.Clamp(rows, (short)6, (short)160);
        lock (gate)
        {
            if (disposed || pseudoConsoleHandle == 0) return;
            _ = ResizePseudoConsole(pseudoConsoleHandle, new Coord(cols, rows));
        }
    }

    public void Stop() => Dispose();

    private void ReadLoop()
    {
        char[] buffer = new char[4096];
        try
        {
            using var stream = new FileStream(outputRead, FileAccess.Read, bufferSize: 4096, isAsync: false);
            using var reader = new StreamReader(stream, new UTF8Encoding(false, false), detectEncodingFromByteOrderMarks: false);
            while (!lifetime.IsCancellationRequested)
            {
                int read = reader.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                OutputReceived?.Invoke(new string(buffer, 0, read));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            int? code = ExitCode;
            Exited?.Invoke(code);
        }
    }

    private static string BuildTerminalEnvironmentBlock(string executablePath, IReadOnlyDictionary<string, string> extraVars)
    {
        var dict = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in WindowsProcessNative.BuildSanitizedEnvironmentDictionary(executablePath, extraSafeVars: extraVars))
            dict[pair.Key] = pair.Value;

        // Allow standard developer tools on PATH for interactive user-authorized ConPTY sessions,
        // while keeping KYNOVELT secrets / provider tokens out of child environment.
        var pathParts = new List<string>();
        if (dict.TryGetValue("PATH", out var basePath) && !string.IsNullOrWhiteSpace(basePath))
            pathParts.AddRange(basePath.Split(';', StringSplitOptions.RemoveEmptyEntries));

        foreach (string dir in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Blender Foundation", "Blender 5.3"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0")
        })
        {
            if (Directory.Exists(dir) && !pathParts.Contains(dir, StringComparer.OrdinalIgnoreCase))
                pathParts.Add(dir);
        }
        dict["PATH"] = string.Join(';', pathParts);

        var sb = new StringBuilder();
        foreach (var pair in dict)
            sb.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        sb.Append('\0');
        return sb.ToString();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        try { lifetime.Cancel(); } catch { }
        input.Writer.TryComplete();
        try { WindowsProcessNative.TerminateJob(jobHandle, 1); } catch { }
        try { inputStream.Dispose(); } catch { }
        try { inputWrite.Dispose(); } catch { }
        if (pseudoConsoleHandle != 0)
        {
            try { ClosePseudoConsole(pseudoConsoleHandle); } catch { }
        }
        try { outputRead.Dispose(); } catch { }
        try { jobHandle.Dispose(); } catch { }
        try { processHandle.Dispose(); } catch { }
        lifetime.Dispose();
    }

    private sealed class SafeThreadHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeThreadHandle() : base(true) { }
        protected override bool ReleaseHandle() => WindowsProcessNative.CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Coord(short x, short y)
    {
        public readonly short X = x;
        public readonly short Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint nLength;
        public nint lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoW
    {
        public uint cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoExW
    {
        public StartupInfoW StartupInfo;
        public nint lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(Coord size, nint hInput, nint hOutput, uint dwFlags, out nint phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(nint hPC, Coord size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(nint hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, ref SecurityAttributes lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(nint lpAttributeList, int dwAttributeCount, int dwFlags, ref nint lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        nint lpAttributeList, uint dwFlags, nint attribute, nint lpValue, nint cbSize, nint lpPreviousValue, nint lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(nint lpAttributeList);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool CreateProcessW(
        string? lpApplicationName, char* lpCommandLine, nint lpProcessAttributes, nint lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles, uint dwCreationFlags, nint lpEnvironment,
        string? lpCurrentDirectory, ref StartupInfoExW lpStartupInfo, out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle hJob, SafeProcessHandle hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeThreadHandle hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle hProcess, uint uExitCode);
}

public sealed class ConPtyManager : IEmergencyStop, IDisposable
{
    private const int MaxActiveSessions = 6;
    private readonly object gate = new();
    private readonly Func<bool>? allowTerminalGate;
    private readonly Dictionary<Guid, ConPtySession> sessions = [];
    private string? authorizedWorkspaceRoot;
    private bool allowTerminalExecution;
    private bool emergencyStopped;
    private bool disposed;

    public ConPtyManager(Func<bool>? allowTerminalExecution = null, string? authorizedWorkspaceRoot = null)
    {
        allowTerminalGate = allowTerminalExecution;
        this.authorizedWorkspaceRoot = authorizedWorkspaceRoot;
    }

    public bool AllowTerminalExecution
    {
        get { lock (gate) return allowTerminalGate?.Invoke() ?? allowTerminalExecution; }
        set { lock (gate) allowTerminalExecution = value; }
    }

    public bool IsEmergencyStopped { get { lock (gate) return emergencyStopped; } }

    public IReadOnlyList<ConPtySessionInfo> Sessions
    {
        get { lock (gate) return sessions.Values.Select(s => s.ToInfo()).ToArray(); }
    }

    public event Action? SessionsChanged;

    public void SetAuthorizedWorkspaceRoot(string? workspaceRoot)
    {
        lock (gate) authorizedWorkspaceRoot = string.IsNullOrWhiteSpace(workspaceRoot) ? null : workspaceRoot;
    }

    public ConPtySession CreateSession(ConPtyLaunchOptions? options = null, Action<ConPtySession>? attach = null)
    {
        options ??= new ConPtyLaunchOptions();
        string? root;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (emergencyStopped)
                throw new RejectedRequest("Emergency stop is active. Reset before starting interactive terminal sessions.", FailureKind.Cancelled);
            if (!(allowTerminalGate?.Invoke() ?? allowTerminalExecution))
                throw new RejectedRequest("Interactive terminal sessions require AllowTerminalExecution to be enabled.", FailureKind.ScopeOrPermission);
            if (sessions.Count >= MaxActiveSessions)
                throw new RejectedRequest($"Maximum concurrent ConPTY sessions ({MaxActiveSessions}) reached.", FailureKind.Budget);
            root = authorizedWorkspaceRoot;
        }

        string workingDir = ProcessExecutionService.ValidateWorkingDirectory(options.WorkingDirectory, root);
        (string exePath, string[] args, string title) = ResolveShell(options.ShellKind);

        var session = ConPtySession.Launch(exePath, args, title, workingDir, options.Cols, options.Rows);
        session.Exited += _ => SessionsChanged?.Invoke();

        try
        {
            lock (gate)
            {
                if (disposed || emergencyStopped || !(allowTerminalGate?.Invoke() ?? allowTerminalExecution) ||
                    sessions.Count >= MaxActiveSessions)
                    throw new RejectedRequest("Interactive terminal authority changed during startup.", FailureKind.ScopeOrPermission);
                attach?.Invoke(session);
                sessions.Add(session.SessionId, session);
                session.StartIo();
            }
        }
        catch
        {
            session.Dispose();
            throw;
        }

        SessionsChanged?.Invoke();
        return session;
    }

    public ConPtySession? GetSession(Guid sessionId)
    {
        lock (gate) return sessions.TryGetValue(sessionId, out var session) ? session : null;
    }

    public Task WriteAsync(Guid sessionId, string text, CancellationToken cancellation = default)
    {
        var session = GetSession(sessionId)
            ?? throw new RejectedRequest($"Interactive terminal session '{sessionId}' was not found.");
        if (IsEmergencyStopped)
            throw new RejectedRequest("Emergency stop is active.", FailureKind.Cancelled);
        return session.WriteInputAsync(text, cancellation);
    }

    public bool Resize(Guid sessionId, short cols, short rows)
    {
        var session = GetSession(sessionId);
        if (session == null) return false;
        session.Resize(cols, rows);
        return true;
    }

    public bool CloseSession(Guid sessionId)
    {
        ConPtySession? session;
        lock (gate)
        {
            if (!sessions.Remove(sessionId, out session)) return false;
        }
        session.Dispose();
        SessionsChanged?.Invoke();
        return true;
    }

    public void Stop()
    {
        List<ConPtySession> active;
        lock (gate)
        {
            if (disposed) return;
            emergencyStopped = true;
            active = sessions.Values.ToList();
            sessions.Clear();
        }
        foreach (var session in active)
        {
            try { session.Dispose(); } catch { }
        }
        SessionsChanged?.Invoke();
    }

    public void ResetEmergencyStop()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            emergencyStopped = false;
        }
    }

    private static (string ExePath, string[] Args, string Title) ResolveShell(string? shellKind)
    {
        string normalized = (shellKind ?? "powershell").Trim().ToLowerInvariant();
        if (normalized is "cmd" or "cmd.exe")
        {
            string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            return (cmd, ["/D"], "Command Prompt (ConPTY)");
        }
        string pwsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        if (normalized == "pwsh" && File.Exists(pwsh))
            return (pwsh, ["-NoLogo", "-NoProfile"], "PowerShell 7 (ConPTY)");

        string winPs = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        return (winPs, ["-NoLogo", "-NoProfile"], "Windows PowerShell (ConPTY)");
    }

    public void Dispose()
    {
        Stop();
        lock (gate) disposed = true;
    }
}
