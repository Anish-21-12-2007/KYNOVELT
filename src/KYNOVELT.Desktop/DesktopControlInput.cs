using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using KYNOVELT.Core;

namespace KYNOVELT.Desktop;

internal sealed partial class DesktopTarget
{
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }

    private bool NativeControl(nint hwnd)
    {
        if (hwnd == 0 || !IsWindowVisible(hwnd) || !IsWindowEnabled(hwnd)) return false;
        if (GetWindowThreadProcessId(hwnd, out uint pid) == 0) return false;
        if (pid != Identity.Pid && (Identity.HostPid == 0 || pid != Identity.HostPid)) return false;
        var root = GetAncestor(hwnd, 2);
        if (root == Identity.Handle) return true;
        if (Identity.ContentHandle != 0 && (hwnd == Identity.ContentHandle || root == Identity.ContentHandle)) return true;
        return EligibleWindow(Identity.Handle, out nint popup) && popup != 0 &&
            (hwnd == popup || root == popup || GetAncestor(hwnd, 3) == Identity.Handle);
    }

    private bool PlainEdit(nint hwnd)
    {
        if (!NativeControl(hwnd)) return false;
        string type = Class(hwnd);
        return (type.Equals("Edit", StringComparison.OrdinalIgnoreCase) || type.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase))
            && (GetWindowLongW(hwnd, -16) & (0x20 | 0x800)) == 0;
    }

    internal static bool OrdinaryText(string text) => text.Length is > 0 and <= 256 &&
        text.All(c => !char.IsControl(c) && char.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate));

    internal static bool MultilineOrdinaryText(string text) => text.Length is > 0 and <= 2048 &&
        text.All(c => (!char.IsControl(c) || c is '\n' or '\r' or '\t') &&
            char.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate));

    private static bool TryReadEditLength(nint h, out int length)
    {
        length = 0;
        if (SendMessageTimeoutW(h, 0x000e, 0, 0, 2, 300, out nint raw) == 0 || raw < 0) return false;
        length = (int)Math.Min(raw, int.MaxValue);
        return true;
    }

    private static bool ReadText(nint h, out string value)
    {
        value = "";
        if (SendMessageTimeoutW(h, 0x000e, 0, 0, 2, 300, out nint length) == 0 || length < 0 || length > 4096) return false;
        int count = (int)length;
        var buffer = new StringBuilder(count + 1);
        if (ReadMessage(h, 0x000d, count + 1, buffer, 2, 300, out nint received) == 0 || received != length) return false;
        value = buffer.ToString();
        return value.Length == count;
    }

    private (AutomationElement Element, nint Hwnd) RebindElement(Geometry geometry, Node observed, Func<string, bool> sensitive, CancellationToken token)
    {
        if (Require() != geometry) throw new RejectedRequest("Observed window geometry or document changed. Re-observe.");
        var entry = Read(geometry, sensitive, token, out _).SingleOrDefault(e => e.Node == observed);
        if (entry == null || !entry.Node.Enabled) throw new RejectedRequest("Observed control changed. Re-observe.");
        var h = (nint)(uint)entry.Element.Current.NativeWindowHandle;
        if (entry.Element.Current.IsPassword || IsCredentialControl(entry.Element.Current, sensitive))
            throw new RejectedRequest("The control cannot be bound safely.");
        if (h != 0 && !NativeControl(h)) throw new RejectedRequest("The native control cannot be bound safely.");
        return (entry.Element, h);
    }

    private nint Rebind(Geometry geometry, Node observed, Func<string, bool> sensitive, CancellationToken token)
    {
        var (_, h) = RebindElement(geometry, observed, sensitive, token);
        if (h == 0 || !NativeControl(h)) throw new RejectedRequest("The native control cannot be bound safely.");
        return h;
    }

    internal bool IsFileDialog(Geometry geometry, Node observed) =>
        geometry.ActivePopupHandle != 0 && geometry.PopupClass == "#32770" &&
        observed.IsDialogControl && observed.Role is "Edit" or "ComboBox" &&
        (observed.AutomationId is "1001" or "1148");

    internal bool IsSaveButton(Geometry geometry, Node observed) =>
        Identity.BuiltIn && string.Equals(Identity.Application, "Notepad", StringComparison.OrdinalIgnoreCase) && geometry.ActivePopupHandle != 0 &&
        geometry.PopupClass == "#32770" && observed.IsDialogControl && observed.Role == "Button" &&
        observed.Pattern == "invoke" && observed.AutomationId == "1" && observed.Label == "Save";

    internal bool IsMultilineEdit(Geometry geometry, Node observed, Func<string, bool> sensitive, CancellationToken token)
    {
        if (observed.Role == "Document") return true;
        var (_, h) = RebindElement(geometry, observed, sensitive, token);
        return h != 0 && PlainEdit(h) && (GetWindowLongW(h, -16) & 0x0004) != 0;
    }

    internal bool TextMatches(Geometry geometry, Node observed, string expected, Func<string, bool> sensitive, CancellationToken token)
    {
        var (element, h) = RebindElement(geometry, observed, sensitive, token);
        if (h != 0 && PlainEdit(h) && ReadText(h, out var value))
            return string.Equals(value, expected, StringComparison.Ordinal) && geometry == Require() && NativeControl(h);
        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp)
            return string.Equals(vp.Current.Value ?? "", expected, StringComparison.Ordinal) && geometry == Require();
        if (element.TryGetCurrentPattern(TextPattern.Pattern, out var tpObj) && tpObj is TextPattern tp)
        {
            string actual = tp.DocumentRange.GetText(4096) ?? "";
            return (string.Equals(actual, expected, StringComparison.Ordinal) ||
                    (!expected.EndsWith('\r') && string.Equals(actual.TrimEnd('\r'), expected, StringComparison.Ordinal))) &&
                   geometry == Require();
        }
        throw new RejectedRequest("Readable text is unavailable.");
    }

    internal bool TryReadObservedControlText(Geometry geometry, Node observed, Func<string, bool> sensitive, CancellationToken token, out string text)
    {
        text = "";
        var (element, h) = RebindElement(geometry, observed, sensitive, token);
        if (h != 0 && PlainEdit(h) && ReadText(h, out text))
            return true;
        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp)
        {
            text = vp.Current.Value ?? "";
            return true;
        }
        if (element.TryGetCurrentPattern(TextPattern.Pattern, out var tpObj) && tpObj is TextPattern tp)
        {
            text = tp.DocumentRange.GetText(4096) ?? "";
            return true;
        }
        return false;
    }

    internal bool VerifyUiaText(Node observed, string expected, Func<string, bool> sensitive, CancellationToken token)
    {
        var geometry = Require();
        var refreshed = Read(geometry, sensitive, token, out _).SingleOrDefault(e => SameControl(e.Node, observed));
        if (refreshed == null) return false;
        var element = refreshed.Element;
        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var value) && value is ValuePattern vp)
            return vp.Current.Value == expected && Require() == geometry;
        if (element.TryGetCurrentPattern(TextPattern.Pattern, out var text) && text is TextPattern tp)
        {
            string actual = tp.DocumentRange.GetText(expected.Length + 2);
            return (actual == expected || actual == expected + "\r") && Require() == geometry;
        }
        return false;
    }

    internal bool EnterText(Geometry geometry, Node observed, string text, Func<string, bool> sensitive, Action before, CancellationToken token,
        bool replace = false, bool allowMultiline = false)
    {
        bool validText = allowMultiline ? MultilineOrdinaryText(text) : OrdinaryText(text);
        if (!validText || sensitive(text) || observed.Pattern != "text")
            throw new RejectedRequest("Use bounded ordinary nonsecret text in an editable control.");
        var (element, h) = RebindElement(geometry, observed, sensitive, token);
        bool isPlain = h != 0 && PlainEdit(h);
        ValuePattern? vp = element.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern v && !v.Current.IsReadOnly ? v : null;
        if (!isPlain && vp == null) throw new RejectedRequest("Editable text entry is unavailable on this control.");

        string initial;
        if (isPlain && ReadText(h, out var plainInitial)) initial = plainInitial;
        else if (vp != null) initial = vp.Current.Value ?? "";
        else throw new RejectedRequest("The reviewed editable field could not be read.");

        if (!replace && initial.Length != 0) throw new RejectedRequest("The reviewed editable field is no longer empty.");
        if (Require() != geometry || (h != 0 && !NativeControl(h))) throw new RejectedRequest("Target changed before text entry.");
        token.ThrowIfCancellationRequested();
        before();
        token.ThrowIfCancellationRequested();

        if (isPlain && IsFileDialog(geometry, observed))
        {
            // A common file dialog can display WM_SETTEXT while retaining its previous shell selection.
            // Replace the edit selection so its parent receives the normal EN_CHANGE notification.
            element.SetFocus();
            if (Require() != geometry || !NativeControl(h) || !FocusedEditor(h))
                throw new RejectedRequest("The file-name field no longer has focus.");
            if (SendMessageTimeoutW(h, 0x00b1, 0, -1, 2, 300, out _) == 0 ||
                WriteMessage(h, 0x00c2, 1, text, 2, 400, out _) == 0) return false;
            token.ThrowIfCancellationRequested();
            return Require() == geometry && NativeControl(h) && ReadText(h, out var filename) && filename == text;
        }
        if (isPlain)
        {
            // WM_SETTEXT is marshalled by Windows to this HWND. It cannot type into the foreground shell.
            if (WriteMessage(h, 0x000c, 0, text, 2, 400, out var success) != 0 && success != 0)
            {
                token.ThrowIfCancellationRequested();
                Require();
                if (NativeControl(h) && PlainEdit(h) && ReadText(h, out var actual) && actual == text)
                    return true;
            }
            if (vp == null) return false;
        }

        if (vp != null)
        {
            vp.SetValue(text);
            token.ThrowIfCancellationRequested();
            Require();
            var refreshed = Read(Require(), sensitive, token, out _).SingleOrDefault(e => SameControl(e.Node, observed));
            if (refreshed != null && refreshed.Element.TryGetCurrentPattern(ValuePattern.Pattern, out var postObj) && postObj is ValuePattern postVp)
                return string.Equals(postVp.Current.Value ?? "", text, StringComparison.Ordinal);
            return string.Equals(vp.Current.Value ?? "", text, StringComparison.Ordinal);
        }
        return false;
    }

    internal bool ClickToggle(Geometry geometry, Node observed, string desired, Func<string, bool> sensitive, Action before, CancellationToken token)
    {
        if (observed.Pattern != "toggle" || (observed.State, desired) is not (("Off", "On") or ("On", "Off")))
            throw new RejectedRequest("A click requires a checkbox and its opposite expected state.");
        var h = Rebind(geometry, observed, sensitive, token);
        if (Class(h) != "Button" || (GetWindowLongW(h, -16) & 15) != 3 || !GetClientRect(h, out var box))
            throw new RejectedRequest("This control does not support a grounded native pointer click.");
        var pt = new Point { X = box.Right / 2, Y = box.Bottom / 2 };
        if (pt.X <= 0 || pt.Y <= 0 || pt.X > 32767 || pt.Y > 32767) throw new RejectedRequest("Control geometry is unavailable.");
        nint coords = (pt.Y << 16) | pt.X;
        nint expectedFg = geometry.ActivePopupHandle != 0 ? geometry.ActivePopupHandle : Identity.Handle;
        if (!ClientToScreen(h, ref pt) || WindowFromPoint(pt) != h || !MatchesTargetForeground(GetForegroundWindow(), geometry))
            throw new RejectedRequest("Bring the target to the foreground and uncover the checkbox before clicking.");
        if (Require() != geometry || !NativeControl(h)) throw new RejectedRequest("Control changed before click.");
        token.ThrowIfCancellationRequested();
        before();
        // Deliver both messages to the bound control. Never redirect a release to the desktop or a new foreground window.
        string pressMarker = $"KYNOVELT.Click.{Guid.NewGuid():N}";
        if (!SetPropW(h, pressMarker, 1)) throw new RejectedRequest("Cannot pin the checkbox for pointer release.");
        bool released = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (SendMessageTimeoutW(h, 0x0201, 1, coords, 2, 300, out _) == 0) return false;
            if (GetPropW(h, pressMarker) != 1 || !NativeControl(h) || Require() != geometry ||
                WindowFromPoint(pt) != h || !MatchesTargetForeground(GetForegroundWindow(), geometry))
                throw new RejectedRequest("The target changed while the pointer was down.");
            token.ThrowIfCancellationRequested();
            released = SendMessageTimeoutW(h, 0x0202, 0, coords, 2, 300, out _) != 0;
            if (!released) return false;
        }
        finally
        {
            if (GetPropW(h, pressMarker) == 1)
            {
                if (!released)
                {
                    SendMessageTimeoutW(h, 0x001f, 0, 0, 2, 300, out _); // WM_CANCELMODE
                    SendMessageTimeoutW(h, 0x0202, 0, new nint(-1), 2, 300, out _);
                }
                RemovePropW(h, pressMarker);
            }
        }
        token.ThrowIfCancellationRequested();
        var postGeom = Require();
        return Read(postGeom, sensitive, token, out _).Any(e => SameControl(e.Node, observed) && e.Node.State == desired);
    }

    [DllImport("user32", ExactSpelling = true)] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32")] private static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32", ExactSpelling = true)] private static extern nint SendMessageTimeoutW(nint h, uint msg, nint w, nint l, uint flags, uint timeout, out nint result);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint ReadMessage(nint h, uint msg, nint w, StringBuilder l, uint flags, uint timeout, out nint result);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint WriteMessage(nint h, uint msg, nint w, string l, uint flags, uint timeout, out nint result);
}
