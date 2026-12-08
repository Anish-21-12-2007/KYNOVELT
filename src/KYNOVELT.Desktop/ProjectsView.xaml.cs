using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using KYNOVELT.Storage;
using KYNOVELT.Tools;
using Microsoft.Win32;

namespace KYNOVELT.Desktop;

public partial class ProjectsView : UserControl
{
    public ProjectsView() => InitializeComponent();

    private WorkspaceViewModel Vm => (WorkspaceViewModel)DataContext;

    private async void OpenReadOnly(object sender, RoutedEventArgs e) => await ChooseProjectAsync(writable: false);

    private async void OpenReadWrite(object sender, RoutedEventArgs e) => await ChooseProjectAsync(writable: true);

    private async Task ChooseProjectAsync(bool writable)
    {
        var picker = new OpenFolderDialog
        {
            Title = writable ? "Open a read/write project folder" : "Open a read-only project folder"
        };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            await Vm.OpenProjectFolderAsync(picker.FolderName, writable);
    }

    private async void RefreshProject(object sender, RoutedEventArgs e) => await Vm.RefreshProjectWorkspaceAsync();

    private async void InspectCodex(object sender, RoutedEventArgs e) => await Vm.InspectCodexAsync();
    private async void ConnectCodex(object sender, RoutedEventArgs e) => await Vm.ConnectCodexAsync();
    private async void CheckCodexUsage(object sender, RoutedEventArgs e) => await Vm.CheckCodexUsageAsync();
    private async void DisconnectCodex(object sender, RoutedEventArgs e) => await Vm.DisconnectCodexAsync();
    private void OpenCodexVerificationPage(object sender, RoutedEventArgs e) => Vm.OpenCodexVerificationPage();
    private void OpenCodexInstallGuide(object sender, RoutedEventArgs e) => Vm.OpenCodexInstallGuide();

    private async void OpenRecentReadOnly(object sender, RoutedEventArgs e)
    {
        if (RecentProjectsList.SelectedItem is SavedProject item)
            await Vm.OpenRecentProjectAsync(item, writable: false);
    }

    private async void OpenRecentReadWrite(object sender, RoutedEventArgs e)
    {
        if (RecentProjectsList.SelectedItem is SavedProject item)
            await Vm.OpenRecentProjectAsync(item, writable: true);
    }

    private void RemoveRecent(object sender, RoutedEventArgs e)
    {
        if (RecentProjectsList.SelectedItem is SavedProject item)
            Vm.RemoveRecentProject(item);
    }

    private void CreateStarter(object sender, RoutedEventArgs e) =>
        Vm.CreateStarterProjectUnderWorkspace(Vm.NewProjectFolderName, Vm.NewProjectTemplate);

    private void SelectExplorerTab(object sender, RoutedEventArgs e) => Vm.SelectProjectTab("Explorer");

    private void SelectSearchTab(object sender, RoutedEventArgs e) => Vm.SelectProjectTab("Search");

    private void SelectChangesTab(object sender, RoutedEventArgs e) => Vm.SelectProjectTab("Changes");

    private void SelectGitContextTab(object sender, RoutedEventArgs e) => Vm.SelectProjectTab("GitContext");

    private async void TreeSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is ProjectTreeNode { IsDirectory: false } node && !Vm.Busy)
        {
            Vm.SelectedProjectFile = Vm.ProjectFiles.FirstOrDefault(f =>
                f.RelativePath.Equals(node.RelativePath, StringComparison.OrdinalIgnoreCase));
            await Vm.PreviewProjectFileAsync(node.RelativePath);
        }
    }

    private async void FileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!Vm.Busy && ProjectFilesList.SelectedItem is ProjectIndexedFile file)
            await Vm.PreviewProjectFileAsync(file.RelativePath);
    }

    private async void SearchProject(object sender, RoutedEventArgs e) => await Vm.SearchProjectTextAsync();

    private async void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await Vm.SearchProjectTextAsync();
    }

    private async void OpenSearchMatch(object sender, MouseButtonEventArgs e)
    {
        if (SearchResultsList.SelectedItem is ProjectTextMatch match)
        {
            Vm.SelectProjectTab("Explorer");
            int startLine = Math.Max(1, match.LineNumber - 20);
            await Vm.PreviewProjectFileAsync(match.RelativePath, startLine, 200);
        }
    }

    private async void OpenSelectedEditor(object sender, RoutedEventArgs e)
    {
        if (Vm.SelectedProjectFile is { } file)
            await Vm.OpenEditorAtAsync(file.RelativePath, 1);
    }

    private void RefreshChanges(object sender, RoutedEventArgs e) => Vm.RefreshProjectChanges();

    private async void RestoreSelectedChange(object sender, RoutedEventArgs e) =>
        await Vm.RestoreProjectChangeAsync(Vm.SelectedProjectChange);

    private async void RefreshGitStatus(object sender, RoutedEventArgs e) => await Vm.RefreshProjectGitAsync();

    private async void LoadUnstagedDiff(object sender, RoutedEventArgs e) =>
        await Vm.LoadProjectGitDiffAsync(relativePath: null, staged: false);

    private async void LoadStagedDiff(object sender, RoutedEventArgs e) =>
        await Vm.LoadProjectGitDiffAsync(relativePath: null, staged: true);

    private async void LoadSelectedGitFileDiff(object sender, RoutedEventArgs e)
    {
        if (Vm.SelectedGitChange is { } change)
            await Vm.LoadProjectGitDiffAsync(change.RelativePath, change.Staged && !change.Unstaged);
    }

    private void ClearContextSelection(object sender, RoutedEventArgs e) => Vm.ClearProjectContextSelections();
}
