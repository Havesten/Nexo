using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Nexo.Core.Contracts.Content;
using Nexo.Desktop.ViewModels;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace Nexo.Desktop.Controls;

// One drawing surface for the whole map. Only label the visible nodes at readable zoom levels.
internal sealed class ModMap : FrameworkElement
{
    private ModMapLayout? _layout;
    private ZoomSurface? _surface;
    private ModMapLayout.Node? _selection, _pressed;
    private ModMapLayout.Group? _drag;
    private Point _origin;
    private bool _moved, _includeOptional, _issues;
    private string _query = "";
    private readonly Dictionary<(string Label, bool Small, int Width), FormattedText> _text = [];
    private readonly Dictionary<(string Key, bool Bold, bool Dotted), Pen> _pens = [];
    private readonly Dictionary<string, Brush> _brushes = [];
    private readonly HashSet<ModMapLayout.Node> _related = [];
    private readonly HashSet<ModMapLayout.Node> _matches = [];
    private readonly List<ModMapLayout.Connection> _focusLinks = [];
    private readonly List<ModMapLayout.Node> _visibleNodes = [];
    private Rect _rendered;
    private double _renderedScale;

    // Panning inside the overscan area only changes the compositor transform.
    private void ViewChanged()
    {
        if (_surface == null) return;
        static int Level(double scale) => scale >= .53 ? 2 : scale >= .33 ? 1 : 0;
        if (_rendered.IsEmpty || _renderedScale == 0 || Level(_surface.Scale) != Level(_renderedScale) ||
            !_rendered.Contains(_surface.Viewport)) InvalidateVisual();
    }

    private static DependencyProperty Watch(string name, Type type) => DependencyProperty.Register(name, type,
        typeof(ModMap), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender,
            (d, _) => ((ModMap)d).ClearDrawingCache()));
    private static readonly DependencyProperty PaletteProperty = Watch("Palette", typeof(Brush));
    private static readonly DependencyProperty AccentProperty = Watch("Accent", typeof(Brush));
    private static readonly DependencyProperty LabelFontProperty = Watch("LabelFont", typeof(System.Windows.Media.FontFamily));
    private static readonly DependencyProperty LocaleProperty = Watch("Locale", typeof(string));

    public ModMap()
    {
        SetResourceReference(PaletteProperty, "NexoTextPrimaryBrush");
        SetResourceReference(AccentProperty, "NexoAccentBrush");
        SetResourceReference(LabelFontProperty, "NexoFontFamily");
        SetResourceReference(LocaleProperty, "Ui.LanguageCode");
    }

    private void ClearDrawingCache()
    {
        _pens.Clear();
        _brushes.Clear();
        _text.Clear();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ClearDrawingCache();
        InvalidateVisual();
    }
    internal bool Locked { get; set; } = true;
    internal event Action<ModEntry, bool>? Pick;
    internal event Action<string>? Missing;
    internal int NodeCount => _layout?.Nodes.Count ?? 0;
    internal int GroupCount => _layout?.Groups.Count ?? 0;
    internal int LastVisible => _visibleNodes.Count;

    internal void Attach(ModMapLayout layout, ZoomSurface surface)
    {
        if (_surface != null) _surface.ViewChanged -= ViewChanged;
        _layout = layout;
        _surface = surface;
        _surface.ViewChanged += ViewChanged;
        Width = layout.Size.Width;
        Height = layout.Size.Height;
        InvalidateVisual();
    }

    internal void Select(ModEntry? item, bool optional, bool issues, string query, bool center, IEnumerable<ModEntry> results)
    {
        _includeOptional = optional;
        _issues = issues;
        _query = query;
        _selection = item == null ? null : _layout?.Nodes.GetValueOrDefault(item.FilePath);
        _related.Clear();
        _matches.Clear();
        _focusLinks.Clear();
        if (_layout != null)
        {
            if (_issues || _query.Length != 0)
            {
                foreach (var result in results)
                    if (_layout.Nodes.TryGetValue(result.FilePath, out var match)) _matches.Add(match);
                foreach (var node in _layout.Nodes.Values)
                    if (node.Data == null && node.Caption.Contains(_query, StringComparison.OrdinalIgnoreCase)) _matches.Add(node);
            }
            if (_selection != null)
                foreach (var link in _selection.Adjacent)
                {
                    if (!link.Edge.Issue && link.Edge.Kind != ModEdgeKind.Incompatible) _focusLinks.Add(link);
                    if (!_includeOptional && link.Edge.Optional || _issues && !link.Edge.Issue) continue;
                    if (link.From == _selection) _related.Add(link.To);
                    if (link.To == _selection) _related.Add(link.From);
                }
        }
        if (center && _selection != null && _surface is { } view)
            view.Center(_selection.Bounds, Math.Max(.82, view.Scale));
        InvalidateVisual();
    }

    internal void Reset()
    {
        _layout?.Arrange();
        _surface?.Fit();
        InvalidateVisual();
    }

    private Brush Color(string key) => _brushes.TryGetValue(key, out var color) ? color :
        _brushes[key] = TryFindResource("Nexo" + key + "Brush") as Brush ?? Brushes.Gray;

    private Pen Line(string key, bool bold = false, bool dotted = false)
    {
        var id = (key, bold, dotted);
        if (_pens.TryGetValue(id, out var saved)) return saved;
        var pen = new Pen(Color(key), bold ? 2.8 : 1.4);
        if (dotted) pen.DashStyle = DashStyles.Dash;
        if (pen.Brush.IsFrozen && pen.CanFreeze) pen.Freeze();
        return _pens[id] = pen;
    }

    private void Label(DrawingContext dc, string name, double x, double y, double maximum, bool small = false)
    {
        var width = (int)Math.Min(580, maximum);
        if (width <= 0 || name.Length == 0) return;
        var key = (name, small, width);
        if (!_text.TryGetValue(key, out var text))
        {
            if (_text.Count >= 2400) _text.Clear();
            var font = TryFindResource("NexoFontFamily") as System.Windows.Media.FontFamily ?? System.Windows.SystemFonts.MessageFontFamily;
            var face = new Typeface(font, FontStyles.Normal, small ? FontWeights.Regular : FontWeights.SemiBold, FontStretches.Normal);
            text = new FormattedText(name.Length > 240 ? name[..240] : name, UiText.Format, System.Windows.FlowDirection.LeftToRight,
                face, small ? 11 : 13, Color(small ? "TextSecondary" : "TextPrimary"), VisualTreeHelper.GetDpi(this).PixelsPerDip)
                { MaxLineCount = 1, MaxTextWidth = width, Trimming = TextTrimming.CharacterEllipsis };
            _text[key] = text;
        }
        dc.DrawText(text, new Point(x, y));
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_layout == null || _surface == null) return;
        var visible = _surface.Viewport;
        visible.Inflate(visible.Width * .12, visible.Height * .12);
        _rendered = visible;
        _renderedScale = _surface.Scale;
        var labels = _surface.Scale >= .33;
        var text = _surface.Scale >= .53;
        _visibleNodes.Clear();
        var outline = Line("Border");
        var tile = Color("WindowBg");
        var baseFill = Color("SubtleFill");
        var activeFill = Color("AccentSoft");
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        foreach (var group in _layout.Groups)
        {
            if (!visible.IntersectsWith(group.Bounds)) continue;
            group.CollectVisible(visible, _visibleNodes);
            dc.DrawRoundedRectangle(baseFill, outline, group.Bounds, 9, 9);
            if (group.Head == null && labels)
                Label(dc, UiText.Text("其他模组（{0}）", group.Members.Count), group.Bounds.X + 11, group.Bounds.Y + 7, group.Bounds.Width - 18);
        }

        // At overview scale a dense mesh obscures the nodes. Highlight the selected neighborhood
        // and problems, and show other links again on zoom.
        var all = labels && _layout.Links.Count <= 900;
        foreach (var link in all ? _layout.Links : _layout.Alerts) DrawLink(link);
        if (!all)
        {
            // In a dense graph draw ordinary edges between visible nodes once,
            // even past 900 links. Alerts and the selection may extend off screen.
            if (labels)
                foreach (var node in _visibleNodes)
                    foreach (var link in node.Adjacent)
                        if (link.To == node && link.To != _selection && link.From != _selection &&
                            !link.Edge.Issue && link.Edge.Kind != ModEdgeKind.Incompatible &&
                            visible.IntersectsWith(link.From.Bounds)) DrawLink(link);
            foreach (var link in _focusLinks) DrawLink(link);
        }
        void DrawLink(ModMapLayout.Connection link)
        {
            if (!_includeOptional && link.Edge.Optional || _issues && !link.Edge.Issue) return;
            bool strong = link.From == _selection || link.To == _selection;
            bool highlight = link.Edge.Issue || link.Edge.Kind == ModEdgeKind.Incompatible;
            var a = link.From.Bounds;
            var b = link.To.Bounds;
            if (!visible.IntersectsWith(Rect.Union(a, b))) return;
            bool vertical = Math.Abs(a.X - b.X) < 70 || link.From.IsHub;
            var right = a.X <= b.X;
            var down = a.Y <= b.Y;
            var start = vertical ? new Point(a.X + a.Width / 2, down ? a.Bottom : a.Top)
                : new Point(right ? a.Right : a.Left, a.Y + a.Height / 2);
            var end = vertical ? new Point(b.X + b.Width / 2, down ? b.Top : b.Bottom)
                : new Point(right ? b.Left : b.Right, b.Y + b.Height / 2);
            var pen = Line(highlight ? link.Edge.Color : strong ? "Accent" : "TextMuted", strong, link.Edge.Optional);
            dc.PushOpacity(strong ? .92 : highlight ? .7 : .24);
            dc.DrawLine(pen, start, end);
            if (strong && labels) dc.DrawEllipse(pen.Brush, null, end, 3.8, 3.8);
            dc.Pop();
        }

        // Paint in hit-test order, including after a group has been dragged over another.
        foreach (var node in _visibleNodes) DrawNode(node);

        void DrawNode(ModMapLayout.Node node)
        {
            var r = node.Bounds;
            var current = node == _selection;
            var active = current || _related.Contains(node);
            var tone = node.Data == null || node.Problem ? "Amber" : node.Data.IsEnabled ? "Accent" : "TextMuted";
            var dim = (_issues || _query.Length != 0) && !_matches.Contains(node) || _selection != null && !active && _query.Length == 0;
            if (!labels && !active)
            {
                if (dim) dc.PushOpacity(.33);
                dc.DrawRectangle(node.Problem || node.IsHub ? Line(tone).Brush : tile, outline, r);
                if (dim) dc.Pop();
                return;
            }
            if (dim) dc.PushOpacity(_query.Length == 0 ? .58 : .23);
            var fill = current ? activeFill : tile;
            dc.DrawRoundedRectangle(fill, active ? Line(tone, true) : node.Problem || node.IsHub ? Line(tone) : outline, r, 7, 7);
            dc.DrawRoundedRectangle(Line(tone).Brush, null, new Rect(r.X + 4, r.Y + 7, labels ? 4 : 12, r.Height - 14), 2, 2);
            if (labels) Label(dc, node.Caption, r.X + 13, r.Y + (text ? 5 : 14), r.Width - 20);
            if (text)
            {
                var detail = node.Data == null ? UiText.Get("缺少前置") :
                    !node.Data.IsEnabled ? UiText.Get("已禁用") :
                    node.IsHub ? UiText.Text("被 {0} 个模组依赖", node.Users.Count) : node.Data.Version;
                Label(dc, detail, r.X + 13, r.Y + 25, r.Width - 20, true);
            }
            if (dim) dc.Pop();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_layout == null) return;
        _origin = e.GetPosition(this);
        _pressed = _layout.At(_origin);
        _moved = false;
        if (e.ClickCount >= 2 && _pressed?.Data is { } detail)
        {
            _pressed = null;
            e.Handled = true;
            Pick?.Invoke(detail, true);
            return;
        }
        if (Locked) return;
        var group = _pressed?.Group ?? _layout.Groups.LastOrDefault(g => g.Bounds.Contains(_origin));
        if (group != null && CaptureMouse()) { _drag = group; e.Handled = true; }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_drag == null || e.LeftButton != MouseButtonState.Pressed || _layout == null) return;
        var position = e.GetPosition(this);
        var delta = position - _origin;
        if (!_moved && delta.Length * (_surface?.Scale ?? 1) < SystemParameters.MinimumHorizontalDragDistance) return;
        if (!_moved) _layout.BringToFront(_drag);
        _moved = true;
        var bounds = _drag.Bounds;
        delta.X = Math.Clamp(delta.X, -bounds.X, Math.Max(0, _layout.Size.Width - bounds.Right));
        delta.Y = Math.Clamp(delta.Y, -bounds.Y, Math.Max(0, _layout.Size.Height - bounds.Bottom));
        _drag.Move(delta);
        _origin += delta;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _drag = null;
        _pressed = null;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var hit = _pressed;
        _pressed = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (_moved || hit == null || _layout?.At(e.GetPosition(this)) != hit) return;
        e.Handled = true;
        if (hit.Data is { } item) Pick?.Invoke(item, false);
        else Missing?.Invoke(hit.Caption);
    }
}
