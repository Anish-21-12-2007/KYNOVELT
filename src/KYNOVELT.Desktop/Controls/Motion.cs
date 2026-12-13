using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace KYNOVELT.Desktop.Controls;

public enum Entrance { None, Page, Drawer, Rise, Pop, Underline, Fade }
public enum ButtonPose { Rest, Hover, Pressed }

/// <summary>Render-only transitions. The control's layout and command hit area stay fixed.</summary>
public static class Motion
{
    public static readonly DependencyProperty EnterProperty = DependencyProperty.RegisterAttached(
        "Enter", typeof(Entrance), typeof(Motion), new PropertyMetadata(Entrance.None, EntranceChanged));
    public static readonly DependencyProperty DelayProperty = DependencyProperty.RegisterAttached(
        "Delay", typeof(int), typeof(Motion), new PropertyMetadata(0));
    public static readonly DependencyProperty PoseProperty = DependencyProperty.RegisterAttached(
        "Pose", typeof(ButtonPose), typeof(Motion), new PropertyMetadata(ButtonPose.Rest, PoseChanged));
    public static readonly DependencyProperty TurnProperty = DependencyProperty.RegisterAttached(
        "Turn", typeof(bool), typeof(Motion), new PropertyMetadata(false, TurnChanged));

    public static Entrance GetEnter(DependencyObject d) => (Entrance)d.GetValue(EnterProperty);
    public static void SetEnter(DependencyObject d, Entrance value) => d.SetValue(EnterProperty, value);
    public static int GetDelay(DependencyObject d) => (int)d.GetValue(DelayProperty);
    public static void SetDelay(DependencyObject d, int value) => d.SetValue(DelayProperty, value);
    public static ButtonPose GetPose(DependencyObject d) => (ButtonPose)d.GetValue(PoseProperty);
    public static void SetPose(DependencyObject d, ButtonPose value) => d.SetValue(PoseProperty, value);
    public static bool GetTurn(DependencyObject d) => (bool)d.GetValue(TurnProperty);
    public static void SetTurn(DependencyObject d, bool value) => d.SetValue(TurnProperty, value);

    internal static bool Enabled => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    private static void EntranceChanged(DependencyObject d, DependencyPropertyChangedEventArgs args)
    {
        var element = (FrameworkElement)d;
        element.IsVisibleChanged -= OnVisibility;
        if (GetEnter(element) != Entrance.None) element.IsVisibleChanged += OnVisibility;
    }

    private static void OnVisibility(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not FrameworkElement { IsVisible: true } element || !Enabled) return;
        Reveal(element, GetEnter(element), GetDelay(element));
    }

    internal static void Reveal(FrameworkElement element, Entrance kind, int delay = 0)
    {
        if (!Enabled) return;
        // Hold the first keyframe during a stagger, then relinquish the property to its binding.
        var target = (double)element.GetAnimationBaseValue(UIElement.OpacityProperty);
        element.BeginAnimation(UIElement.OpacityProperty, Ease(kind == Entrance.Page ? .45 : 0, target, 180, delay));
        if (kind == Entrance.Fade) return;
        if (kind is Entrance.Pop or Entrance.Underline)
        {
            var scale = new ScaleTransform();
            element.RenderTransformOrigin = new Point(.5, .5);
            element.RenderTransform = scale;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, Ease(kind == Entrance.Pop ? .7 : .08, 1, 260, delay, true));
            if (kind == Entrance.Pop)
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, Ease(.7, 1, 260, delay, true));
            return;
        }
        var move = new TranslateTransform();
        element.RenderTransform = move;
        var horizontal = kind == Entrance.Drawer;
        move.BeginAnimation(horizontal ? TranslateTransform.XProperty : TranslateTransform.YProperty,
            Ease(horizontal ? 30 : kind == Entrance.Rise ? 12 : 7, 0, horizontal ? 280 : 230, delay));
    }

    private static void PoseChanged(DependencyObject d, DependencyPropertyChangedEventArgs args)
    {
        var element = (FrameworkElement)d;
        var pose = GetPose(d);
        bool press = pose == ButtonPose.Pressed;
        bool hover = pose == ButtonPose.Hover;
        var previous = element.RenderTransform.Value;
        var scale = new ScaleTransform(press ? .94 : 1, press ? .94 : 1);
        var move = new TranslateTransform(0, press ? 1 : hover ? -1 : 0);
        element.RenderTransformOrigin = new Point(.5, .5);
        element.RenderTransform = new TransformGroup { Children = { scale, move } };
        if (!Enabled || !element.IsVisible)
        {
            element.RenderTransform = Transform.Identity;
            return;
        }
        var duration = press ? 85 : 210;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, Ease(previous.M11, scale.ScaleX, duration, spring: !press));
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, Ease(previous.M22, scale.ScaleY, duration, spring: !press));
        move.BeginAnimation(TranslateTransform.YProperty, Ease(previous.OffsetY, move.Y, duration, spring: !press));
    }

    private static void TurnChanged(DependencyObject d, DependencyPropertyChangedEventArgs args)
    {
        var element = (FrameworkElement)d;
        double start = (element.RenderTransform as RotateTransform)?.Angle ?? 0;
        var rotation = new RotateTransform(GetTurn(d) ? 90 : 0);
        element.RenderTransformOrigin = new Point(.5, .5);
        element.RenderTransform = rotation;
        if (Enabled && element.IsVisible)
            rotation.BeginAnimation(RotateTransform.AngleProperty, Ease(start, rotation.Angle, 180));
    }

    private static DoubleAnimationUsingKeyFrames Ease(double from, double to, int ms, int delay = 0, bool spring = false)
    {
        var animation = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.Zero));
        if (delay > 0) animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.FromMilliseconds(delay)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(to, TimeSpan.FromMilliseconds(delay + ms),
            spring ? new BackEase { Amplitude = .45, EasingMode = EasingMode.EaseOut }
                   : new CubicEase { EasingMode = EasingMode.EaseOut }));
        return animation;
    }
}
