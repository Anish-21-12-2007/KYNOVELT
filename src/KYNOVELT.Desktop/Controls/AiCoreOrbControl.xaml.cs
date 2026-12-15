using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace KYNOVELT.Desktop.Controls;

public partial class AiCoreOrbControl : UserControl
{
    public static readonly DependencyProperty OrbStateProperty = DependencyProperty.Register(nameof(OrbState), typeof(string),
        typeof(AiCoreOrbControl), new PropertyMetadata("idle", OnVisualChanged));
    public static readonly DependencyProperty AudioLevelProperty = DependencyProperty.Register(nameof(AudioLevel), typeof(double),
        typeof(AiCoreOrbControl), new PropertyMetadata(0d, OnLevelChanged));
    public static readonly DependencyProperty QualityProperty = DependencyProperty.Register(nameof(Quality), typeof(string),
        typeof(AiCoreOrbControl), new PropertyMetadata("balanced", OnVisualChanged));

    // Frozen paths are shared by all the orbs, including miniature instances in the HUD.
    private const int SamplesPerTurn = 144;
    private static readonly Geometry Primary = Ribbon(0, 0);
    private static readonly Geometry Secondary = Ribbon(1.65, 0);
    private static readonly Geometry Front = Ribbon(0, 6);
    private static readonly Geometry Back = Ribbon(1.65, 5);
    private static readonly Geometry ScaleMarks = Dial();

    private readonly SolidColorBrush tint = new(Color.FromRgb(88, 223, 255));
    private Window? host;
    private string? palette;
    private bool disposed;
    internal bool IsAnimating { get; private set; }

    public AiCoreOrbControl()
    {
        InitializeComponent();
        Resources["OrbTint"] = tint;
        NearTrace.Data = Primary;
        FarTrace.Data = Secondary;
        NearRibbons.Data = Front;
        FarRibbons.Data = Back;
        Ticks.Data = ScaleMarks;
        SizeChanged += (_, _) =>
        {
            bool wide = ActualWidth >= 1.26 * ActualHeight;
            CoreLayers.Width = wide ? 580 : 420;
            OrbitalPlane.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        };
        Loaded += OnLoaded;
        Unloaded += (_, _) => Detach();
        IsVisibleChanged += (_, _) => SyncState();
    }

    public string OrbState { get => (string)GetValue(OrbStateProperty); set => SetValue(OrbStateProperty, value); }
    public double AudioLevel { get => (double)GetValue(AudioLevelProperty); set => SetValue(AudioLevelProperty, value); }
    public string Quality { get => (string)GetValue(QualityProperty); set => SetValue(QualityProperty, value); }

    private static void OnVisualChanged(DependencyObject source, DependencyPropertyChangedEventArgs _) => ((AiCoreOrbControl)source).SyncState();
    private static void OnLevelChanged(DependencyObject source, DependencyPropertyChangedEventArgs _) => ((AiCoreOrbControl)source).UpdateLevel();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (disposed) return;
        host = Window.GetWindow(this);
        if (host != null) host.StateChanged += OnWindowChanged;
        SystemParameters.StaticPropertyChanged += OnPreferenceChanged;
        SyncState();
    }

    private void Detach()
    {
        SystemParameters.StaticPropertyChanged -= OnPreferenceChanged;
        if (host != null) host.StateChanged -= OnWindowChanged;
        host = null;
        StopAnimations();
    }

    private void OnWindowChanged(object? sender, EventArgs e) => SyncState();
    private void OnPreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast))
            Dispatcher.InvokeAsync(SyncState);
    }

    private void SyncState()
    {
        if (disposed || CoreLayers == null) return;
        bool muted = OrbState == "muted";
        bool moving = !muted && IsLoaded && IsVisible && host is { WindowState: not WindowState.Minimized } &&
            Motion.Enabled && Quality != "lite";
        CoreLayers.Opacity = muted ? .55 : 1;
        SetPalette(moving);
        UpdateLevel();
        if (!moving)
        {
            StopAnimations();
            return;
        }

        // No render callback. The compositor rotates the same vector paths between audio updates.
        IsAnimating = true;
        bool fast = OrbState is "thinking" or "executing";
        Rotate(OuterRotation, fast ? 11 : 46, 1);
        Rotate(InnerRotation, fast ? 14 : 37, -1);
        Rotate(FlowRotation, fast ? 8 : 25, 1);
        bool attention = OrbState is "approval" or "recording" or "alert";
        var glow = new DoubleAnimation(attention ? .36 : .68, 1, TimeSpan.FromSeconds(attention ? .7 : 2.3))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Halo.BeginAnimation(OpacityProperty, glow);
    }

    private void Rotate(RotateTransform rotation, double seconds, int direction)
    {
        double start = rotation.Angle % 360;
        var turn = new DoubleAnimation(start, start + direction * 360, TimeSpan.FromSeconds(seconds))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Timeline.SetDesiredFrameRate(turn, Quality == "ultra" ? 60 : 30);
        rotation.BeginAnimation(RotateTransform.AngleProperty, turn);
    }

    private void StopAnimations()
    {
        if (!IsAnimating) return;
        IsAnimating = false;
        OuterRotation.BeginAnimation(RotateTransform.AngleProperty, null);
        InnerRotation.BeginAnimation(RotateTransform.AngleProperty, null);
        FlowRotation.BeginAnimation(RotateTransform.AngleProperty, null);
        Halo.BeginAnimation(OpacityProperty, null);
    }

    private void SetPalette(bool animate)
    {
        if (palette == OrbState) return;
        palette = OrbState;
        var color = OrbState switch
        {
            "listening" => Color.FromRgb(22, 225, 255),
            "speaking" => Color.FromRgb(44, 241, 184),
            "thinking" or "executing" => Color.FromRgb(164, 129, 255),
            "recording" or "alert" => Color.FromRgb(255, 60, 92),
            "approval" => Color.FromRgb(255, 182, 57),
            _ => Color.FromRgb(88, 223, 255)
        };
        void SetColor(Animatable target, DependencyProperty property, Color value)
        {
            var previous = (Color)target.GetValue(property);
            target.SetValue(property, value);
            target.BeginAnimation(property, animate
                ? new ColorAnimation(previous, value, TimeSpan.FromMilliseconds(275)) { FillBehavior = FillBehavior.Stop }
                : null);
        }

        SetColor(tint, SolidColorBrush.ColorProperty, color);
        SetColor(CoreColor, GradientStop.ColorProperty, Color.FromArgb(179, color.R, color.G, color.B));
        SetColor(HaloColor, GradientStop.ColorProperty, Color.FromArgb(66, color.R, color.G, color.B));
    }

    private void UpdateLevel()
    {
        if (disposed || ReactiveScale == null) return;
        double level = OrbState is "listening" or "speaking" && double.IsFinite(AudioLevel)
            ? Math.Sqrt(Math.Clamp(AudioLevel, 0, 1)) : 0;
        double scale = 1 + .10 * level;
        ReactiveScale.ScaleX = ReactiveScale.ScaleY = scale;
        SpeechCorona.Opacity = OrbState is "approval" or "recording" or "alert" ? 1 : .65 * level;
    }

    private static Point Polar(double angle, double radius) =>
        new(200 + radius * Math.Cos(angle), 200 + radius * Math.Sin(angle));

    private static Geometry Dial()
    {
        var path = new StreamGeometry();
        using (var context = path.Open())
        {
            for (int i = 0; i < 176; ++i)
            {
                double angle = i * Math.Tau / 176;
                double height = 5 + (i % 11 == 0 ? 5 : 0) + 14 * Math.Pow(Math.Abs(Math.Sin(3 * angle + .78)), 32);
                context.BeginFigure(Polar(angle, 145), false, false);
                context.LineTo(Polar(angle, 145 + height), true, false);
            }
        }
        path.Freeze();
        return path;
    }

    private static Geometry Ribbon(double phase, int strands)
    {
        var path = new StreamGeometry();
        using (var context = path.Open())
        {
            for (int n = -strands; n <= strands; n++)
            {
                if (n == 0 && strands > 0) continue;
                double offset = n == 0 ? 0 : (double)n / strands;
                for (int i = 0; i < SamplesPerTurn; ++i)
                {
                    double a = i * Math.Tau / SamplesPerTurn;
                    double radius = 120 + 8 * Math.Sin(4 * a + phase + 1.4 * offset)
                        + 7 * Math.Cos(7 * a + phase - 1.3 * offset)
                        + 4 * Math.Sin(11 * a + 1.8 * phase + .85 * offset)
                        + 9 * offset * Math.Cos(2 * a + phase);
                    if (i == 0) context.BeginFigure(Polar(a, radius), false, true);
                    else context.LineTo(Polar(a, radius), true, true);
                }
            }
        }
        path.Freeze();
        return path;
    }

    internal void DisposeHost()
    {
        disposed = true;
        Detach();
    }
}
