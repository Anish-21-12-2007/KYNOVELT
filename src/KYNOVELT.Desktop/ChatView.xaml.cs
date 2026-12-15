using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using KYNOVELT.Core;
using KYNOVELT.Desktop.Controls;

namespace KYNOVELT.Desktop;

public partial class ChatView : UserControl
{
    public ChatView()
    {
        InitializeComponent();
        SizeChanged += (_, _) =>
        {
            QuickActions.Columns = ActualWidth < 600 ? 2 : 4;
            // Four timers and labels need enough room. The complete list remains expandable.
            RecentActivity.Visibility = ActualWidth >= 764 ? Visibility.Visible : Visibility.Collapsed;
        };
    }
    private WorkspaceViewModel Vm => (WorkspaceViewModel)DataContext;

    private void EnterItem(object sender, RoutedEventArgs e)
    {
        if (!Motion.Enabled || sender is not FrameworkElement item ||
            item.RenderTransform is TranslateTransform) return;
        var container = ItemsControl.ContainerFromElement(null, item);
        var list = container == null ? null : ItemsControl.ItemsControlFromItemContainer(container);
        int index = list?.ItemContainerGenerator.IndexFromContainer(container!) ?? 0;
        if (list != null && index < list.Items.Count - 4) return;
        Motion.Reveal(item, Entrance.Rise, Math.Max(0, index % 4) * 30);
    }

    private void EditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
        Vm.Send.Execute(null);
        e.Handled = true;
    }

    private void OnScroll(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange > 0 && e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - e.ExtentHeightChange - 2)
            MessagesScroll.ScrollToEnd();
    }

    private void StartPrompt(object sender, RoutedEventArgs e)
    {
        if (!Vm.Editable || sender is not Button { Tag: string prefix }) return;
        if (string.IsNullOrWhiteSpace(Vm.Input)) Vm.Input = prefix;
        Editor.Focus();
        Editor.CaretIndex = Editor.Text.Length;
    }

    private void SpeakMessage(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Message msg })
            _ = Vm.SpeakReplyAsync(msg.DisplayText);
    }

    private void CopyMessage(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Message msg } && !string.IsNullOrEmpty(msg.DisplayText))
        {
            try { Clipboard.SetText(msg.DisplayText); ConfirmCopy((Button)sender); }
            catch (System.Runtime.InteropServices.ExternalException) { }
        }
    }

    private void CopyCode(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ReplyPart part } && part.Text.Length != 0)
        {
            try { Clipboard.SetText(part.Text); ConfirmCopy((Button)sender); }
            catch (System.Runtime.InteropServices.ExternalException) { }
        }
    }

    private static void ConfirmCopy(Button button)
    {
        var receipt = new ObjectAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(1300),
            FillBehavior = FillBehavior.Stop,
            KeyFrames = { new DiscreteObjectKeyFrame("✓", TimeSpan.Zero) }
        };
        button.BeginAnimation(ContentControl.ContentProperty, receipt);
        if (Motion.Enabled)
            button.BeginAnimation(OpacityProperty, new DoubleAnimation(.45, 1, TimeSpan.FromMilliseconds(170))
                { FillBehavior = FillBehavior.Stop });
    }

    private void OpenProviderSettings(object sender, RoutedEventArgs e)
    {
        Vm.SettingsTabIndex = 0;
        Vm.Settings.Execute(null);
    }

    private void OpenFolderMenu(object sender, RoutedEventArgs e) => OpenComposerMenu(sender);

    private void OpenPermissionMenu(object sender, RoutedEventArgs e) => OpenComposerMenu(sender);

    private static void OpenComposerMenu(object sender)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.IsOpen = true;
    }

    private void SelectPermissionMode(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) window.SelectMode(sender, e);
    }

    private void Approve(object sender, RoutedEventArgs e) => Decide(sender, true);
    private void Deny(object sender, RoutedEventArgs e) => Decide(sender, false);
    private void Decide(object sender, bool approve) => Vm.Decide(((Button)sender).Tag as ApprovalRequest, approve);

    private void SendAnswer(object sender, RoutedEventArgs e) =>
        Vm.SendClarification(((Button)sender).Tag as ApprovalRequest);

    private void OpenImagePreview(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkspaceViewModel { IsReviewingVisionImage: true, VisionImagePreview: { } frame } vm) return;
        var preview = new Window
        {
            Owner = Window.GetWindow(this),
            Title = "KYNOVELT — Reviewed image",
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(SystemParameters.WorkArea.Width, frame.PixelWidth + 35),
            Height = Math.Min(SystemParameters.WorkArea.Height, frame.PixelHeight + 75),
            Background = FindResource("Canvas") as System.Windows.Media.Brush,
            Content = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new Image
                {
                    Source = frame,
                    Width = frame.PixelWidth,
                    Height = frame.PixelHeight,
                    Stretch = System.Windows.Media.Stretch.Uniform
                }
            }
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
