using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace KYNOVELT.Desktop.Controls;

public partial class AiCoreOrbControl : UserControl
{
    public static readonly DependencyProperty OrbStateProperty =
        DependencyProperty.Register(nameof(OrbState), typeof(string), typeof(AiCoreOrbControl),
            new PropertyMetadata("idle", OnVisualPropertyChanged));

    public static readonly DependencyProperty AudioLevelProperty =
        DependencyProperty.Register(nameof(AudioLevel), typeof(double), typeof(AiCoreOrbControl),
            new PropertyMetadata(0.0, OnVisualPropertyChanged));

    public static readonly DependencyProperty QualityProperty =
        DependencyProperty.Register(nameof(Quality), typeof(string), typeof(AiCoreOrbControl),
            new PropertyMetadata("balanced", OnVisualPropertyChanged));

    private readonly DispatcherTimer animTimer;
    private bool initializingWebView, webViewReady, disposed;
    private double phase;

    public AiCoreOrbControl()
    {
        InitializeComponent();
        animTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Background, OnTick, Dispatcher);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => SyncAnimationTimer();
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

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SyncOrbState();
        SyncAnimationTimer();
        if (!webViewReady && !initializingWebView && WebHudEnvironment.HasModule("ai-core"))
            _ = InitializeWebViewAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        animTimer.Stop();
    }

    private void SyncAnimationTimer()
    {
        if (disposed) return;
        if (IsVisible && !webViewReady)
            animTimer.Start();
        else
            animTimer.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsVisible || webViewReady) return;
        string state = (OrbState ?? "idle").Trim().ToLowerInvariant();
        double speed = state switch
        {
            "executing" => 2.6,
            "thinking" => 2.0,
            "alert" => 2.8,
            "speaking" => 1.8,
            "listening" => 1.4,
            _ => 0.75
        };

        phase += 0.08 * speed;
        OuterSpin.Angle = (OuterSpin.Angle + 1.1 * speed) % 360.0;
        InnerSpin.Angle = (InnerSpin.Angle - 1.6 * speed + 360.0) % 360.0;
        double level = Math.Clamp(AudioLevel, 0.0, 1.0);
        double pulse = 1.0 + Math.Sin(phase) * 0.04 + level * 0.14;
        CoreScale.ScaleX = pulse;
        CoreScale.ScaleY = pulse;
    }

    private async Task InitializeWebViewAsync()
    {
        if (initializingWebView || webViewReady || disposed) return;
        initializingWebView = true;
        try
        {
            var env = await WebHudEnvironment.GetEnvironmentAsync();
            if (env == null || disposed) return;
            await OrbWebView.EnsureCoreWebView2Async(env);
            if (disposed || OrbWebView.CoreWebView2 == null) return;

            var core = OrbWebView.CoreWebView2;
            if (!WebHudEnvironment.ConfigureLocalHudWebView(core, "ai-core")) return;

            core.WebMessageReceived += OnCoreWebMessage;
            OrbWebView.Source = new Uri($"https://{WebHudEnvironment.VirtualHost}/ai-core/index.html");
        }
        catch
        {
            // Keep smooth WPF fallback active when WebView2 is unavailable
        }
        finally
        {
            initializingWebView = false;
        }
    }

    private void OnCoreWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (disposed || !WebHudEnvironment.IsModuleDocument(e.Source, "ai-core")) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            if (doc.RootElement.TryGetProperty("type", out var typeEl) && typeEl.GetString() == "ready")
            {
                webViewReady = true;
                OrbWebView.Visibility = Visibility.Visible;
                FallbackVisual.Visibility = Visibility.Collapsed;
                animTimer.Stop();
                PushStateToWebView();
            }
        }
        catch
        {
            // Ignore malformed telemetry packets
        }
    }

    private void SyncOrbState()
    {
        string state = (OrbState ?? "idle").Trim().ToLowerInvariant();
        string quality = (Quality ?? "balanced").Trim().ToUpperInvariant();
        StateBadge.Text = $"AI CORE · {state.ToUpperInvariant()}";
        QualityBadge.Text = quality;

        string brushKey = state switch
        {
            "executing" => "HudOnline",
            "alert" => "HudDanger",
            "thinking" => "HudCyanBright",
            "speaking" => "Accent",
            "listening" => "HudCyanBright",
            _ => "HudOnline"
        };
        if (TryFindResource(brushKey) is Brush b)
        {
            StateDot.Fill = b;
            OuterRing.Stroke = b;
            PulseCore.BorderBrush = b;
        }

        string innerKey = state switch
        {
            "alert" => "HudDanger",
            "thinking" => "HudPurple",
            "executing" => "Accent",
            "speaking" => "HudCyanBright",
            "listening" => "HudOnline",
            _ => "HudCyanBright"
        };
        if (TryFindResource(innerKey) is Brush innerBrush)
            InnerRing.Stroke = innerBrush;

        if (webViewReady)
            PushStateToWebView();
    }

    private void PushStateToWebView()
    {
        if (!webViewReady || disposed || OrbWebView.CoreWebView2 == null) return;
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "setState",
                state = (OrbState ?? "idle").Trim().ToLowerInvariant(),
                level = Math.Clamp(AudioLevel, 0.0, 1.0),
                quality = (Quality ?? "balanced").Trim().ToLowerInvariant(),
                transparent = true,
                hud = false
            });
            OrbWebView.CoreWebView2.PostWebMessageAsJson(payload);
        }
        catch
        {
            // Ignore transient disposal races
        }
    }

    internal void DisposeHost()
    {
        disposed = true;
        animTimer.Stop();
        try
        {
            if (OrbWebView.CoreWebView2 != null)
                OrbWebView.CoreWebView2.WebMessageReceived -= OnCoreWebMessage;
            OrbWebView.Dispose();
        }
        catch
        {
            // Ignore teardown race
        }
    }
}
