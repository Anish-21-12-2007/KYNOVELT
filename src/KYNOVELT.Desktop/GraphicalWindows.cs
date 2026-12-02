using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class GraphicalWindows : IGraphicalTarget, IDisposable
{
    internal const string PracticeTitle = "KYNOVELT — Graphical practice";
    internal const string PracticeSwitch = "--graphical-practice";
    private readonly SafeJobHandle job;
    private readonly LaunchedProcess process;
    private readonly PinnedExecutable executable;
    private readonly string marker;
    private int disposed;

    private GraphicalWindows(SafeJobHandle job, LaunchedProcess process, PinnedExecutable executable, Guid instance)
    {
        this.job = job;
        this.process = process;
        this.executable = executable;
        marker = Marker(instance);
    }

    internal static GraphicalWindows Start(string appPath, CancellationToken token)
    {
        if (!NormalDesktop()) throw new RejectedRequest("A normal interactive Windows desktop is required.");
        token.ThrowIfCancellationRequested();
        var pinned = CommandCatalog.PinExecutable(appPath);
        using var lease = new EntryLease();
        lease.AbsoluteDirectory(Path.GetDirectoryName(pinned.Path)!);
        using var file = File.OpenHandle(pinned.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        EntryLease.Check(file, pinned.Path, directory: false);
        CommandCatalog.VerifyPinned(pinned);
        Guid instance = Guid.NewGuid();
        var job = WindowsProcessNative.CreateSessionJobObject(activeProcessLimit: 1);
        try
        {
            // Redirect only to keep child handles isolated. Closed parent stdin gives the child EOF.
            var child = WindowsProcessNative.LaunchProcess(pinned.Path, [PracticeSwitch, instance.ToString("N")],
                Path.GetDirectoryName(pinned.Path)!, job, createNoWindow: true, redirectStreams: true,
                requireRequestedImage: true, cancellation: token);
            child.StdoutRead?.Dispose();
            child.StderrRead?.Dispose();
            return new GraphicalWindows(job, child, pinned, instance);
        }
        catch { job.Dispose(); throw; }
    }

    internal static string Marker(Guid instance) => $"KYNOVELT.GraphicalPractice.{instance:N}";

    internal IReadOnlyList<UiWindow> Discover()
    {
        RequireProcess();
        var windows = new List<UiWindow>();
        EnumWindows((hwnd, _) =>
        {
            if (TryDescribe(hwnd) is { } description) windows.Add(description);
            return windows.Count < 2;
        }, 0);
        if (windows.Count > 1) throw new RejectedRequest("The practice window identity is ambiguous.");
        return windows.AsReadOnly();
    }

    internal UiWindow RequireWindow(UiWindow expected)
    {
        RequireProcess();
        var actual = TryDescribe((nint)expected.Handle);
        if (actual == null || actual.ProcessId != expected.ProcessId || actual.CreatedUtc != expected.CreatedUtc ||
            actual.ImagePath != expected.ImagePath || actual.ImageHash != expected.ImageHash || actual.Title != expected.Title ||
            actual.ClassName != expected.ClassName)
            throw new RejectedRequest("The authorized window closed, changed identity or is no longer accessible.");
        return actual;
    }

    private void RequireProcess()
    {
        if (Volatile.Read(ref disposed) != 0 || !NormalDesktop() || WindowsProcessNative.TryGetExitCode(process.ProcessHandle, out int code) ||
            code != WindowsProcessNative.StillActive || !WindowsProcessNative.VerifyProcessIdentity(process.ProcessHandle, process.CreatedUtc, process.ImagePath))
            throw new RejectedRequest("The owned practice process is no longer available on the normal desktop.");
    }

    private UiWindow? TryDescribe(nint hwnd)
    {
        if (GetWindowThreadProcessId(hwnd, out uint owner) == 0 || owner != process.ProcessId || GetPropW(hwnd, marker) != 1 ||
            !IsWindowVisible(hwnd) || IsIconic(hwnd) || GetAncestor(hwnd, 2) != hwnd ||
            DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) != 0 || cloaked != 0)
            return null;
        var title = new StringBuilder(128);
        var type = new StringBuilder(256);
        if (GetWindowTextW(hwnd, title, title.Capacity) <= 0 || title.ToString() != PracticeTitle ||
            GetClassNameW(hwnd, type, type.Capacity) <= 0 || !type.ToString().StartsWith("HwndWrapper[", StringComparison.Ordinal))
            return null;
        uint dpi = GetDpiForWindow(hwnd);
        if (dpi == 0 || DwmGetWindowAttribute(hwnd, 9, out Rect bounds, Marshal.SizeOf<Rect>()) != 0) return null;
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = "" };
        if (!GetMonitorInfoW(MonitorFromWindow(hwnd, 2), ref monitor)) return null;
        return new UiWindow(hwnd.ToInt64(), process.ProcessId, process.CreatedUtc, process.ImagePath, executable.Sha256,
            title.ToString(), type.ToString(), (int)dpi, $"{bounds.Left}, {bounds.Top} · {bounds.Right - bounds.Left} × {bounds.Bottom - bounds.Top}",
            monitor.Device, GetForegroundWindow() == hwnd);
    }

    internal static bool NormalDesktop()
    {
        nint desktop = OpenInputDesktop(0, false, 1);
        if (desktop == 0) return false;
        try { return IsDefaultDesktop(desktop) && IsDefaultDesktop(GetThreadDesktop(GetCurrentThreadId())); }
        finally { CloseDesktop(desktop); }
    }

    private static bool IsDefaultDesktop(nint desktop)
    {
        var name = new StringBuilder(64);
        return desktop != 0 && GetUserObjectInformationW(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
            name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        job.Dispose();
        process.ProcessHandle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    private delegate bool WindowEnumerator(nint hwnd, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowEnumerator callback, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint GetPropW(nint hwnd, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] internal static extern bool SetPropW(nint hwnd, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] internal static extern nint RemovePropW(nint hwnd, string name);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flag);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetClassNameW(nint hwnd, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, uint attribute, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, uint attribute, out Rect value, int size);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint handle);
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, StringBuilder info, int size, out int needed);
}
