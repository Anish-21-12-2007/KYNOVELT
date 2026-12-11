using System.Globalization;
using System.Runtime.InteropServices;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal readonly record struct DesktopPixelBounds(int Left, int Top, int Right, int Bottom)
{
    internal int Width => Right - Left;
    internal int Height => Bottom - Top;
    internal bool IsValid => Width > 0 && Height > 0;

    internal bool Contains(DesktopPixelBounds other) =>
        other.Left >= Left && other.Top >= Top && other.Right <= Right && other.Bottom <= Bottom;
}

internal sealed record DesktopDisplayGeometry(
    DesktopPixelBounds Window,
    DesktopPixelBounds Client,
    DesktopPixelBounds? LogicalClient,
    int WindowDpi,
    nint MonitorHandle,
    DesktopPixelBounds Monitor,
    int? MonitorScalePercent,
    DesktopPixelBounds VirtualDesktop,
    int IntersectingMonitors,
    string MonitorTopology)
{
    private const uint MonitorDefaultToNearest = 2;
    private const int MaxIntersectingMonitors = 16;
    private const int VirtualScreenLeft = 76;
    private const int VirtualScreenTop = 77;
    private const int VirtualScreenWidth = 78;
    private const int VirtualScreenHeight = 79;

    internal sealed record MonitorGeometry(nint Handle, DesktopPixelBounds Bounds, DesktopPixelBounds VirtualDesktop, int Dpi);

    internal static MonitorGeometry ReadActiveMonitor()
    {
        if (!GraphicalWindows.NormalDesktop() || !AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), new nint(-4)))
            throw new RejectedRequest("A normal interactive Windows desktop is required.", FailureKind.ScopeOrPermission);
        nint monitor = MonitorFromWindow(GetForegroundWindow(), MonitorDefaultToNearest);
        if (monitor == 0 && GetCursorPos(out var cursor))
            monitor = MonitorFromPoint(cursor, MonitorDefaultToNearest);
        return ReadMonitor(monitor);
    }

    internal static MonitorGeometry ReadMonitor(nint monitor)
    {
        if (!GraphicalWindows.NormalDesktop() || !AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), new nint(-4)))
            throw new RejectedRequest("A normal interactive Windows desktop is required.", FailureKind.ScopeOrPermission);
        int left = GetSystemMetrics(VirtualScreenLeft), top = GetSystemMetrics(VirtualScreenTop);
        var desktop = new DesktopPixelBounds(left, top, left + GetSystemMetrics(VirtualScreenWidth), top + GetSystemMetrics(VirtualScreenHeight));
        if (!TryReadMonitor(monitor, out var bounds, out var scale) || !desktop.IsValid || !desktop.Contains(bounds))
            throw new RejectedRequest("Windows could not confirm the active monitor. Capture again.");
        return new(monitor, bounds, desktop, (scale ?? 100) * 96 / 100);
    }

    internal static DesktopDisplayGeometry Read(nint surface)
    {
        var origin = new NativePoint();
        if (!AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), new nint(-4)) ||
            !GetWindowRect(surface, out var window) || !GetClientRect(surface, out var area) ||
            !ClientToScreen(surface, ref origin) || GetDpiForWindow(surface) is not (> 0 and var windowDpi))
            throw new RejectedRequest("Windows could not confirm the physical client geometry. Observe again.");

        var client = new DesktopPixelBounds(origin.X, origin.Y, origin.X + area.Right - area.Left, origin.Y + area.Bottom - area.Top);
        int left = GetSystemMetrics(VirtualScreenLeft);
        int top = GetSystemMetrics(VirtualScreenTop);
        var desktop = new DesktopPixelBounds(left, top, left + GetSystemMetrics(VirtualScreenWidth), top + GetSystemMetrics(VirtualScreenHeight));
        nint monitor = MonitorFromWindow(surface, MonitorDefaultToNearest);
        if (!window.Bounds.IsValid || !client.IsValid || !desktop.IsValid ||
            !TryReadMonitor(monitor, out var monitorBounds, out int? scale) || !desktop.Contains(monitorBounds))
            throw new RejectedRequest("Windows could not confirm the display geometry. Observe again.");

        var (count, topology) = monitorBounds.Contains(client) ? (1, "") : ReadIntersectingMonitors(client);
        return new(window.Bounds, client, ReadLogicalClient(surface, client), (int)windowDpi, monitor,
            monitorBounds, scale, desktop, count, topology);
    }

    internal bool Matches(UiCaptureGeometry capture) =>
        capture.ClientX == Client.Left && capture.ClientY == Client.Top &&
        capture.Width == Client.Width && capture.Height == Client.Height &&
        capture.Window.Dpi == WindowDpi && capture.MonitorHandle == MonitorHandle.ToInt64() &&
        new DesktopPixelBounds(capture.MonitorLeft, capture.MonitorTop, capture.MonitorRight, capture.MonitorBottom) == Monitor;

    internal object Describe(FrameTransform transform) => new
    {
        units = "physicalPixels",
        physicalWindow = Window,
        physicalClient = Client,
        logicalClient = LogicalClient,
        windowDpi = WindowDpi,
        monitor = new
        {
            id = HashCode.Combine(MonitorHandle).ToString("X8", CultureInfo.InvariantCulture),
            bounds = Monitor,
            scalePercent = MonitorScalePercent,
            estimatedEffectiveDpi = MonitorScalePercent * 0.96
        },
        virtualDesktop = VirtualDesktop,
        intersectingMonitors = IntersectingMonitors,
        imageToClientScale = new { x = (double)Client.Width / transform.ImageWidth, y = (double)Client.Height / transform.ImageHeight }
    };

    internal static bool IsDisplayedPoint(int x, int y) => MonitorFromPoint(new NativePoint { X = x, Y = y }, 0) != 0;

    private static DesktopPixelBounds? ReadLogicalClient(nint surface, DesktopPixelBounds client)
    {
        var start = new NativePoint { X = client.Left, Y = client.Top };
        var end = new NativePoint { X = client.Right, Y = client.Bottom };
        if (!PhysicalToLogicalPointForPerMonitorDPI(surface, ref start) ||
            !PhysicalToLogicalPointForPerMonitorDPI(surface, ref end))
            return null;
        var logical = new DesktopPixelBounds(start.X, start.Y, end.X, end.Y);
        return logical.IsValid ? logical : null;
    }

    private static (int Count, string Topology) ReadIntersectingMonitors(DesktopPixelBounds client)
    {
        var clip = new NativeRect { Left = client.Left, Top = client.Top, Right = client.Right, Bottom = client.Bottom };
        var members = new List<string>();
        bool complete = EnumDisplayMonitors(0, ref clip, (handle, _, _, _) =>
        {
            if (members.Count == MaxIntersectingMonitors || !TryReadMonitor(handle, out var bounds, out int? scale))
                return false;
            members.Add(string.Create(CultureInfo.InvariantCulture,
                $"{handle.ToInt64()},{bounds.Left},{bounds.Top},{bounds.Right},{bounds.Bottom},{scale}"));
            return true;
        }, 0);
        if (!complete || members.Count == 0)
            throw new RejectedRequest("Windows could not confirm the displays intersecting this client area. Observe again.");
        members.Sort(StringComparer.Ordinal);
        return (members.Count, string.Join('|', members));
    }

    private static bool TryReadMonitor(nint monitor, out DesktopPixelBounds bounds, out int? scale)
    {
        var info = new NativeMonitorInfo { Size = Marshal.SizeOf<NativeMonitorInfo>() };
        bounds = default;
        scale = null;
        if (monitor == 0 || !GetMonitorInfoW(monitor, ref info)) return false;
        bounds = info.Monitor.Bounds;
        if (GetScaleFactorForMonitor(monitor, out int percent) == 0 && percent is >= 100 and <= 500)
            scale = percent;
        return bounds.IsValid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly DesktopPixelBounds Bounds => new(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo
    {
        public int Size;
        public NativeRect Monitor, Work;
        public uint Flags;
    }

    private delegate bool MonitorCallback(nint monitor, nint dc, nint bounds, nint data);

    [DllImport("user32", ExactSpelling = true)] private static extern nint GetThreadDpiAwarenessContext();
    [DllImport("user32", ExactSpelling = true)] private static extern bool AreDpiAwarenessContextsEqual(nint first, nint second);
    [DllImport("user32", ExactSpelling = true)] private static extern bool GetWindowRect(nint hwnd, out NativeRect area);
    [DllImport("user32", ExactSpelling = true)] private static extern bool GetClientRect(nint hwnd, out NativeRect area);
    [DllImport("user32", ExactSpelling = true)] private static extern bool ClientToScreen(nint hwnd, ref NativePoint point);
    [DllImport("user32", ExactSpelling = true)] private static extern bool PhysicalToLogicalPointForPerMonitorDPI(nint hwnd, ref NativePoint point);
    [DllImport("user32", ExactSpelling = true)] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32", ExactSpelling = true)] private static extern int GetSystemMetrics(int index);
    [DllImport("user32", ExactSpelling = true)] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32", ExactSpelling = true)] private static extern nint GetForegroundWindow();
    [DllImport("user32", ExactSpelling = true)] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32", ExactSpelling = true)] private static extern nint MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("user32", ExactSpelling = true)] private static extern bool GetMonitorInfoW(nint monitor, ref NativeMonitorInfo info);
    [DllImport("user32", ExactSpelling = true)] private static extern bool EnumDisplayMonitors(nint dc, ref NativeRect clip, MonitorCallback callback, nint data);
    [DllImport("shcore", ExactSpelling = true)] private static extern int GetScaleFactorForMonitor(nint monitor, out int scale);
}
