using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Automation;
using KYNOVELT.Core;
using KYNOVELT.Tools;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Desktop;

internal sealed record CalculatorObservation(string Display, string Expression, string Bounds, string Controls);

internal sealed class CalculatorWindows : IDisposable
{
    internal const string AppId = "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App";
    private const string FrameClass = "ApplicationFrameWindow";
    private const string ContentClass = "Windows.UI.Core.CoreWindow";
    private const string ResultsId = "CalculatorResults";
    private const string ExpressionId = "CalculatorExpression";
    private static readonly string[] ButtonIds = ["clearButton", "plusButton", "minusButton", "multiplyButton", "divideButton", "equalButton",
        .. Enumerable.Range(0, 10).Select(n => $"num{n}Button")];
    private readonly SafeProcessHandle app;
    private readonly SafeProcessHandle host;
    private readonly SafeFileHandle binary;
    private readonly DateTime hostCreated;
    private readonly string hostPath;
    private readonly nint frame, content;
    private readonly uint hostPid, appPid;
    private readonly string package;
    private int disposed;

    private CalculatorWindows(nint frame, nint content, uint hostPid, uint appPid, SafeProcessHandle host, SafeProcessHandle app,
        string hostPath, string path, string package, SafeFileHandle binary, string digest)
    {
        this.frame = frame; this.content = content; this.hostPid = hostPid; this.appPid = appPid;
        this.host = host; this.app = app; this.binary = binary; this.hostPath = hostPath; this.package = package;
        hostCreated = WindowsProcessNative.GetProcessCreationTimeUtc(host);
        var started = WindowsProcessNative.GetProcessCreationTimeUtc(app);
        DisplayIdentity = $"Windows Calculator · Standard\nPackage {package}\nPID {appPid} · Started {started:O}\n" +
            $"Frame PID {hostPid} · HWND 0x{frame:X}\nContent HWND 0x{content:X}\n{path}\nSHA-256 {digest}";
        AppStarted = started;
        ImagePath = path;
    }

    internal string DisplayIdentity { get; }
    internal string Scope { get; } = $"ui://calculator/{Guid.NewGuid():N}";
    internal int ProcessId => checked((int)appPid);
    internal bool IsDisposed => Volatile.Read(ref disposed) != 0;
    private DateTime AppStarted { get; }
    private string ImagePath { get; }

    internal static CalculatorWindows Discover(CancellationToken token)
    {
        if (!GraphicalWindows.NormalDesktop()) throw new RejectedRequest("Calculator requires a normal interactive Windows desktop.");
        var frames = new List<nint>();
        int visited = 0;
        EnumWindows((window, _) =>
        {
            if (IsWindowVisible(window) && Class(window) == FrameClass) frames.Add(window);
            return !token.IsCancellationRequested && ++visited <= 512;
        }, 0);
        token.ThrowIfCancellationRequested();
        if (visited > 512) throw new RejectedRequest("Window discovery limit reached.");
        CalculatorWindows? found = null;
        try
        {
            foreach (nint window in frames)
            {
                token.ThrowIfCancellationRequested();
                nint child = FindWindowExW(window, 0, ContentClass, null);
                if (child == 0 || FindWindowExW(window, child, ContentClass, null) != 0 || !UsableFrame(window)) continue;
                GetWindowThreadProcessId(child, out uint pid);
                using var candidate = OpenProcess(0x1000, false, pid);
                if (candidate.IsInvalid || IdentityText(candidate, GetApplicationUserModelId) != AppId) continue;
                if (found != null) throw new RejectedRequest("More than one Calculator window matched. Leave only the intended window open.");
                found = Open(window, child, pid);
            }
            if (found == null) throw new RejectedRequest("Open Windows Calculator in Standard mode and leave its window visible, then inspect again.");
            token.ThrowIfCancellationRequested();
            var result = found;
            found = null;
            return result;
        }
        finally { found?.Dispose(); }
    }

    private static CalculatorWindows Open(nint frame, nint content, uint appPid)
    {
        GetWindowThreadProcessId(frame, out uint hostPid);
        var app = OpenProcess(0x1000, false, appPid);
        var host = OpenProcess(0x1000, false, hostPid);
        SafeFileHandle? binary = null;
        try
        {
            if (app.IsInvalid || host.IsInvalid || appPid == hostPid || IdentityText(app, GetApplicationUserModelId) != AppId)
                throw new RejectedRequest("The Calculator host or package identity changed.");
            string package = IdentityText(app, GetPackageFullName);
            var install = new StringBuilder(512);
            uint capacity = (uint)install.Capacity;
            if (!package.StartsWith("Microsoft.WindowsCalculator_", StringComparison.Ordinal) ||
                GetPackagePathByFullName(package, ref capacity, install) != 0)
                throw new RejectedRequest("Windows did not resolve an installed Calculator package.");
            string storeInstall = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps", package);
            string path = WindowsProcessNative.QueryFullProcessImageName(app);
            string hostPath = WindowsProcessNative.QueryFullProcessImageName(host);
            if (!Path.GetFullPath(install.ToString()).Equals(storeInstall, StringComparison.OrdinalIgnoreCase) ||
                !Path.Combine(storeInstall, "CalculatorApp.exe").Equals(path, StringComparison.OrdinalIgnoreCase) ||
                !Path.Combine(Environment.SystemDirectory, "ApplicationFrameHost.exe").Equals(hostPath, StringComparison.OrdinalIgnoreCase))
                throw new RejectedRequest("The Calculator executable or Windows frame does not match the installed application.");
            binary = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var stream = File.OpenRead(path);
            string digest = Convert.ToHexString(SHA256.HashData(stream));
            var target = new CalculatorWindows(frame, content, hostPid, appPid, host, app, hostPath, path, package, binary, digest);
            binary = null;
            return target;
        }
        catch { host.Dispose(); app.Dispose(); throw; }
        finally { binary?.Dispose(); }
    }

    internal CalculatorObservation Observe(CancellationToken token) => Read(token).Observation;

    internal int Calculate(CalculatorObservation approved, string[] buttons, int expected, string expression,
        Action attempted, CancellationToken token)
    {
        var state = Read(token);
        if (state.Observation != approved) throw new RejectedRequest("The Calculator display, controls or window changed after review.");
        foreach (string id in buttons)
        {
            token.ThrowIfCancellationRequested();
            state = Read(token);
            if (state.Observation.Bounds != approved.Bounds || state.Observation.Controls != approved.Controls)
                throw new RejectedRequest("The reviewed Calculator controls or window changed.");
            var button = state.Elements[id];
            var current = button.Current;
            if (current.AutomationId != id || current.IsOffscreen || !current.IsEnabled || current.ProcessId != ProcessId ||
                !button.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern) || pattern is not InvokePattern invoke)
                throw new RejectedRequest("The reviewed Calculator button is unavailable.");
            token.ThrowIfCancellationRequested();
            attempted();
            invoke.Invoke();
            if (id == "clearButton") WaitForDisplay("Display is 0", expression: null, approved, token);
        }

        WaitForDisplay($"Display is {expected.ToString("#,0", CultureInfo.InvariantCulture)}", expression, approved, token);
        return expected;
    }

    private void WaitForDisplay(string expected, string? expression, CalculatorObservation approved, CancellationToken token)
    {
        for (int i = 0; i < 12; i++)
        {
            token.ThrowIfCancellationRequested();
            var after = Read(token).Observation;
            if (after.Controls != approved.Controls || after.Bounds != approved.Bounds)
                throw new RejectedRequest("Calculator identity changed during read-back.");
            bool expressionMatches = expression == null ? !after.Expression.Contains('=') : MatchesExpression(after.Expression, expression);
            string display = after.Display.Replace('−', '-').Replace('–', '-')
                .Replace("Display is negative ", "Display is -", StringComparison.OrdinalIgnoreCase);
            if (display == expected && expressionMatches) return;
            if (token.WaitHandle.WaitOne(60)) token.ThrowIfCancellationRequested();
        }
        throw new RejectedRequest("Calculator did not return the expected display and expression state.");
    }

    internal static bool MatchesExpression(string observed, string expected)
    {
        const string prefix = "Expression is ";
        return observed.StartsWith(prefix, StringComparison.Ordinal) &&
            string.Concat(observed[prefix.Length..].Where(c => !char.IsWhiteSpace(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format))
                .Replace("Minus(", "-", StringComparison.Ordinal).Replace('−', '-').Replace('–', '-') == expected;
    }

    private (CalculatorObservation Observation, Dictionary<string, AutomationElement> Elements) Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string bounds = VerifyWindow();
        var root = AutomationElement.FromHandle(content);
        var walker = TreeWalker.ControlViewWalker;
        var elements = new Dictionary<string, AutomationElement>(StringComparer.Ordinal);
        int visited = 0;
        bool standard = false;
        Walk(root, 0);
        if (!standard || !elements.TryGetValue(ResultsId, out var result) || ButtonIds.Any(id => !elements.ContainsKey(id)))
            throw new RejectedRequest("Calculator needs its supported English Standard layout with the numeric keypad visible.");
        string state = ShortName(result);
        string expression = elements.TryGetValue(ExpressionId, out var line) ? ShortName(line) : "";
        string controls = string.Join(';', ButtonIds.Select(id => id + ":" + string.Join('.', elements[id].GetRuntimeId())));
        if (VerifyWindow() != bounds) throw new RejectedRequest("Calculator moved during inspection.");
        return (new(state, expression, bounds, controls), elements);

        void Walk(AutomationElement element, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (++visited > 192 || depth > 16) throw new RejectedRequest("Calculator accessibility tree exceeded its inspection limit.");
            var current = element.Current;
            if (current.ProcessId != ProcessId || current.IsPassword ||
                (current.NativeWindowHandle != 0 && (long)(uint)current.NativeWindowHandle != content.ToInt64())) return;
            string id = current.AutomationId;
            if (!current.IsOffscreen)
            {
                if (id == "Header" && current.Name == "Standard Calculator mode" && current.ControlType == ControlType.Text) standard = true;
                if (id is ResultsId or ExpressionId || (current.ControlType == ControlType.Button && current.IsEnabled && ButtonIds.Contains(id)))
                    if (!elements.TryAdd(id, element)) throw new RejectedRequest("Calculator returned duplicate control identities.");
            }
            for (var child = walker.GetFirstChild(element); child != null; child = walker.GetNextSibling(child)) Walk(child, depth + 1);
        }
    }

    private static string ShortName(AutomationElement element)
    {
        string name = element.Current.Name;
        if (name.Length > 100 || name.Any(char.IsControl)) throw new RejectedRequest("Calculator display text is unsupported.");
        return name;
    }

    private string VerifyWindow()
    {
        try
        {
            if (IsDisposed || !GraphicalWindows.NormalDesktop() || !UsableFrame(frame) ||
                GetWindowThreadProcessId(frame, out uint frameOwner) == 0 || frameOwner != hostPid ||
                FindWindowExW(frame, 0, ContentClass, null) != content || FindWindowExW(frame, content, ContentClass, null) != 0 ||
                GetWindowThreadProcessId(content, out uint contentOwner) == 0 || contentOwner != appPid ||
                !IsWindowVisible(content) || !IsWindowEnabled(content) ||
                WindowsProcessNative.TryGetExitCode(host, out _) || WindowsProcessNative.TryGetExitCode(app, out _) ||
                !WindowsProcessNative.VerifyProcessIdentity(host, hostCreated, hostPath) ||
                !WindowsProcessNative.VerifyProcessIdentity(app, AppStarted, ImagePath) ||
                IdentityText(app, GetApplicationUserModelId) != AppId || IdentityText(app, GetPackageFullName) != package ||
                DwmGetWindowAttribute(frame, 9, out Rect dimensions, Marshal.SizeOf<Rect>()) != 0)
                throw new RejectedRequest("The authorized Calculator window is no longer available.");
            return $"{dimensions.Left},{dimensions.Top},{dimensions.Right},{dimensions.Bottom}";
        }
        catch (ObjectDisposedException)
        {
            throw new RejectedRequest("The authorized Calculator window is no longer available.");
        }
    }

    private static bool UsableFrame(nint frame) => Class(frame) == FrameClass && IsWindowVisible(frame) && IsWindowEnabled(frame) &&
        !IsIconic(frame) && DwmGetWindowAttribute(frame, 14, out int cloaked, sizeof(int)) == 0 && cloaked == 0;

    private static string Class(nint window)
    {
        var name = new StringBuilder(128);
        return GetClassNameW(window, name, name.Capacity) > 0 ? name.ToString() : "";
    }

    private static string IdentityText(SafeProcessHandle process, IdentityQuery query)
    {
        var value = new StringBuilder(256);
        uint length = (uint)value.Capacity;
        return query(process, ref length, value) == 0 ? value.ToString() : "";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        binary.Dispose(); app.Dispose(); host.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool WindowEnumerator(nint hwnd, nint state);
    private delegate int IdentityQuery(SafeProcessHandle handle, ref uint length, StringBuilder buffer);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowEnumerator callback, nint state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetClassNameW(nint window, StringBuilder text, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint FindWindowExW(nint parent, nint after, string type, string? title);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, uint attribute, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, uint attribute, out Rect value, int size);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetApplicationUserModelId(SafeProcessHandle handle, ref uint length, StringBuilder buffer);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetPackageFullName(SafeProcessHandle handle, ref uint length, StringBuilder buffer);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetPackagePathByFullName(string package, ref uint length, StringBuilder buffer);
}
