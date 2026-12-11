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

    private void ToggleMicrophone(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm) return;
        if (vm.IsVoiceListening) vm.ToggleMicCommand.Execute(null);
        else vm.ToggleVoiceListeningCommand.Execute(null);
    }

    private void OpenOfflineVoiceSettings(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm || !vm.OpenVoiceAudioSettingsCommand.CanExecute(null)) return;
        vm.OpenVoiceAudioSettingsCommand.Execute(null);
        if (Window.GetWindow(this) is VoiceModeWindow window)
        {
            var owner = window.Owner;
            window.Close();
            owner?.Activate();
        }
    }

    private void SwitchToText(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm)
            vm.CommandCenter.Execute(null);
        if (Window.GetWindow(this) is VoiceModeWindow win)
            win.Close();
    }
}
