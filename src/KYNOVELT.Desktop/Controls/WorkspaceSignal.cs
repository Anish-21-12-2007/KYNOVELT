using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace KYNOVELT.Desktop.Controls;

public enum SignalKind { Ribbon, Thinking, Sweep }

/// <summary>A small native drawing surface. Only its own bounds are invalidated by the phase clock.</summary>
public sealed class WorkspaceSignal : FrameworkElement
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind),
        typeof(SignalKind), typeof(WorkspaceSignal), new FrameworkPropertyMetadata(SignalKind.Ribbon,
            FrameworkPropertyMetadataOptions.AffectsRender, Refresh));
    public static readonly DependencyProperty QualityProperty = DependencyProperty.Register(nameof(Quality),
        typeof(string), typeof(WorkspaceSignal), new PropertyMetadata("balanced", Refresh));
    private static readonly DependencyProperty PhaseProperty = DependencyProperty.Register("Phase",
        typeof(double), typeof(WorkspaceSignal), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public SignalKind Kind { get => (SignalKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public string Quality { get => (string)GetValue(QualityProperty); set => SetValue(QualityProperty, value); }
    private Window? host;
    internal bool IsAnimating { get; private set; }
    private static readonly Brush Spectrum = CreateSpectrum();
    private static readonly Lazy<Brush> Ribbon = new(CreateRibbon);
    private readonly ScaleTransform swell = new();

    public WorkspaceSignal()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        RenderTransformOrigin = new(.5, .5);
        RenderTransform = swell;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateClock();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        host = Window.GetWindow(this);
        if (host != null) host.StateChanged += OnWindowChanged;
        SystemParameters.StaticPropertyChanged += OnPreferenceChanged;
        UpdateClock();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= OnPreferenceChanged;
        if (host != null) host.StateChanged -= OnWindowChanged;
        host = null;
        UpdateClock();
    }

    private void OnWindowChanged(object? sender, EventArgs e) => UpdateClock();
    private void OnPreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast))
            Dispatcher.InvokeAsync(UpdateClock);
    }

    private static void Refresh(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((WorkspaceSignal)d).UpdateClock();

    private void UpdateClock()
    {
        IsAnimating = host != null && host.WindowState != WindowState.Minimized && IsLoaded && IsVisible &&
            Motion.Enabled && Quality != "lite";
        BeginAnimation(PhaseProperty, null);
        swell.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        if (!IsAnimating) return;
        if (Kind == SignalKind.Ribbon)
        {
            swell.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(.90, 1.08, TimeSpan.FromSeconds(6))
                {
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                    AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever
                });
            return;
        }
        double seconds = Kind == SignalKind.Thinking ? 1.15 : 1.8;
        var phase = new DoubleAnimation(0, 1, TimeSpan.FromSeconds(seconds)) { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(phase, 60);
        BeginAnimation(PhaseProperty, phase);
    }

    private static Brush CreateSpectrum()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, .5), EndPoint = new Point(1, .5),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, 54, 202, 233), 0),
                new GradientStop(Color.FromRgb(51, 198, 228), .21),
                new GradientStop(Color.FromRgb(119, 131, 251), .48),
                new GradientStop(Color.FromRgb(185, 131, 248), .76),
                new GradientStop(Color.FromArgb(0, 159, 114, 255), 1)
            }
        };
        brush.Freeze();
        return brush;
    }

    // Draw the two filaments and their light points once. The compositor animates
    // a transform of the retained drawing, without rebuilding geometry per frame.
    private static Brush CreateRibbon()
    {
        var drawing = new DrawingGroup();
        var random = new Random(29);
        using (var dc = drawing.Open())
        {
            var glow = new RadialGradientBrush(Color.FromArgb(82, 76, 198, 255), Color.FromArgb(0, 76, 198, 255));
            foreach (int side in new[] { -1, 1 })
            {
                var spectrum = new LinearGradientBrush
                {
                    StartPoint = new Point(600, 150), EndPoint = new Point(side < 0 ? 0 : 1200, 150),
                    MappingMode = BrushMappingMode.Absolute,
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0, 93, 214, 253), 0),
                        new GradientStop(Color.FromRgb(91, 215, 252), .24),
                        new GradientStop(side < 0 ? Color.FromRgb(75, 191, 246) : Color.FromRgb(143, 128, 255), .61),
                        new GradientStop(Color.FromArgb(0, 94, 151, 251), 1)
                    }
                };
                for (int i = 0; i < 31; i++)
                {
                    double v = i / 30d;
                    var strand = new StreamGeometry();
                    using (var path = strand.Open())
                    {
                        path.BeginFigure(new Point(600, 150), false, false);
                        path.BezierTo(new Point(600 + side * 227, 150 - side * (22 + v * 126)),
                            new Point(600 + side * 236, 150 + side * (147 - v * 126)),
                            new Point(600 + side * 394, 150 + side * (15 - v * 69)), true, true);
                        path.BezierTo(new Point(600 + side * 474, 150 - side * (52 + v * 40)),
                            new Point(600 + side * 535, 150 + side * (56 - v * 44)),
                            new Point(600 + side * 605, 150 - side * (36 - v * 96)), true, true);
                    }
                    dc.PushOpacity(i is 2 or 27 ? .59 : .12 + .15 * v);
                    dc.DrawGeometry(null, new Pen(spectrum, i is 2 or 27 ? 1.4 : .78), strand);
                    dc.Pop();
                }
                // Batch the star field so software rendering also draws just two paths per side.
                foreach (double radius in new[] { .54, 1.05 })
                {
                    var points = new StreamGeometry();
                    using (var path = points.Open())
                    {
                        int count = radius < 1 ? 320 : 62;
                        for (int i = 0; i < count; i++)
                        {
                            var p = new Point(600 + side * 600 * random.NextDouble(),
                                150 + 259 * (random.NextDouble() - .5) * random.NextDouble());
                            if (radius > 1 && i % 9 == 0) dc.DrawEllipse(glow, null, p, 5, 5);
                            path.BeginFigure(new Point(p.X - radius, p.Y), true, true);
                            path.LineTo(new Point(p.X, p.Y + radius), true, false);
                            path.LineTo(new Point(p.X + radius, p.Y), true, false);
                            path.LineTo(new Point(p.X, p.Y - radius), true, false);
                        }
                    }
                    dc.PushOpacity(radius > 1 ? .84 : .57);
                    dc.DrawGeometry(spectrum, null, points);
                    dc.Pop();
                }
            }
        }
        var brush = new DrawingBrush(drawing)
        {
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 1200, 300)
        };
        brush.Freeze();
        return brush;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double phase = (double)GetValue(PhaseProperty);
        double angle = Math.Tau * phase;
        if (Kind == SignalKind.Sweep)
        {
            double x = IsAnimating ? (phase * 1.5 - .5) * w : w * .25;
            dc.DrawRoundedRectangle(Spectrum, null, new Rect(x, 0, w * .5, h), h / 2, h / 2);
            return;
        }
        if (Kind == SignalKind.Thinking)
        {
            var dot = (Brush)FindResource("Accent");
            for (int i = 0; i < 3; ++i)
            {
                var lift = IsAnimating ? Math.Max(0, Math.Sin(angle - i * .95)) : 0;
                dc.PushOpacity(.65 + .35 * lift);
                double radius = 2 + .4 * lift;
                dc.DrawEllipse(dot, null, new Point(w * (i + .5) / 3, h * .6 - 4 * lift), radius, radius);
                dc.Pop();
            }
            return;
        }

        dc.DrawRectangle(Ribbon.Value, null, new Rect(0, 0, w, h));
    }
}
