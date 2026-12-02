using System.Windows;
using System.Windows.Controls;

namespace KYNOVELT.Desktop;

public partial class GraphicalView : UserControl
{
    public GraphicalView() => InitializeComponent();
    private WorkspaceViewModel Vm => (WorkspaceViewModel)DataContext;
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
