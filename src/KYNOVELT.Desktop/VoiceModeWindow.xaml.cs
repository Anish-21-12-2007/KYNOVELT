using System.Windows;

namespace KYNOVELT.Desktop;

public partial class VoiceModeWindow : Window
{
    internal bool AutoListen { get; init; }
    internal event Action? TypingRequested;

    public VoiceModeWindow()
    {
        InitializeComponent();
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
