using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Control = System.Windows.Controls.Control;
using Size = System.Windows.Size;
using Point = System.Windows.Point;

namespace Nexo.Desktop.Controls;

public static class ControlMotion
{
    public static readonly DependencyProperty PressedProperty = DependencyProperty.RegisterAttached(
        "Pressed", typeof(bool), typeof(ControlMotion), new PropertyMetadata(false, (sender, e) =>
        {
            var element = (FrameworkElement)sender;
            if (NexoAnimator.IsReduced)
            {
                element.ClearValue(UIElement.RenderTransformProperty);
                return;
            }
            if (element.RenderTransform is not ScaleTransform { IsFrozen: false } scale)
                element.RenderTransform = scale = new ScaleTransform();
            var down = e.NewValue is true;
            To(scale, ScaleTransform.ScaleXProperty, down ? .976 : 1, down ? 85 : 145);
            To(scale, ScaleTransform.ScaleYProperty, down ? .976 : 1, down ? 85 : 145);
        }));
    public static void SetPressed(FrameworkElement element, bool value) => element.SetValue(PressedProperty, value);
    public static bool GetPressed(FrameworkElement element) => (bool)element.GetValue(PressedProperty);

    public static readonly DependencyProperty IndicatorProperty = DependencyProperty.RegisterAttached(
        "Indicator", typeof(bool), typeof(ControlMotion), new PropertyMetadata(false, (sender, e) =>
        {
            var element = (FrameworkElement)sender;
            if (e.NewValue is true && Transition(.15, 1, 180) is { } motion)
            {
                var scale = new ScaleTransform();
                element.RenderTransform = scale;
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, motion);
            }
            else element.ClearValue(UIElement.RenderTransformProperty);
        }));
    public static void SetIndicator(FrameworkElement element, bool value) => element.SetValue(IndicatorProperty, value);
    public static bool GetIndicator(FrameworkElement element) => (bool)element.GetValue(IndicatorProperty);

    // A template uses the same layer for both directions. Reversals start from
    // the current frame. No layout property changes while the animation runs.
    public static readonly DependencyProperty ActiveProperty = DependencyProperty.RegisterAttached(
        "Active", typeof(bool), typeof(ControlMotion), new PropertyMetadata(false, ActiveChanged));
    public static void SetActive(FrameworkElement element, bool value) => element.SetValue(ActiveProperty, value);
    public static bool GetActive(FrameworkElement element) => (bool)element.GetValue(ActiveProperty);

    private static void ActiveChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var part = (FrameworkElement)sender;
        bool active = e.NewValue is true;
        double ms = part.IsLoaded && part.IsVisible ? active ? 195 : 145 : 0;
        if (part.Name == "Thumb")
        {
            if (part.RenderTransform is not TranslateTransform { IsFrozen: false } shift)
                part.RenderTransform = shift = new TranslateTransform();
            To(shift, TranslateTransform.XProperty, active ? 19.6 : 0, ms);
            return;
        }

        Fade(part, active ? 1 : 0, ms);
        if (part.Name == "SelectionFill") return;
        bool mark = part.Name == "CheckFill";
        double rest = mark ? .65 : .16;
        if (part.RenderTransform is not ScaleTransform { IsFrozen: false } scale)
            part.RenderTransform = scale = new ScaleTransform(mark ? rest : 1, rest);
        if (mark) To(scale, ScaleTransform.ScaleXProperty, active ? 1 : rest, ms);
        To(scale, ScaleTransform.ScaleYProperty, active ? 1 : rest, ms);
    }

    internal static void To(Animatable target, DependencyProperty property, double destination, double ms)
    {
        var from = (double)target.GetValue(property);
        // These transforms belong to the template. Persist the final value under
        // the animation clock, including when a click reverses an active transition.
        target.SetValue(property, destination);
        target.BeginAnimation(property, Transition(from, destination, ms));
    }

    internal static DoubleAnimation? Transition(double from, double to, double duration)
    {
        var ms = NexoAnimator.ScaleMs(duration);
        if (ms <= 0 || Math.Abs(from - to) < .001) return null;
        return new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
    }

    private static void Fade(FrameworkElement? part, double opacity, double duration)
    {
        if (part is null) return;
        var motion = Transition(part.Opacity, opacity, duration);
        part.Opacity = opacity;
        part.BeginAnimation(UIElement.OpacityProperty, motion);
    }

    public static readonly DependencyProperty InputProperty = DependencyProperty.RegisterAttached(
        "Input", typeof(bool), typeof(ControlMotion), new PropertyMetadata(false, InputChanged));
    public static void SetInput(Control element, bool value) => element.SetValue(InputProperty, value);
    public static bool GetInput(Control element) => (bool)element.GetValue(InputProperty);

    private static void InputChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Control input) return;
        if (e.NewValue is true)
        {
            input.IsKeyboardFocusWithinChanged += Focus;
            input.MouseEnter += Hover;
            input.MouseLeave += Hover;
        }
        else
        {
            input.IsKeyboardFocusWithinChanged -= Focus;
            input.MouseEnter -= Hover;
            input.MouseLeave -= Hover;
        }
    }

    private static void Hover(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var input = (Control)sender;
        if (!input.IsKeyboardFocusWithin) Edge(input, false);
    }

    private static void Edge(Control input, bool active) =>
        Fade(input.Template?.FindName("Edge", input) as Border,
            active ? .46 : input.IsMouseOver ? .22 : 0, 125);

    private static void Focus(object sender, DependencyPropertyChangedEventArgs e) =>
        ApplyInputFocus((Control)sender, e.NewValue is true);

    internal static void ApplyInputFocus(Control input, bool active)
    {
        if (input.Template?.FindName("FocusBar", input) is not Border bar) return;
        Edge(input, active);
        Fade(bar, active ? 1 : 0, active ? 125 : 145);
        Fade(input.Template.FindName("Placeholder", input) as FrameworkElement, active ? .66 : 1, 140);
        if (bar.RenderTransform is ScaleTransform scale)
        {
            if (scale.IsFrozen) bar.RenderTransform = scale = scale.Clone();
            To(scale, ScaleTransform.ScaleXProperty, active ? 1 : .25, active ? 195 : 145);
        }
    }

    public static readonly DependencyProperty ExpandedProperty = DependencyProperty.RegisterAttached(
        "Expanded", typeof(bool), typeof(ControlMotion), new PropertyMetadata(false, (sender, e) =>
        {
            var arrow = (FrameworkElement)sender;
            if (arrow.RenderTransform is not RotateTransform { IsFrozen: false } rotation)
                arrow.RenderTransform = rotation = new RotateTransform();
            To(rotation, RotateTransform.AngleProperty, e.NewValue is true ? 90 : 0, arrow.IsVisible ? 165 : 0);
        }));
    public static void SetExpanded(FrameworkElement target, bool value) => target.SetValue(ExpandedProperty, value);
    public static bool GetExpanded(FrameworkElement target) => (bool)target.GetValue(ExpandedProperty);

    public static readonly DependencyProperty RevealProperty = DependencyProperty.RegisterAttached(
        "Reveal", typeof(bool), typeof(ControlMotion), new PropertyMetadata(false, (sender, e) =>
        {
            var element = (FrameworkElement)sender;
            if (e.NewValue is true) element.IsVisibleChanged += Reveal;
            else element.IsVisibleChanged -= Reveal;
        }));
    public static void SetReveal(FrameworkElement target, bool value) => target.SetValue(RevealProperty, value);
    public static bool GetReveal(FrameworkElement target) => (bool)target.GetValue(RevealProperty);

    private static void Reveal(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is FrameworkElement { IsLoaded: true } element)
            NexoAnimator.PlaySlideFadeIn(element, -7, 190);
    }
}

// Measure content at its natural height, then reveal a clipped portion. The child
// keeps the same constraint throughout the transition, even if the user reverses it.
public sealed class RevealHost : Decorator
{
    public RevealHost()
    {
        ClipToBounds = true;
        Visibility = Visibility.Collapsed;
    }

    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
        nameof(IsOpen), typeof(bool), typeof(RevealHost), new PropertyMetadata(false,
            (sender, _) => ((RevealHost)sender).Update()));
    public bool IsOpen { get => (bool)GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }

    private static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(RevealHost),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure,
            (sender, e) => ((RevealHost)sender).Opacity = (double)e.NewValue));
    internal double Progress => (double)GetValue(ProgressProperty);

    private void Update()
    {
        bool open = IsOpen;
        var start = Progress;
        double end = open ? 1 : 0;
        Visibility = Visibility.Visible;
        IsEnabled = open;
        var transition = ControlMotion.Transition(start, end, IsLoaded && IsVisible ? open ? 220 : 170 : 0);
        SetValue(ProgressProperty, end);
        if (!open && transition != null)
            transition.Completed += (_, _) => { if (!IsOpen && Progress <= .001) Visibility = Visibility.Collapsed; };
        BeginAnimation(ProgressProperty, transition);
        if (!open && transition == null) Visibility = Visibility.Collapsed;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is null) return default;
        Child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        return new Size(Child.DesiredSize.Width, Child.DesiredSize.Height * Progress);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is not null)
        {
            var height = Child.DesiredSize.Height;
            Child.Arrange(new Rect(new Point(0, -Math.Min(10, height) * (1 - Progress)), new Size(finalSize.Width, height)));
        }
        return finalSize;
    }
}
