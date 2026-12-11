using System.Runtime.InteropServices;
using System.Security.Cryptography;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal static class DesktopMonitorCapture
{
    internal sealed record Layer(nint Handle, uint Process, DesktopPixelBounds Bounds);
    internal sealed record PrimaryWindow(DesktopTarget Target, DesktopTarget.Geometry Geometry, UiCaptureGeometry CaptureGeometry,
        long Generation, string PixelHash);
    internal sealed record Frame(DesktopDisplayGeometry.MonitorGeometry Monitor, IReadOnlyList<Layer> Layers,
        AgentPng Png, PrimaryWindow? Foreground, int VisibleApps);

    internal static Frame Capture(DesktopWindowNavigation navigation, Func<string, bool> sensitive, CancellationToken token)
    {
        using var dpi = new ThreadDpiScope();
        var monitor = DesktopDisplayGeometry.ReadActiveMonitor();
        var bounds = monitor.Bounds;
        if (bounds.Width > GraphicalWindows.MaxRawWidth || bounds.Height > GraphicalWindows.MaxRawHeight)
            throw new RejectedRequest("The active monitor exceeds the 3840 × 2160 capture limit.");

        var layers = ReadLayers(bounds, token);
        var candidates = navigation.ListCaptureCandidates(token).ToDictionary(w => w.Handle);
        var allowed = layers.Select((layer, index) => (layer, index))
            .Where(item => candidates.ContainsKey(item.layer.Handle) &&
                !layers.Take(item.index).Any(top => top.Bounds.Contains(Clip(item.layer.Bounds, bounds))))
            .Take(4).Select(item => item.layer.Handle).ToHashSet();
        int visible = 0;
        PrimaryWindow? foreground = null;
        byte[] canvas = new byte[checked(bounds.Width * bounds.Height * 4)];
        try
        {
            Array.Fill<byte>(canvas, 38);
            // Paint in reverse z-order. An unreviewable window masks any eligible pixels beneath it.
            foreach (var layer in layers.Reverse())
            {
                token.ThrowIfCancellationRequested();
                Paint(canvas, bounds, layer.Bounds, null);
                if (!allowed.Contains(layer.Handle)) continue;
                var candidate = candidates[layer.Handle];
                try
                {
                    if (sensitive(candidate.Title) || InteractiveActionSafety.IsProtectedSurface(candidate.Title) ||
                        sensitive(candidate.Application) || InteractiveActionSafety.IsProtectedSurface(candidate.Application))
                        continue;
                    var target = navigation.BindCaptureCandidate(candidate, token);
                    var geometry = target.Require();
                    if (!target.IsOrdinarySurface(geometry)) continue;
                    var pixels = target.CaptureMasked(token, sensitive);
                    try
                    {
                        if (target.Require() != geometry || pixels.Geometry is not { } actual ||
                            geometry.Coordinates?.Client is not { } client || !layer.Bounds.Contains(client))
                            continue;
                        Paint(canvas, bounds, client, pixels.Bgr32);
                        visible++;
                        if (DesktopTarget.IsForegroundSurface(candidate))
                            foreground = new(target, geometry, actual, target.Generation,
                                Convert.ToHexString(SHA256.HashData(pixels.Bgr32)));
                    }
                    finally { Array.Clear(pixels.Bgr32); }
                }
                catch (Exception ex) when (ex is RejectedRequest or InvalidOperationException or COMException or
                    System.Windows.Automation.ElementNotAvailableException or System.IO.IOException)
                {
                    // A failed privacy scan, unavailable HWND or failed capture leaves the layer masked.
                }
            }

            var png = VisionImageEncoder.EncodeMaskedMonitor(new(bounds.Width, bounds.Height, monitor.Dpi, canvas), token);
            EnsureCurrent(monitor, layers, token);
            return new(monitor, layers, png, foreground, visible);
        }
        finally { Array.Clear(canvas); }
    }

    internal static void EnsureCurrent(DesktopDisplayGeometry.MonitorGeometry monitor, IReadOnlyList<Layer> layers, CancellationToken token)
    {
        if (DesktopDisplayGeometry.ReadActiveMonitor() != monitor || !ReadLayers(monitor.Bounds, token).SequenceEqual(layers))
            throw new RejectedRequest("The active monitor or visible windows changed. Capture again.", FailureKind.DesktopFocusChanged);
    }

    internal static FrameTransform Transform(DesktopDisplayGeometry.MonitorGeometry monitor, int width, int height, long generation) =>
        new(width, height, monitor.Bounds.Width, monitor.Bounds.Height, monitor.Bounds.Left, monitor.Bounds.Top, (uint)monitor.Dpi,
            monitor.Handle, monitor.Bounds.Left, monitor.Bounds.Top, monitor.Bounds.Right, monitor.Bounds.Bottom, generation);

    internal static void Paint(byte[] canvas, DesktopPixelBounds monitor, DesktopPixelBounds area, byte[]? source)
    {
        int left = Math.Max(monitor.Left, area.Left), top = Math.Max(monitor.Top, area.Top);
        int right = Math.Min(monitor.Right, area.Right), bottom = Math.Min(monitor.Bottom, area.Bottom);
        if (left >= right || top >= bottom) return;

        int bytes = (right - left) * 4;
        for (int y = top; y < bottom; y++)
        {
            int dest = ((y - monitor.Top) * monitor.Width + left - monitor.Left) * 4;
            if (source == null)
                canvas.AsSpan(dest, bytes).Fill(38);
            else
                source.AsSpan(((y - area.Top) * area.Width + left - area.Left) * 4, bytes)
                    .CopyTo(canvas.AsSpan(dest, bytes));
        }
    }

    private static DesktopPixelBounds Clip(DesktopPixelBounds first, DesktopPixelBounds second) => new(
        Math.Max(first.Left, second.Left), Math.Max(first.Top, second.Top),
        Math.Min(first.Right, second.Right), Math.Min(first.Bottom, second.Bottom));

    private static IReadOnlyList<Layer> ReadLayers(DesktopPixelBounds bounds, CancellationToken token)
    {
        var layers = new List<Layer>();
        int visited = 0;
        bool complete = EnumWindows((window, _) =>
        {
            if (++visited > 1024 || token.IsCancellationRequested) return false;
            if (!IsWindowVisible(window) || IsIconic(window) ||
                DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;
            if (!GetWindowRect(window, out var rectangle)) return true;
            var area = new DesktopPixelBounds(rectangle.Left, rectangle.Top, rectangle.Right, rectangle.Bottom);
            if (!area.IsValid || area.Left >= bounds.Right || area.Right <= bounds.Left ||
                area.Top >= bounds.Bottom || area.Bottom <= bounds.Top)
                return true;
            GetWindowThreadProcessId(window, out uint pid);
            if (pid == (uint)Environment.ProcessId && DesktopTarget.IsOwnCompanionOverlay(window))
                return true;
            layers.Add(new(window, pid, area));
            return true;
        }, 0);
        token.ThrowIfCancellationRequested();
        if (!complete) throw new RejectedRequest("The visible window stack could not be confirmed.");
        return layers.AsReadOnly();
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool EnumProc(nint window, nint data);

    [DllImport("user32")] private static extern bool EnumWindows(EnumProc callback, nint data);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern bool IsIconic(nint window);
    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
}
