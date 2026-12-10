using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace KYNOVELT.Desktop;

public partial class VoiceModePanel : UserControl
{
    public VoiceModePanel()
    {
        InitializeComponent();
    }

    internal void DisposeHost() => VoiceOrb.DisposeHost();

    private void OnDragSurface(object sender, MouseButtonEventArgs e)
    {
        if (Window.GetWindow(this) is VoiceModeWindow win)
            win.DragWindow(e);
    }

    private void SwitchToText(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            vm.CommandCenter.Execute(null);
        if (Window.GetWindow(this) is VoiceModeWindow win)
            win.Close();
    }
}
