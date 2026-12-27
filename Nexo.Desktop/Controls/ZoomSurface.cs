using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Point = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Size = System.Windows.Size;

namespace Nexo.Desktop.Controls;

// Arrange once at the natural size. Pointer movement changes only the render transform.
internal sealed class ZoomSurface : System.Windows.Controls.Decorator
{
    private readonly MatrixTransform _transform = new();
    private Point? _anchor;
    private Point _previous;
    private bool _fit = true;
    private bool _drag;
    private Size _natural;
    private Size _viewport;
    internal double Scale => _transform.Matrix.M11;
    internal event Action<double>? ScaleChanged;
    internal event Action? ViewChanged;
    internal Rect Viewport => new(-_transform.Matrix.OffsetX / Scale, -_transform.Matrix.OffsetY / Scale,
        _viewport.Width / Scale, _viewport.Height / Scale);

    internal void Center(Rect bounds, double desired)
    {
        if (_viewport.Width <= 0 || _viewport.Height <= 0) return;
        _fit = false;
        var scale = Math.Clamp(desired, .015625, 32);
        Set(scale, _viewport.Width / 2 - (bounds.Left + bounds.Width / 2) * scale,
            _viewport.Height / 2 - (bounds.Top + bounds.Height / 2) * scale);
    }

    public ZoomSurface()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    protected override Size MeasureOverride(Size available)
    {
        Child?.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return new(double.IsFinite(available.Width) ? available.Width : 0,
            double.IsFinite(available.Height) ? available.Height : 0);
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (Child == null) return size;
        Child.RenderTransform = _transform;
        var dimensions = Child.DesiredSize;
        Child.Arrange(new Rect(dimensions));
        if (_natural != dimensions || _viewport != size)
        {
            var old = _viewport;
            var previous = _natural;
            _natural = dimensions;
            _viewport = size;
            if (_fit) Fit();
            else Pan((size.Width - old.Width - Scale * (dimensions.Width - previous.Width)) / 2,
                (size.Height - old.Height - Scale * (dimensions.Height - previous.Height)) / 2);
        }
        return size;
    }

    protected override void OnRender(DrawingContext dc) => dc.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(RenderSize));

    private void Set(double scale, double x, double y)
    {
        double Limit(double position, double length, double view)
        {
            var min = Math.Min(40, Math.Min(length, view) * 0.35);
            return Math.Clamp(position, min - length, view - min);
        }
        var changed = Math.Abs(Scale - scale) > 0.000001;
        var next = new Matrix(scale, 0, 0, scale, Limit(x, _natural.Width * scale, _viewport.Width),
            Limit(y, _natural.Height * scale, _viewport.Height));
        if (_transform.Matrix == next) { ViewChanged?.Invoke(); return; }
        _transform.Matrix = next;
        if (changed) ScaleChanged?.Invoke(scale);
        ViewChanged?.Invoke();
    }

    internal void Fit()
    {
        _fit = true;
        if (_natural.Width <= 0 || _natural.Height <= 0 || _viewport.Width <= 0 || _viewport.Height <= 0) return;
        var scale = Math.Min(1, Math.Min(_viewport.Width / _natural.Width, _viewport.Height / _natural.Height));
        Set(scale, (_viewport.Width - scale * _natural.Width) / 2, (_viewport.Height - scale * _natural.Height) / 2);
    }

    internal void Zoom(double scale, Point? around = null)
    {
        if (!double.IsFinite(scale) || Scale <= 0) return;
        _fit = false;
        scale = Math.Clamp(scale, 0.015625, 32);
        var target = around ?? new Point(_viewport.Width / 2, _viewport.Height / 2);
        var matrix = _transform.Matrix;
        Set(scale, target.X + (matrix.OffsetX - target.X) * scale / Scale,
            target.Y + (matrix.OffsetY - target.Y) * scale / Scale);
    }

    private void Pan(double x, double y) => Set(Scale, _transform.Matrix.OffsetX + x, _transform.Matrix.OffsetY + y);

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        Zoom(Scale * Math.Pow(1.15, e.Delta / 120.0), e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _anchor = _previous = e.GetPosition(this);
        Focus();
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        if (!_anchor.HasValue || e.LeftButton != MouseButtonState.Pressed || Child?.IsMouseCaptureWithin == true) { EndDrag(); return; }
        var pos = e.GetPosition(this);
        if (!_drag && (pos - _anchor.Value).Length < SystemParameters.MinimumHorizontalDragDistance) return;
        if (!_drag)
        {
            _drag = CaptureMouse();
            if (!_drag) return;
            Cursor = System.Windows.Input.Cursors.SizeAll;
        }
        _fit = false;
        Pan(pos.X - _previous.X, pos.Y - _previous.Y);
        _previous = pos;
        e.Handled = true;
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag) e.Handled = true;
        EndDrag();
    }

    private void EndDrag()
    {
        _anchor = null;
        if (!_drag) return;
        _drag = false;
        Cursor = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) { if (e.OriginalSource == this) EndDrag(); }
}
