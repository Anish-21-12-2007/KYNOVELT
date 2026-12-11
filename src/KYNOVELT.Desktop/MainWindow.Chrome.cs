using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace KYNOVELT.Desktop;

public partial class MainWindow
{
    private CaptionSubclass? captionSubclass;
    public static readonly DependencyProperty NativeMaximizeHoverProperty = DependencyProperty.Register(
        nameof(NativeMaximizeHover), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));

    public bool NativeMaximizeHover => (bool)GetValue(NativeMaximizeHoverProperty);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var source = (HwndSource)PresentationSource.FromVisual(this)!;
        captionSubclass = HandleNativeCaption;
        SetWindowSubclass(source.Handle, captionSubclass, 1, 0);
        ApplyNativeBackdrop(source);
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        // WPF's Fluent theme can update the window backdrop during the first render.
        if (PresentationSource.FromVisual(this) is HwndSource source)
            ApplyNativeBackdrop(source);
    }

    private void ApplyNativeBackdrop(HwndSource source)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) || SystemParameters.HighContrast) return;
        int dark = vm.Dark ? 1 : 0;
        DwmSetWindowAttribute(source.Handle, 20, ref dark, sizeof(int));
        int mica = 2;
        if (DwmSetWindowAttribute(source.Handle, 38, ref mica, sizeof(int)) == 0)
        {
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
            ShellRoot.Background = Brushes.Transparent;
        }
    }

    private nint HandleNativeCaption(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        const int hitMaximize = 9;
        switch (message)
        {
            case 0x0084 when MaximizeControl is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 } &&
                PresentationSource.FromVisual(MaximizeControl) != null:
                var screen = new Point(unchecked((short)(long)lParam), unchecked((short)((long)lParam >> 16)));
                var local = MaximizeControl.PointFromScreen(screen);
                bool inside = new Rect(MaximizeControl.RenderSize).Contains(local) &&
                    (WindowState == WindowState.Maximized || local.Y >= 6);
                SetValue(NativeMaximizeHoverProperty, inside);
                if (inside)
                {
                    // The system uses HTMAXBUTTON to present native Windows 11 snap layouts.
                    return hitMaximize;
                }
                break;
            case 0x00A1 when wParam == hitMaximize:
                return 0;
            case 0x00A2 when wParam == hitMaximize:
                ToggleShellMaximize(this, new RoutedEventArgs());
                return 0;
            case 0x02A2:
                SetValue(NativeMaximizeHoverProperty, false);
                break;
            case 0x0082 when captionSubclass != null:
                RemoveWindowSubclass(window, captionSubclass, id);
                break;
        }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private void MinimizeShell(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void CloseShell(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);
    private void ToggleShellMaximize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
    private delegate nint CaptionSubclass(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint window, CaptionSubclass callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint window, CaptionSubclass callback, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);
}
