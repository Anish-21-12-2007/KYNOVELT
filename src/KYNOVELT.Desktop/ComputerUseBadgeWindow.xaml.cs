using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace KYNOVELT.Desktop;

public partial class ComputerUseBadgeWindow : Window
{
    private Point? dragOrigin;
    private double? originalTop;
    internal event Action? ToggleRequested;

    public ComputerUseBadgeWindow()
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - Width - 18;
        Top = workArea.Top + 12;
        SourceInitialized += (_, _) =>
        {
            nint handle = new WindowInteropHelper(this).Handle;
            const int exStyle = -20;
            const int noActivate = 0x08000000;
            const int toolWindow = 0x80;
            SetWindowLongW(handle, exStyle, GetWindowLongW(handle, exStyle) | noActivate | toolWindow);
            DesktopMonitorCapture.ExcludeCompanionFromCapture(handle);
        };
    }

    internal void SetRecording(bool recording)
    {
        double width = recording ? 196 : 42;
        if (Width == width) return;
        var area = SystemParameters.WorkArea;
        Width = width;
        Left = area.Right - width - 18;
        // On a narrow desktop the recording control would cover the centered capsule.
        if (recording && Left < area.Left + (area.Width + WorkWindow.PreferredWidth) / 2 + 8)
        {
            originalTop = Top;
            Top = Math.Max(area.Top, area.Bottom - Height - 12);
        }
        else if (!recording && originalTop is { } top)
        {
            Top = Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - Height));
            originalTop = null;
        }
    }

    private void StartDrag(object sender, MouseButtonEventArgs e) => dragOrigin = e.GetPosition(this);

    private void MoveBadge(object sender, MouseEventArgs e)
    {
        if (dragOrigin is not { } start || e.LeftButton != MouseButtonState.Pressed ||
            (e.GetPosition(this) - start).Length < 5) return;
        dragOrigin = null;
        DragMove();
    }

    private void FinishClick(object sender, MouseButtonEventArgs e)
    {
        if (dragOrigin == null) return;
        dragOrigin = null;
        ToggleRequested?.Invoke();
    }

    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(nint window, int index, int value);
}
