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

    private TimeSpan? previousFrame;
    private double envelope, orbitSpeed = 11, pulse, phase;
    private bool animating;
    private readonly SolidColorBrush tint = new(Color.FromRgb(143, 185, 206));
    private string? palette;

    private void SetPalette()
    {
        if (palette == OrbState) return;
        palette = OrbState;
        var color = OrbState switch
        {
            "listening" => Color.FromRgb(22, 225, 255),
            "speaking" => Color.FromRgb(44, 241, 184),
            "thinking" or "executing" => Color.FromRgb(148, 117, 255),
            "recording" or "alert" => Color.FromRgb(255, 60, 92),
            "approval" => Color.FromRgb(255, 182, 57),
            _ => Color.FromRgb(143, 185, 206)
        };
        var duration = TimeSpan.FromMilliseconds(IsLoaded && SystemParameters.ClientAreaAnimation ? 320 : 0);
        ColorAnimation Fade(Color target) => new(target, duration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        tint.BeginAnimation(SolidColorBrush.ColorProperty, Fade(color));
        Bloom.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.ColorProperty, Fade(color));
        CoreLight.BeginAnimation(GradientStop.ColorProperty, Fade(Color.FromRgb(
            (byte)((color.R + 255) / 2), (byte)((color.G + 255) / 2), (byte)((color.B + 255) / 2))));
        CoreColor.BeginAnimation(GradientStop.ColorProperty, Fade(color));
        HaloColor.BeginAnimation(GradientStop.ColorProperty, Fade(Color.FromArgb(95, color.R, color.G, color.B)));
    }
    private bool disposed;

    public AiCoreOrbControl()
    {
        InitializeComponent();
        Resources["OrbTint"] = tint;
        Loaded += (_, _) => SyncState();
        Unloaded += (_, _) => StopAnimations();
        IsVisibleChanged += (_, _) => SyncState();
    }

    public string OrbState { get => (string)GetValue(OrbStateProperty); set => SetValue(OrbStateProperty, value); }
    public double AudioLevel { get => (double)GetValue(AudioLevelProperty); set => SetValue(AudioLevelProperty, value); }
    public string Quality { get => (string)GetValue(QualityProperty); set => SetValue(QualityProperty, value); }

    private static void OnVisualChanged(DependencyObject source, DependencyPropertyChangedEventArgs _) => ((AiCoreOrbControl)source).SyncState();

    private static void OnLevelChanged(DependencyObject source, DependencyPropertyChangedEventArgs _) =>
        ((AiCoreOrbControl)source).SyncStaticLevel();

    private void SyncState()
    {
        if (disposed || CoreLayers == null) return;
        SetPalette();
        bool muted = OrbState == "muted";
        CoreLayers.Opacity = muted ? 0.55 : OrbState == "idle" ? 0.79 : 1;
        bool shouldAnimate = !muted && IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation && Quality != "lite";
        if (!shouldAnimate)
        {
            StopAnimations();
            SyncStaticLevel();
            return;
        }
        if (animating) return;
        animating = true;
        CompositionTarget.Rendering += RenderFrame;
    }

    private double SpeechLevel => OrbState is "listening" or "speaking"
        ? Math.Sqrt(Math.Clamp(AudioLevel, 0, 1)) : 0;

    private void SyncStaticLevel()
    {
        if (disposed || animating || ReactiveScale == null) return;
        ReactiveScale.ScaleX = ReactiveScale.ScaleY = 1 + 0.15 * SpeechLevel;
        Halo.Opacity = OrbState == "muted" ? 0.20 : 0.8;
        SpeechCorona.Opacity = 0.4 * SpeechLevel;
    }

    private void RenderFrame(object? sender, EventArgs e)
    {
        var time = ((RenderingEventArgs)e).RenderingTime;
        double dt = previousFrame is { } previous ? Math.Clamp((time - previous).TotalSeconds, 0, 0.05) : 0;
        previousFrame = time;
        if (dt == 0) return;
        double level = SpeechLevel;
        double onset = Math.Max(0, level - envelope);
        envelope += (level - envelope) * (1 - Math.Exp(-dt * (level > envelope ? 21 : 7)));
        pulse = Math.Max(onset, pulse * Math.Exp(-dt * 11));
        double desiredSpeed = 11 + 68 * envelope + (OrbState is "thinking" or "executing" ? 24 : 0);
        orbitSpeed += (desiredSpeed - orbitSpeed) * (1 - Math.Exp(-dt * 6));
        OuterRotation.Angle = (OuterRotation.Angle + orbitSpeed * dt) % 360;
        InnerRotation.Angle = (InnerRotation.Angle - 0.72 * orbitSpeed * dt) % 360;
        bool waiting = OrbState is "recording" or "approval" or "thinking" or "executing";
        phase = (phase + dt * ((waiting ? .85 : .32) + 3.4 * envelope) * Math.Tau) % Math.Tau;
        double wave = 0.5 + 0.5 * Math.Sin(phase);
        ReactiveScale.ScaleX = ReactiveScale.ScaleY = 1 + 0.16 * envelope + 0.07 * pulse * wave;
        Halo.Opacity = Math.Clamp((waiting ? 0.43 + 0.55 * wave : 0.68 + 0.09 * wave) + 0.22 * envelope, 0, 1);
        SpeechCorona.Opacity = Math.Clamp(0.45 * envelope * wave + 0.55 * pulse, 0, 1);
    }

    private void StopAnimations()
    {
        if (!animating) return;
        CompositionTarget.Rendering -= RenderFrame;
        animating = false;
        previousFrame = null;
    }

    internal void DisposeHost()
    {
        StopAnimations();
        disposed = true;
    }
}
