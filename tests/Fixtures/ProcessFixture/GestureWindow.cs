using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ProcessFixture;

internal static class GestureWindow
{
    private const int WmMouseHWheel = 0x020e;

    internal static int Run(string[] args)
    {
        using var dragStarted = EventWaitHandle.OpenExisting(args[1]);
        using var reset = EventWaitHandle.OpenExisting(args[2]);
        var scroll = new ScrollViewer
        {
            Width = 410,
            Height = 140,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Visible,
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            Content = new Border
            {
                Width = 830,
                Height = 1020,
                Background = Brushes.WhiteSmoke,
                Child = new TextBlock { Text = "Wheel over this nested surface", Margin = new Thickness(16) }
            }
        };
        AutomationProperties.SetName(scroll, "Nested scroll");
        AutomationProperties.SetAutomationId(scroll, "gesture-inner");

        var outerContent = new StackPanel { Height = 510, Background = Brushes.LightGray };
        outerContent.Children.Add(scroll);
        outerContent.Children.Add(new TextBlock { Text = "Outer scroll content", Margin = new Thickness(16) });
        var outer = new ScrollViewer
        {
            Width = 460,
            Height = 218,
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            Content = outerContent
        };
        AutomationProperties.SetName(outer, "Outer scroll");
        AutomationProperties.SetAutomationId(outer, "gesture-outer");

        var slider = new Slider
        {
            Width = 410,
            Height = 45,
            Margin = new Thickness(0, 12, 0, 0),
            Minimum = 0,
            Maximum = 100,
            Value = 20,
            IsSnapToTickEnabled = true,
            TickFrequency = 10,
            Background = Brushes.LightSteelBlue
        };
        AutomationProperties.SetName(slider, "Adjustment");
        AutomationProperties.SetAutomationId(slider, "gesture-slider");
        var otherSlider = new Slider
        {
            Width = slider.Width,
            Height = slider.Height,
            Minimum = slider.Minimum,
            Maximum = slider.Maximum,
            Value = slider.Value,
            Background = slider.Background
        };
        AutomationProperties.SetName(otherSlider, "Other adjustment");
        AutomationProperties.SetAutomationId(otherSlider, "gesture-other");

        var stack = new StackPanel { Margin = new Thickness(18), Background = Brushes.White };
        stack.Children.Add(outer);
        stack.Children.Add(slider);
        stack.Children.Add(otherSlider);
        var window = new Window
        {
            Title = "KYNOVELT gesture fixture",
            Width = 526,
            Height = 409,
            Content = stack,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize
        };

        void PublishState()
        {
            Console.WriteLine(FormattableString.Invariant(
                $"state {scroll.VerticalOffset:R} {scroll.HorizontalOffset:R} {outer.VerticalOffset:R} {slider.Value:R} {otherSlider.Value:R}"));
            Console.Out.Flush();
        }

        scroll.ScrollChanged += (_, _) => PublishState();
        outer.ScrollChanged += (_, _) => PublishState();
        slider.ValueChanged += (_, _) => PublishState();
        otherSlider.ValueChanged += (_, _) => PublishState();
        slider.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, _) =>
        {
            dragStarted.Set();
            Console.WriteLine("down");
            Console.Out.Flush();
        }), handledEventsToo: true);
        window.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) =>
        {
            Console.WriteLine("up");
            Console.Out.Flush();
        }), handledEventsToo: true);

        window.SourceInitialized += (_, _) =>
            ((HwndSource)PresentationSource.FromVisual(window)).AddHook((nint hwnd, int message, nint wParam,
                nint lParam, ref bool handled) =>
            {
                if (message != WmMouseHWheel) return 0;
                var at = scroll.PointFromScreen(new Point(unchecked((short)lParam), unchecked((short)(lParam >> 16))));
                if (at.X < 0 || at.X >= scroll.ViewportWidth || at.Y < 0 || at.Y >= scroll.ViewportHeight) return 0;
                int delta = unchecked((short)(wParam >> 16));
                scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset + 48 * (delta / 120.0));
                handled = true;
                return 0;
            });

        window.ContentRendered += (_, _) =>
        {
            if (slider.Template.FindName("PART_Track", slider) is not Track { Thumb: { } thumb } track)
                throw new InvalidOperationException("The gesture slider did not expose a track.");
            slider.Focus();
            var wheel = scroll.PointToScreen(new Point(45, 52));
            var start = thumb.PointToScreen(new Point(thumb.ActualWidth / 2, thumb.ActualHeight / 2));
            var trackEnd = track.PointToScreen(new Point(track.ActualWidth - thumb.ActualWidth / 2, 0));
            double endX = start.X + (trackEnd.X - start.X) * 0.75;
            var other = otherSlider.PointToScreen(new Point(otherSlider.ActualWidth / 2, otherSlider.ActualHeight / 2));
            static int Pixel(double value) => (int)Math.Round(value);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"ready {Pixel(wheel.X)} {Pixel(wheel.Y)} {Pixel(start.X)} {Pixel(start.Y)} {Pixel(endX)} {Pixel(other.X)} {Pixel(other.Y)}"));
            Console.Out.Flush();
            PublishState();
        };

        var dispatcher = Dispatcher.CurrentDispatcher;
        var resetWait = ThreadPool.RegisterWaitForSingleObject(reset, (_, _) =>
        {
            dispatcher.InvokeAsync(() =>
            {
                scroll.ScrollToVerticalOffset(0);
                scroll.ScrollToHorizontalOffset(0);
                outer.ScrollToVerticalOffset(0);
                slider.Value = 20;
                otherSlider.Value = 20;
                dispatcher.InvokeAsync(() =>
                {
                    PublishState();
                    Console.WriteLine("reset");
                    Console.Out.Flush();
                }, DispatcherPriority.ApplicationIdle);
            });
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        window.Closed += (_, _) => dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
        window.Show();
        try { Dispatcher.Run(); }
        finally { resetWait.Unregister(null); }
        return 0;
    }
}
