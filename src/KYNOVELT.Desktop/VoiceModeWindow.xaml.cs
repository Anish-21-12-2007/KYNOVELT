using System.Windows;

namespace KYNOVELT.Desktop;

public partial class VoiceModeWindow : Window
{
    public VoiceModeWindow()
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, workArea.Width);
        MinHeight = Math.Min(MinHeight, workArea.Height);
        Width = Math.Min(Width, workArea.Width);
        Height = Math.Min(Height, workArea.Height);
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
}
