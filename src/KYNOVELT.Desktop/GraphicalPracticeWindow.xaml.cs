using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace KYNOVELT.Desktop;

public partial class GraphicalPracticeWindow : Window
{
    private int count;
    private Window? secondary;

    internal GraphicalPracticeWindow(Guid identity)
    {
        InitializeComponent();
        string marker = GraphicalWindows.Marker(identity);
        nint hwnd = 0;
        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            if (!GraphicalWindows.SetPropW(hwnd, marker, 1))
                Dispatcher.BeginInvoke(Close);
        };
        Closed += (_, _) => { if (hwnd != 0) GraphicalWindows.RemovePropW(hwnd, marker); };
    }

    private void Increment(object sender, RoutedEventArgs e)
    {
        count = Math.Min(count + 1, 10000);
        CounterLabel.Text = $"Counter {count}";
    }

    private void OpenSecondary(object sender, RoutedEventArgs e)
    {
        if (secondary != null) { secondary.Activate(); return; }
        secondary = new Window
        {
            Title = "KYNOVELT practice · separate window", Owner = this, Width = 365, Height = 150,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new TextBlock { Text = "This window is outside the authorized target.", Margin = new Thickness(18), TextWrapping = TextWrapping.Wrap }
        };
        secondary.Closed += (_, _) => secondary = null;
        secondary.Show();
    }
}
