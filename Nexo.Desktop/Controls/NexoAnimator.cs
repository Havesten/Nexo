using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Nexo.Core.Contracts.Settings;
using WpfPoint = System.Windows.Point;

namespace Nexo.Desktop.Controls;

/// <summary>
/// Motion shared by pages, lists, dialogs and the version sidebar.
/// </summary>
public static class NexoAnimator
{
    private static double _rate = 1d;

    public static void Configure(AnimationSpeed speed, int? tick = null)
    {
        _rate = tick switch
        {
            30 => 0,
            >= 0 and < 30 => (tick.Value + 1) / 10d,
            _ => speed switch { AnimationSpeed.Fast => 1.5, AnimationSpeed.Reduced => 0, _ => 1 }
        };
    }

    public static bool IsReduced => _rate == 0 || !SystemParameters.ClientAreaAnimation;

    public static double ScaleMs(double baseMs) => baseMs <= 0 || IsReduced ? 0 : baseMs / _rate;

    private static (ScaleTransform Scale, TranslateTransform Translate) EnsureTransformGroup(FrameworkElement target)
    {
        target.RenderTransformOrigin = new WpfPoint(0.5, 0.5);
        if (target.RenderTransform is TransformGroup { IsFrozen: false } group
            && group.Children.Count == 2
            && group.Children[0] is ScaleTransform { IsFrozen: false } existingScale
            && group.Children[1] is TranslateTransform { IsFrozen: false } existingTranslate)
        {
            return (existingScale, existingTranslate);
        }

        var scale = new ScaleTransform(1, 1);
        var translate = new TranslateTransform(0, 0);
        var next = new TransformGroup();
        next.Children.Add(scale);
        next.Children.Add(translate);
        target.RenderTransform = next;
        return (scale, translate);
    }

    private static readonly DependencyProperty EntranceEndProperty = DependencyProperty.RegisterAttached(
        "EntranceEnd", typeof(long), typeof(NexoAnimator), new PropertyMetadata(0L));
    private static readonly DependencyProperty SplashCompletionProperty = DependencyProperty.RegisterAttached(
        "SplashCompletion", typeof(TaskCompletionSource), typeof(NexoAnimator));

    private static void ResetImmediate(FrameworkElement target)
    {
        target.ClearValue(EntranceEndProperty);
        target.BeginAnimation(UIElement.OpacityProperty, null);
        target.SetCurrentValue(UIElement.OpacityProperty, 1d);
        if (target.RenderTransform is not TransformGroup { IsFrozen: false } group ||
            group.Children.Count != 2 || group.Children[0] is not ScaleTransform { IsFrozen: false } scale ||
            group.Children[1] is not TranslateTransform { IsFrozen: false } translate) return;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        translate.BeginAnimation(TranslateTransform.XProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        scale.ScaleX = scale.ScaleY = 1;
        translate.X = translate.Y = 0;
    }

    public static Task PlaySplashIntroAsync(FrameworkElement? content) => PlaySplashAsync(content, dismiss: false);
    public static Task PlaySplashDismissAsync(FrameworkElement? overlay) => PlaySplashAsync(overlay, dismiss: true);

    private static async Task PlaySplashAsync(FrameworkElement? target, bool dismiss)
    {
        if (target == null) return;
        // A replaced animation clock never raises Completed. Release the previous waiter first.
        (target.GetValue(SplashCompletionProperty) as TaskCompletionSource)?.TrySetResult();
        var ms = ScaleMs(dismiss ? 240 : 280);
        ResetImmediate(target);
        if (dismiss) target.SetCurrentValue(UIElement.OpacityProperty, 0d);
        if (ms <= 0 || !target.IsVisible || target.Dispatcher.HasShutdownStarted) return;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.SetValue(SplashCompletionProperty, completion);
        void Unloaded(object sender, RoutedEventArgs e) => completion.TrySetResult();
        target.Unloaded += Unloaded;
        try
        {
            var (scale, translate) = EnsureTransformGroup(target);
            var duration = TimeSpan.FromMilliseconds(ms);
            IEasingFunction ease = dismiss ? new CubicEase { EasingMode = EasingMode.EaseInOut }
                : new QuinticEase { EasingMode = EasingMode.EaseOut };
            DoubleAnimation Motion(double from, double to) =>
                new(from, to, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
            var opacity = Motion(dismiss ? 1 : 0, dismiss ? 0 : 1);
            opacity.Completed += (_, _) => completion.TrySetResult();
            var size = Motion(dismiss ? 1 : .92, dismiss ? 1.03 : 1);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, size);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, size);
            if (!dismiss) translate.BeginAnimation(TranslateTransform.YProperty, Motion(10, 0));
            target.BeginAnimation(UIElement.OpacityProperty, opacity);
            // A minimized window can stop receiving render ticks. Keep startup independent of them.
            await Task.WhenAny(completion.Task, Task.Delay(duration + TimeSpan.FromMilliseconds(300)));
        }
        finally
        {
            target.Unloaded -= Unloaded;
            if (ReferenceEquals(target.GetValue(SplashCompletionProperty), completion))
            {
                target.ClearValue(SplashCompletionProperty);
                ResetImmediate(target);
                if (dismiss) target.SetCurrentValue(UIElement.OpacityProperty, 0d);
            }
        }
    }

    // List refreshes and multiple property changes can request the same transition in one frame.
    // Let an active entrance finish instead of rewinding its opacity. Keep text at natural scale.
    private static void Enter(FrameworkElement? target, double x, double y, double opacity, double durationMs)
    {
        if (target == null || !target.IsVisible) return;
        var ms = ScaleMs(durationMs);
        if (ms <= 0) { ResetImmediate(target); return; }
        var now = Environment.TickCount64;
        if ((long)target.GetValue(EntranceEndProperty) > now) return;
        target.SetValue(EntranceEndProperty, now + (long)Math.Ceiling(ms));
        var (_, translate) = EnsureTransformGroup(target);
        var duration = TimeSpan.FromMilliseconds(ms);
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        DoubleAnimation Move(double from, double to) =>
            new(from, to, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        target.BeginAnimation(UIElement.OpacityProperty, opacity < 1 ? Move(opacity, 1) : null);
        translate.BeginAnimation(TranslateTransform.XProperty, x == 0 ? null : Move(x, 0));
        translate.BeginAnimation(TranslateTransform.YProperty, y == 0 ? null : Move(y, 0));
    }

    internal static void MoveDialog(FrameworkElement target, bool closing, bool nested = false)
    {
        if (IsReduced) { ResetImmediate(target); return; }
        var (scale, offset) = EnsureTransformGroup(target);
        if (closing)
        {
            // Reverse from the current frame, including when Esc interrupts the entrance.
            ControlMotion.To(scale, ScaleTransform.ScaleXProperty, .982, 135);
            ControlMotion.To(scale, ScaleTransform.ScaleYProperty, .982, 135);
            ControlMotion.To(offset, TranslateTransform.YProperty, 6, 135);
            return;
        }
        var ms = nested ? 175 : 225;
        var zoom = ControlMotion.Transition(nested ? .99 : .966, 1, ms);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
        offset.BeginAnimation(TranslateTransform.YProperty, ControlMotion.Transition(nested ? -4 : 11, 0, ms));
        target.BeginAnimation(UIElement.OpacityProperty, ControlMotion.Transition(0, 1, ms * .8));
    }

    public static void PlaySidebarGlideIn(FrameworkElement? target, double durationMs = 300) =>
        Enter(target, -18, 0, 0, durationMs);

    internal static void RevealStartupPage(FrameworkElement sidebar, FrameworkElement toolbar,
        FrameworkElement page, System.Windows.Media.Brush cover)
    {
        const double duration = 270;
        Enter(sidebar, -18, 0, 1, 280);
        Enter(toolbar, 0, -8, 1, 220);
        Enter(page, 0, 14, 1, duration);
        cover.Opacity = 0;
        var ms = ScaleMs(duration);
        if (ms > 0) cover.BeginAnimation(System.Windows.Media.Brush.OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
        });
    }

    public static void PlayPageEntrance(FrameworkElement? target, double durationMs = 240) =>
        Enter(target, 0, 14, .05, durationMs);

    public static void PlaySlideFadeIn(FrameworkElement? target, double offsetY = 10, double durationMs = 210) =>
        Enter(target, 0, offsetY, 0, durationMs);

    public static void PlayDirectionalTabSlide(FrameworkElement? target, int direction, double durationMs = 230) =>
        Enter(target, Math.Sign(direction) * 24, direction == 0 ? 10 : 0, .15, durationMs);

    public static void PlayBack(FrameworkElement? target)
    {
        // A rapid Back can reveal a page whose entrance is still running.
        target?.ClearValue(EntranceEndProperty);
        Enter(target, -19, 0, .24, 205);
    }

    public static void PlayHorizontalSlideIn(FrameworkElement? target, double offsetX = 24, double durationMs = 230) =>
        Enter(target, offsetX, 0, .05, durationMs);

    public static void PlaySpringPopIn(FrameworkElement? target, double fromScale = 0.94, double offsetY = -8, double durationMs = 260)
    {
        if (target is null || !target.IsVisible) return;
        var ms = ScaleMs(durationMs);
        if (ms <= 0) { ResetImmediate(target); return; }

        var (scale, translate) = EnsureTransformGroup(target);
        var dur = TimeSpan.FromMilliseconds(ms);
        var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.24 };
        var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        target.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms * 0.72)) { EasingFunction = fadeEase, FillBehavior = FillBehavior.Stop });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = spring, FillBehavior = FillBehavior.Stop });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = spring, FillBehavior = FillBehavior.Stop });
        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(offsetY, 0, dur) { EasingFunction = spring, FillBehavior = FillBehavior.Stop });
    }

    public static void PlayToastDropIn(FrameworkElement? toast) =>
        PlaySpringPopIn(toast, fromScale: 0.95, offsetY: -14, durationMs: 240);

    internal static void RefreshList(FrameworkElement list) => Enter(list, 0, 10, .38, 265);

    internal static void RotateRefresh(FrameworkElement icon)
    {
        if (!icon.IsVisible) return;
        if (icon.RenderTransform is not RotateTransform { IsFrozen: false } turn)
            icon.RenderTransform = turn = new RotateTransform();
        var current = turn.Angle % 360;
        turn.BeginAnimation(RotateTransform.AngleProperty, ControlMotion.Transition(current, current > 240 ? 720 : 360, 480));
    }

    public static void PlayListReveal(FrameworkElement? list, double durationMs = 190) =>
        PlaySlideFadeIn(list, offsetY: 8, durationMs: durationMs);

    private static readonly DependencyProperty DrawerRevisionProperty = DependencyProperty.RegisterAttached(
        "DrawerRevision", typeof(int), typeof(NexoAnimator), new PropertyMetadata(0));

    /// <summary>
    /// During motion the detail pane spans both columns. Animate only compositor
    /// transforms and opacity. Change layout at the boundaries, never on every frame.
    /// </summary>
    public static void PlayWidthCollapse(FrameworkElement panel, FrameworkElement content, bool open,
        double expandedWidth, double durationMs = 240)
    {
        var revision = (int)panel.GetValue(DrawerRevisionProperty) + 1;
        panel.SetValue(DrawerRevisionProperty, revision);
        var (_, shift) = EnsureTransformGroup(panel);
        var (_, bodyShift) = EnsureTransformGroup(content);
        var full = expandedWidth + panel.Margin.Left + panel.Margin.Right;
        var origin = panel.Visibility == Visibility.Collapsed ? -full : Math.Clamp(shift.X, -full, 0);
        var destination = open ? 0 : -full;
        var fraction = Math.Abs(origin - destination) / full;
        var ms = content.IsVisible && fraction > 0.001 ? ScaleMs(durationMs * Math.Sqrt(fraction)) : 0;
        var alpha = panel.Visibility == Visibility.Collapsed ? 0 : panel.Opacity;
        panel.Width = expandedWidth;
        panel.IsHitTestVisible = open;

        void Finish()
        {
            if ((int)panel.GetValue(DrawerRevisionProperty) != revision) return;
            panel.BeginAnimation(UIElement.OpacityProperty, null);
            shift.BeginAnimation(TranslateTransform.XProperty, null);
            bodyShift.BeginAnimation(TranslateTransform.XProperty, null);
            panel.Opacity = 1;
            shift.X = bodyShift.X = 0;
            panel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            System.Windows.Controls.Grid.SetColumn(content, open ? 1 : 0);
            System.Windows.Controls.Grid.SetColumnSpan(content, open ? 1 : 2);
        }

        if (ms <= 0)
        {
            Finish();
            return;
        }

        System.Windows.Controls.Grid.SetColumn(content, 0);
        System.Windows.Controls.Grid.SetColumnSpan(content, 2);
        panel.Visibility = Visibility.Visible;
        var time = TimeSpan.FromMilliseconds(ms);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var movement = new DoubleAnimation(origin, destination, time) { EasingFunction = ease };
        movement.Completed += (_, _) => Finish();
        shift.BeginAnimation(TranslateTransform.XProperty, movement);
        bodyShift.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(origin + full, destination + full, time) { EasingFunction = ease });
        panel.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(alpha, open ? 1 : 0, time) { EasingFunction = ease });
    }
}
