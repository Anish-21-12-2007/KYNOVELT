using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace KYNOVELT.Desktop.Controls;

public partial class SystemPulse : UserControl
{
    private readonly SystemDiagnosticsService counters = new();
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromSeconds(1.5)
    };
    private Window? host;

    public SystemPulse()
    {
        InitializeComponent();
        timer.Tick += Sample;
        Loaded += (_, _) =>
        {
            host = Window.GetWindow(this);
            if (host != null) host.StateChanged += Refresh;
            Refresh(this, EventArgs.Empty);
        };
        Unloaded += (_, _) =>
        {
            timer.Stop();
            if (host != null) host.StateChanged -= Refresh;
            host = null;
        };
        IsVisibleChanged += (_, _) => Refresh(this, EventArgs.Empty);
    }

    internal bool IsSampling => timer.IsEnabled;

    private void Refresh(object? sender, EventArgs e)
    {
        if (!IsVisible || host is null || host.WindowState == WindowState.Minimized)
        {
            timer.Stop();
            return;
        }
        if (timer.IsEnabled) return;
        counters.ResetBaseline();
        Sample(this, EventArgs.Empty);
        timer.Start();
    }

    private void Sample(object? sender, EventArgs e)
    {
        var (cpu, memory) = counters.ReadLoad();
        Display(Cpu, CpuArc, cpu);
        Display(Memory, MemoryArc, memory);
    }

    private static void Display(TextBlock text, Ellipse arc, int? value)
    {
        text.Text = value.HasValue ? $"{value}%" : "—";
        arc.Visibility = value > 0 ? Visibility.Visible : Visibility.Hidden;
        // Dash lengths are multiples of the pen width, measured on the stroke centerline.
        double length = Math.PI * (32 - arc.StrokeThickness) / arc.StrokeThickness;
        arc.StrokeDashArray = [length * value.GetValueOrDefault() / 100, length];
    }
}
