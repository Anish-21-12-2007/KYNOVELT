using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal static class DesktopCoordinateInput
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseEventfMove = 0x0001;
    private const uint MouseEventfLeftDown = 0x0002;
    private const uint MouseEventfLeftUp = 0x0004;
    private const uint MouseEventfRightDown = 0x0008;
    private const uint MouseEventfRightUp = 0x0010;
    private const uint MouseEventfWheel = 0x0800;
    private const uint MouseEventfHWheel = 0x1000;
    private const uint MouseEventfVirtualDesk = 0x4000;
    private const uint MouseEventfAbsolute = 0x8000;
    private const uint AbsoluteDesktop = MouseEventfAbsolute | MouseEventfVirtualDesk;
    private const uint KeyEventfExtendedKey = 0x0001;
    private const uint KeyEventfKeyUp = 0x0002;
    private const uint KeyEventfUnicode = 0x0004;

    private static readonly int[] StuckInputKeys = [0x01, 0x02, 0x10, 0x11, 0x12, 0x5B, 0x5C];

    private static readonly string[] BlockedSinkTokens =
    [
        "terminal", "consolewindowclass", "cascadia", "powershell", "pwsh", "cmd",
        "bash", "wsl", "chrome", "msedge", "edge", "firefox", "browser",
        "credential", "creddialog", "password", "passphrase", "keepass", "keypass"
    ];

    internal static bool IsSupportedBrowser(DesktopTarget target) =>
        IsSupportedBrowser(target.Identity.Image, target.Identity.WindowClass);

    internal static bool IsSupportedBrowser(string image, string windowClass) =>
        windowClass.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal) &&
        System.IO.Path.GetFileName(image).ToLowerInvariant() is "chrome.exe" or "msedge.exe";

    internal static bool IsAddressBarFocused(string runtime)
    {
        var field = AutomationElement.FocusedElement;
        if (field == null || string.Join(".", field.GetRuntimeId()) != runtime) return false;
        var info = field.Current;
        if (info.IsPassword || info.ControlType != ControlType.Edit ||
            !(info.AutomationId is "addressEditBox" or "OmniboxViewViews" ||
              info.Name is "Address and search bar" or "Search or enter web address")) return false;
        // A site can label an edit box like browser chrome. Never auto-submit inside its document.
        var parent = TreeWalker.RawViewWalker.GetParent(field);
        for (int depth = 0; parent != null && depth < 32; depth++, parent = TreeWalker.RawViewWalker.GetParent(parent))
        {
            var type = parent.Current.ControlType;
            if (type == ControlType.Document) return false;
            if (type == ControlType.Window) return true;
        }
        return false;
    }

    internal static bool UsesChromiumControls(DesktopTarget target) =>
        target.Identity.WindowClass.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal) ||
        UsesPackagedWebView(target);

    private static bool UsesPackagedWebView(DesktopTarget target) =>
        string.Equals(target.Identity.PackageFamily, "5319275A.WhatsAppDesktop_cv1g1gvanyjgm", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> NavigationKeys = new(StringComparer.Ordinal)
    {
        "Tab", "Up", "Down", "Left", "Right", "Home", "End"
    };

    private static readonly IReadOnlyDictionary<string, (ushort Vk, bool Extended)> NamedKeys =
        new Dictionary<string, (ushort, bool)>(StringComparer.Ordinal)
        {
            ["Tab"] = (0x09, false),
            ["Up"] = (0x26, true),
            ["Down"] = (0x28, true),
            ["Left"] = (0x25, true),
            ["Right"] = (0x27, true),
            ["Home"] = (0x24, true),
            ["End"] = (0x23, true),
            ["PageUp"] = (0x21, true),
            ["PageDown"] = (0x22, true),
            ["Enter"] = (0x0D, false),
            ["Escape"] = (0x1B, false),
            ["Delete"] = (0x2E, true),
            ["Backspace"] = (0x08, false),
            ["Space"] = (0x20, false)
        };

    internal static bool IsSimpleNavigationKey(string key) => NavigationKeys.Contains(key);

    internal static bool TryResolveSingleKey(string key, out ushort vk, out bool extended)
    {
        if (NamedKeys.TryGetValue(key, out var entry))
        {
            vk = entry.Vk;
            extended = entry.Extended;
            return true;
        }
        vk = 0;
        extended = false;
        return false;
    }

    internal static bool TryResolveShortcut(IReadOnlyList<string> modifiers, string key,
        out ushort[] modifierVks, out ushort keyVk, out bool keyExtended)
    {
        modifierVks = [];
        keyVk = 0;
        keyExtended = false;
        if (modifiers.Count is < 1 or > 2) return false;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vks = new List<ushort>(2);
        bool hasCtrl = false, hasShift = false;
        foreach (string raw in modifiers)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string norm = raw.Trim();
            if (norm.Equals("Win", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("LWin", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("RWin", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("Windows", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("Meta", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("Super", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("Alt", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("Menu", StringComparison.OrdinalIgnoreCase))
                return false;

            if (norm.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                if (!seen.Add("Ctrl")) return false;
                hasCtrl = true;
                vks.Add(0x11);
            }
            else if (norm.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                if (!seen.Add("Shift")) return false;
                hasShift = true;
                vks.Add(0x10);
            }
            else
            {
                return false;
            }
        }

        if (key.Equals("Insert", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Ins", StringComparison.OrdinalIgnoreCase))
            return false;

        if (NamedKeys.TryGetValue(key, out var named))
        {
            keyVk = named.Vk;
            keyExtended = named.Extended;
        }
        else if (key.Length == 1 && key[0] is >= 'A' and <= 'Z')
        {
            keyVk = key[0];
        }
        else if (key.Length == 1 && key[0] is >= 'a' and <= 'z')
        {
            keyVk = (ushort)(key[0] - 'a' + 'A');
        }
        else if (key.Length == 1 && key[0] is >= '0' and <= '9')
        {
            keyVk = key[0];
        }
        else
        {
            return false;
        }

        bool editorShortcut = hasCtrl && (hasShift ? keyVk is 'S' or 'Z' : keyVk is 'A' or 'Z' or 'Y' or 'F');
        bool selection = hasShift && !hasCtrl && key is "Left" or "Right" or "Up" or "Down" or "Home" or "End" or "Tab";
        if (!editorShortcut && !selection) return false;

        modifierVks = vks.ToArray();
        return true;
    }

    internal static bool IsBlockedSinkTarget(DesktopTarget target)
    {
        bool chromium = UsesChromiumControls(target);
        string exeName = System.IO.Path.GetFileNameWithoutExtension(target.Identity.Image);
        return ContainsBlockedToken(target.Identity.Application, chromium) ||
               ContainsBlockedToken(target.Identity.WindowClass, chromium) ||
               ContainsBlockedToken(exeName, chromium);
    }

    internal static bool IsBlockedSinkNode(DesktopTarget.Node node, Func<string, bool> sensitive, bool allowChromium = false) =>
        ContainsBlockedToken(node.Label, allowChromium) ||
        ContainsBlockedToken(node.Role, allowChromium) ||
        sensitive(node.Label);

    internal static bool IsBlockedSinkElement(DesktopTarget target, AutomationElement.AutomationElementInformation info, Func<string, bool> sensitive)
    {
        if (info.IsPassword) return true;
        nint hwnd = (nint)(uint)info.NativeWindowHandle;
        if (hwnd != 0 && DesktopTarget.Class(hwnd).Equals("Edit", StringComparison.OrdinalIgnoreCase) &&
            (GetWindowLongW(hwnd, -16) & 0x20) != 0)
            return true;
        string name = info.Name ?? "";
        string id = info.AutomationId ?? "";
        string cls = info.ClassName ?? "";
        bool chromium = UsesChromiumControls(target);
        return ContainsBlockedToken(cls, chromium) ||
               ContainsBlockedToken(id, chromium) ||
               (chromium && sensitive(name)) ||
               ((info.ControlType == ControlType.Edit || info.ControlType == ControlType.Document) &&
                (ContainsBlockedToken(name, chromium) || name.Contains("secret", StringComparison.OrdinalIgnoreCase) || sensitive(name))) ||
               (cls.Contains("WebView", StringComparison.OrdinalIgnoreCase) && !UsesPackagedWebView(target)) ||
               cls.Contains("Mozilla", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsFileDialogElement(DesktopTarget.Geometry geometry, AutomationElement.AutomationElementInformation info)
    {
        if (geometry.ActivePopupHandle == 0) return false;
        if (info.ControlType != ControlType.Edit && info.ControlType != ControlType.ComboBox) return false;
        string name = (info.Name ?? "").ToLowerInvariant();
        string id = (info.AutomationId ?? "").ToLowerInvariant();
        if (name.Contains("file name", StringComparison.Ordinal) ||
            name.Contains("filename", StringComparison.Ordinal) ||
            id is "1001" or "1148")
            return true;
        if (!string.Equals(geometry.PopupClass, "#32770", StringComparison.Ordinal)) return false;
        var title = new StringBuilder(128);
        GetWindowTextW(geometry.ActivePopupHandle, title, title.Capacity);
        string titleLower = title.ToString().ToLowerInvariant();
        return titleLower.Contains("save", StringComparison.Ordinal) || titleLower.Contains("open", StringComparison.Ordinal);
    }

    private static bool ContainsBlockedToken(string? value, bool allowChromium = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string lower = value.ToLowerInvariant();
        return BlockedSinkTokens.Any(token =>
            (!allowChromium || token is not ("chrome" or "msedge" or "edge" or "browser")) &&
            lower.Contains(token, StringComparison.Ordinal));
    }

    internal static void EnsureNoHeldModifiersOrButtons()
    {
        using var dpiScope = new ThreadDpiScope();
        if (StuckInputKeys.Any(k => GetAsyncKeyState(k) < 0))
            throw new RejectedRequest("Release held modifier keys or mouse buttons before automated input.");
    }

    internal static bool IsOwnedUnoccludedPoint(DesktopTarget target, DesktopTarget.Geometry geometry, int screenX, int screenY)
    {
        using var dpiScope = new ThreadDpiScope();
        nint hit = WindowFromPoint(new WinPoint { X = screenX, Y = screenY });
        if (hit == 0 || GetWindowThreadProcessId(hit, out uint hitPid) == 0) return false;
        if (hitPid == (uint)Environment.ProcessId) return false;
        if (hitPid != (uint)target.Identity.Pid && (target.Identity.HostPid == 0 || hitPid != (uint)target.Identity.HostPid))
            return false;

        nint root = DesktopTarget.GetAncestor(hit, 2);
        if (geometry.ActivePopupHandle != 0)
            return hit == geometry.ActivePopupHandle || root == geometry.ActivePopupHandle;

        nint rootOwner = DesktopTarget.GetAncestor(hit, 3);
        return hit == target.Identity.Handle ||
               (target.Identity.ContentHandle != 0 && (hit == target.Identity.ContentHandle || root == target.Identity.ContentHandle)) ||
               root == target.Identity.Handle ||
               rootOwner == target.Identity.Handle;
    }

    internal static (int Dx, int Dy) NormalizeVirtualDesktopPoint(int screenX, int screenY, int vLeft, int vTop, int vWidth, int vHeight)
    {
        if (vWidth <= 0 || vHeight <= 0)
            throw new RejectedRequest("Virtual desktop bounds are unavailable.");
        if (screenX < vLeft || screenX >= vLeft + vWidth || screenY < vTop || screenY >= vTop + vHeight)
            throw new RejectedRequest("Target coordinate falls outside the virtual desktop.");
        int dx = (int)Math.Clamp(Math.Floor((screenX - vLeft + 0.5) * 65536.0 / vWidth), 0, 65535);
        int dy = (int)Math.Clamp(Math.Floor((screenY - vTop + 0.5) * 65536.0 / vHeight), 0, 65535);
        return (dx, dy);
    }

    internal static void SendPointerAction(
        DesktopTarget target, DesktopTarget.Geometry expectedGeometry, IReadOnlyList<DesktopTarget> enrolled,
        string op, int screenAtX, int screenAtY, int? screenToX, int? screenToY, int? delta,
        bool horizontal, Func<string, bool> sensitive, Action validateObservation, Action requireAccess,
        Action readBefore, Action beforeEffect, CancellationToken token, bool monitor = false, bool routine = false)
    {
        using var dpiScope = new ThreadDpiScope();
        EnsureNoHeldModifiersOrButtons();
        if (target.Require() != expectedGeometry)
            throw new RejectedRequest("Target window changed before pointer input. Observe again.");
        if (!monitor && (!target.Focus(enrolled, token) || target.Require() != expectedGeometry))
            throw new RejectedRequest("Target window must be foreground and unchanged for pointer input.");

        validateObservation();
        var desktop = expectedGeometry.Coordinates?.VirtualDesktop ??
            throw new RejectedRequest("Reviewed virtual desktop geometry is unavailable. Observe again.");
        SendGesture(desktop, op, screenAtX, screenAtY, screenToX, screenToY, delta, horizontal,
            requireAccess, readBefore, beforeEffect, token, monitor, target, expectedGeometry, sensitive, routine);
    }

    internal static void SendGesture(DesktopPixelBounds desktop, string op, int screenAtX, int screenAtY,
        int? screenToX, int? screenToY, int? delta, bool horizontal, Action requireAccess, Action readBefore,
        Action beforeEffect, CancellationToken token, bool monitor, DesktopTarget? target,
        DesktopTarget.Geometry? geometry, Func<string, bool> sensitive, bool routine)
    {
        using var dpi = new ThreadDpiScope();
        var expectedGeometry = geometry!;
        EnsureNoHeldModifiersOrButtons();
        var start = (X: screenAtX, Y: screenAtY);
        var path = new List<(int X, int Y)>(8);
        if (op == "drag")
        {
            if (screenToX is not { } toX || screenToY is not { } toY || start == (toX, toY))
                throw new RejectedRequest("Drag requires a distinct destination.");
            for (int step = 1; step <= 8; step++)
                path.Add((start.X + (int)Math.Round((toX - start.X) * (step / 8.0)),
                          start.Y + (int)Math.Round((toY - start.Y) * (step / 8.0))));
        }
        CheckPoint(start);
        foreach (var point in path) CheckPoint(point);

        var inputGate = new object();
        uint heldRelease = 0;
        using var onCancel = token.Register(() => ReleaseButton());
        try
        {
            if (monitor)
            {
                requireAccess();
                if (target != null) VerifyPointUnoccluded(target, expectedGeometry, start.X, start.Y);
                if (!SetCursorPos(start.X, start.Y))
                    throw new RejectedRequest("Windows could not position the pointer.");
            }
            Dispatch(start, MouseEventfMove | AbsoluteDesktop, 0, effect: op is "move" or "hover");
            WaitForCursor(start, token);
            if (op is "move" or "hover") return;
            if (monitor && token.WaitHandle.WaitOne(40)) token.ThrowIfCancellationRequested();
            if (op is "scroll" or "drag") readBefore();
            CheckPoint(start);
            RequireCursor(start);
            EnsureNoHeldModifiersOrButtons();

            switch (op)
            {
                case "click":
                case "doubleClick":
                    Click(start);
                    if (op == "doubleClick")
                    {
                        if (token.WaitHandle.WaitOne(25)) token.ThrowIfCancellationRequested();
                        CheckPoint(start);
                        Click(start);
                    }
                    break;
                case "rightClick":
                    Click(start, MouseEventfRightDown, MouseEventfRightUp);
                    break;
                case "scroll":
                    if (delta is not { } wheel || wheel == 0)
                        throw new RejectedRequest("Scroll requires a non-zero delta.");
                    if (target != null && (!monitor || target.MightBeForeground())) InspectFocusedSurface(target, expectedGeometry, sensitive);
                    Dispatch(start, horizontal ? MouseEventfHWheel : MouseEventfWheel, unchecked((uint)wheel), start, effect: true);
                    break;
                case "drag":
                    Dispatch(start, MouseEventfLeftDown, 0, start, effect: true);
                    var previous = start;
                    foreach (var point in path)
                    {
                        CheckPoint(point);
                        Dispatch(point, MouseEventfMove | AbsoluteDesktop, 0, previous);
                        WaitForCursor(point, token);
                        if (token.WaitHandle.WaitOne(12)) token.ThrowIfCancellationRequested();
                        previous = point;
                    }
                    CheckPoint(previous);
                    Dispatch(previous, MouseEventfLeftUp, 0, previous);
                    break;
                default:
                    throw new RejectedRequest("Unsupported pointer operation.");
            }
        }
        finally
        {
            if (!ReleaseButton())
                throw new RejectedRequest("Windows could not confirm submission of the held pointer release.");
        }

        void CheckPoint((int X, int Y) point)
        {
            token.ThrowIfCancellationRequested();
            requireAccess();
            if (target == null)
            {
                CheckPhysicalPoint(point, desktop, sensitive, routine);
                return;
            }
            var element = HitTestEligible(target, expectedGeometry, point.X, point.Y, sensitive, requireForeground: !monitor);
            if (routine && InteractiveActionSafety.IsImpactfulControl(element.Current.Name))
                throw new RejectedRequest("The pointer target requires explicit review.", FailureKind.ScopeOrPermission);
        }

        void Click((int X, int Y) point, uint down = MouseEventfLeftDown, uint up = MouseEventfLeftUp)
        {
            Dispatch(point, down, 0, point, effect: true);
            if (monitor && token.WaitHandle.WaitOne(30)) token.ThrowIfCancellationRequested();
            Dispatch(point, up, 0, point);
        }

        void Dispatch((int X, int Y) point, uint flags, uint data, (int X, int Y)? cursor = null, bool effect = false)
        {
            lock (inputGate)
            {
                token.ThrowIfCancellationRequested();
                requireAccess();
                // Release a submitted press even when Windows changes the active app on mouse-down.
                if (target != null && (flags != heldRelease || heldRelease == 0))
                {
                    if (!monitor) target.RequireForeground(expectedGeometry);
                    else if (target.Require() != expectedGeometry)
                        throw new RejectedRequest("Target window changed before pointer input.", FailureKind.DesktopFocusChanged);
                    VerifyPointUnoccluded(target, expectedGeometry, point.X, point.Y);
                }
                if (cursor is { } expected) RequireCursor(expected);
                var (dx, dy) = (flags & MouseEventfAbsolute) == 0
                    ? (0, 0) : NormalizeVirtualDesktopPoint(point.X, point.Y,
                        desktop.Left, desktop.Top, desktop.Width, desktop.Height);
                token.ThrowIfCancellationRequested();
                requireAccess();
                if (effect) beforeEffect();
                SendMouseInput(dx, dy, data, flags);
                if (flags == heldRelease) heldRelease = 0;
                if (flags == MouseEventfLeftDown) heldRelease = MouseEventfLeftUp;
                if (flags == MouseEventfRightDown) heldRelease = MouseEventfRightUp;
            }
        }

        bool ReleaseButton()
        {
            lock (inputGate)
            {
                if (heldRelease == 0) return true;
                // Release only our own press, at the current cursor without sending further movement.
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (!TrySendMouseInput(0, 0, 0, heldRelease)) continue;
                    heldRelease = 0;
                    return true;
                }
                return false;
            }
        }
    }

    internal static bool CheckPhysicalPoint((int X, int Y) point, DesktopPixelBounds desktop,
        Func<string, bool> sensitive, bool routine)
    {
        NormalizeVirtualDesktopPoint(point.X, point.Y, desktop.Left, desktop.Top, desktop.Width, desktop.Height);
        var hit = WindowFromPoint(new WinPoint { X = point.X, Y = point.Y });
        if (hit == 0) return false;
        GetWindowThreadProcessId(hit, out uint pid);
        var root = DesktopTarget.GetAncestor(hit, 2);
        string title = DesktopTarget.SanitizeWindowTitle(root);
        if (pid == Environment.ProcessId || pid == 0 || sensitive(title))
            throw new RejectedRequest("KYNOVELT and protected surfaces cannot receive pointer input.", FailureKind.ScopeOrPermission);
        using var process = System.Diagnostics.Process.GetProcessById((int)pid);
        if (DesktopMonitorCapture.ProtectedWindow(process.ProcessName, title, DesktopTarget.Class(root)))
            throw new RejectedRequest("This Windows surface is protected.", FailureKind.ScopeOrPermission);
        try
        {
            var info = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y))?.Current;
            if (info?.IsPassword == true)
                throw new RejectedRequest("Password controls are protected.", FailureKind.ScopeOrPermission);
            if (InteractiveActionSafety.IsImpactfulControl(info?.Name ?? ""))
            {
                if (routine) throw new RejectedRequest("The control now needs review.", FailureKind.ScopeOrPermission);
                return true;
            }
        }
        catch (ElementNotAvailableException) { } // A capture overlay need not expose UI Automation.
        return false;
    }

    internal static bool ConfirmPhysicalPoint(int x, int y) =>
        CursorMatches((x, y)) && (GetAsyncKeyState(1) & 0x8000) == 0 && (GetAsyncKeyState(2) & 0x8000) == 0;

    internal static AutomationElement HitTestEligible(DesktopTarget target, DesktopTarget.Geometry geometry,
        int x, int y, Func<string, bool> sensitive, bool requireForeground = true)
    {
        if (requireForeground) target.RequireForeground(geometry);
        else if (target.Require() != geometry)
            throw new RejectedRequest("Target window changed before pointer input.", FailureKind.DesktopFocusChanged);
        VerifyPointUnoccluded(target, geometry, x, y);
        var surface = AutomationElement.FromHandle(target.ActiveSurfaceHandle);
        var element = AutomationElement.FromPoint(new System.Windows.Point(x, y));
        RequireEligibleAncestry(target, surface, element, sensitive);
        return element ?? throw new RejectedRequest("Windows could not identify the pointer control.");
    }

    private static bool CursorMatches((int X, int Y) point) =>
        GetCursorPos(out var actual) && actual.X == point.X && actual.Y == point.Y;

    private static void RequireCursor((int X, int Y) point)
    {
        if (!CursorMatches(point)) throw new RejectedRequest("Pointer position changed before input. Observe again.");
    }

    private static void WaitForCursor((int X, int Y) point, CancellationToken token)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (CursorMatches(point)) return;
            if (token.WaitHandle.WaitOne(5)) token.ThrowIfCancellationRequested();
        }
        token.ThrowIfCancellationRequested();
        if (!CursorMatches(point))
            throw new RejectedRequest("Windows did not confirm arrival at the reviewed pointer position. Observe again.");
    }

    internal static (string Role, string Runtime, bool FileDialog, bool Impactful) InspectFocusedSurface(
        DesktopTarget target, DesktopTarget.Geometry geometry, Func<string,bool> sensitive)
    {
        using var dpiScope = new ThreadDpiScope();
        target.RequireForeground(geometry);
        var focus = AutomationElement.FocusedElement ?? throw new RejectedRequest("Windows cannot establish the focused control.");
        var root = AutomationElement.FromHandle(target.ActiveSurfaceHandle);
        RequireEligibleAncestry(target, root, focus, sensitive);
        var info = focus.Current;
        var role = info.ControlType ?? throw new RejectedRequest("Windows could not identify the focused control role.");
        var runtime = focus.GetRuntimeId();
        if (runtime is not { Length: >= 1 and <= 16 })
            throw new RejectedRequest("Windows could not identify the focused control.");
        return (role.ProgrammaticName.Replace("ControlType.", "", StringComparison.Ordinal),
            string.Join(".", runtime), IsFileDialogElement(geometry, info), InteractiveActionSafety.IsImpactfulControl(info.Name));
    }

    // Virtual controls can have no HWND. Both input paths must prove exact UIA ancestry.
    private static void RequireEligibleAncestry(DesktopTarget target, AutomationElement root, AutomationElement? element,
        Func<string, bool> sensitive)
    {
        for (int depth = 0; element != null && depth < 32; depth++, element = TreeWalker.RawViewWalker.GetParent(element))
        {
            var info = element.Current;
            if ((info.ProcessId != target.Identity.Pid && (target.Identity.HostPid == 0 || info.ProcessId != target.Identity.HostPid)) ||
                IsBlockedSinkElement(target, info, sensitive))
                throw new RejectedRequest("Input control is outside the permitted surface.", FailureKind.ScopeOrPermission);
            if (Automation.Compare(root, element)) return;
        }
        throw new RejectedRequest("The input control could not be bound to the enrolled root.", FailureKind.ScopeOrPermission);
    }

    internal static void FocusControlElement(
        DesktopTarget target,
        DesktopTarget.Geometry expectedGeometry,
        DesktopTarget.Node node,
        Func<string, bool> sensitive,
        CancellationToken token)
    {
        using var dpiScope = new ThreadDpiScope();
        var sample = target.Inspect(sensitive, token);
        if (sample.Geometry != expectedGeometry)
            throw new RejectedRequest("Target geometry changed before focusing control. Observe again.");
        var root = AutomationElement.FromHandle(target.ActiveSurfaceHandle);
        var match = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.RuntimeIdProperty,
            node.Runtime.Split('.').Select(int.Parse).ToArray()));
        if (match == null)
            throw new RejectedRequest("Reviewed control is no longer present. Observe again.");
        var info = match.Current;
        RequireEligibleAncestry(target, root, match, sensitive);
        if (!info.IsEnabled)
            throw new RejectedRequest("Reviewed control cannot accept keyboard input.");
        match.SetFocus();
    }

    internal static void SendKeyboardText(string text, Action revalidate, Action beforeEffect, CancellationToken token)
    {
        using var dpiScope = new ThreadDpiScope();
        EnsureNoHeldModifiersOrButtons();
        token.ThrowIfCancellationRequested();
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (char ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                inputs.Add(KeyInput(0x0D, 0, 0));
                inputs.Add(KeyInput(0x0D, 0, KeyEventfKeyUp));
                continue;
            }
            inputs.Add(KeyInput(0, ch, KeyEventfUnicode));
            inputs.Add(KeyInput(0, ch, KeyEventfUnicode | KeyEventfKeyUp));
        }

        if (inputs.Count == 0) return;
        SendInputsInChunks(inputs, revalidate, beforeEffect, token);
    }

    internal static void SendKeyPress(ushort vk, bool extended, Action revalidate, Action beforeEffect, CancellationToken token) =>
        SendShortcutPress([], vk, extended, revalidate, beforeEffect, token);

    internal static void SendShortcutPress(ushort[] modifierVks, ushort keyVk, bool keyExtended,
        Action revalidate, Action beforeEffect, CancellationToken token)
    {
        using var dpiScope = new ThreadDpiScope();
        uint ext = keyExtended ? KeyEventfExtendedKey : 0;
        var inputs = new List<INPUT>(modifierVks.Length * 2 + 2);
        foreach (ushort modifier in modifierVks)
            inputs.Add(KeyInput(modifier, 0, modifier == 0x5B ? KeyEventfExtendedKey : 0));
        inputs.Add(KeyInput(keyVk, 0, ext));
        inputs.Add(KeyInput(keyVk, 0, ext | KeyEventfKeyUp));
        for (int i = modifierVks.Length - 1; i >= 0; i--)
            inputs.Add(KeyInput(modifierVks[i], 0,
                KeyEventfKeyUp | (modifierVks[i] == 0x5B ? KeyEventfExtendedKey : 0)));

        EnsureNoHeldModifiersOrButtons();
        token.ThrowIfCancellationRequested();
        revalidate();
        token.ThrowIfCancellationRequested();
        beforeEffect();
        // Windows serializes these bounded key events as a single input batch.
        uint sent = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        if (sent == inputs.Count) return;

        // Release only keys whose down event succeeded and up event did not.
        if (sent == modifierVks.Length + 1) TryReleaseKey(keyVk, keyExtended);
        for (int i = modifierVks.Length - 1; i >= 0; i--)
        {
            int releaseEvent = modifierVks.Length * 2 + 1 - i;
            if (i < sent && releaseEvent >= sent) TryReleaseKey(modifierVks[i], extended: modifierVks[i] == 0x5B);
        }
        throw new RejectedRequest("Windows did not deliver the complete keyboard action.");
    }

    private static void VerifyPointUnoccluded(DesktopTarget target, DesktopTarget.Geometry geometry, int screenX, int screenY)
    {
        if (!DesktopDisplayGeometry.IsDisplayedPoint(screenX, screenY) ||
            !IsOwnedUnoccludedPoint(target, geometry, screenX, screenY))
            throw new RejectedRequest("Target point is occluded by another window or outside the active window surface.");
    }

    private static void SendMouseInput(int dx, int dy, uint mouseData, uint flags)
    {
        if (!TrySendMouseInput(dx, dy, mouseData, flags))
            throw new RejectedRequest("Windows rejected the pointer input.");
    }

    private static bool TrySendMouseInput(int dx, int dy, uint mouseData, uint flags)
    {
        var input = new INPUT
        {
            type = InputMouse,
            u = new InputUnion
            {
                mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = mouseData, dwFlags = flags }
            }
        };
        return SendInput(1, [input], Marshal.SizeOf<INPUT>()) == 1;
    }

    private static INPUT KeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        type = InputKeyboard,
        u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } }
    };

    private static void TryReleaseKey(ushort vk, bool extended)
    {
        var input = KeyInput(vk, 0, (extended ? KeyEventfExtendedKey : 0) | KeyEventfKeyUp);
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void SendInputsInChunks(List<INPUT> inputs, Action revalidate, Action beforeEffect, CancellationToken token)
    {
        int size = Marshal.SizeOf<INPUT>();
        for (int offset = 0; offset < inputs.Count; offset += 64)
        {
            token.ThrowIfCancellationRequested();
            revalidate();
            int count = Math.Min(64, inputs.Count - offset);
            var batch = inputs.GetRange(offset, count).ToArray();
            token.ThrowIfCancellationRequested();
            beforeEffect();
            if (SendInput((uint)count, batch, size) != (uint)count)
                throw new RejectedRequest("Windows rejected part of the keyboard input.");
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct WinPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll")] private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(WinPoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out WinPoint point);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetWindowTextW(nint h, StringBuilder title, int cap);
}
