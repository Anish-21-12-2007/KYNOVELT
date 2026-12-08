using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Xunit;
using Xunit.Abstractions;

namespace KYNOVELT.Desktop.Layout.Tests;

public sealed class HudSurfaceLayoutTests(LayoutDispatcher host, ITestOutputHelper output) : IClassFixture<LayoutDispatcher>
{
    [Theory]
    [InlineData(1050, 680)]
    [InlineData(600, 440)]
    public void MemoryHintTracksTextWithoutObscuringInput(int width, int height) => host.Run(() =>
    {
        var data = new MemoryLayoutData();
        var view = new MemoryView { DataContext = data };
        var root = Page(view, width, height);
        var search = Named<TextBox>(root, "Search memory");
        var hint = Label(root, "Search memories...");
        Assert.False(hint.IsHitTestVisible);
        Assert.Equal(Visibility.Visible, hint.Visibility);
        Fits(hint, search, root);
        Fits(Named<TextBox>(root, "Memory content"), root, root);
        Assert.True(Named<TextBox>(root, "Memory content").ActualWidth > 145);
        Assert.Equal(Visibility.Visible, Label(root, "No memories stored yet.").Visibility);
        Assert.Equal(Visibility.Visible, Label(root, "No learned skills yet.").Visibility);
        Save(root, "memory-empty");

        search.SetCurrentValue(TextBox.TextProperty, "fixture");
        Settle(root);
        Assert.Equal("fixture", data.MemorySearchQuery);
        Assert.Equal(Visibility.Collapsed, hint.Visibility);
        Assert.Equal(Visibility.Visible, Label(root, "No matching memories.").Visibility);
        data.MemoryEntries.Add(new { Category = "ProjectFact", Key = "Fixture", UpdatedAtText = "Local", Content = "Synthetic layout sample." });
        data.SkillEntries.Add(new { Name = "Fixture skill", StepsCount = 2, Summary = "Synthetic workflow.", LastUsedText = "Never" });
        Settle(root);
        Assert.Equal(Visibility.Collapsed, Label(root, "No matching memories.").Visibility);
        Assert.Equal(Visibility.Collapsed, Label(root, "No matching skills.").Visibility);
        Fits(Label(root, "Synthetic layout sample."), root, root);
        Save(root, "memory-query");
        search.SetCurrentValue(TextBox.TextProperty, "");
        Settle(root);
        Assert.Equal(Visibility.Visible, hint.Visibility);
    });

    [Theory]
    [InlineData(1050, 680)]
    [InlineData(780, 500)]
    [InlineData(600, 440)]
    public void GraphicalActionsStayVisibleWhileTargetsScroll(int width, int height) => host.Run(() =>
    {
        var view = new GraphicalView { DataContext = new GraphicalLayoutData() };
        var root = Page(view, width, height);
        var scroll = (ScrollViewer)view.FindName("GraphicalScroll");
        var viewport = (ScrollContentPresenter)scroll.Template.FindName("PART_ScrollContentPresenter", scroll);
        Fits(ButtonWith(root, "Find windows"), viewport, root);
        var pinned = new[] { "Pause", "Emergency stop", "Preview Plan", "Execute Task", "Open Voice HUD" }.Select(text => ButtonWith(root, text)).ToArray();
        var bounds = pinned.Select(button => RectIn(button, root)).ToArray();
        Assert.All(pinned, button => Fits(button, root, root));
        Assert.All(pinned, FullCaption);
        Assert.True(scroll.ViewportHeight >= 120);
        Assert.True(Named<TextBox>(root, "Computer Use command composer").ActualWidth >= 100);
        Save(root, "graphical-top");
        scroll.ScrollToEnd();
        Settle(root);
        Assert.True(scroll.VerticalOffset > 0);
        Assert.Equal(0, scroll.ScrollableWidth);
        Assert.Equal(bounds, pinned.Select(button => RectIn(button, root)).ToArray());
        Save(root, "graphical-end");
        foreach (var button in Descendants<Button>(viewport).Where(button => button.ActualHeight > 0))
        {
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + RectIn(button, viewport).Top - 3);
            Settle(root);
            Fits(button, viewport, root);
            FullCaption(button);
        }
        view.DataContext = new GraphicalLayoutData { ComputerUseBadge = "Computer Use: On · " + new string('W', 200) };
        Settle(root);
        Assert.All(pinned, button => Fits(button, root, root));
        Fits(Label(root, "Computer use"), root, root);
    });

    [Theory]
    [InlineData(1280, 820)]
    [InlineData(1024, 656)]
    [InlineData(940, 710)]
    [InlineData(680, 560)]
    public void VoiceWindowKeepsTransportAndReviewReachable(int width, int height) => host.Run(() =>
    {
        var window = new VoiceModeWindow { Width = width, Height = height, WindowStartupLocation = WindowStartupLocation.Manual,
            ShowActivated = false, ShowInTaskbar = false };
        try
        {
            var panel = Assert.IsType<VoiceModePanel>(window.Content);
            window.Content = null;
            var handle = new WindowInteropHelper(window).EnsureHandle();
            Assert.True(GetWindowRect(handle, out var outer));
            Assert.True(GetClientRect(handle, out var client));
            var dips = HwndSource.FromHwnd(handle)!.CompositionTarget!.TransformFromDevice.Transform(new Vector(client.Right, client.Bottom));
            int clientWidth = (int)Math.Round(dips.X), clientHeight = (int)Math.Round(dips.Y);
            Assert.InRange(clientWidth, width - 40, width);
            Assert.InRange(clientHeight, height - 80, height);
            panel.DataContext = new VoiceLayoutData();
            var root = Page(panel, clientWidth, clientHeight, shell: false);
            var scroll = Descendants<ScrollViewer>(panel).First();
            var transport = new[] { "Start Listening", "Mute mic", "Test Voice", "Interrupt (Barge-In)" }.Select(text => Label(panel, text)).ToArray();
            Assert.All(transport, text => Fits(text, root, root));
            Fits(ButtonWith(root, "Emergency stop"), root, root);
            Fits(Named<TextBox>(root, "Local dictation transcript"), scroll, root);
            Fits(Named<TextBox>(root, "Spoken text"), scroll, root);
            Assert.False(panel.IsLoaded);
            Assert.Equal(0, scroll.ScrollableWidth);
            output.WriteLine($"Outer {width}x{height} DIP / {outer.Right - outer.Left}x{outer.Bottom - outer.Top} native px; client {clientWidth}x{clientHeight} DIP; vertical overflow {scroll.ScrollableHeight:F1} DIP.");
            Save(root, $"voice-{width}x{height}-top");
            if (width == 1280) Assert.InRange(scroll.ScrollableHeight, 0, 1);
            var before = transport.Select(text => RectIn(text, root)).ToArray();
            scroll.ScrollToEnd();
            Settle(root);
            Assert.Equal(before, transport.Select(text => RectIn(text, root)).ToArray());
            var download = ButtonWith(panel, "Download Offline Voice Models (Kokoro / SenseVoice)");
            Fits(download, scroll, root);
            Fits(Label(download, (string)download.Content), download, root);
            Fits(Named<Slider>(root, "Voice volume"), scroll, root);
            Fits(Named<Slider>(root, "Speech speed"), scroll, root);
            if (scroll.ScrollableHeight > 1) Save(root, $"voice-{width}x{height}-end");
        }
        finally { window.Close(); }
    });

    [Fact]
    public void VoicePanelFitsExact1280By820ContentRaster() => host.Run(() =>
    {
        var root = Page(new VoiceModePanel { DataContext = new VoiceLayoutData() }, 1280, 820, shell: false);
        var scroll = Descendants<ScrollViewer>(root).First();
        Assert.Equal(0, scroll.ScrollableHeight);
        Fits(Named<Slider>(root, "Speech speed"), scroll, root);
        Fits(Label(root, "Interrupt (Barge-In)"), root, root);
        Save(root, "voice-panel");
    });

    private static Border Page(FrameworkElement view, int width, int height, bool shell = true)
    {
        var root = new Border { Child = view, Background = (Brush)Application.Current.FindResource("Canvas"), UseLayoutRounding = true };
        TextElement.SetForeground(root, (Brush)Application.Current.FindResource("Ink"));
        if (shell)
        {
            TextElement.SetFontFamily(root, new FontFamily("Segoe UI Variable Text, Segoe UI"));
            TextElement.SetFontSize(root, 13);
        }
        TextOptions.SetTextFormattingMode(root, TextFormattingMode.Display);
        var size = new Size(width, height);
        root.Measure(size);
        root.Arrange(new Rect(size));
        Settle(root);
        return root;
    }

    private static void Settle(FrameworkElement root)
    {
        root.UpdateLayout();
        root.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        root.UpdateLayout();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static T Named<T>(FrameworkElement root, string name) where T : FrameworkElement =>
        Assert.Single(Descendants<T>(root), element => AutomationProperties.GetName(element) == name);
    private static TextBlock Label(FrameworkElement root, string text) => Assert.Single(Descendants<TextBlock>(root), label => label.Text == text);
    private static Button ButtonWith(FrameworkElement root, string text) => Assert.Single(Descendants<Button>(root), button => Equals(button.Content, text));
    private static Rect RectIn(FrameworkElement element, FrameworkElement root) => element.TransformToVisual(root).TransformBounds(new Rect(element.RenderSize));

    private static void FullCaption(Button button)
    {
        var presenter = Descendants<ContentPresenter>(button).First();
        var natural = new TextBlock { Text = Assert.IsType<string>(button.Content), FontFamily = button.FontFamily,
            FontSize = button.FontSize, FontWeight = button.FontWeight, FontStyle = button.FontStyle };
        TextOptions.SetTextFormattingMode(natural, TextOptions.GetTextFormattingMode(button));
        natural.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.True(presenter.ActualWidth + 2 >= natural.DesiredSize.Width,
            $"Caption '{button.Content}' needs {natural.DesiredSize.Width:F1} DIP, has {presenter.ActualWidth:F1} DIP");
        Fits(presenter, button, button);
    }

    private static void Fits(FrameworkElement element, FrameworkElement container, FrameworkElement root)
    {
        var expected = RectIn(container, root);
        expected.Inflate(1, 1);
        var actual = RectIn(element, root);
        Assert.True(actual.Width > 0 && actual.Height > 0 && expected.Contains(actual), $"{element} at {actual} outside {container.GetType().Name} {expected}");
    }

    private static void Save(FrameworkElement root, string name)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Round(root.ActualWidth), (int)Math.Round(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        string? destination = Environment.GetEnvironmentVariable("KYNOVELT_LAYOUT_CAPTURE_DIR");
        if (string.IsNullOrWhiteSpace(destination)) return;
        Directory.CreateDirectory(destination);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(destination, $"{name}-{bitmap.PixelWidth}x{bitmap.PixelHeight}.png"));
        encoder.Save(stream);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out ClientRect rect);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out ClientRect rect);
}

public sealed class LayoutDispatcher : IDisposable
{
    private readonly Thread thread;
    private readonly TaskCompletionSource<Dispatcher> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LayoutDispatcher()
    {
        thread = new Thread(() =>
        {
            try
            {
#pragma warning disable WPF0001
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown, ThemeMode = ThemeMode.Dark };
#pragma warning restore WPF0001
                foreach (string theme in new[] { "Dark", "Controls" })
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"/KYNOVELT.Desktop;component/Themes/{theme}.xaml", UriKind.Relative) });
                ready.SetResult(app.Dispatcher);
                Dispatcher.Run();
            }
            catch (Exception error) { ready.TrySetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public void Run(Action action) => ready.Task.GetAwaiter().GetResult().Invoke(action);
    public void Dispose()
    {
        if (ready.Task.IsCompletedSuccessfully) Run(() => Application.Current.Shutdown());
        thread.Join(TimeSpan.FromSeconds(5));
    }
}
