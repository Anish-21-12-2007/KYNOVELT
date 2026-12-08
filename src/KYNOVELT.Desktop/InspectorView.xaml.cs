using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using KYNOVELT.Core;

namespace KYNOVELT.Desktop;

public partial class InspectorView : UserControl
{
    public InspectorView() => InitializeComponent();
    private void Approve(object sender, RoutedEventArgs e) => Decide(sender, true);
    private void Deny(object sender, RoutedEventArgs e) => Decide(sender, false);
    private void SendAnswer(object sender, RoutedEventArgs e) =>
        ((WorkspaceViewModel)DataContext).SendClarification(((Button)sender).Tag as ApprovalRequest);
    private void Decide(object sender, bool approve) =>
        ((WorkspaceViewModel)DataContext).Decide(((Button)sender).Tag as ApprovalRequest, approve);

    private void OpenImagePreview(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel { IsReviewingVisionImage: true, VisionImagePreview: { } frame } vm) return;
        var preview = new Window
        {
            Owner = Window.GetWindow(this), Title = "KYNOVELT — Reviewed image", ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(SystemParameters.WorkArea.Width, frame.PixelWidth + 35),
            Height = Math.Min(SystemParameters.WorkArea.Height, frame.PixelHeight + 75),
            Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new Image { Source = frame, Width = frame.PixelWidth, Height = frame.PixelHeight, Stretch = Stretch.Uniform } }
        };
        void CloseWhenReviewEnds(object? _, System.ComponentModel.PropertyChangedEventArgs __)
        {
            if (!vm.IsReviewingVisionImage || !ReferenceEquals(vm.VisionImagePreview, frame)) preview.Close();
        }
        vm.PropertyChanged += CloseWhenReviewEnds;
        preview.Closed += (_, _) => vm.PropertyChanged -= CloseWhenReviewEnds;
        preview.KeyDown += (_, args) => { if (args.Key == Key.Escape) preview.Close(); };
        preview.Show();
    }
}
