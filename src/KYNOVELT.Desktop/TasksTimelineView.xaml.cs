using System.Windows;
using System.Windows.Controls;

namespace KYNOVELT.Desktop;

public partial class TasksTimelineView : UserControl
{
    public TasksTimelineView()
    {
        InitializeComponent();
    }

    private void OpenRun(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && ((Button)sender).DataContext is RunItem run)
            vm.ShowRun(run);
    }
}
