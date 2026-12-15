using System.Windows;
using System.Windows.Interop;

namespace KYNOVELT.Desktop;

public partial class VoiceModeWindow : Window
{
    internal bool AutoListen { get; init; }
    internal event Action? TypingRequested;

    public VoiceModeWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => DesktopMonitorCapture.ExcludeCompanionFromCapture(new WindowInteropHelper(this).Handle);
        Loaded += async (_, _) =>
        {
            if (DataContext is not WorkspaceViewModel vm) return;
            vm.VoiceModeActive = true;
            if (AutoListen) await vm.StartCompanionVoiceAsync();
        };
        Closed += (_, _) =>
        {
            VoicePanel.DisposeHost();
            if (DataContext is WorkspaceViewModel vm)
                vm.VoiceModeActive = false;
        };
    }

    internal void SetExpanded(bool expanded)
    {
        var area = WorkWindow.GetActiveMonitorWorkArea(this);
        var center = new Point(Left + ActualWidth / 2, Top + ActualHeight / 2);
        double scale = Math.Min(1, Math.Min(area.Width / 580, area.Height / 510));
        Width = expanded ? 580 * scale : 280;
        VoicePanel.SetExpanded(expanded);
        // The compact panel gains a row while speech is active. Measure the new mode
        // so switching back and forth without a caption won't walk up the screen.
        VoicePanel.Measure(new Size(Width, double.PositiveInfinity));
        double height = VoicePanel.DesiredSize.Height;
        var bounds = WorkWindow.ClampBounds(center.X - Width / 2, center.Y - height / 2, Width, height,
            area.Left, area.Top, area.Right, area.Bottom);
        Left = bounds.Left;
        Top = bounds.Top;
    }

    internal void SwitchToTyping()
    {
        if (DataContext is WorkspaceViewModel vm) vm.TransferCompanionVoiceDraft();
        TypingRequested?.Invoke();
        Close();
    }
}
