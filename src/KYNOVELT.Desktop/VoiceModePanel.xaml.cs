using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace KYNOVELT.Desktop;

public partial class VoiceModePanel : UserControl
{
    private Point? dragOrigin;
    private bool moved;

    public VoiceModePanel() => InitializeComponent();

    internal void DisposeHost() => VoiceOrb.DisposeHost();

    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        for (DependencyObject? parent = e.OriginalSource as DependencyObject; parent is Visual; parent = VisualTreeHelper.GetParent(parent))
        {
            if (ReferenceEquals(parent, TypingButton) || ReferenceEquals(parent, CloseVoiceButton)) return;
            if (ReferenceEquals(parent, CoreSurface)) break;
        }
        moved = false;
        dragOrigin = e.GetPosition(CoreSurface);
    }

    private void TrackDrag(object sender, MouseEventArgs e)
    {
        if (dragOrigin is not { } start || e.LeftButton != MouseButtonState.Pressed ||
            (e.GetPosition(CoreSurface) - start).Length < 5 || Window.GetWindow(this) is not VoiceModeWindow window) return;
        dragOrigin = null;
        moved = true;
        Mouse.Capture(null);
        e.Handled = true;
        window.DragMove();
    }

    private void ToggleMicrophone(object sender, RoutedEventArgs e)
    {
        if (!moved && DataContext is WorkspaceViewModel vm) vm.ToggleCompanionMicrophone();
        moved = false;
        dragOrigin = null;
    }

    private void SwitchToText(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is VoiceModeWindow window) window.SwitchToTyping();
    }

    private void CloseVoiceMode(object sender, RoutedEventArgs e) => Window.GetWindow(this)?.Close();
}
