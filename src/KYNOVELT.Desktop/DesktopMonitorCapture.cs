using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal static class DesktopMonitorCapture
{
    internal sealed record Layer(nint Handle, uint Process, DesktopPixelBounds Bounds, bool Passive = false, bool Protected = false);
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
            return layer == null || layer.Protected ? null : Windows.FirstOrDefault(window => window.Target.Identity.Handle == layer.Handle &&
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

    internal static string SaveScreenshot(AgentPng png, string pictures, CancellationToken token) =>
        SaveScreenshot(png.CopyBytes(), pictures, token);

    internal static string SaveScreenshot(byte[] bytes, string pictures, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(pictures)) throw new IOException("Pictures is unavailable.");
        var directory = Directory.CreateDirectory(Path.Combine(pictures, "KYNOVELT Screenshots"));
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Screenshot folder redirects to another location.");
        string stem = $"KYNOVELT-{DateTime.Now:yyyyMMdd-HHmmss}";
        string name = stem + ".png";
        string path = Path.Combine(directory.FullName, name);
        if (File.Exists(path))
        {
            name = $"{stem}-{Guid.NewGuid():N}.png";
            path = Path.Combine(directory.FullName, name);
        }
        var digest = SHA256.HashData(bytes);
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            file.Write(bytes);
            file.Flush(true);
            file.Position = 0;
            if (!SHA256.HashData(file).AsSpan().SequenceEqual(digest))
                throw new IOException("Screenshot verification failed.");
            return Path.Combine(directory.Name, name);
        }
        finally { Array.Clear(bytes); }
    }

    internal static Frame Capture(DesktopWindowNavigation navigation, Func<string, bool> sensitive, CancellationToken token, Action<UiPixels>? saveSource = null)
    {
        using var dpi = new ThreadDpiScope();
        var monitor = DesktopDisplayGeometry.ReadActiveMonitor();
        var bounds = monitor.Bounds;
        if (bounds.Width > GraphicalWindows.MaxRawWidth || bounds.Height > GraphicalWindows.MaxRawHeight)
            throw new RejectedRequest("The active monitor exceeds the 3840 × 2160 capture limit.");

        // Visibility is independent of the set of windows that can receive input.
        // Pin the monitor, not the foreground HWND. A focus transition is normal here.
        var before = ReadLayers(bounds, sensitive, token);
        var geometry = Describe(monitor);
        var raw = GraphicalWindows.CaptureClient(() => geometry, token, composited: true).Bgr32;
        try
        {
            var layers = ReadLayers(bounds, sensitive, token);
            if (DesktopDisplayGeometry.ReadMonitor(monitor.Handle) != monitor)
                throw new RejectedRequest("Display geometry changed during capture. Capture again.");
            MaskProtected(raw, bounds, before);
            MaskProtected(raw, bounds, layers);
            bool nonBlank = GraphicalWindows.HasColorVariation(raw);
            var png = VisionImageEncoder.EncodeMaskedMonitor(new(bounds.Width, bounds.Height, monitor.Dpi, raw), token);

            // Optional input bindings must never decide whether a screenshot can be shared.
            var visible = new List<PrimaryWindow>();
            PrimaryWindow? foreground = null;
            var candidates = navigation.ListCaptureCandidates(token).ToDictionary(w => w.Handle);
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (layer.Passive || layer.Protected || !candidates.TryGetValue(layer.Handle, out var candidate) ||
                    layers.Take(i).Any(top => !top.Passive && top.Bounds.Contains(Clip(layer.Bounds, bounds)))) continue;
                try
                {
                    var target = navigation.BindCaptureCandidate(candidate, token);
                    var state = target.Require();
                    if (!target.IsOrdinarySurface(state) || state.Coordinates?.Client is not { } area) continue;
                    var client = Clip(area, bounds);
                    if (!client.IsValid) continue;
                    var region = DesktopTarget.ClipMonitorRegions(target.VisualGeometry(), [], bounds).Geometry;
                    if (region.ClientX != client.Left || region.ClientY != client.Top ||
                        region.Width != client.Width || region.Height != client.Height) continue;
                    var pixels = new byte[checked(client.Width * client.Height * 4)];
                    try
                    {
                        Paint(pixels, client, bounds, raw);
                        var observed = new PrimaryWindow(target, state, region, target.Generation,
                            Convert.ToHexString(SHA256.HashData(pixels)));
                        visible.Add(observed);
                        if (DesktopTarget.IsForegroundSurface(candidate)) foreground = observed;
                    }
                    finally { Array.Clear(pixels); }
                }
                catch (Exception ex) when (ex is RejectedRequest or InvalidOperationException or COMException or IOException or
                    System.Windows.Automation.ElementNotAvailableException) { /* The window is visible but cannot receive input. */ }
            }
            saveSource?.Invoke(new(bounds.Width, bounds.Height, monitor.Dpi, raw));
            return new(monitor, layers, png, foreground, visible.AsReadOnly(), nonBlank);
        }
        finally { Array.Clear(raw); }
    }

    internal static void MaskProtected(byte[] pixels, DesktopPixelBounds bounds, IReadOnlyList<Layer> layers)
    {
        for (int i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            if (!layer.Protected) continue;
            var region = Clip(layer.Bounds, bounds);
            if (!layers.Take(i).Any(top => !top.Passive && top.Bounds.Contains(region)))
                Paint(pixels, bounds, region, null);
        }
    }

    internal static UiCaptureGeometry Describe(DesktopDisplayGeometry.MonitorGeometry monitor)
    {
        var bounds = monitor.Bounds;
        var display = new UiWindow(0, 0, default, "", "", "Active Windows monitor", "", monitor.Dpi, "", "", false);
        return new(display, bounds.Left, bounds.Top, bounds.Width, bounds.Height, monitor.Handle,
            bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
    }

    internal static UiPixels RecaptureRegion(DesktopDisplayGeometry.MonitorGeometry monitor, UiCaptureGeometry geometry,
        Func<string, bool> sensitive, CancellationToken token)
    {
        if (DesktopDisplayGeometry.ReadMonitor(monitor.Handle) != monitor)
            throw new RejectedRequest("The monitor geometry changed. Capture again.", FailureKind.DesktopFocusChanged);
        var pixels = GraphicalWindows.CaptureClient(() => geometry, token, composited: true);
        try
        {
            var bounds = new DesktopPixelBounds(geometry.ClientX, geometry.ClientY,
                geometry.ClientX + geometry.Width, geometry.ClientY + geometry.Height);
            MaskProtected(pixels.Bgr32, bounds, ReadLayers(bounds, sensitive, token));
            return pixels;
        }
        catch { Array.Clear(pixels.Bgr32); throw; }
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

    private static bool IsGameOverlay(string process, int style) => (style & 0x08000000) != 0 &&
        process is "NVIDIA Overlay" or "NVIDIA Share" or "GameBar" or "GameBarFTServer" or "GameBarWidget";

    internal static void ExcludeCompanionFromCapture(nint window) => SetWindowDisplayAffinity(window, 0x11);

    internal static bool ProtectedWindow(string process, string title, string windowClass) =>
        process.ToLowerInvariant() is "credentialuibroker" or "consent" or "logonui" or "keepass" or "keepassxc" or
            "bitwarden" or "1password" or "dashlane" or "lastpass" ||
        windowClass is "Credential Dialog Xaml Host" or "CredentialUIBroker" ||
        InteractiveActionSafety.IsProtectedSurface(title) ||
        title.Contains("Windows Hello", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("Enter your password", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("Sign in to your account", StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<Layer> ReadLayers(DesktopPixelBounds bounds, Func<string, bool> sensitive, CancellationToken token)
    {
        var layers = new List<Layer>();
        var processes = new Dictionary<uint, string>();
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
            if (pid == (uint)Environment.ProcessId && DesktopTarget.IsOwnCompanionOverlay(window)) return true;
            // Excluded overlays are absent from the screen DC. Masking their rectangles
            // would hide the underlying application a second time.
            bool hasAffinity = GetWindowDisplayAffinity(window, out uint affinity);
            if (hasAffinity && affinity == 0x11) return true;
            if (!processes.TryGetValue(pid, out var name))
            {
                try
                {
                    using var process = System.Diagnostics.Process.GetProcessById((int)pid);
                    name = process.ProcessName;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                { name = ""; }
                processes[pid] = name;
            }
            string title = DesktopTarget.SanitizeWindowTitle(window);
            bool protect = sensitive(title) || ProtectedWindow(name, title, DesktopTarget.Class(window)) ||
                hasAffinity && affinity == 1;
            int style = GetWindowLongW(window, -20);
            bool hasLayeredAttributes = GetLayeredWindowAttributes(window, out _, out byte alpha, out uint attributes);
            bool passive = pid == (uint)Environment.ProcessId || IsPassiveOverlay(style, hasLayeredAttributes, alpha, attributes) ||
                IsGameOverlay(name, style);
            layers.Add(new(window, pid, area, passive, protect));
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
