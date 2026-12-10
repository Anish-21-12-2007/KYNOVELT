using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;

namespace KYNOVELT.Desktop;

public partial class WorkWindow : Window
{
    private const uint MonitorDefaultToNearest = 2;

    public WorkWindow()
    {
        InitializeComponent();
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width);
        Left = Math.Max(area.Left, area.Right - Width - 18);
        Top = area.Top + 18;
        SourceInitialized += (_, _) => ClampToActiveMonitor();
        SizeChanged += (_, _) => ClampToActiveMonitor();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ClampToActiveMonitor();
    }

    internal void ClampToActiveMonitor()
    {
        var area = GetActiveMonitorWorkArea();
        if (area.Width <= 0 || area.Height <= 0) return;

        double currentWidth = ActualWidth > 0 ? ActualWidth : Width;
        double currentHeight = ActualHeight > 0 ? ActualHeight : Height;
        if (double.IsNaN(currentWidth) || currentWidth <= 0) currentWidth = MinWidth;
        if (double.IsNaN(currentHeight) || currentHeight <= 0) currentHeight = 0;

        var clamped = ClampBounds(Left, Top, currentWidth, currentHeight, area.Left, area.Top, area.Right, area.Bottom);
        if (clamped.Width < currentWidth && !double.IsNaN(Width))
            Width = Math.Max(Math.Min(MinWidth, area.Width), clamped.Width);
        if (Math.Abs(Left - clamped.Left) > 0.5)
            Left = clamped.Left;
        if (Math.Abs(Top - clamped.Top) > 0.5)
            Top = clamped.Top;
    }

    internal static (double Left, double Top, double Width, double Height) ClampBounds(
        double left, double top, double width, double height,
        double workLeft, double workTop, double workRight, double workBottom)
    {
        double workWidth = Math.Max(0, workRight - workLeft);
        double workHeight = Math.Max(0, workBottom - workTop);
        double clampedWidth = workWidth > 0 ? Math.Min(Math.Max(0, width), workWidth) : Math.Max(0, width);
        double clampedHeight = workHeight > 0 ? Math.Min(Math.Max(0, height), workHeight) : Math.Max(0, height);

        double maxLeft = workRight - clampedWidth;
        double maxTop = workBottom - clampedHeight;
        double safeLeft = double.IsNaN(left) ? workLeft : left;
        double safeTop = double.IsNaN(top) ? workTop : top;

        double clampedLeft = maxLeft >= workLeft ? Math.Clamp(safeLeft, workLeft, maxLeft) : workLeft;
        double clampedTop = maxTop >= workTop ? Math.Clamp(safeTop, workTop, maxTop) : workTop;
        return (clampedLeft, clampedTop, clampedWidth, clampedHeight);
    }

    private Rect GetActiveMonitorWorkArea()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            nint monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor != 0)
            {
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfoW(monitor, ref info))
                {
                    uint dpi = GetDpiForWindow(hwnd);
                    double scale = (dpi > 0 ? dpi : 96u) / 96.0;
                    double left = info.rcWork.Left / scale;
                    double top = info.rcWork.Top / scale;
                    double width = Math.Max(0, (info.rcWork.Right - info.rcWork.Left) / scale);
                    double height = Math.Max(0, (info.rcWork.Bottom - info.rcWork.Top) / scale);
                    return new Rect(left, top, width, height);
                }
            }
        }
        return SystemParameters.WorkArea;
    }

    private void TaskInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not WorkspaceViewModel vm) return;
        if (vm.SubmitWork.CanExecute(null))
        {
            vm.SubmitWork.Execute(null);
            e.Handled = true;
        }
    }

    private void OpenCommands(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }

    private void ChooseCommand(object sender, RoutedEventArgs e)
    {
        var vm = (WorkspaceViewModel)DataContext;
        if (!vm.Editable) return;
        vm.BarInput = (string)((MenuItem)sender).Tag;
        TaskInput.Focus();
        TaskInput.SelectAll();
    }

    private void OpenWorkspace(object sender, RoutedEventArgs e)
    {
        Hide();
        ((WorkspaceViewModel)DataContext).OpenFullWorkspace.Execute(null);
    }

    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
            ClampToActiveMonitor();
        }
    }

    private void HideClicked(object sender, RoutedEventArgs e)
    {
        Hide();
        if (DataContext is WorkspaceViewModel vm) vm.OnWorkBarHidden();
    }

    private void SendInlineClarification(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && sender is Button btn)
            vm.SendClarification(btn.Tag as KYNOVELT.Core.ApprovalRequest);
    }

    private void SpeakBarReply(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && !string.IsNullOrWhiteSpace(vm.BarDisplayReply))
            _ = vm.SpeakReplyAsync(vm.BarDisplayReply);
    }

    private void CopyBarReply(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && !string.IsNullOrWhiteSpace(vm.BarDisplayReply))
        {
            try { Clipboard.SetText(vm.BarDisplayReply); }
            catch (ExternalException) { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
