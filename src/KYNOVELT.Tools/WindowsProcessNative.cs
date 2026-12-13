using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

public sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeJobHandle() : base(true) { }

    protected override bool ReleaseHandle() => WindowsProcessNative.CloseHandle(handle);
}

internal sealed class SafeThreadHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeThreadHandle() : base(true) { }

    protected override bool ReleaseHandle() => WindowsProcessNative.CloseHandle(handle);
}

internal sealed record LaunchedProcess(
    SafeProcessHandle ProcessHandle,
    int ProcessId,
    DateTime CreatedUtc,
    string ImagePath,
    bool InJobObject,
    SafeFileHandle? StdoutRead,
    SafeFileHandle? StderrRead,
    SafeFileHandle? StdinWrite);

internal sealed record WindowSummary(nint Handle, string Title, bool Visible, bool Minimized);

public static class WindowsProcessNative
{
    internal const uint StillActive = 259;

    private const uint JobObjectLimitActiveProcess = 0x00000008;
    private const uint JobObjectLimitDieOnUnhandledException = 0x00000400;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNewConsole = 0x00000010;
    private const uint CreateNoWindow = 0x08000000;

    private const uint StartfUseStdHandles = 0x00000100;
    private const uint HandleFlagInherit = 0x00000001;
    private static readonly nint ProcThreadAttributeHandleList = 0x00020002;

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint WmClose = 0x0010;
    private const uint SmtoAbortIfHung = 0x0002;
    private const int SwRestore = 9;
    private const uint WaitObject0 = 0x00000000;
    private const uint Infinite = 0xFFFFFFFF;

    private static readonly string[] AllowlistedEnvKeys =
    [
        "SYSTEMROOT",
        "WINDIR",
        "TEMP",
        "TMP",
        "NUMBER_OF_PROCESSORS",
        "PROCESSOR_ARCHITECTURE",
        "ProgramFiles",
        "ProgramFiles(x86)",
        "ProgramW6432",
        "USERPROFILE",
        "APPDATA",
        "LOCALAPPDATA",
        "HOMEDRIVE",
        "HOMEPATH"
    ];

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "idle",
        "system",
        "registry",
        "memory compression",
        "smss",
        "csrss",
        "wininit",
        "services",
        "lsass",
        "lsaiso",
        "svchost",
        "winlogon",
        "dwm",
        "fontdrvhost",
        "sihost",
        "taskhostw",
        "spoolsv",
        "audiodg",
        "werfault",
        "taskmgr",
        "msmpeng",
        "mpcmdrun",
        "mpdefendercoreservice",
        "nissrv",
        "securityhealthservice",
        "securityhealthsystray",
        "smartscreen",
        "sgrmbroker",
        "mousocoreworker",
        "aura.desktop", // Older builds also remain protected.
        "executionproof",
        "kynovelt.desktop",
        "kynovelt.executionproof"
    };

    public static SafeJobHandle CreateSessionJobObject(uint activeProcessLimit = 16)
    {
        if (activeProcessLimit == 0)
            throw new ArgumentOutOfRangeException(nameof(activeProcessLimit));

        var job = CreateJobObjectW(0, null);
        if (job.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new Win32Exception(error, "Failed to create Windows Job Object.");
        }

        try
        {
            var info = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnJobClose | JobObjectLimitDieOnUnhandledException | JobObjectLimitActiveProcess,
                    ActiveProcessLimit = activeProcessLimit
                }
            };

            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref info,
                    (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to configure Windows Job Object limits.");
            }

            return job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    public static bool IsProcessInJob(SafeProcessHandle processHandle, SafeJobHandle jobHandle)
    {
        if (!IsProcessInJobNative(processHandle, jobHandle, out bool result))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to verify Windows Job Object membership.");
        return result;
    }

    public static void TerminateJob(SafeJobHandle jobHandle, uint exitCode = 1)
    {
        if (jobHandle.IsInvalid || jobHandle.IsClosed) return;
        if (!TerminateJobObject(jobHandle, exitCode))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to terminate Windows Job Object.");
    }

    public static IReadOnlyDictionary<string, string> BuildSanitizedEnvironmentDictionary(
        string executablePath,
        IDictionary<string, string?>? sourceEnvironment = null,
        IReadOnlyDictionary<string, string>? extraSafeVars = null)
    {
        var source = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (sourceEnvironment != null)
        {
            foreach (var pair in sourceEnvironment)
                source[pair.Key] = pair.Value;
        }
        else
        {
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key)
                    source[key] = entry.Value as string;
            }
        }

        var result = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in AllowlistedEnvKeys)
        {
            if (source.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
                result[key] = value;
        }

        result["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        result["DOTNET_NOLOGO"] = "1";
        result["NO_COLOR"] = "1";

        if (extraSafeVars != null)
        {
            foreach (var pair in extraSafeVars)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) ||
                    pair.Key.Equals("PATH", StringComparison.OrdinalIgnoreCase) ||
                    pair.Key.Contains('=') ||
                    pair.Key.Any(char.IsControl) ||
                    pair.Value is null ||
                    pair.Value.Contains('\0'))
                {
                    throw new ArgumentException($"Unsafe environment override '{pair.Key}'.", nameof(extraSafeVars));
                }

                result[pair.Key] = pair.Value;
            }
        }

        var pathEntries = new List<string>();
        void AddPath(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            if (!pathEntries.Any(p => p.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
                pathEntries.Add(normalized);
        }

        AddPath(Environment.SystemDirectory);
        if (!string.IsNullOrWhiteSpace(executablePath))
            AddPath(Path.GetDirectoryName(executablePath));

        result["PATH"] = string.Join(';', pathEntries);
        return result;
    }

    public static string BuildSanitizedEnvironmentBlock(
        string executablePath,
        IDictionary<string, string?>? sourceEnvironment = null,
        IReadOnlyDictionary<string, string>? extraSafeVars = null)
    {
        var dict = BuildSanitizedEnvironmentDictionary(executablePath, sourceEnvironment, extraSafeVars);
        var builder = new StringBuilder();
        foreach (var pair in dict)
            builder.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        builder.Append('\0');
        return builder.ToString();
    }

    public static string BuildCommandLine(string executablePath, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        AppendQuotedArgument(sb, executablePath);
        foreach (string arg in arguments)
        {
            sb.Append(' ');
            AppendQuotedArgument(sb, arg);
        }
        return sb.ToString();
    }

    internal static string BuildArguments(IReadOnlyList<string> arguments)
    {
        var builder = new StringBuilder();
        foreach (var arg in arguments)
        {
            if (builder.Length > 0) builder.Append(' ');
            AppendQuotedArgument(builder, arg);
        }
        return builder.ToString();
    }

    private static void AppendQuotedArgument(StringBuilder sb, string arg)
    {
        if (arg.Length > 0 && !arg.Any(c => c is ' ' or '\t' or '"' or '\n' or '\v'))
        {
            sb.Append(arg);
            return;
        }

        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }
        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        sb.Append('"');
    }

    internal static LaunchedProcess LaunchPinnedProcess(PinnedExecutable executable, IReadOnlyList<string> arguments,
        string workingDirectory, SafeJobHandle jobHandle, bool createNoWindow, bool redirectStreams,
        CancellationToken cancellation, IReadOnlyDictionary<string, string>? extraSafeVars = null, bool createNewConsole = false)
    {
        cancellation.ThrowIfCancellationRequested();
        using var directories = new EntryLease();
        var parent = directories.AbsoluteDirectory(Path.GetDirectoryName(executable.Path)!);
        directories.AbsoluteDirectory(workingDirectory);
        using var binary = WindowsEntries.Open(parent, Path.GetFileName(executable.Path), WindowsEntries.Read,
            directory: false, share: FileShare.Read)!;
        // Installed binaries can have legitimate NTFS aliases, such as Windows component hard links.
        // The held file object denies data changes and deletion through any alias during image creation.
        if (!WindowsEntries.Canonical(binary).Equals(executable.Path, StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("Executable resolved to a different image before launch.");
        CommandCatalog.VerifyPinned(executable);
        return LaunchProcess(executable.Path, arguments, workingDirectory, jobHandle, createNoWindow, redirectStreams,
            extraSafeVars, requireRequestedImage: true, cancellation: cancellation, createNewConsole: createNewConsole);
    }

    internal static unsafe LaunchedProcess LaunchProcess(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        SafeJobHandle jobHandle,
        bool createNoWindow,
        bool redirectStreams,
        IReadOnlyDictionary<string, string>? extraSafeVars = null,
        bool keepStdin = false,
        bool requireRequestedImage = false,
        CancellationToken cancellation = default, bool createNewConsole = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (createNewConsole && (createNoWindow || redirectStreams || keepStdin))
            throw new ArgumentException("An interactive console requires its own unredirected Windows console.");
        string commandLine = BuildCommandLine(executablePath, arguments);
        string envBlock = BuildSanitizedEnvironmentBlock(executablePath, extraSafeVars: extraSafeVars);

        SafeFileHandle? stdinRead = null, stdinWrite = null;
        SafeFileHandle? stdoutRead = null, stdoutWrite = null;
        SafeFileHandle? stderrRead = null, stderrWrite = null;
        nint attributeList = 0;
        SafeProcessHandle? processHandle = null;
        SafeThreadHandle? threadHandle = null;

        try
        {
            var startupInfoEx = new StartupInfoExW();
            startupInfoEx.StartupInfo.cb = (uint)Marshal.SizeOf<StartupInfoExW>();

            nint[]? inheritedHandles = null;
            if (redirectStreams)
            {
                CreateRestrictedPipe(out stdinRead, out stdinWrite, childIsReadEnd: true);
                CreateRestrictedPipe(out stdoutRead, out stdoutWrite, childIsReadEnd: false);
                CreateRestrictedPipe(out stderrRead, out stderrWrite, childIsReadEnd: false);

                inheritedHandles =
                [
                    stdinRead.DangerousGetHandle(),
                    stdoutWrite.DangerousGetHandle(),
                    stderrWrite.DangerousGetHandle()
                ];

                nint listSize = 0;
                InitializeProcThreadAttributeList(0, 1, 0, ref listSize);
                attributeList = Marshal.AllocHGlobal(listSize);
                if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref listSize))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to initialize process attribute list.");

                fixed (nint* handlePtr = inheritedHandles)
                {
                    if (!UpdateProcThreadAttribute(
                            attributeList,
                            0,
                            ProcThreadAttributeHandleList,
                            (nint)handlePtr,
                            (nint)(inheritedHandles.Length * nint.Size),
                            0,
                            0))
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to restrict inherited handles.");
                    }

                    startupInfoEx.lpAttributeList = attributeList;
                    startupInfoEx.StartupInfo.dwFlags = StartfUseStdHandles;
                    startupInfoEx.StartupInfo.hStdInput = stdinRead.DangerousGetHandle();
                    startupInfoEx.StartupInfo.hStdOutput = stdoutWrite.DangerousGetHandle();
                    startupInfoEx.StartupInfo.hStdError = stderrWrite.DangerousGetHandle();

                    return CreateAndAttach(ref startupInfoEx);
                }
            }
            else
            {
                return CreateAndAttach(ref startupInfoEx);
            }

            LaunchedProcess CreateAndAttach(ref StartupInfoExW siEx)
            {
                uint flags = ExtendedStartupInfoPresent | CreateUnicodeEnvironment | CreateSuspended |
                    (createNoWindow ? CreateNoWindow : 0u) | (createNewConsole ? CreateNewConsole : 0u);

                char[] cmdBuffer = new char[commandLine.Length + 1];
                commandLine.CopyTo(0, cmdBuffer, 0, commandLine.Length);

                ProcessInformation procInfo;
                fixed (char* cmdPtr = cmdBuffer)
                fixed (char* envPtr = envBlock)
                {
                    if (!CreateProcessW(
                            executablePath,
                            cmdPtr,
                            0,
                            0,
                            redirectStreams,
                            flags,
                            (nint)envPtr,
                            workingDirectory,
                            ref siEx,
                            out procInfo))
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows failed to create the child process.");
                    }
                }

                GC.KeepAlive(stdinRead);
                GC.KeepAlive(stdoutWrite);
                GC.KeepAlive(stderrWrite);

                processHandle = new SafeProcessHandle(procInfo.hProcess, ownsHandle: true);
                threadHandle = new SafeThreadHandle();
                Marshal.InitHandle(threadHandle, procInfo.hThread);

                // Close parent copies of child pipe ends. Inspection commands get EOF immediately.
                stdinRead?.Dispose();
                stdinRead = null;
                if (!keepStdin)
                {
                    stdinWrite?.Dispose();
                    stdinWrite = null;
                }
                stdoutWrite?.Dispose();
                stdoutWrite = null;
                stderrWrite?.Dispose();
                stderrWrite = null;

                if (!AssignProcessToJobObject(jobHandle, processHandle))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to assign child process to the session Job Object.");

                bool inJob = IsProcessInJob(processHandle, jobHandle);
                if (!inJob)
                    throw new InvalidOperationException("Child process is not confined to the session Job Object.");

                DateTime createdUtc = GetProcessCreationTimeUtc(processHandle);
                string imagePath = QueryFullProcessImageName(processHandle);
                if (requireRequestedImage && !imagePath.Equals(executablePath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Windows opened a different executable image.");

                cancellation.ThrowIfCancellationRequested();
                if (ResumeThread(threadHandle) == unchecked((uint)-1))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to resume suspended child process.");

                var launched = new LaunchedProcess(
                    processHandle,
                    (int)procInfo.dwProcessId,
                    createdUtc,
                    imagePath,
                    inJob,
                    stdoutRead,
                    stderrRead,
                    stdinWrite);

                // Transfer ownership of retained handles to LaunchedProcess.
                processHandle = null;
                stdoutRead = null;
                stderrRead = null;
                stdinWrite = null;
                return launched;
            }
        }
        catch
        {
            if (processHandle != null && !processHandle.IsInvalid && !processHandle.IsClosed)
            {
                try { TerminateProcess(processHandle, 1); } catch { }
            }
            processHandle?.Dispose();
            stdoutRead?.Dispose();
            stderrRead?.Dispose();
            throw;
        }
        finally
        {
            threadHandle?.Dispose();
            stdinRead?.Dispose();
            stdinWrite?.Dispose();
            stdoutWrite?.Dispose();
            stderrWrite?.Dispose();
            if (attributeList != 0)
            {
                DeleteProcThreadAttributeList(attributeList);
                Marshal.FreeHGlobal(attributeList);
            }
        }
    }

    private static void CreateRestrictedPipe(out SafeFileHandle readPipe, out SafeFileHandle writePipe, bool childIsReadEnd)
    {
        var sa = new SecurityAttributes
        {
            nLength = (uint)Marshal.SizeOf<SecurityAttributes>(),
            lpSecurityDescriptor = 0,
            bInheritHandle = 0
        };
        if (!CreatePipe(out readPipe, out writePipe, ref sa, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create process stream pipe.");

        var childEnd = childIsReadEnd ? readPipe : writePipe;
        if (!SetHandleInformation(childEnd, HandleFlagInherit, HandleFlagInherit))
        {
            int error = Marshal.GetLastWin32Error();
            readPipe.Dispose();
            writePipe.Dispose();
            throw new Win32Exception(error, "Failed to configure restricted pipe inheritance.");
        }
    }

    public static DateTime GetProcessCreationTimeUtc(SafeProcessHandle handle)
    {
        if (!GetProcessTimes(handle, out long creation, out _, out _, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to read process creation time.");
        return DateTime.FromFileTimeUtc(creation);
    }

    public static bool TryGetProcessDurationMs(SafeProcessHandle handle, out long durationMs)
    {
        durationMs = 0;
        if (handle.IsInvalid || handle.IsClosed) return false;
        if (!GetProcessTimes(handle, out long creation, out long exit, out _, out _) || exit <= 0 || exit < creation)
            return false;
        durationMs = Math.Max(0, (exit - creation) / TimeSpan.TicksPerMillisecond);
        return true;
    }

    public static string QueryFullProcessImageName(SafeProcessHandle handle)
    {
        int capacity = 512;
        while (capacity <= 32768)
        {
            var buffer = new char[capacity];
            uint size = (uint)buffer.Length;
            if (QueryFullProcessImageNameW(handle, 0, buffer, ref size))
                return new string(buffer, 0, (int)size);

            int err = Marshal.GetLastWin32Error();
            if (err != 122) // ERROR_INSUFFICIENT_BUFFER
                throw new Win32Exception(err, "Failed to query full process image name.");
            capacity *= 2;
        }
        throw new Win32Exception(122, "Process image path exceeded buffer limit.");
    }

    public static bool TryGetExitCode(SafeProcessHandle handle, out int exitCode)
    {
        if (!GetExitCodeProcess(handle, out uint raw))
        {
            exitCode = -1;
            return false;
        }
        exitCode = unchecked((int)raw);
        return raw != StillActive;
    }

    public static bool WaitForProcessExit(SafeProcessHandle handle, int milliseconds)
    {
        uint wait = WaitForSingleObject(handle.DangerousGetHandle(), milliseconds < 0 ? Infinite : (uint)milliseconds);
        GC.KeepAlive(handle);
        return wait == WaitObject0;
    }

    public static bool Terminate(SafeProcessHandle handle, uint exitCode = 1)
    {
        if (handle.IsInvalid || handle.IsClosed) return false;
        return TerminateProcess(handle, exitCode);
    }

    public static bool VerifyProcessIdentity(SafeProcessHandle handle, DateTime expectedCreatedUtc, string expectedImagePath)
    {
        if (handle.IsInvalid || handle.IsClosed) return false;
        try
        {
            DateTime actualCreated = GetProcessCreationTimeUtc(handle);
            bool exited = TryGetExitCode(handle, out _);
            string? actualImage = null;
            try
            {
                actualImage = QueryFullProcessImageName(handle);
            }
            catch (Win32Exception)
            {
                if (!exited)
                    exited = TryGetExitCode(handle, out _);
                if (!exited)
                    return false;
            }

            return VerifyIdentityValues(
                actualCreated,
                expectedCreatedUtc,
                actualImage,
                expectedImagePath,
                allowMissingImagePathWhenExited: exited);
        }
        catch
        {
            return false;
        }
    }

    public static bool VerifyIdentityValues(
        DateTime? actualCreatedUtc,
        DateTime expectedCreatedUtc,
        string? actualImagePath,
        string expectedImagePath,
        bool allowMissingImagePathWhenExited = false)
    {
        if (actualCreatedUtc == null || string.IsNullOrWhiteSpace(expectedImagePath))
            return false;

        if (actualCreatedUtc.Value != expectedCreatedUtc)
            return false;

        if (string.IsNullOrWhiteSpace(actualImagePath))
            return allowMissingImagePathWhenExited;

        string normalizedActual = Path.GetFullPath(actualImagePath);
        string normalizedExpected = Path.GetFullPath(expectedImagePath);
        return string.Equals(normalizedActual, normalizedExpected, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsProtectedTarget(int processId, string? imagePath = null)
    {
        if (processId <= 4 || processId == Environment.ProcessId)
            return true;

        string? resolvedImage = imagePath;
        if (string.IsNullOrWhiteSpace(resolvedImage))
        {
            using var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                return error == 5; // ERROR_ACCESS_DENIED -> protect system/elevated target
            }
            try
            {
                resolvedImage = QueryFullProcessImageName(handle);
            }
            catch
            {
                return true;
            }
        }

        string name = Path.GetFileNameWithoutExtension(resolvedImage);
        return ProtectedProcessNames.Contains(name);
    }

    internal static IReadOnlyList<WindowSummary> EnumerateWindowsForProcess(int processId)
    {
        var results = new List<WindowSummary>();
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint ownerPid);
            if ((int)ownerPid != processId) return true;

            bool visible = IsWindowVisible(hwnd);
            int length = GetWindowTextLengthW(hwnd);
            string title = "";
            if (length > 0)
            {
                var buffer = new char[length + 1];
                int copied = GetWindowTextW(hwnd, buffer, buffer.Length);
                if (copied > 0) title = new string(buffer, 0, copied);
            }
            results.Add(new WindowSummary(hwnd, title, visible, IsIconic(hwnd)));
            return true;
        }, 0);
        return results;
    }

    internal static bool FocusWindow(nint hwnd, out bool foregroundVerified)
    {
        if (hwnd == 0)
        {
            foregroundVerified = false;
            return false;
        }
        if (IsIconic(hwnd))
            ShowWindow(hwnd, SwRestore);
        SetForegroundWindow(hwnd);
        foregroundVerified = GetForegroundWindow() == hwnd;
        return true;
    }

    internal static bool SendCloseMessage(nint hwnd, uint timeoutMs = 2000)
    {
        if (hwnd == 0) return false;
        nint res = SendMessageTimeoutW(hwnd, WmClose, 0, 0, SmtoAbortIfHung, timeoutMs, out _);
        return res != 0;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeJobHandle CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeJobHandle hJob,
        int jobObjectInformationClass,
        ref JobObjectExtendedLimitInformation lpJobObjectInformation,
        uint cbJobObjectInformationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle hJob, SafeProcessHandle hProcess);

    [DllImport("kernel32.dll", EntryPoint = "IsProcessInJob", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJobNative(SafeProcessHandle processHandle, SafeJobHandle jobHandle, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeJobHandle hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, ref SecurityAttributes lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(SafeFileHandle hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(nint lpAttributeList, int dwAttributeCount, int dwFlags, ref nint lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        nint lpAttributeList,
        uint dwFlags,
        nint attribute,
        nint lpValue,
        nint cbSize,
        nint lpPreviousValue,
        nint lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(nint lpAttributeList);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool CreateProcessW(
        string? lpApplicationName,
        char* lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfoExW lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeThreadHandle hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        SafeProcessHandle hProcess,
        out long lpCreationTime,
        out long lpExitTime,
        out long lpKernelTime,
        out long lpUserTime);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        SafeProcessHandle hProcess,
        uint dwFlags,
        [Out] char[] lpExeName,
        ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextLengthW(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextW(nint hWnd, [Out] char[] lpString, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SendMessageTimeoutW(
        nint hWnd,
        uint msg,
        nuint wParam,
        nint lParam,
        uint fuFlags,
        uint uTimeout,
        out nuint lpdwResult);
}
