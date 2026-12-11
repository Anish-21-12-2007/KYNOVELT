using System.Windows;
using System.Windows.Controls;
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

    private Storyboard? runningStoryboard;
    private bool disposed;

    public AiCoreOrbControl()
    {
        InitializeComponent();
        Loaded += (_, _) => SyncState();
        Unloaded += (_, _) => StopAnimations();
        IsVisibleChanged += (_, _) => SyncState();
    }

    public string OrbState { get => (string)GetValue(OrbStateProperty); set => SetValue(OrbStateProperty, value); }
    public double AudioLevel { get => (double)GetValue(AudioLevelProperty); set => SetValue(AudioLevelProperty, value); }
    public string Quality { get => (string)GetValue(QualityProperty); set => SetValue(QualityProperty, value); }

    private static void OnVisualChanged(DependencyObject source, DependencyPropertyChangedEventArgs _) => ((AiCoreOrbControl)source).SyncState();

    private static void OnLevelChanged(DependencyObject source, DependencyPropertyChangedEventArgs _) => ((AiCoreOrbControl)source).SyncLevel();

    private void SyncState()
    {
        if (disposed || CoreLayers == null) return;
        StopAnimations();
        bool muted = OrbState == "muted";
        CoreLayers.Opacity = muted ? 0.55 : OrbState == "idle" ? 0.79 : 1;
        Halo.Opacity = muted ? 0.20 : 0.88;
        SpeechCorona.Opacity = OrbState is "thinking" or "executing" ? 0.27 : 0;
        SyncLevel();
        if (muted || !IsLoaded || !IsVisible || !SystemParameters.ClientAreaAnimation || Quality == "lite") return;
        string animation = OrbState switch
        {
            "thinking" or "executing" => "OrbitActive",
            "speaking" => "OrbitSpeaking",
            _ => "OrbitDrift"
        };
        runningStoryboard = (Storyboard)FindResource(animation);
        runningStoryboard.Begin(this, isControllable: true);
    }

    private void SyncLevel()
    {
        if (disposed || ReactiveScale == null) return;
        double scale = OrbState is "listening" or "speaking"
            ? 1 + Math.Sqrt(Math.Clamp(AudioLevel, 0, 1)) * 0.15 : 1;
        if (!IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            ReactiveScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, null);
            ReactiveScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, null);
            ReactiveScale.ScaleX = ReactiveScale.ScaleY = scale;
            return;
        }
        var motion = new DoubleAnimation(ReactiveScale.ScaleX, scale, TimeSpan.FromMilliseconds(100))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        ReactiveScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, motion);
        ReactiveScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, motion);
    }

    private void StopAnimations()
    {
        runningStoryboard?.Remove(this);
        runningStoryboard = null;
    }

    internal void DisposeHost()
    {
        StopAnimations();
        disposed = true;
    }
}
