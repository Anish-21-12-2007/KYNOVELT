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
    private static readonly Brush Halo = CreateHalo();

    public WorkspaceSignal()
    {
        IsHitTestVisible = false;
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
        if (!IsAnimating)
        {
            BeginAnimation(PhaseProperty, null);
            return;
        }
        double seconds = Kind switch { SignalKind.Ribbon => 7.2, SignalKind.Thinking => 1.15, _ => 1.8 };
        var phase = new DoubleAnimation(0, 1, TimeSpan.FromSeconds(seconds)) { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(phase, Quality == "ultra" || Kind != SignalKind.Ribbon ? 60 : 30);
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

    private static Brush CreateHalo()
    {
        var halo = new RadialGradientBrush(Color.FromArgb(52, 114, 120, 255), Color.FromArgb(0, 114, 120, 255));
        halo.Freeze();
        return halo;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double phase = (double)GetValue(PhaseProperty);
        double angle = Math.Tau * phase;
        if (Kind == SignalKind.Sweep)
        {
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
            double x = IsAnimating ? (phase * 1.5 - .5) * w : w * .25;
            dc.DrawRoundedRectangle(Spectrum, null, new Rect(x, 0, w * .5, h), h / 2, h / 2);
            dc.Pop();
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

        // Two interlaced fans of light. Each strand shares a waist, with the two lobes out of phase.
        dc.DrawEllipse(Halo, null, new Point(w * .5, h * .5), w * .46, h * .5);
        for (int index = 0; index < 13; ++index)
        {
            double t = index / 12d;
            double shift = Math.Tau * t + angle;
            double left = (.23 + .075 * Math.Cos(angle)) * Math.Sin(shift);
            double right = (.24 + .075 * Math.Sin(angle)) * Math.Cos(shift + .6);
            double waist = .5 + .09 * Math.Cos(shift);
            var path = new StreamGeometry();
            using (var g = path.Open())
            {
                g.BeginFigure(new Point(0, h * .5), false, false);
                g.BezierTo(new Point(w * .20, h * .5), new Point(w * .29, h * (.5 - 2 * left)),
                    new Point(w * .5, h * waist), true, true);
                g.BezierTo(new Point(w * .71, h * (2 * waist - .5 + 2 * left)),
                    new Point(w * .73, h * (.5 + right)), new Point(w, h * .5), true, true);
            }
            path.Freeze();
            dc.PushOpacity(index % 4 == 0 ? .91 : .36);
            dc.DrawGeometry(null, index % 4 == 0 ? BrightPen : FinePen, path);
            dc.Pop();
        }
    }

    private static readonly Pen BrightPen = Stroke(1.65);
    private static readonly Pen FinePen = Stroke(.85);
    private static Pen Stroke(double width)
    {
        var pen = new Pen(Spectrum, width);
        pen.Freeze();
        return pen;
    }
}
