using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace KYNOVELT.Desktop.Controls;

/// <summary>
/// Lightweight native WPF animated vector orb driven by smooth radial gradients and Storyboards.
/// </summary>
public partial class AiCoreOrbControl : UserControl
{
    public static readonly DependencyProperty OrbStateProperty =
        DependencyProperty.Register(nameof(OrbState), typeof(string), typeof(AiCoreOrbControl),
            new PropertyMetadata("idle", OnVisualPropertyChanged));

    public static readonly DependencyProperty AudioLevelProperty =
        DependencyProperty.Register(nameof(AudioLevel), typeof(double), typeof(AiCoreOrbControl),
            new PropertyMetadata(0.0, OnAudioLevelChanged));

    public static readonly DependencyProperty QualityProperty =
        DependencyProperty.Register(nameof(Quality), typeof(string), typeof(AiCoreOrbControl),
            new PropertyMetadata("balanced"));

    private string? activeStoryboardKey;
    private bool disposed;
    private ScaleTransform[]? audioBars;
    private static readonly double[] BarWeights = [0.48, 0.76, 1.0, 0.82, 0.53];

    public AiCoreOrbControl()
    {
        InitializeComponent();
        audioBars = [AudioBar1, AudioBar2, AudioBar3, AudioBar4, AudioBar5];
        Loaded += (_, _) => SyncOrbState();
        Unloaded += (_, _) => StopActiveStoryboard();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) SyncOrbState();
            else StopActiveStoryboard();
        };
    }

    public string OrbState
    {
        get => (string)GetValue(OrbStateProperty);
        set => SetValue(OrbStateProperty, value);
    }

    public double AudioLevel
    {
        get => (double)GetValue(AudioLevelProperty);
        set => SetValue(AudioLevelProperty, value);
    }

    public string Quality
    {
        get => (string)GetValue(QualityProperty);
        set => SetValue(QualityProperty, value);
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AiCoreOrbControl control)
            control.SyncOrbState();
    }

    private static void OnAudioLevelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AiCoreOrbControl control)
            control.ApplyAudioLevel();
    }

    private void ApplyAudioLevel()
    {
        double level = Math.Clamp(AudioLevel, 0.0, 1.0);
        string state = (OrbState ?? "idle").Trim().ToLowerInvariant();
        double gain = state switch
        {
            "listening" => 0.22,
            "speaking" => 0.26,
            _ => 0.08
        };
        double scale = 1.0 + level * gain;
        AudioLevelScale.ScaleX = scale;
        AudioLevelScale.ScaleY = scale;
        if (state == "speaking")
            WaveRing.Opacity = Math.Clamp(0.25 + level * 0.7, 0.2, 0.95);

        if (audioBars == null || !IsVisible || state is not ("listening" or "speaking")) return;
        double amplitude = Math.Sqrt(level);
        for (int i = 0; i < audioBars.Length; i++)
        {
            double height = 0.13 + 0.87 * amplitude * BarWeights[i];
            var bar = audioBars[i];
            if (Math.Abs(bar.ScaleY - height) < 0.025) continue;
            var ease = new DoubleAnimation(bar.ScaleY, height, TimeSpan.FromMilliseconds(85))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            if (SystemParameters.ClientAreaAnimation)
                bar.BeginAnimation(ScaleTransform.ScaleYProperty, ease, HandoffBehavior.SnapshotAndReplace);
            else
                bar.ScaleY = height;
        }
    }

    private void SyncOrbState()
    {
        if (disposed) return;

        string state = (OrbState ?? "idle").Trim().ToLowerInvariant();

        (Color highlight, Color mid, Color deep, Color haloInner, Color haloMid, string storyboardKey, double orbitOpacity, double waveOpacity) = state switch
        {
            "listening" => (
                Color.FromRgb(0xE4, 0xE6, 0xFF),
                Color.FromRgb(0x83, 0x86, 0xDC),
                Color.FromRgb(0x2C, 0x30, 0x62),
                Color.FromArgb(0x70, 0x82, 0x85, 0xEE),
                Color.FromArgb(0x28, 0x82, 0x85, 0xEE),
                "ListeningStoryboard",
                0.55,
                0.0),
            "thinking" or "executing" => (
                Color.FromRgb(0xE0, 0xE7, 0xFF),
                Color.FromRgb(0x5E, 0x6A, 0xD2),
                Color.FromRgb(0x27, 0x2E, 0x6B),
                Color.FromArgb(0x78, 0x5E, 0x6A, 0xD2),
                Color.FromArgb(0x32, 0x5E, 0x6A, 0xD2),
                "ThinkingStoryboard",
                0.92,
                0.0),
            "speaking" => (
                Color.FromRgb(0xC7, 0xD2, 0xFE),
                Color.FromRgb(0x81, 0x8C, 0xF8),
                Color.FromRgb(0x31, 0x2E, 0x81),
                Color.FromArgb(0x80, 0x81, 0x8C, 0xF8),
                Color.FromArgb(0x34, 0x5E, 0x6A, 0xD2),
                "SpeakingStoryboard",
                0.65,
                0.45),
            "alert" => (
                Color.FromRgb(0xFE, 0xCA, 0xCA),
                Color.FromRgb(0xEF, 0x44, 0x44),
                Color.FromRgb(0x5C, 0x19, 0x19),
                Color.FromArgb(0x75, 0xEF, 0x44, 0x44),
                Color.FromArgb(0x2C, 0xEF, 0x44, 0x44),
                "AlertStoryboard",
                0.25,
                0.0),
            _ => (
                Color.FromRgb(0xC7, 0xD2, 0xFE),
                Color.FromRgb(0x5E, 0x6A, 0xD2),
                Color.FromRgb(0x1E, 0x24, 0x48),
                Color.FromArgb(0x60, 0x5E, 0x6A, 0xD2),
                Color.FromArgb(0x24, 0x5E, 0x6A, 0xD2),
                "IdleStoryboard",
                0.30,
                0.0)
        };

        bool showWaveform = state is "listening" or "speaking";
        AudioBars.Visibility = showWaveform ? Visibility.Visible : Visibility.Collapsed;
        CoreSphere.Opacity = showWaveform ? 0.25 : 0.90;
        CoreHighlight.Color = highlight;
        CoreMid.Color = mid;
        CoreDeep.Color = deep;
        HaloStopInner.Color = haloInner;
        HaloStopMid.Color = haloMid;
        OrbitStop1.Color = highlight;
        InnerOrbitBrush.Color = mid;
        OrbitShimmer.Opacity = orbitOpacity;
        InnerOrbit.Opacity = orbitOpacity * 0.55;
        WaveRing.Opacity = waveOpacity;
        if (state != "listening")
            PulseRing.Opacity = 0;

        ApplyAudioLevel();

        if (!IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            StopActiveStoryboard();
            return;
        }

        if (!string.Equals(activeStoryboardKey, storyboardKey, StringComparison.Ordinal))
        {
            StopActiveStoryboard();
            if (TryFindResource(storyboardKey) is Storyboard sb)
            {
                activeStoryboardKey = storyboardKey;
                sb.Begin(this, isControllable: true);
            }
        }
    }

    private void StopActiveStoryboard()
    {
        if (activeStoryboardKey != null && TryFindResource(activeStoryboardKey) is Storyboard sb)
            sb.Stop(this);
        activeStoryboardKey = null;
    }

    internal void DisposeHost()
    {
        disposed = true;
        StopActiveStoryboard();
    }
}
