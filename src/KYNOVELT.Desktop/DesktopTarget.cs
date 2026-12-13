using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed record DesktopCandidate(nint Handle, int Pid, DateTime Started, string Image, string Application,
    string WindowClass, string Title, bool BuiltIn, int HostPid = 0, nint ContentHandle = 0,
    string ProcessName = "", int Dpi = 96, int? MonitorScalePercent = null, string ClientBounds = "", string AppUserModelId = "", string PackageFamily = "")
{
    public string Label => string.IsNullOrEmpty(ClientBounds)
        ? $"{Application} · {Title} · PID {Pid} · 0x{Handle:X}"
        : $"{Application} · {Title} · {ClientBounds} · {Dpi} DPI · PID {Pid} · 0x{Handle:X}";
}

internal sealed partial class DesktopTarget : IDisposable
{
    internal sealed record Geometry(int Left, int Top, int Right, int Bottom, uint Dpi, nint Monitor, string Document,
        nint ActivePopupHandle = 0, string PopupClass = "", string PopupTitleHash = "", DesktopDisplayGeometry? Coordinates = null);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool EnumProc(nint hwnd, nint unused);
    private static readonly string[] BlockedExecutableTokens =
    [
        "terminal", "powershell", "pwsh", "cmd", "conhost", "openconsole", "bash", "wsl",
        "mintty", "alacritty", "wezterm", "kitty", "hyper",
        "credential", "creddialog", "credwiz", "logonui", "lockapp", "consent",
        "keepass", "keypass", "1password", "bitwarden", "lastpass", "dashlane", "enpass",
        "passphrase", "sechealthui", "taskmgr",
        "shellexperiencehost", "startmenuexperiencehost", "searchhost", "searchapp", "textinputhost", "kynovelt"
    ];
    private static readonly HashSet<string> BlockedShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW", "NotifyIconOverflowWindow",
        "Windows.UI.Core.CoreWindow", "Credential Dialog Xaml Host", "CredDialog", "TaskManagerWindow",
        "LockScreenControllerProxyWindow", "LockScreenBackstopFrame", "AuthUI", "LogonUIWindow", "SecHealthUI",
        "TaskListThumbnailWnd", "MultitaskingViewFrame", "ForegroundStaging",
        "ApplicationManager_DesktopShellWindow", "Shell_InputSwitchTopLevelWindow",
        "Windows.UI.Input.InputSite.WindowClass"
    };
    private static readonly HashSet<string> BlockedDialogClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Credential Dialog Xaml Host", "CredDialog", "IME", "MSCTFIME UI", "CicMarshalWndClass",
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW", "NotifyIconOverflowWindow",
        "Windows.UI.Core.CoreWindow", "SecHealthUI", "TaskManagerWindow",
        "LockScreenControllerProxyWindow", "LockScreenBackstopFrame", "AuthUI", "LogonUIWindow",
        "TaskListThumbnailWnd", "MultitaskingViewFrame", "ForegroundStaging",
        "ApplicationManager_DesktopShellWindow", "Shell_InputSwitchTopLevelWindow",
        "Windows.UI.Input.InputSite.WindowClass"
    };
    private readonly SafeProcessHandle process;
    internal bool ProcessExited => !process.IsClosed && WindowsProcessNative.TryGetExitCode(process, out _);
    private readonly SafeProcessHandle? host;
    private readonly DateTime hostStarted;
    private readonly string hostImage;
    private readonly string marker = $"KYNOVELT.Window.{Guid.NewGuid():N}";
    private int disposed;
    private long generation;
    private Geometry? lastRequiredGeometry;
    private nint lastPopupHandle;
    public DesktopCandidate Identity { get; }
    public string Id { get; } = Guid.NewGuid().ToString("N");
    internal bool IsDisposed => Volatile.Read(ref disposed) != 0;
    internal long Generation => Interlocked.Read(ref generation);
    internal nint ActivePopupHandle => lastPopupHandle;
    internal nint ActiveSurfaceHandle => lastPopupHandle != 0 ? lastPopupHandle :
        (Identity.ContentHandle != 0 ? Identity.ContentHandle : Identity.Handle);

    private DesktopTarget(DesktopCandidate identity, SafeProcessHandle process, SafeProcessHandle? host = null,
        DateTime hostStarted = default, string hostImage = "")
    {
        Identity = identity;
        this.process = process;
        this.host = host;
        this.hostStarted = hostStarted;
        this.hostImage = hostImage;
    }

    internal static IReadOnlyList<DesktopCandidate> DiscoverWindows(IEnumerable<ApprovedApplicationEntry>? catalog = null, CancellationToken token = default) =>
        Discover(catalog ?? [], token);

    // The operator chooses an instance locally. Only enrolled aliases leave the host.
    internal static IReadOnlyList<DesktopCandidate> Discover(IEnumerable<ApprovedApplicationEntry> catalog, CancellationToken token)
    {
        if (!GraphicalWindows.NormalDesktop()) throw new RejectedRequest("A normal interactive Windows desktop is required.");
        using var dpiScope = new ThreadDpiScope();
        var entries = catalog.Where(a => a.Available && !a.AllowArguments).ToArray();
        var installedDesktop = entries.Where(a => a.Kind == ApplicationKind.Desktop).ToArray();
        var installedPackages = entries.Where(a => a.Kind == ApplicationKind.Packaged).ToArray();
        string explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        string frameHostPath = Path.Combine(Environment.SystemDirectory, "ApplicationFrameHost.exe");
        if (!ProcessIdToSessionId((uint)Environment.ProcessId, out uint currentSession))
            throw new RejectedRequest("Windows session identity is unavailable.");
        var result = new List<DesktopCandidate>();
        int visited = 0;
        EnumWindows((hwnd, _) =>
        {
            if (++visited > 1024 || token.IsCancellationRequested) return false;
            if (!EligibleWindow(hwnd, out nint popup)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == Environment.ProcessId || !ProcessIdToSessionId(pid, out uint targetSession) ||
                targetSession != currentSession) return true;
            try
            {
                using var handle = OpenProcess(0x1000, false, pid);
                if (handle.IsInvalid || !SameUserAtAllowedIntegrity(handle)) return true;
                string path = WindowsProcessNative.QueryFullProcessImageName(handle);
                string cls = Class(hwnd);

                if (cls == "ApplicationFrameWindow" && path.Equals(frameHostPath, StringComparison.OrdinalIgnoreCase))
                {
                    nint coreHwnd = FindWindowExW(hwnd, 0, "Windows.UI.Core.CoreWindow", null);
                    if (coreHwnd == 0 || FindWindowExW(hwnd, coreHwnd, "Windows.UI.Core.CoreWindow", null) != 0) return true;
                    if (!IsWindowVisible(coreHwnd) || (!IsWindowEnabled(coreHwnd) && popup == 0)) return true;
                    GetWindowThreadProcessId(coreHwnd, out uint childPid);
                    if (childPid == 0 || childPid == pid || childPid == Environment.ProcessId ||
                        !ProcessIdToSessionId(childPid, out uint childSession) || childSession != currentSession) return true;
                    if (popup != 0)
                    {
                        if (GetWindowThreadProcessId(popup, out uint popPid) == 0 || (popPid != pid && popPid != childPid)) return true;
                    }
                    using var childHandle = OpenProcess(0x1000, false, childPid);
                    if (childHandle.IsInvalid || !SameUserAtAllowedIntegrity(childHandle)) return true;
                    string childPath = WindowsProcessNative.QueryFullProcessImageName(childHandle);
                    if (!TryResolveApplication(childPath, childHandle, cls, explorerPath, installedDesktop, installedPackages,
                        out string application, out bool builtIn))
                        return true;
                    if (!TryReadCandidateGeometry(popup != 0 ? popup : hwnd, out int frameDpi, out int? frameScale, out string frameClientBounds))
                        return true;
                    result.Add(new(hwnd, (int)childPid, WindowsProcessNative.GetProcessCreationTimeUtc(childHandle), childPath,
                        application, cls, SanitizeWindowTitle(hwnd), builtIn, HostPid: (int)pid, ContentHandle: coreHwnd,
                        ProcessName: Path.GetFileNameWithoutExtension(childPath), Dpi: frameDpi,
                        MonitorScalePercent: frameScale, ClientBounds: frameClientBounds, AppUserModelId: GetProcessAumid(childHandle),
                        PackageFamily: ReadPackageFamily(childHandle)));
                    return result.Count < 64;
                }

                if (popup != 0)
                {
                    if (GetWindowThreadProcessId(popup, out uint popPid) == 0 || popPid != pid) return true;
                }

                if (!TryResolveApplication(path, handle, cls, explorerPath, installedDesktop, installedPackages,
                    out string appName, out bool isBuiltIn))
                    return true;
                if (!TryReadCandidateGeometry(popup != 0 ? popup : hwnd, out int dpi, out int? scale, out string clientBounds))
                    return true;

                result.Add(new(hwnd, (int)pid, WindowsProcessNative.GetProcessCreationTimeUtc(handle), path, appName,
                    cls, SanitizeWindowTitle(hwnd), isBuiltIn,
                    ProcessName: Path.GetFileNameWithoutExtension(path), Dpi: dpi,
                    MonitorScalePercent: scale, ClientBounds: clientBounds, AppUserModelId: GetProcessAumid(handle),
                    PackageFamily: ReadPackageFamily(handle)));
            }
            catch (Exception e) when (e is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException or RejectedRequest) { }
            return result.Count < 64;
        }, 0);
        token.ThrowIfCancellationRequested();
        return result.AsReadOnly();
    }

    private static bool TryReadCandidateGeometry(nint surface, out int dpi, out int? scalePercent, out string clientBounds)
    {
        dpi = 96;
        scalePercent = null;
        clientBounds = "";
        try
        {
            var geom = DesktopDisplayGeometry.Read(surface);
            dpi = geom.WindowDpi;
            scalePercent = geom.MonitorScalePercent;
            clientBounds = $"{geom.Client.Left},{geom.Client.Top},{geom.Client.Width}x{geom.Client.Height}";
            return true;
        }
        catch (RejectedRequest)
        {
            return false;
        }
    }

    internal static string SanitizeWindowTitle(nint hwnd)
    {
        var title = new StringBuilder(256);
        GetWindowTextW(hwnd, title, title.Capacity);
        string cleaned = string.Concat(title.ToString().Where(ch => !char.IsControl(ch)));
        return cleaned.Length > 200 ? cleaned[..200] : cleaned;
    }

    internal bool IsOrdinarySurface(Geometry geometry) =>
        geometry.ActivePopupHandle == 0 &&
        !Path.GetFileName(Identity.Image).Equals("SystemSettings.exe", StringComparison.OrdinalIgnoreCase) &&
        !InteractiveActionSafety.IsProtectedSurface(Identity.Application) &&
        !InteractiveActionSafety.IsProtectedSurface(SanitizeWindowTitle(Identity.Handle));

    internal bool IsChromeProfilePicker =>
        IsChromePicker(Identity.Image, SanitizeWindowTitle(Identity.Handle));

    internal string ReadTitle(Geometry geometry)
    {
        if (Require() != geometry) throw new RejectedRequest("Window changed before checking the title.");
        string title = SanitizeWindowTitle(Identity.Handle);
        if (Require() != geometry) throw new RejectedRequest("Window changed during the title check.");
        return title;
    }

    internal static bool IsOwnCompanionOverlay(nint window) => SanitizeWindowTitle(window) is
        "KYNOVELT Typing Capsule" or "KYNOVELT Computer Use" or "KYNOVELT Voice" or "KYNOVELT screen-edge aura";

    internal static bool IsChromePicker(string image, string title) =>
        Path.GetFileName(image).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase) &&
        title.Replace('’', '\'').Contains("Who's using Chrome", StringComparison.OrdinalIgnoreCase);

    private static bool TryResolveApplication(string path, SafeProcessHandle process, string windowClass, string explorerPath,
        ApprovedApplicationEntry[] installedDesktop, ApprovedApplicationEntry[] installedPackages,
        out string application, out bool builtIn)
    {
        application = "";
        builtIn = false;
        if (path.Equals(explorerPath, StringComparison.OrdinalIgnoreCase))
        {
            if (windowClass != "CabinetWClass") return false;
            application = "Explorer";
            builtIn = true;
            return true;
        }
        if (LocalApplication(path, process) is { } local)
        {
            application = local;
            builtIn = true;
            return true;
        }
        if (HasBlockedExecutableName(path))
            return false;

        string aumid = GetProcessAumid(process);
        if (!string.IsNullOrEmpty(aumid) && HasBlockedName(aumid))
            return false;

        var desktopEntry = installedDesktop.FirstOrDefault(a => string.Equals(a.ExecutablePath, path, StringComparison.OrdinalIgnoreCase));
        if (desktopEntry != null)
        {
            application = string.IsNullOrWhiteSpace(desktopEntry.DisplayName)
                ? FriendlyApplicationName(path)
                : desktopEntry.DisplayName;
            return true;
        }
        var packagedEntry = installedPackages.FirstOrDefault(a =>
            aumid.Length != 0 && string.Equals(a.AppUserModelId, aumid, StringComparison.OrdinalIgnoreCase));
        if (packagedEntry == null && aumid.Length == 0 && ReadPackageFamily(process) is { Length: > 0 } family)
        {
            var samePackage = installedPackages.Where(a =>
                string.Equals(PackageFamilyFromAumid(a.AppUserModelId), family, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (samePackage.Length == 1) packagedEntry = samePackage[0];
        }
        if (packagedEntry != null && !HasBlockedName(packagedEntry.DisplayName))
        {
            application = string.IsNullOrWhiteSpace(packagedEntry.DisplayName)
                ? FriendlyApplicationName(path)
                : packagedEntry.DisplayName;
            return true;
        }

        // General eligible visible Windows desktop applications (Win32, WPF, WinUI/UWP, Electron/Chromium, Blender, VS Code, Edge, etc.).
        application = FriendlyApplicationName(path);
        return application.Length > 0;
    }

    private static string FriendlyApplicationName(string path)
    {
        string exe = Path.GetFileNameWithoutExtension(path);
        return exe.ToLowerInvariant() switch
        {
            "msedge" => "Microsoft Edge",
            "chrome" => "Google Chrome",
            "firefox" => "Firefox",
            "code" => "Visual Studio Code",
            "blender" => "Blender",
            "devenv" => "Visual Studio",
            _ => exe
        };
    }

    private static bool HasBlockedExecutableName(string path)
    {
        string exe = Path.GetFileNameWithoutExtension(path);
        return exe.Equals("wt", StringComparison.OrdinalIgnoreCase) ||
               exe.Equals("applicationframehost", StringComparison.OrdinalIgnoreCase) ||
               HasBlockedName(exe);
    }

    private static bool HasBlockedName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string lower = value.ToLowerInvariant();
        return BlockedExecutableTokens.Any(lower.Contains);
    }

    private static string GetProcessAumid(SafeProcessHandle process)
    {
        uint size = 256;
        var buffer = new StringBuilder((int)size);
        return GetApplicationUserModelId(process, ref size, buffer) == 0 ? buffer.ToString() : "";
    }

    internal static string? PackageFamilyFromAumid(string? aumid)
    {
        int separator = aumid?.IndexOf('!') ?? -1;
        return separator > 0 ? aumid![..separator] : null;
    }

    private static string ReadPackageFamily(SafeProcessHandle process)
    {
        uint size = 128;
        var family = new StringBuilder((int)size);
        return GetPackageFamilyName(process, ref size, family) == 0 ? family.ToString() : "";
    }

    private static string? LocalApplication(string path, SafeProcessHandle process)
    {
        foreach (var name in new[] { "charmap", "notepad", "mspaint" })
            if (path.Equals(Path.Combine(Environment.SystemDirectory, name + ".exe"), StringComparison.OrdinalIgnoreCase)) return name;
        if (!path.StartsWith(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps") + "\\", StringComparison.OrdinalIgnoreCase)) return null;
        uint size = 256;
        var family = new StringBuilder((int)size);
        if (GetPackageFamilyName(process, ref size, family) != 0) return null;
        return (family.ToString(), Path.GetFileName(path).ToLowerInvariant()) switch
        {
            ("Microsoft.WindowsNotepad_8wekyb3d8bbwe", "notepad.exe") => "Notepad",
            ("Microsoft.Paint_8wekyb3d8bbwe", "mspaint.exe") => "Paint",
            ("Microsoft.WindowsCalculator_8wekyb3d8bbwe", "calculatorapp.exe") => "Calculator",
            _ => null
        };
    }

    internal static DesktopTarget Enroll(DesktopCandidate candidate, IEnumerable<ApprovedApplicationEntry> catalog)
    {
        var entries = catalog.ToArray();
        if (IsBlockedWindowClass(candidate.WindowClass) || IsBlockedDialogClass(candidate.WindowClass))
            throw new RejectedRequest("Protected shell or credential windows cannot be enrolled.");
        var handle = OpenProcess(0x1000, false, (uint)candidate.Pid);
        SafeProcessHandle? hostHandle = null;
        try
        {
            if (handle.IsInvalid || !SameUserAtAllowedIntegrity(handle))
                throw new RejectedRequest("Windows could not open or verify the selected process.");
            if (!candidate.BuiltIn)
            {
                if (HasBlockedExecutableName(candidate.Image))
                    throw new RejectedRequest("Terminal, shell, and credential executables cannot be enrolled.");
                var approvedDesktop = entries.FirstOrDefault(e => e.ApprovedByUser && e.Available && !e.AllowArguments &&
                    e.Kind == ApplicationKind.Desktop && string.Equals(e.ExecutablePath, candidate.Image, StringComparison.OrdinalIgnoreCase));
                if (approvedDesktop != null)
                {
                    if (!string.Equals(CommandCatalog.PinExecutable(candidate.Image).Sha256, approvedDesktop.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new RejectedRequest("The approved executable changed. Review the application catalog.");
                }
                else
                {
                    string aumid = GetProcessAumid(handle);
                    if (!string.IsNullOrEmpty(aumid) && HasBlockedName(aumid))
                        throw new RejectedRequest("Protected system applications cannot be enrolled.");
                    if (!Path.IsPathFullyQualified(candidate.Image) ||
                        !string.Equals(Path.GetExtension(candidate.Image), ".exe", StringComparison.OrdinalIgnoreCase))
                        throw new RejectedRequest("Only valid Windows desktop executables can be enrolled.");
                    string windowsApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps") + "\\";
                    if (!candidate.Image.StartsWith(windowsApps, StringComparison.OrdinalIgnoreCase) && !File.Exists(candidate.Image))
                        throw new RejectedRequest("The target executable could not be found on disk.");
                }
            }
            if (!Discover(entries, default).Any(current =>
                current with { Application = candidate.Application } == candidate))
                throw new RejectedRequest("The selected window changed. Refresh windows.");
            DateTime hostStarted = default;
            string hostImage = "";
            if (candidate.HostPid != 0)
            {
                hostHandle = OpenProcess(0x1000, false, (uint)candidate.HostPid);
                if (hostHandle.IsInvalid || !SameUserAtAllowedIntegrity(hostHandle))
                    throw new RejectedRequest("Windows could not verify the host window process.");
                hostImage = WindowsProcessNative.QueryFullProcessImageName(hostHandle);
                if (!hostImage.Equals(Path.Combine(Environment.SystemDirectory, "ApplicationFrameHost.exe"), StringComparison.OrdinalIgnoreCase))
                    throw new RejectedRequest("Unexpected host window binary.");
                hostStarted = WindowsProcessNative.GetProcessCreationTimeUtc(hostHandle);
            }
            var target = new DesktopTarget(candidate, handle, hostHandle, hostStarted, hostImage);
            handle = null!;
            hostHandle = null;
            try
            {
                if (!target.ProcessMatches() || !SetPropW(candidate.Handle, target.marker, 1))
                    throw new RejectedRequest("Windows could not bind this window instance.");
                target.Require();
                return target;
            }
            catch { target.Dispose(); throw; }
        }
        finally
        {
            handle?.Dispose();
            hostHandle?.Dispose();
        }
    }

    private bool ProcessMatches()
    {
        if (process.IsInvalid || !WindowsProcessNative.VerifyProcessIdentity(process, Identity.Started, Identity.Image) ||
            !SameUserAtAllowedIntegrity(process) ||
            Identity.AppUserModelId.Length > 0 && GetProcessAumid(process) != Identity.AppUserModelId ||
            Identity.PackageFamily.Length > 0 && ReadPackageFamily(process) != Identity.PackageFamily)
            return false;
        if (Identity.HostPid != 0)
        {
            if (host == null || host.IsInvalid || !WindowsProcessNative.VerifyProcessIdentity(host, hostStarted, hostImage) ||
                !SameUserAtAllowedIntegrity(host))
                return false;
        }
        return true;
    }

    internal Geometry Require()
    {
        using var dpiScope = new ThreadDpiScope();
        var h = Identity.Handle;
        if (Volatile.Read(ref disposed) != 0 || !GraphicalWindows.NormalDesktop() || !EligibleWindow(h, out nint popup) ||
            GetPropW(h, marker) != 1 || GetWindowThreadProcessId(h, out uint pid) == 0 ||
            pid != (Identity.HostPid != 0 ? (uint)Identity.HostPid : (uint)Identity.Pid) ||
            !ProcessMatches() || Class(h) != Identity.WindowClass || !GetWindowRect(h, out var r) ||
            GetDpiForWindow(h) is not (> 0 and var dpi) || r.Right <= r.Left || r.Bottom <= r.Top)
            throw new RejectedRequest("Window changed, closed, became protected or requires human attention. Refresh the target.");

        if (Identity.ContentHandle != 0)
        {
            nint core = FindWindowExW(h, 0, "Windows.UI.Core.CoreWindow", null);
            if (core != Identity.ContentHandle || FindWindowExW(h, core, "Windows.UI.Core.CoreWindow", null) != 0 ||
                GetWindowThreadProcessId(core, out uint corePid) == 0 || corePid != (uint)Identity.Pid ||
                !IsWindowVisible(core) || (!IsWindowEnabled(core) && popup == 0))
                throw new RejectedRequest("Window content surface changed or closed. Refresh the target.");
        }

        string popupClass = "", popupTitleHash = "";
        if (popup != 0)
        {
            if (GetWindowThreadProcessId(popup, out uint popPid) == 0 ||
                (popPid != (uint)Identity.Pid && (Identity.HostPid == 0 || popPid != (uint)Identity.HostPid)) ||
                !GetWindowRect(popup, out var pr) || pr.Right <= pr.Left || pr.Bottom <= pr.Top)
                throw new RejectedRequest("Owned dialog changed or belongs to another process. Refresh the target.");
            popupClass = Class(popup);
            if (IsBlockedDialogClass(popupClass))
                throw new RejectedRequest("Dialog surface is protected. Complete it manually.");
            var popTitle = new StringBuilder(512);
            GetWindowTextW(popup, popTitle, popTitle.Capacity);
            popupTitleHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(popTitle.ToString())));
        }

        var title = new StringBuilder(512);
        GetWindowTextW(h, title, title.Capacity);
        string stamp = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(title.ToString())));
        var coordinates = DesktopDisplayGeometry.Read(popup != 0 ? popup : h);
        var geometry = new Geometry(r.Left, r.Top, r.Right, r.Bottom, dpi, coordinates.MonitorHandle, stamp,
            popup, popupClass, popupTitleHash, coordinates);
        lastPopupHandle = popup;
        if (lastRequiredGeometry != geometry)
        {
            lastRequiredGeometry = geometry;
            Interlocked.Increment(ref generation);
        }
        return geometry;
    }

    internal (int X, int Y, int Width, int Height, int Dpi) GetClientBounds(Geometry geometry)
    {
        var coordinates = geometry.Coordinates ?? throw new RejectedRequest("The window has no observed client geometry.");
        var client = coordinates.Client;
        return (client.Left, client.Top, client.Width, client.Height, coordinates.WindowDpi);
    }

    internal bool Focus(IReadOnlyList<DesktopTarget> enrolled, CancellationToken token, bool authorizedLaunch = false)
    {
        token.ThrowIfCancellationRequested();
        var geometry = Require();
        nint foreground = GetForegroundWindow();
        if (MatchesTargetForeground(foreground, geometry)) return true;

        if (!authorizedLaunch && foreground != 0 && !MayRequestActivation(foreground, enrolled))
            throw new DesktopForegroundRequired(this, DesktopFocusReason.OtherApplication);

        // The foreground queue can settle asynchronously. Windows still decides whether to activate.
        nint focusTarget = geometry.ActivePopupHandle != 0 ? geometry.ActivePopupHandle : Identity.Handle;
        if ((foreground != 0 || authorizedLaunch) && foreground == GetForegroundWindow()) SetForegroundWindow(focusTarget);
        var wait = Stopwatch.StartNew();
        do
        {
            token.ThrowIfCancellationRequested();
            if (MatchesTargetForeground(GetForegroundWindow(), Require())) return true;
            if (token.WaitHandle.WaitOne(30)) token.ThrowIfCancellationRequested();
        } while (wait.ElapsedMilliseconds < 350);
        throw new DesktopForegroundRequired(this, DesktopFocusReason.ActivationNotConfirmed);
    }

    private static bool MayRequestActivation(nint foreground, IReadOnlyList<DesktopTarget> enrolled)
    {
        GetWindowThreadProcessId(foreground, out uint owner);
        if (owner == Environment.ProcessId) return true;
        foreach (var source in enrolled)
        {
            if (!source.MightBeForeground(foreground)) continue;
            try
            {
                if (source.MatchesTargetForeground(foreground, source.Require())) return true;
            }
            catch (RejectedRequest) { }
        }
        return false;
    }

    internal bool IsCurrentForeground(Geometry reviewed) => Require() == reviewed &&
        MatchesTargetForeground(GetForegroundWindow(), reviewed);

    internal void RequireForeground(Geometry reviewed)
    {
        if (Require() != reviewed)
            throw new RejectedRequest("Target geometry or document changed. Observe again.");
        if (!MatchesTargetForeground(GetForegroundWindow(), reviewed))
            throw new DesktopForegroundRequired(this, DesktopFocusReason.ForegroundChanged);
    }

    internal bool MightBeForeground() => MightBeForeground(GetForegroundWindow());

    internal static bool IsForegroundSurface(DesktopCandidate candidate)
    {
        nint foreground = GetForegroundWindow();
        return foreground != 0 && (foreground == candidate.Handle || foreground == candidate.ContentHandle ||
            EligibleWindow(candidate.Handle, out nint popup) && foreground == popup);
    }

    private bool MightBeForeground(nint foreground) =>
        foreground != 0 && (foreground == Identity.Handle || foreground == Identity.ContentHandle ||
            GetAncestor(foreground, 3) == Identity.Handle);

    internal Geometry? SampleForeground()
    {
        var geometry = Require();
        return MatchesTargetForeground(GetForegroundWindow(), geometry) ? geometry : null;
    }

    internal void InvalidateObservations() => Interlocked.Increment(ref generation);

    internal static bool MatchesSurface(nint foreground, nint window, nint content, nint popup) =>
        foreground != 0 && (popup != 0 ? foreground == popup : foreground == window || foreground == content);

    private bool MatchesTargetForeground(nint foreground, Geometry geometry) =>
        MatchesSurface(foreground, Identity.Handle, Identity.ContentHandle, geometry.ActivePopupHandle);

    internal static bool EligibleWindow(nint h) => EligibleWindow(h, out _);

    internal static bool EligibleWindow(nint h, out nint activePopup)
    {
        activePopup = 0;
        if (!IsWindowVisible(h) || IsIconic(h) || GetAncestor(h, 2) != h || GetWindow(h, 4) != 0 ||
            DwmGetWindowAttribute(h, 14, out int cloaked, 4) != 0 || cloaked != 0 || IsBlockedWindowClass(Class(h)))
            return false;
        int exStyle = GetWindowLongW(h, -20);
        if ((exStyle & 0x00000080) != 0 && (exStyle & 0x00040000) == 0)
            return false;
        if (!GetWindowRect(h, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top)
            return false;
        nint popup = GetLastActivePopup(h);
        if (popup == 0 || popup == h) return IsWindowEnabled(h);
        if ((GetWindow(popup, 4) != h && GetAncestor(popup, 3) != h) || !IsWindowVisible(popup) || !IsWindowEnabled(popup) ||
            IsIconic(popup) || DwmGetWindowAttribute(popup, 14, out int popupCloaked, 4) != 0 || popupCloaked != 0 ||
            IsBlockedDialogClass(Class(popup)))
            return false;
        activePopup = popup;
        return true;
    }

    private static bool IsBlockedWindowClass(string windowClass) => BlockedShellClasses.Contains(windowClass);
    private static bool IsBlockedDialogClass(string dialogClass) => BlockedDialogClasses.Contains(dialogClass);

    internal static string Class(nint hwnd)
    {
        var value = new StringBuilder(256);
        return GetClassNameW(hwnd, value, value.Capacity) > 0 ? value.ToString() : "";
    }
    // A standard host cannot control administrator windows. Even an elevated
    // host never receives system or protected-process targets.
    internal static bool AllowsIntegrity(int level, bool administrator) =>
        level is >= 0 and <= 0x2000 || administrator && level == 0x3000;

    private static bool SameUserAtAllowedIntegrity(SafeProcessHandle p) =>
        SameUserIntegrity(p) is int level && AllowsIntegrity(level, WindowsElevation.IsAdministrator);

    private static int? SameUserIntegrity(SafeProcessHandle p)
    {
        if (!OpenProcessToken(p, 8, out var token)) return null;
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        using (var self = WindowsIdentity.GetCurrent())
        {
            if (identity.User == null || self.User == null || !identity.User.Equals(self.User)) return null;
            // TOKEN_MANDATORY_LABEL contains a SID whose last subauthority is the integrity RID.
            var info = Marshal.AllocHGlobal(256);
            try
            {
                if (!GetTokenInformation(token, 25, info, 256, out _)) return null;
                nint sid = Marshal.ReadIntPtr(info);
                byte count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                if (count == 0) return null;
                return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
            }
            finally { Marshal.FreeHGlobal(info); }
        }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        if (GetPropW(Identity.Handle, marker) == 1) RemovePropW(Identity.Handle, marker);
        process.Dispose();
        host?.Dispose();
    }

    [DllImport("user32")] private static extern bool EnumWindows(EnumProc callback, nint arg);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint h, out uint pid);
    [DllImport("kernel32")] private static extern bool ProcessIdToSessionId(uint pid, out uint session);
    [DllImport("kernel32")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern int GetPackageFamilyName(SafeProcessHandle process, ref uint size, StringBuilder family);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref uint length, StringBuilder modelId);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint FindWindowExW(nint parent, nint after, string type, string? title);
    [DllImport("advapi32")] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, nint info, int length, out int size);
    [DllImport("advapi32")] private static extern nint GetSidSubAuthorityCount(nint sid);
    [DllImport("advapi32")] private static extern nint GetSidSubAuthority(nint sid, uint index);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint h);
    [DllImport("user32")] private static extern bool IsWindowEnabled(nint h);
    [DllImport("user32")] private static extern bool IsIconic(nint h);
    [DllImport("user32")] internal static extern nint GetAncestor(nint h, uint flag);
    [DllImport("user32")] private static extern nint GetWindow(nint h, uint flag);
    [DllImport("user32")] private static extern nint GetLastActivePopup(nint h);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint h);
    [DllImport("user32")] private static extern bool GetWindowRect(nint h, out Rect r);
    [DllImport("user32")] private static extern uint GetDpiForWindow(nint h);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint h, uint attr, out int value, int bytes);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetWindowTextW(nint h, StringBuilder title, int cap);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetClassNameW(nint h, StringBuilder type, int cap);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool SetPropW(nint h, string name, nint value);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint GetPropW(nint h, string name);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint RemovePropW(nint h, string name);
}
