using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace KYNOVELT.Desktop;

public partial class ComputerUseBadgeWindow : Window
{
    private Point? dragOrigin;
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
        double width = recording ? 176 : 42;
        if (Width == width) return;
        Width = width;
        Left = SystemParameters.WorkArea.Right - width - 18;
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
