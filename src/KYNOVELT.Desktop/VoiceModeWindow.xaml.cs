using System.Windows;
using System.Windows.Input;

namespace KYNOVELT.Desktop;

public partial class VoiceModeWindow : Window
{
    public VoiceModeWindow()
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, workArea.Width);
        Width = Math.Min(Width, workArea.Width);
        Loaded += (_, _) =>
        {
            if (DataContext is WorkspaceViewModel vm)
                vm.VoiceModeActive = true;
        };
        StateChanged += (_, _) =>
        {
            if (IsLoaded && DataContext is WorkspaceViewModel vm)
                vm.VoiceModeActive = WindowState != WindowState.Minimized;
        };
        Closed += (_, _) =>
        {
            VoicePanel.DisposeHost();
            if (DataContext is WorkspaceViewModel vm)
                vm.VoiceModeActive = false;
        };
    }

    internal void DragWindow(MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }
}
