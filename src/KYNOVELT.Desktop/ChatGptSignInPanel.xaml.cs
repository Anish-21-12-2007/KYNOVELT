using System.Windows.Controls;
using System.Windows.Input;

namespace KYNOVELT.Desktop;

public partial class ChatGptSignInPanel : UserControl
{
    public ChatGptSignInPanel() => InitializeComponent();

    private void RedirectLinkCopy(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Command != ApplicationCommands.Copy) return;
        e.Handled = true;
        if (DataContext is WorkspaceViewModel vm)
            vm.CopyChatGptSignInLinkCommand.Execute(null);
    }
}
