using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;

namespace KYNOVELT.Desktop;

public partial class ComputerUseAuraWindow : Window
{
    private bool requested;
    private nint currentMonitor;
    private bool Animate => Controls.Motion.Enabled && DataContext is not WorkspaceViewModel { IsLiteProfile: true };

    public ComputerUseAuraWindow() => InitializeComponent();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var source = (HwndSource)PresentationSource.FromVisual(this)!;
        const int extendedStyle = -20;
        const int transparent = 0x20, layered = 0x80000, toolWindow = 0x80, noActivate = 0x08000000;
        SetWindowLongW(source.Handle, extendedStyle,
            GetWindowLongW(source.Handle, extendedStyle) | transparent | layered | toolWindow | noActivate);
        source.AddHook(HitTest);
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            SetWindowDisplayAffinity(source.Handle, 0x11);
    }

    internal void ShowOnForegroundMonitor()
    {
        if (!GraphicalWindows.NormalDesktop()) return;
        using var dpi = new ThreadDpiScope();
        nint monitor = MonitorFromWindow(GetForegroundWindow(), 1);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfoW(monitor, ref info)) return;
        bool wasRequested = requested;
        if (wasRequested && currentMonitor == monitor && IsVisible) return;
        currentMonitor = monitor;
        requested = true;
        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }
        var bounds = info.Screen;
        if (!SetWindowPos(new WindowInteropHelper(this).Handle, new nint(-1), bounds.Left, bounds.Top,
                bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, 0x0010 | 0x0200))
        {
            Hide();
            requested = false;
            return;
        }
        if (!Animate)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = 1;
            return;
        }

        if (!wasRequested)
            BeginAnimation(OpacityProperty, new DoubleAnimation(Opacity, 1, TimeSpan.FromMilliseconds(160)));
    }

    internal void FadeOut()
    {
        if (!requested) return;
        requested = false;
        if (!IsVisible || !Animate)
        {
            Hide();
            BeginAnimation(OpacityProperty, null);
            return;
        }
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(165));
        fade.Completed += (_, _) =>
        {
            if (requested) return;
            Hide();
            BeginAnimation(OpacityProperty, null);
        };
        BeginAnimation(OpacityProperty, fade);
    }

    private static nint HitTest(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0084) { handled = true; return -1; } // HTTRANSPARENT
        if (message == 0x0021) { handled = true; return 3; } // MA_NOACTIVATE
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Screen, Work; public int Flags; }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint insertAfter,
        int left, int top, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(nint window, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
}
