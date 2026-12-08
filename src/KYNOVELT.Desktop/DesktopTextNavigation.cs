using System.Runtime.InteropServices;
using KYNOVELT.Core;

namespace KYNOVELT.Desktop;

internal sealed partial class DesktopTarget
{
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public nint Active, Focused, Capture, MenuOwner, MoveSize, Caret;
        public Rect CaretBounds;
    }

    [DllImport("user32")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);

    private bool FocusedEditor(nint h)
    {
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        uint thread = GetWindowThreadProcessId(h, out uint pid);
        var fg = GetForegroundWindow();
        return !new[] { 0x10, 0x11, 0x12, 0x5b, 0x5c }.Any(key => GetAsyncKeyState(key) < 0) && thread != 0 &&
            (pid == Identity.Pid || (Identity.HostPid != 0 && pid == Identity.HostPid)) &&
            (fg == Identity.Handle || (lastPopupHandle != 0 && fg == lastPopupHandle)) &&
            GetGUIThreadInfo(thread, ref info) && info.Focused == h && info.Active == fg && info.MenuOwner == 0;
    }

    private static (int Start, int End) ReadSelection(nint h)
    {
        if (SendMessageTimeoutW(h, 0x00b0, 0, 0, 2, 250, out nint selection) == 0 || selection == -1)
            throw new RejectedRequest("Windows could not read the text selection.");
        return ((int)(selection & 0xffff), (int)((selection >> 16) & 0xffff));
    }

    private nint BoundTaskText(Geometry geometry, Node node, string taskText, Func<string, bool> sensitive, CancellationToken token)
    {
        var h = Rebind(geometry, node, sensitive, token);
        if (!PlainEdit(h) || Class(h) != "Edit" || (GetWindowLongW(h, -16) & 4) != 0 ||
            !ReadText(h, out var text) || text != taskText || !OrdinaryText(taskText))
            throw new RejectedRequest("This operation requires an unchanged single-line native editor filled by this task.");
        return h;
    }

    internal void FocusTaskEditor(Geometry geometry, Node node, string taskText, Func<string, bool> sensitive, CancellationToken token)
    {
        var h = BoundTaskText(geometry, node, taskText, sensitive, token);
        if (!MatchesTargetForeground(GetForegroundWindow(), geometry)) throw new RejectedRequest("Foreground verification failed before focusing the editor.");
        token.ThrowIfCancellationRequested();
        System.Windows.Automation.AutomationElement.FromHandle(h).SetFocus();
        if (!FocusedEditor(h) || Require() != geometry) throw new RejectedRequest("Windows did not confirm editor focus.");
    }

    internal bool NavigateText(Geometry geometry, Node node, string taskText, string key, Func<string, bool> sensitive, Action before, CancellationToken token)
    {
        var h = BoundTaskText(geometry, node, taskText, sensitive, token);
        if (!FocusedEditor(h)) throw new RejectedRequest("Focus the reviewed editor before using a navigation key.");
        var (start, end) = ReadSelection(h);
        (int vk, int expected) = key switch
        {
            "Home" => (0x24, 0),
            "End" => (0x23, taskText.Length),
            "Left" when start == end => (0x25, Math.Max(0, start - 1)),
            "Right" when start == end => (0x27, Math.Min(taskText.Length, end + 1)),
            _ => throw new RejectedRequest("Unsupported key or ambiguous selection.")
        };
        if (start == expected && end == expected) throw new RejectedRequest("The caret already matches the requested position.");
        if (Require() != geometry || !FocusedEditor(h)) throw new RejectedRequest("Editor focus or geometry changed.");
        token.ThrowIfCancellationRequested();
        before();
        token.ThrowIfCancellationRequested();
        // Direct window messages never depress a physical or global modifier.
        if (SendMessageTimeoutW(h, 0x0100, vk, 1, 2, 250, out _) == 0) return false;
        if (NativeControl(h)) SendMessageTimeoutW(h, 0x0101, vk, unchecked((int)0xc0000001), 2, 250, out _);
        token.ThrowIfCancellationRequested();
        return Require() == geometry && FocusedEditor(h) && ReadSelection(h) == (expected, expected);
    }

    internal bool DragSelection(Geometry geometry, Node node, string taskText, int start, int end, Func<string, bool> sensitive, Action before, CancellationToken token)
    {
        if (start < 0 || start >= end || end >= taskText.Length) throw new RejectedRequest("Select two increasing character positions inside the observed line.");
        var h = BoundTaskText(geometry, node, taskText, sensitive, token);
        if (!MatchesTargetForeground(GetForegroundWindow(), geometry) || !GetClientRect(h, out var area)) throw new RejectedRequest("Uncover the enrolled editor first.");
        int Position(int index)
        {
            if (SendMessageTimeoutW(h, 0x00d6, index, 0, 2, 250, out var pos) == 0 || pos == -1) throw new RejectedRequest("Character has no visible position.");
            int x = (short)(pos & 0xffff), y = Math.Max(1, area.Bottom / 2);
            if (x < 1 || x >= area.Right || y >= area.Bottom || x > 32767 || y > 32767) throw new RejectedRequest("Character falls outside the edit client.");
            return x | y << 16;
        }
        var first = Position(start);
        var last = Position(end);
        if ((last & 0xffff) <= (first & 0xffff)) throw new RejectedRequest("Only a visible left-to-right selection is supported.");
        bool Visible(int packed)
        {
            var point = new Point { X = packed & 0xffff, Y = packed >> 16 };
            return ClientToScreen(h, ref point) && WindowFromPoint(point) == h;
        }
        if (!Visible(first) || !Visible(last) || Require() != geometry) throw new RejectedRequest("The editor is obscured or has moved.");
        var marker = $"KYNOVELT.Drag.{Guid.NewGuid():N}";
        if (!SetPropW(h, marker, 1)) throw new RejectedRequest("Could not pin this edit instance.");
        bool released = false;
        try
        {
            token.ThrowIfCancellationRequested();
            before();
            token.ThrowIfCancellationRequested();
            if (SendMessageTimeoutW(h, 0x0201, 1, first, 2, 250, out _) == 0) return false;
            for (int step = 1; step <= 8; step++)
            {
                token.ThrowIfCancellationRequested();
                int point = first + ((last - first) * step / 8);
                if (GetPropW(h, marker) != 1 || !NativeControl(h) || Require() != geometry ||
                    !Visible(point) || !MatchesTargetForeground(GetForegroundWindow(), geometry)) throw new RejectedRequest("Selection interrupted by a changed target.");
                if (SendMessageTimeoutW(h, 0x0200, 1, point, 2, 250, out _) == 0) return false;
            }
            token.ThrowIfCancellationRequested();
            released = SendMessageTimeoutW(h, 0x0202, 0, last, 2, 250, out _) != 0;
            return released && NativeControl(h) && Require() == geometry && ReadSelection(h) == (start, end);
        }
        finally
        {
            if (GetPropW(h, marker) == 1)
            {
                if (!released)
                {
                    SendMessageTimeoutW(h, 0x001f, 0, 0, 2, 250, out _);
                    SendMessageTimeoutW(h, 0x0202, 0, new nint(-1), 2, 250, out _);
                }
                RemovePropW(h, marker);
            }
        }
    }
}
