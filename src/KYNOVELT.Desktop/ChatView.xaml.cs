using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using KYNOVELT.Core;

namespace KYNOVELT.Desktop;

public partial class ChatView : UserControl
{
    private void LeaveGraphicalObjective(object sender, RoutedEventArgs e) => ((WorkspaceViewModel)DataContext).LeaveGraphicalObjective();
    public ChatView() => InitializeComponent();
    private WorkspaceViewModel Vm => (WorkspaceViewModel)DataContext;
    private void ManageChatGptUsage(object sender, RoutedEventArgs e) => Vm.OpenChatGptUsage();
    private void EditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
        Vm.Send.Execute(null);
        e.Handled = true;
    }
    private void InsertPrompt(object sender, RoutedEventArgs e) { Vm.Input = (string)((Button)sender).Tag; Editor.Focus(); Editor.CaretIndex = Editor.Text.Length; }
    private void OpenModes(object sender, RoutedEventArgs e)
    {
        var b = (Button)sender; b.ContextMenu.PlacementTarget = b; b.ContextMenu.Placement = PlacementMode.Top; b.ContextMenu.IsOpen = true;
    }
    private void SelectMode(object sender, RoutedEventArgs e) => Vm.SelectMode(Enum.Parse<PermissionMode>((string)((MenuItem)sender).Tag),
        () => MessageBox.Show(Window.GetWindow(this), "Allow routine and sensitive operations in KYNOVELT’s granted scope without repeated review? High-impact actions still require approval. Windows permissions still apply.",
        "Activate Full Access?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
    private void OnScroll(object sender, ScrollChangedEventArgs e) { if (e.ExtentHeightChange > 0 && e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - e.ExtentHeightChange - 2) MessagesScroll.ScrollToEnd(); }
    private void SpeakMessage(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Message msg })
            _ = Vm.SpeakReplyAsync(msg.Text);
    }
    private void CopyMessage(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Message msg } && !string.IsNullOrEmpty(msg.Text))
        {
            try { Clipboard.SetText(msg.Text); }
            catch (System.Runtime.InteropServices.ExternalException) { }
        }
    }
    private void OpenWorkspacesChip(object sender, MouseButtonEventArgs e) { if (Vm.Workspaces.CanExecute(null)) Vm.Workspaces.Execute(null); }
    private void OpenVoiceChip(object sender, MouseButtonEventArgs e) { if (Vm.ToggleVoiceModeCommand.CanExecute(null)) Vm.ToggleVoiceModeCommand.Execute(null); }
}
