using System.Windows;
using System.Windows.Controls;

namespace KYNOVELT.Desktop;

public partial class AgentsView : UserControl
{
    public AgentsView()
    {
        InitializeComponent();
    }

    private void PauseAgent(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && ((Button)sender).DataContext is HudAgentCardItem item)
            vm.PauseAgentCard(item);
    }

    private void ResumeAgent(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && ((Button)sender).DataContext is HudAgentCardItem item)
            vm.ResumeAgentCard(item);
    }

    private void CancelAgent(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && ((Button)sender).DataContext is HudAgentCardItem item)
            vm.CancelAgentCard(item);
    }

    private void ReviewPickup(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel vm || sender is not Button { DataContext: HudScheduledJobView job } ||
            Window.GetWindow(this) is not { IsActive: true } owner) return;
        vm.PickUpScheduledWork(job, reviewed => MessageBox.Show(owner,
            $"Stage this exact text as a Work draft? Nothing is sent or run until you submit it.\n\n{reviewed.Name} · due {reviewed.NextDueUtc:yyyy-MM-dd HH:mm:ss} UTC\n\n{reviewed.Goal}",
            "Review scheduled work", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes && owner.IsActive);
    }

    private void DismissPickup(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && sender is Button { DataContext: HudScheduledJobView job })
            vm.DismissScheduledWork(job);
    }

    private void RemoveJob(object sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceViewModel vm && ((Button)sender).DataContext is HudScheduledJobView job)
            vm.RemoveScheduledJob(job);
    }
}
