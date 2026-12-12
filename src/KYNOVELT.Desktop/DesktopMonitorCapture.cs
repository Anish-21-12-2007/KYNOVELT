using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal static class DesktopMonitorCapture
{
    internal sealed record Layer(nint Handle, uint Process, DesktopPixelBounds Bounds, bool Passive = false);
    internal sealed record PrimaryWindow(DesktopTarget Target, DesktopTarget.Geometry Geometry, UiCaptureGeometry CaptureGeometry,
        long Generation, string PixelHash);
    internal sealed record Frame(DesktopDisplayGeometry.MonitorGeometry Monitor, IReadOnlyList<Layer> Layers,
        AgentPng Png, PrimaryWindow? Foreground, IReadOnlyList<PrimaryWindow> Windows, bool NonBlank)
    {
        internal int VisibleApps => Windows.Count;

        internal PrimaryWindow? WindowAt(int x, int y)
        {
            var layer = Layers.FirstOrDefault(layer => !layer.Passive &&
                x >= layer.Bounds.Left && x < layer.Bounds.Right && y >= layer.Bounds.Top && y < layer.Bounds.Bottom);
            return layer == null ? null : Windows.FirstOrDefault(window => window.Target.Identity.Handle == layer.Handle &&
                window.Geometry.Coordinates?.Client is { } client &&
                x >= client.Left && x < client.Right && y >= client.Top && y < client.Bottom);
        }
    }

    internal static bool RequestsSave(string instruction)
    {
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        return !Regex.IsMatch(instruction, @"\b(?:never|not|don['’]?t|without|no|avoid)\b", options) &&
            Regex.IsMatch(instruction, @"(?:^|[,.;]\s*|\b(?:and|then)\s+)(?:(?:please|can you|could you)\s+)*(?:take|save|capture)\s+(?:(?:a|the|my|this|one|another|full|screen|desktop|monitor|of|current)[ -]+){0,5}screen[ -]?shot\b", options);
    }

    internal static string SaveScreenshot(AgentPng png, string pictures, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(pictures)) throw new IOException("Pictures is unavailable.");
        var directory = Directory.CreateDirectory(Path.Combine(pictures, "KYNOVELT Screenshots"));
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Screenshot folder redirects to another location.");
        string name = $"Screenshot-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.png";
        string path = Path.Combine(directory.FullName, name);
        var bytes = png.CopyBytes();
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            file.Write(bytes);
            file.Flush(true);
            file.Position = 0;
            if (Convert.ToHexString(SHA256.HashData(file)) != png.Sha256)
                throw new IOException("Screenshot verification failed.");
            return Path.Combine(directory.Name, name);
        }
        finally { Array.Clear(bytes); }
    }

    internal static Frame Capture(DesktopWindowNavigation navigation, Func<string, bool> sensitive, CancellationToken token)
    {
        using var dpi = new ThreadDpiScope();
        var monitor = DesktopDisplayGeometry.ReadActiveMonitor();
        var bounds = monitor.Bounds;
        if (bounds.Width > GraphicalWindows.MaxRawWidth || bounds.Height > GraphicalWindows.MaxRawHeight)
            throw new RejectedRequest("The active monitor exceeds the 3840 × 2160 capture limit.");

        var layers = ReadLayers(bounds, token);
        var candidates = navigation.ListCaptureCandidates(token).ToDictionary(w => w.Handle);
        var prepared = new Dictionary<nint, (DesktopTarget Target, DesktopTarget.Geometry State, DesktopTarget.MonitorRegions Regions)>();
        for (int i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            if (layer.Passive || !candidates.TryGetValue(layer.Handle, out var candidate) ||
                layers.Take(i).Any(top => !top.Passive && top.Bounds.Contains(Clip(layer.Bounds, bounds))) ||
                sensitive(candidate.Title) || InteractiveActionSafety.IsProtectedSurface(candidate.Title) ||
                sensitive(candidate.Application) || InteractiveActionSafety.IsProtectedSurface(candidate.Application))
                continue;
            try
            {
                var target = navigation.BindCaptureCandidate(candidate, token);
                var state = target.Require();
                if (target.IsOrdinarySurface(state) && state.Coordinates?.Client is { } client && layer.Bounds.Contains(client)
                    && Clip(client, bounds).IsValid)
                    prepared[layer.Handle] = (target, state, target.ScanMonitorRegions(bounds, token, sensitive));
            }
            catch (Exception ex) when (Unavailable(ex)) { /* Leave this layer masked. */ }
        }

        var visible = new List<PrimaryWindow>();
        PrimaryWindow? foreground = null;
        var geometry = Describe(monitor);
        EnsureCurrent(monitor, layers, token);
        // One physical screen-DC read keeps accelerated and overlapping surfaces in the same frame.
        // Only verified client regions are copied out of this short-lived raw buffer.
        var raw = GraphicalWindows.CaptureClient(() => geometry, token, composited: true).Bgr32;
        byte[] canvas = new byte[raw.Length];
        try
        {
            EnsureCurrent(monitor, layers, token);
            Array.Fill<byte>(canvas, 38);
            foreach (var layer in layers.Reverse())
            {
                token.ThrowIfCancellationRequested();
                if (layer.Passive) continue;
                Paint(canvas, bounds, layer.Bounds, null);
                if (!prepared.TryGetValue(layer.Handle, out var entry)) continue;
                var (target, state, before) = entry;
                var client = Clip(state.Coordinates!.Client, bounds);
                try
                {
                    var after = target.ScanMonitorRegions(bounds, token, sensitive);
                    if (target.Require() != state || after.Geometry != before.Geometry ||
                        !after.Masks.SequenceEqual(before.Masks)) continue;
                    if (after.Geometry.ClientX != client.Left || after.Geometry.ClientY != client.Top ||
                        after.Geometry.Width != client.Width || after.Geometry.Height != client.Height) continue;
                    var pixels = new byte[checked(client.Width * client.Height * 4)];
                    try
                    {
                        Paint(pixels, client, bounds, raw);
                        DesktopTarget.ApplyMasks(pixels, client.Width, after.Masks, token);
                        if (!GraphicalWindows.HasColorVariation(pixels)) continue;
                        Paint(canvas, bounds, client, pixels);
                        var observed = new PrimaryWindow(target, state, after.Geometry, target.Generation,
                            Convert.ToHexString(SHA256.HashData(pixels)));
                        visible.Add(observed);
                        if (DesktopTarget.IsForegroundSurface(candidates[layer.Handle])) foreground = observed;
                    }
                    finally { Array.Clear(pixels); }
                }
                catch (Exception ex) when (Unavailable(ex)) { /* Keep only this layer masked. */ }
            }
            bool nonBlank = visible.Count > 0 && GraphicalWindows.HasColorVariation(canvas);
            var png = VisionImageEncoder.EncodeMaskedMonitor(new(bounds.Width, bounds.Height, monitor.Dpi, canvas), token);
            EnsureCurrent(monitor, layers, token);
            return new(monitor, layers, png, foreground, visible.AsReadOnly(), nonBlank);
        }
        finally { Array.Clear(raw); Array.Clear(canvas); }

        static bool Unavailable(Exception ex) => ex is RejectedRequest or InvalidOperationException or COMException or
            System.Windows.Automation.ElementNotAvailableException or IOException;
    }

    internal static UiCaptureGeometry Describe(DesktopDisplayGeometry.MonitorGeometry monitor)
    {
        var bounds = monitor.Bounds;
        var display = new UiWindow(0, 0, default, "", "", "Active Windows monitor", "", monitor.Dpi, "", "", false);
        return new(display, bounds.Left, bounds.Top, bounds.Width, bounds.Height, monitor.Handle,
            bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
    }

    internal static void EnsureCurrent(DesktopDisplayGeometry.MonitorGeometry monitor, IReadOnlyList<Layer> layers, CancellationToken token)
    {
        if (DesktopDisplayGeometry.ReadActiveMonitor() != monitor ||
            !ReadLayers(monitor.Bounds, token).Where(layer => !layer.Passive).SequenceEqual(layers.Where(layer => !layer.Passive)))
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

    internal static bool IsPassiveOverlay(int style, bool hasLayeredAttributes, byte alpha, uint attributes)
    {
        const int layered = 0x80000, clickThrough = 0x20, noActivate = 0x08000000;
        const uint alphaFlag = 2;
        return (style & clickThrough) != 0 && (style & (layered | noActivate)) != 0 ||
            (style & layered) != 0 && hasLayeredAttributes && (attributes & alphaFlag) != 0 && alpha == 0;
    }

    private static bool IsGameOverlay(uint pid, int style)
    {
        // A normal interactive NVIDIA or Xbox settings window is still a content surface.
        if ((style & 0x08000000) == 0) return false;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            return process.ProcessName is "NVIDIA Overlay" or "NVIDIA Share" or "GameBar" or "GameBarFTServer" or "GameBarWidget";
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    internal static void ExcludeCompanionFromCapture(nint window) => SetWindowDisplayAffinity(window, 0x11);

    private static IReadOnlyList<Layer> ReadLayers(DesktopPixelBounds bounds, CancellationToken token)
    {
        var layers = new List<Layer>();
        int visited = 0;
        bool complete = EnumWindows((window, state) =>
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
            bool companion = pid == (uint)Environment.ProcessId && DesktopTarget.IsOwnCompanionOverlay(window);
            if (companion && GetWindowDisplayAffinity(window, out uint affinity) && affinity == 0x11)
                return true;
            int style = GetWindowLongW(window, -20);
            bool hasLayeredAttributes = GetLayeredWindowAttributes(window, out _, out byte alpha, out uint attributes);
            layers.Add(new(window, pid, area, companion || IsPassiveOverlay(style, hasLayeredAttributes, alpha, attributes) ||
                IsGameOverlay(pid, style)));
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
    [DllImport("user32")] private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32")] private static extern bool GetLayeredWindowAttributes(nint window, out uint key, out byte alpha, out uint flags);
    [DllImport("user32")] private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("user32")] private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
}
