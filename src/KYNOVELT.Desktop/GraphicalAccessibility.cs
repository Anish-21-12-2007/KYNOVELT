using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Automation;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal readonly struct ThreadDpiScope : IDisposable
{
    private readonly nint prior;

    public ThreadDpiScope()
    {
        prior = SetThreadDpiAwarenessContext(new nint(-4));
    }

    public void Dispose()
    {
        if (prior != 0) SetThreadDpiAwarenessContext(prior);
    }

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint dpiContext);
}

internal sealed partial class GraphicalWindows
{
    internal const int MaxRawWidth = 3840;
    internal const int MaxRawHeight = 2160;
    private sealed record Element(UiNode Node, object? Pattern);
    private const int MaxDepth = 8;
    private const int MaxElements = 96;
    private static readonly IReadOnlyDictionary<string, (string Name, ControlType Type, UiEffect Effect)> Controls =
        new Dictionary<string, (string, ControlType, UiEffect)>(StringComparer.Ordinal)
        {
            ["practice-root"] = ("KYNOVELT practice window", ControlType.Window, UiEffect.Observe),
            ["practice-text"] = ("Sample text", ControlType.Edit, UiEffect.SetValue),
            ["practice-press"] = ("Increment counter", ControlType.Button, UiEffect.Invoke),
            ["practice-counter"] = ("Counter", ControlType.Text, UiEffect.Observe),
            ["practice-check"] = ("Sample checkbox", ControlType.CheckBox, UiEffect.Toggle),
            ["practice-choices"] = ("Sample choices", ControlType.List, UiEffect.Observe),
            ["practice-blue"] = ("Blue", ControlType.ListItem, UiEffect.Select),
            ["practice-gold"] = ("Gold", ControlType.ListItem, UiEffect.Select),
            ["practice-scroll"] = ("Scrollable sample", ControlType.Pane, UiEffect.Scroll)
        };

    public IReadOnlyList<UiNode> Inspect(UiWindow window, CancellationToken token) =>
        Observe(window, token).Select(value => value.Node).ToArray();

    private IReadOnlyList<Element> Observe(UiWindow window, CancellationToken token)
    {
        using var dpiScope = new ThreadDpiScope();
        token.ThrowIfCancellationRequested();
        RequireWindow(window);
        var root = AutomationElement.FromHandle((nint)window.Handle);
        var walker = TreeWalker.ControlViewWalker;
        var result = new List<Element>();
        int visited = 0;

        Walk(root, "", 0);
        token.ThrowIfCancellationRequested();
        RequireWindow(window);
        if (result.All(e => e.Node.Id != "practice-root") || result.GroupBy(e => e.Node.Id).Any(g => g.Count() != 1) ||
            result.GroupBy(e => e.Node.Runtime).Any(g => g.Count() != 1))
            throw new RejectedRequest("The authorized practice control tree is incomplete or ambiguous.");
        int press = result.FindIndex(e => e.Node.Id == "practice-press" && e.Pattern != null);
        if (press >= 0)
        {
            var item = result[press];
            int count = Counter(result);
            result[press] = item with { Node = item.Node with { Stamp = count.ToString(CultureInfo.InvariantCulture), DisplayState = $"Count {count}" } };
        }
        return result;

        void Walk(AutomationElement element, string parent, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (++visited > MaxElements || depth > MaxDepth)
                throw new RejectedRequest("The accessibility tree exceeds the inspection limit.");

            var current = element.Current;
            if (current.ProcessId != window.ProcessId || current.IsPassword ||
                (current.NativeWindowHandle != 0 && (long)(uint)current.NativeWindowHandle != window.Handle)) return;

            if (Controls.TryGetValue(current.AutomationId, out var contract) &&
                (current.ControlType == contract.Type || (contract.Effect == UiEffect.Scroll && current.ControlType == ControlType.Custom)))
            {
                int[] id = element.GetRuntimeId();
                if (id.Length is 0 or > 16) throw new RejectedRequest("Windows supplied an unsupported control identity.");
                string runtime = string.Join('.', id);
                object? pattern = Pattern(element, contract.Effect);
                var (stamp, state) = State(current, pattern, current.AutomationId);
                var bounds = current.BoundingRectangle;
                var node = new UiNode(current.AutomationId, contract.Name, current.ControlType.ProgrammaticName,
                    runtime, parent, bounds.ToString(CultureInfo.InvariantCulture),
                    pattern == null ? UiEffect.Observe : contract.Effect, current.IsEnabled, current.IsOffscreen, stamp, state);
                result.Add(new(node, pattern));
                parent = runtime;
            }

            for (var child = walker.GetFirstChild(element); child != null; child = walker.GetNextSibling(child))
                Walk(child, parent, depth + 1);
        }
    }

    private static object? Pattern(AutomationElement element, UiEffect effect)
    {
        AutomationPattern? key = effect switch
        {
            UiEffect.SetValue => ValuePattern.Pattern, UiEffect.Invoke => InvokePattern.Pattern,
            UiEffect.Toggle => TogglePattern.Pattern, UiEffect.Select => SelectionItemPattern.Pattern,
            UiEffect.Scroll => ScrollPattern.Pattern, _ => null
        };
        if (key == null || !element.TryGetCurrentPattern(key, out object? pattern)) return null;
        return pattern switch
        {
            ValuePattern value when value.Current.IsReadOnly => null,
            ScrollPattern scroll when !scroll.Current.VerticallyScrollable => null,
            _ => pattern
        };
    }

    private static (string Fingerprint, string Label) State(AutomationElement.AutomationElementInformation element, object? pattern, string id)
    {
        if (id == "practice-counter")
        {
            string name = element.Name;
            const string prefix = "Counter ";
            if (!name.StartsWith(prefix, StringComparison.Ordinal) ||
                !int.TryParse(name.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count is < 0 or > 10000)
                throw new RejectedRequest("The counter status does not match its accessibility contract.");
            return (count.ToString(CultureInfo.InvariantCulture), $"Count {count}");
        }
        return pattern switch
        {
            ValuePattern value => TextState(value.Current.Value),
            TogglePattern toggle => EnumState(toggle.Current.ToggleState.ToString()),
            SelectionItemPattern selection => EnumState(selection.Current.IsSelected ? "Selected" : "Not selected"),
            ScrollPattern scroll => ScrollState(scroll.Current.VerticalScrollPercent),
            _ => ("", "")
        };
    }

    private static (string, string) TextState(string text)
    {
        if (text.Length > 120) throw new RejectedRequest("The practice input exceeds its expected length.");
        return (Fingerprint(text), $"{text.Length} characters");
    }

    private static string Fingerprint(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static (string, string) EnumState(string value) => (value, value);
    private static (string, string) ScrollState(double value) => (value.ToString("R", CultureInfo.InvariantCulture), $"Vertical {value:0.#}%");

    public UiReadback Apply(UiWindow window, UiNode expected, string? text, int? position, Action beforeEffect, CancellationToken token)
    {
        using var dpiScope = new ThreadDpiScope();
        var tree = Observe(window, token);
        var target = tree.SingleOrDefault(e => e.Node.Id == expected.Id);
        if (target == null || target.Node != expected || !target.Node.Enabled || target.Node.Offscreen)
            throw new RejectedRequest("The exact reviewed control or its state changed. Inspect the window again.");

        // A button's own UIA state does not contain the counter. The snapshot binds the known resulting control too.
        string desired;
        string verifyId = expected.Id;
        Action change;
        Func<string, bool>? matchesScroll = null;
        switch (target.Pattern)
        {
            case ValuePattern value when expected.Effect == UiEffect.SetValue && text != null:
                desired = Fingerprint(text);
                change = () => value.SetValue(text);
                break;
            case InvokePattern press when expected.Effect == UiEffect.Invoke:
                verifyId = "practice-counter";
                int count = Counter(tree);
                if (count >= 10000) throw new RejectedRequest("The practice counter reached its limit.");
                desired = (count + 1).ToString(CultureInfo.InvariantCulture);
                change = press.Invoke;
                break;
            case TogglePattern toggle when expected.Effect == UiEffect.Toggle && expected.Stamp is "On" or "Off":
                desired = expected.Stamp == "On" ? "Off" : "On";
                change = toggle.Toggle;
                break;
            case SelectionItemPattern select when expected.Effect == UiEffect.Select:
                desired = "Selected";
                change = select.Select;
                break;
            case ScrollPattern scroll when expected.Effect == UiEffect.Scroll && position is >= 0 and <= 100:
                desired = position.Value.ToString(CultureInfo.InvariantCulture);
                matchesScroll = state => double.TryParse(state, CultureInfo.InvariantCulture, out double actual) && Math.Abs(actual - position.Value) <= 1.0;
                change = () => scroll.SetScrollPercent(ScrollPattern.NoScroll, position.Value);
                break;
            default:
                throw new RejectedRequest("The observed control no longer supports the required interaction.");
        }

        bool Matches(string state) => matchesScroll?.Invoke(state) ?? state == desired;
        if (verifyId == expected.Id && Matches(target.Node.Stamp))
            throw new RejectedRequest("The control already has the requested state.");

        RequireWindow(window);
        token.ThrowIfCancellationRequested();
        beforeEffect();
        token.ThrowIfCancellationRequested();
        change();

        // Fresh UIA readback can lag the WPF dispatcher after a successful ValuePattern action.
        // Re-observe within the existing worker deadline. Never repeat the effect.
        var wait = Stopwatch.StartNew();
        string? verificationRuntime = tree.SingleOrDefault(e => e.Node.Id == verifyId)?.Node.Runtime;
        do
        {
            var observed = Observe(window, token).SingleOrDefault(e => e.Node.Id == verifyId && e.Node.Runtime == verificationRuntime);
            // Observe reads the value from a newly resolved element and fingerprints that exact sample.
            if (observed != null && Matches(observed.Node.Stamp))
                return new UiReadback($"Verified {expected.Name} · {observed.Node.DisplayState}", "Separate UI Automation state read-back", true);
            if (token.WaitHandle.WaitOne(35)) token.ThrowIfCancellationRequested();
        } while (wait.Elapsed < TimeSpan.FromMilliseconds(1600));
        return new UiReadback("Windows accepted the action but the expected practice state was not verified.", "UI Automation state read-back", false);
    }

    private static int Counter(IReadOnlyList<Element> tree) =>
        int.TryParse(tree.SingleOrDefault(value => value.Node.Id == "practice-counter")?.Node.Stamp, out int count)
            ? count : throw new RejectedRequest("The practice counter is unavailable.");

    public UiPixels Capture(UiWindow window, CancellationToken token) =>
        CaptureClient(() => CaptureGeometry(window), token);

    internal static UiPixels CaptureClient(Func<UiCaptureGeometry> geometry, CancellationToken token, bool composited = false)
    {
        using var dpiScope = new ThreadDpiScope();
        token.ThrowIfCancellationRequested();
        var actual = geometry();
        nint hwnd = (nint)actual.Window.Handle;
        int width = actual.Width, height = actual.Height;
        if (width is < 1 or > MaxRawWidth || height is < 1 or > MaxRawHeight)
            throw new RejectedRequest($"The client area exceeds the {MaxRawWidth} × {MaxRawHeight} capture limit.");

        nint dc = CreateCompatibleDC(0), bitmap = 0, previous = 0;
        if (dc == 0) throw new RejectedRequest("Windows could not allocate a local capture surface.");
        try
        {
            var header = new BitmapHeader { Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = width, Height = -height, Planes = 1, Bits = 32 };
            bitmap = CreateDIBSection(dc, ref header, 0, out nint bits, 0, 0);
            if (bitmap == 0 || bits == 0 || (previous = SelectObject(dc, bitmap)) is 0 or -1)
                throw new RejectedRequest("Windows could not allocate the bounded bitmap.");
            token.ThrowIfCancellationRequested();
            if (actual != geometry()) throw new RejectedRequest("The authorized window changed before capture.");
            bool rendered = composited ? CopyCompositedClient(dc, actual) : PrintWindow(hwnd, dc, 3);
            byte[] buffer = new byte[checked(width * height * 4)];
            if (rendered) Marshal.Copy(bits, buffer, 0, buffer.Length);
            if (!composited && (!rendered || !HasColorVariation(buffer)))
            {
                if (!PrintWindow(hwnd, dc, 1))
                {
                    if (!rendered) throw new RejectedRequest("Windows did not render the authorized client area.");
                }
                else
                {
                    Marshal.Copy(bits, buffer, 0, buffer.Length);
                }
            }
            if (!rendered && composited) throw new RejectedRequest("Windows could not read the composited client pixels.");
            token.ThrowIfCancellationRequested();
            var verified = geometry();
            if (actual != verified)
                throw new RejectedRequest("Window geometry, protection or DPI changed during capture.");
            if (!composited && !HasColorVariation(buffer)) throw new RejectedRequest("Windows returned a blank capture.");
            return new UiPixels(width, height, verified.Window.Dpi, buffer, verified);
        }
        finally
        {
            if (previous is not (0 or -1)) SelectObject(dc, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }

    private static bool CopyCompositedClient(nint destination, UiCaptureGeometry area)
    {
        const uint sourceCopy = 0x00CC0020;
        const uint captureLayeredWindows = 0x40000000;
        nint screen = GetDC(0);
        if (screen == 0) return false;
        try
        {
            return BitBlt(destination, 0, 0, area.Width, area.Height, screen, area.ClientX, area.ClientY,
                sourceCopy | captureLayeredWindows);
        }
        finally { ReleaseDC(0, screen); }
    }

    public UiCaptureGeometry CaptureGeometry(UiWindow window) => DescribeClient(RequireWindow(window));

    internal static UiCaptureGeometry DescribeClient(UiWindow actual)
    {
        using var dpiScope = new ThreadDpiScope();
        nint hwnd = (nint)actual.Handle;
        var origin = new ClientPoint();
        if (!GetWindowDisplayAffinity(hwnd, out uint affinity) || affinity != 0 || !GetClientRect(hwnd, out Rect area) ||
            !ClientToScreen(hwnd, ref origin))
            throw new RejectedRequest("Windows cannot confirm that this window supports local capture.");
        nint monitor = MonitorFromWindow(hwnd, 2);
        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = "" };
        if (monitor == 0 || !GetMonitorInfoW(monitor, ref monitorInfo))
            throw new RejectedRequest("Windows cannot confirm the monitor bounds for this window.");
        uint dpi = GetDpiForWindow(hwnd);
        var window = dpi > 0 && dpi != actual.Dpi ? actual with { Foreground = false, Dpi = (int)dpi } : actual with { Foreground = false };
        return new UiCaptureGeometry(window, origin.X, origin.Y, area.Right - area.Left, area.Bottom - area.Top,
            monitor.ToInt64(), monitorInfo.Monitor.Left, monitorInfo.Monitor.Top, monitorInfo.Monitor.Right, monitorInfo.Monitor.Bottom);
    }

    internal static bool HasColorVariation(byte[] pixels)
    {
        for (int i = 4; i < pixels.Length; i += 4)
            if (pixels[i] != pixels[0] || pixels[i + 1] != pixels[1] || pixels[i + 2] != pixels[2]) return true;
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int HorizontalResolution, VerticalResolution;
        public uint ColorsUsed, ColorsImportant;
    }
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Rect area);
    [StructLayout(LayoutKind.Sequential)] private struct ClientPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref ClientPoint point);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapHeader info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint destination, int x, int y, int width, int height,
        nint source, int sourceX, int sourceY, uint operation);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
}
