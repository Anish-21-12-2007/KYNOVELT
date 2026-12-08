using System.Windows;
using System.Windows.Controls;

namespace KYNOVELT.Desktop;

public partial class GraphicalView : UserControl
{
    public GraphicalView() => InitializeComponent();

    private void FitCockpit(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        var cockpit = (Grid)sender;
        bool stackPreview = e.NewSize.Width < 600;
        bool stackTimeline = e.NewSize.Width < 900;
        cockpit.ColumnDefinitions[3].Width = new GridLength(stackTimeline ? 0 : 10);
        cockpit.ColumnDefinitions[4].Width = new GridLength(stackTimeline ? 0 : 0.95, GridUnitType.Star);
        Grid.SetColumnSpan(TargetColumn, stackPreview ? 5 : 1);
        Grid.SetColumn(PreviewColumn, stackPreview ? 0 : 2);
        Grid.SetColumnSpan(PreviewColumn, stackPreview ? 5 : 1);
        Grid.SetRow(PreviewColumn, stackPreview ? 1 : 0);
        Grid.SetColumn(TimelineColumn, stackTimeline ? 0 : 4);
        Grid.SetColumnSpan(TimelineColumn, stackTimeline ? 5 : 1);
        Grid.SetRow(TimelineColumn, stackPreview ? 2 : stackTimeline ? 1 : 0);
    }

    private WorkspaceViewModel Vm => (WorkspaceViewModel)DataContext;
    private async void FindWindows(object sender, RoutedEventArgs e) => await Vm.RefreshDesktopWindowsAsync();
    private void EnrollWindow(object sender, RoutedEventArgs e) => Vm.EnrollDesktopWindow();
    private async void PreviewWindow(object sender, RoutedEventArgs e) => await Vm.PreviewDesktopWindowAsync();
    private void ReviewSelectedImage(object sender, RoutedEventArgs e) => Vm.BeginDesktopVision();
    private void ReleaseWindows(object sender, RoutedEventArgs e) { Vm.RevokeDesktopAccess(); Vm.RefreshDesktopWindowStatus(); }
    private async void OpenPractice(object sender, RoutedEventArgs e) => await Vm.OpenGraphicalPracticeAsync();
    private void Authorize(object sender, RoutedEventArgs e) => Vm.AuthorizeGraphicalWindow();
    private void ClosePractice(object sender, RoutedEventArgs e) => Vm.CloseGraphicalPractice();
    private async void Inspect(object sender, RoutedEventArgs e) => await Vm.InspectGraphicalWindowAsync();
    private async void Capture(object sender, RoutedEventArgs e) => await Vm.CaptureGraphicalPreviewAsync();
    private void StartObjective(object sender, RoutedEventArgs e) => Vm.BeginGraphicalObjective();
    private void StartVision(object sender, RoutedEventArgs e) => Vm.BeginVisionObjective();
    private async void InspectCalculator(object sender, RoutedEventArgs e) => await Vm.DiscoverCalculatorAsync();
    private async void AuthorizeCalculator(object sender, RoutedEventArgs e) => await Vm.AuthorizeCalculatorAsync();
    private void StartCalculator(object sender, RoutedEventArgs e) => Vm.BeginCalculatorObjective();
    private void RevokeCalculator(object sender, RoutedEventArgs e) => Vm.RevokeCalculatorAccess();
    private void SelectControl(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is WorkspaceViewModel vm) vm.GraphicalSelectedControl = (e.NewValue as GraphicalTreeItem)?.Observation;
    }
}
