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

    internal void SwitchToTyping()
    {
        if (DataContext is WorkspaceViewModel vm) vm.TransferCompanionVoiceDraft();
        TypingRequested?.Invoke();
        Close();
    }
}
