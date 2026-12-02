using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using KYNOVELT.Tools;
using Microsoft.Win32;

namespace KYNOVELT.Desktop;

public partial class FilesystemView : UserControl
{
    public FilesystemView() => InitializeComponent();
    private WorkspaceViewModel Vm => (WorkspaceViewModel)DataContext;
    private async void ChooseRead(object sender, RoutedEventArgs e) => await Choose(false);
    private async void ChooseWrite(object sender, RoutedEventArgs e) => await Choose(true);
    private async void ChooseDocuments(object sender, RoutedEventArgs e) => await Choose(true, Environment.SpecialFolder.MyDocuments);
    private async Task Choose(bool writable, Environment.SpecialFolder initial = Environment.SpecialFolder.DesktopDirectory)
    {
        var picker = new OpenFolderDialog
        {
            Title = writable ? "Authorize a read/write workspace" : "Authorize a read-only workspace",
            InitialDirectory = Environment.GetFolderPath(initial)
        };
        if (picker.ShowDialog(Window.GetWindow(this)) == true && Vm.GrantWorkspace(picker.FolderName, writable))
            await Vm.BrowseWorkspaceAsync(".");
    }

    private void RemoveGrant(object sender, RoutedEventArgs e) => Vm.RemoveWorkspace();
    private async void RefreshFolder(object sender, RoutedEventArgs e) => await Vm.BrowseWorkspaceAsync(Vm.BrowseFolder);
    private async void UpFolder(object sender, RoutedEventArgs e) =>
        await Vm.BrowseWorkspaceAsync(string.IsNullOrEmpty(Path.GetDirectoryName(Vm.BrowseFolder)) ? "." : Path.GetDirectoryName(Vm.BrowseFolder)!);
    private async void OpenEntry(object sender, RoutedEventArgs e) => await OpenSelected();
    private async void OpenEntryKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await OpenSelected();
    }
    private Task OpenSelected() => Entries.SelectedItem is WorkspaceEntry entry
        ? entry.Directory ? Vm.BrowseWorkspaceAsync(entry.RelativePath) : Vm.PreviewWorkspaceAsync(entry)
        : Task.CompletedTask;

    private void RefreshRecovery(object sender, RoutedEventArgs e) => Vm.RefreshRecoveryRecords();
    private async void RestoreSelected(object sender, RoutedEventArgs e)
    {
        if (Records.SelectedItem is RecoveryRecord record) await Vm.RestoreWorkspaceAsync(record);
    }
    private void ClearHistory(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this), "Clear history for already restored records? Available and pending recovery records are retained.",
            "Clear restored history", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            Vm.ClearRestoredRecoveryHistory();
    }
}
