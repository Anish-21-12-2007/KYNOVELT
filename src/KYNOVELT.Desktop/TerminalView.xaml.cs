using System.Windows;
using System.Windows.Controls;

namespace KYNOVELT.Desktop;

public partial class TerminalView : UserControl
{
    public TerminalView() => InitializeComponent();

    private WorkspaceViewModel Vm => (WorkspaceViewModel)DataContext;

    private async void RefreshSelected(object sender, RoutedEventArgs e) => await Vm.RefreshProcessStatusAsync();

    private async void FocusSelected(object sender, RoutedEventArgs e) => await Vm.FocusSelectedApplicationAsync();

    private async void CloseSelected(object sender, RoutedEventArgs e) => await Vm.CloseSelectedApplicationAsync();

    private async void StopSelected(object sender, RoutedEventArgs e) => await Vm.StopSelectedProcessAsync(ConfirmStop);

    private bool ConfirmStop()
    {
        var selected = Vm.SelectedProcess;
        string target = selected == null ? "the selected process" : $"{selected.DisplayName} (PID {selected.ProcessId})";
        return MessageBox.Show(
            Window.GetWindow(this),
            $"Terminate {target}? Unsaved work in the process may be lost.",
            "Stop tracked process",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes;
    }
}
