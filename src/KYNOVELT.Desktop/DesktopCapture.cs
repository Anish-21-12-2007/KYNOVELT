using System.Diagnostics;
using System.Windows.Automation;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class DesktopTarget
{
    internal UiCaptureGeometry VisualGeometry() => DescribeVisualGeometry().Capture;

    private (UiCaptureGeometry Capture, DesktopDisplayGeometry Display) DescribeVisualGeometry()
    {
        using var dpiScope = new ThreadDpiScope();
        var g = Require();
        nint surface = g.ActivePopupHandle != 0 ? g.ActivePopupHandle : Identity.Handle;
        var display = g.Coordinates!;
        var capture = GraphicalWindows.DescribeClient(new UiWindow(surface, Identity.Pid, Identity.Started, Identity.Image,
            Id, Identity.Application, Class(surface), display.WindowDpi,
            $"{g.Left},{g.Top},{g.Right},{g.Bottom} · {g.Document}", g.Monitor.ToString(), false));
        if (!display.Matches(capture))
            throw new RejectedRequest("Window or display geometry changed during capture. Observe again.");
        return (capture, display);
    }

    internal UiPixels CaptureMasked(CancellationToken token) => CaptureMasked(token, sensitiveLabel: null);

    internal UiPixels CaptureMasked(CancellationToken token, Func<string, bool>? sensitiveLabel)
    {
        using var dpiScope = new ThreadDpiScope();
        // Raw UIA can temporarily include an HWND from a disappearing surface. A fresh
        // attempt must pass the complete ownership and masking checks before pixels leave here.
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return CaptureValidatedFrame(token, sensitiveLabel); }
            catch (UnboundCaptureControl) when (attempt == 0)
            {
                if (token.WaitHandle.WaitOne(120)) token.ThrowIfCancellationRequested();
            }
            catch (UnboundCaptureControl)
            {
                throw new RejectedRequest("Windows could not confirm this control is safe to capture.");
            }
        }
    }

    private sealed class UnboundCaptureControl : Exception;

    internal sealed record MonitorRegions(UiCaptureGeometry Geometry, List<(int Left, int Top, int Right, int Bottom)> Masks);

    internal MonitorRegions ScanMonitorRegions(DesktopPixelBounds monitor, CancellationToken token, Func<string, bool> sensitive)
    {
        var geometry = VisualGeometry();
        try
        {
            var masks = CaptureMasks(geometry, token, sensitive, monitor: true);
            return ClipMonitorRegions(geometry, masks, monitor);
        }
        catch (UnboundCaptureControl)
        {
            throw new RejectedRequest("Windows could not confirm the monitor region ownership.");
        }
    }

    internal static MonitorRegions ClipMonitorRegions(UiCaptureGeometry geometry,
        List<(int Left, int Top, int Right, int Bottom)> masks, DesktopPixelBounds monitor)
    {
        int x = Math.Max(0, monitor.Left - geometry.ClientX), y = Math.Max(0, monitor.Top - geometry.ClientY);
        int w = Math.Min(geometry.Width, monitor.Right - geometry.ClientX) - x;
        int h = Math.Min(geometry.Height, monitor.Bottom - geometry.ClientY) - y;
        if (w <= 0 || h <= 0) throw new RejectedRequest("The client moved off this monitor.");
        var clipped = geometry with { ClientX = geometry.ClientX + x, ClientY = geometry.ClientY + y, Width = w, Height = h };
        return new(clipped, masks.Where(m => m.Right > x && m.Bottom > y && m.Left < x + w && m.Top < y + h)
            .Select(m => (Math.Max(0, m.Left - x), Math.Max(0, m.Top - y),
                Math.Min(w, m.Right - x), Math.Min(h, m.Bottom - y))).ToList());
    }

    internal UiPixels RecaptureMonitorRegion(DesktopPixelBounds monitor, CancellationToken token, Func<string, bool> sensitive)
    {
        var before = ScanMonitorRegions(monitor, token, sensitive);
        var pixels = GraphicalWindows.CaptureClient(() => before.Geometry, token, composited: true);
        try
        {
            var after = ScanMonitorRegions(monitor, token, sensitive);
            if (after.Geometry != before.Geometry || !after.Masks.SequenceEqual(before.Masks))
                throw new RejectedRequest("The protected regions changed. Capture again.", FailureKind.DesktopFocusChanged);
            ApplyMasks(pixels.Bgr32, pixels.Width, after.Masks, token);
            return pixels;
        }
        catch { Array.Clear(pixels.Bgr32); throw; }
    }

    internal static void ApplyMasks(byte[] pixels, int width,
        List<(int Left, int Top, int Right, int Bottom)> masks, CancellationToken token)
    {
        foreach (var (left, top, right, bottom) in masks)
        {
            for (int y = top; y < bottom; y++)
            {
                token.ThrowIfCancellationRequested();
                pixels.AsSpan((y * width + left) * 4, (right - left) * 4).Fill(78);
            }
        }
    }

    private UiPixels CaptureValidatedFrame(CancellationToken token, Func<string, bool>? sensitiveLabel)
    {
        var (geometry, display) = DescribeVisualGeometry();
        var masks = CaptureMasks(geometry, token, sensitiveLabel, monitor: false);
        var pixels = GraphicalWindows.CaptureClient(() =>
        {
            var (current, currentDisplay) = DescribeVisualGeometry();
            if (currentDisplay != display)
                throw new RejectedRequest("Display geometry changed during capture. Observe again.");
            return current;
        }, token);
        try
        {
            if (pixels.Geometry != geometry || !CaptureMasks(geometry, token, sensitiveLabel, monitor: false).SequenceEqual(masks) ||
                Require().Coordinates != display)
                throw new RejectedRequest("The protected regions changed during capture.");
            ApplyMasks(pixels.Bgr32, pixels.Width, masks, token);
            return pixels;
        }
        catch { Array.Clear(pixels.Bgr32); throw; }
    }

    private List<(int Left, int Top, int Right, int Bottom)> CaptureMasks(
        UiCaptureGeometry g, CancellationToken token, Func<string, bool>? sensitiveLabel, bool monitor)
    {
        using var dpiScope = new ThreadDpiScope();
        var masks = new List<(int, int, int, int)>();
        var watch = Stopwatch.StartNew();
        var walker = TreeWalker.RawViewWalker;
        nint surfaceRoot = (nint)g.Window.Handle;
        nint activePopup = surfaceRoot != Identity.Handle ? surfaceRoot : 0;
        if (sensitiveLabel != null && !IsOrdinarySurface(Require()))
            throw new RejectedRequest("This window is outside automatic image sharing.", FailureKind.ScopeOrPermission);
        int visited = 0;
        Visit(AutomationElement.FromHandle(surfaceRoot), 0);
        return masks;

        bool IsReadOnlyBrowserDocument(AutomationElement element) =>
            DesktopCoordinateInput.IsSupportedBrowser(this) &&
            element.TryGetCurrentPattern(TextPattern.Pattern, out object pattern) &&
            ((TextPattern)pattern).DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is true;

        void Visit(AutomationElement element, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (++visited > 512 || depth > 18 || watch.ElapsedMilliseconds > 1800)
                throw new RejectedRequest("The complete window privacy scan exceeded its limit.");
            var info = element.Current;
            if (info.IsOffscreen && depth != 0) return;
            if (info.ProcessId != Identity.Pid && (Identity.HostPid == 0 || info.ProcessId != Identity.HostPid))
                throw new RejectedRequest("Capture is unavailable for protected or foreign-process surfaces.");
            if (depth != 0 && info.ControlType == ControlType.Window && activePopup == 0 && !IsContentDialogElement(info))
                throw new RejectedRequest("Capture is unavailable for embedded dialog surfaces.");
            nint child = (nint)(uint)info.NativeWindowHandle;
            if (child != 0 && !BelongsToSurface(child, surfaceRoot, activePopup))
                throw new UnboundCaptureControl();

            bool isPasswordEdit = child != 0 && Class(child).Equals("Edit", StringComparison.OrdinalIgnoreCase) &&
                (GetWindowLongW(child, -16) & 0x20) != 0;
            bool credential = info.IsPassword || isPasswordEdit || IsCredentialControl(info, _ => false);
            bool protectedRegion = sensitiveLabel != null && (credential ||
                InteractiveActionSafety.IsProtectedSurface(info.Name) ||
                (!string.IsNullOrEmpty(info.Name) && sensitiveLabel(info.Name)));
            if (!monitor && protectedRegion)
                throw new RejectedRequest("Automatic screenshot sharing is disabled for protected windows.", FailureKind.ScopeOrPermission);

            // Chromium exposes the entire picker/page as a Document. Mask the actual
            // input fields and protected descendants, not their read-only container.
            bool browserPage = monitor && info.ControlType == ControlType.Document &&
                DesktopCoordinateInput.UsesChromiumControls(this);
            bool isStrictEditable = credential || protectedRegion ||
                info.ControlType == ControlType.Edit ||
                info.ControlType == ControlType.Document && !browserPage && !IsReadOnlyBrowserDocument(element);
            bool hasValuePattern = !browserPage && !isStrictEditable && element.TryGetCurrentPattern(ValuePattern.Pattern, out _);

            if (isStrictEditable || hasValuePattern)
            {
                var b = info.BoundingRectangle;
                bool finite = double.IsFinite(b.Left) && double.IsFinite(b.Top) &&
                    double.IsFinite(b.Right) && double.IsFinite(b.Bottom) &&
                    double.IsFinite(b.Width) && double.IsFinite(b.Height);

                if (b.IsEmpty || !finite)
                {
                    if (isStrictEditable || !b.IsEmpty)
                        throw new RejectedRequest("An editable region cannot be reliably masked.");
                }
                else if (b.Width > 0 && b.Height > 0 &&
                    b.Right > g.ClientX && b.Left < g.ClientX + g.Width &&
                    b.Bottom > g.ClientY && b.Top < g.ClientY + g.Height)
                {
                    int left = (int)Math.Clamp(Math.Floor(b.Left - g.ClientX) - 2, 0, g.Width);
                    int top = (int)Math.Clamp(Math.Floor(b.Top - g.ClientY) - 2, 0, g.Height);
                    int right = (int)Math.Clamp(Math.Ceiling(b.Right - g.ClientX) + 2, 0, g.Width);
                    int bottom = (int)Math.Clamp(Math.Ceiling(b.Bottom - g.ClientY) + 2, 0, g.Height);
                    if (right <= left || bottom <= top)
                        throw new RejectedRequest("An editable region cannot be reliably masked.");
                    masks.Add((left, top, right, bottom));
                }
            }

            for (var childElement = walker.GetFirstChild(element); childElement != null; childElement = walker.GetNextSibling(childElement))
                Visit(childElement, depth + 1);
        }
    }
}
