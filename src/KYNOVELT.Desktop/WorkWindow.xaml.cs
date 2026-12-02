using System.Windows;

namespace KYNOVELT.Desktop;

public partial class WorkWindow : Window
{
    public WorkWindow()
    {
        InitializeComponent();
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, area.Right - Width - 18);
        Top = area.Top + 18;
    }

    private void HideClicked(object sender, RoutedEventArgs e) => Hide();
}
