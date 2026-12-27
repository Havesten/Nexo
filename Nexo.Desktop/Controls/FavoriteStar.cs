using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Path = System.Windows.Shapes.Path;

namespace Nexo.Desktop.Controls;

public sealed class FavoriteStar : Grid
{
    private static readonly Geometry Star = CreateStar();
    private readonly Path _fill = new() { Data = Star, Stretch = Stretch.Fill, Margin = new Thickness(.65), Opacity = 0 };
    private readonly ScaleTransform _scale = new();

    public static readonly DependencyProperty IsFilledProperty = DependencyProperty.Register(
        nameof(IsFilled), typeof(bool), typeof(FavoriteStar), new PropertyMetadata(false,
            (sender, _) => ((FavoriteStar)sender).Update()));

    public bool IsFilled
    {
        get => (bool)GetValue(IsFilledProperty);
        set => SetValue(IsFilledProperty, value);
    }

    // Recycled version rows use an explicit cue after regrouping.
    public bool AnimateChanges { get; set; } = true;
    internal double FillOpacity => _fill.Opacity;

    public FavoriteStar()
    {
        Width = Height = 15;
        IsHitTestVisible = false;
        RenderTransformOrigin = new System.Windows.Point(.5, .5);
        RenderTransform = _scale;
        var outline = new Path { Data = Star, Stretch = Stretch.Fill, StrokeThickness = 1.3, StrokeLineJoin = PenLineJoin.Round };
        outline.SetResourceReference(Path.StrokeProperty, "NexoAmberBrush");
        _fill.SetResourceReference(Path.FillProperty, "NexoAmberBrush");
        Children.Add(_fill);
        Children.Add(outline);
        DataContextChanged += (_, _) =>
        {
            if (!AnimateChanges) Update();
        };
    }

    private static Geometry CreateStar()
    {
        var shape = Geometry.Parse("M8,1 L10.16,5.32 15,6.04 11.5,9.43 12.32,14.2 8,11.94 3.68,14.2 4.5,9.43 1,6.04 5.84,5.32 Z");
        shape.Freeze();
        return shape;
    }

    private void Update() => Transition(AnimateChanges && IsLoaded && IsVisible, _fill.Opacity);

    internal void Replay() => Transition(IsLoaded && IsVisible, IsFilled ? 0 : 1);

    private void Transition(bool animate, double from)
    {
        var duration = animate ? NexoAnimator.ScaleMs(IsFilled ? 290 : 220) : 0;
        var target = IsFilled ? 1d : 0d;
        _fill.Opacity = target;
        _fill.BeginAnimation(OpacityProperty, ControlMotion.Transition(from, target, duration > 0 ? 175 : 0));
        DoubleAnimationUsingKeyFrames? pulse = null;
        if (duration > 0)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            pulse = new() { Duration = TimeSpan.FromMilliseconds(duration), FillBehavior = FillBehavior.Stop };
            pulse.KeyFrames.Add(new LinearDoubleKeyFrame(_scale.ScaleX, KeyTime.FromPercent(0)));
            pulse.KeyFrames.Add(new EasingDoubleKeyFrame(IsFilled ? 1.22 : .8, KeyTime.FromPercent(.38), ease));
            pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(1), ease));
        }
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
    }
}
