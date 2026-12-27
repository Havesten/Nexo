using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace Nexo.Desktop.Controls;

public sealed class WinUiSegmentOption : DependencyObject
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string? IconData { get; set; }
}

/// <summary>
/// Segmented navigation with a time-based indicator and cached label layout.
/// Supports click, smooth pointer-drag scrubbing, optional vector icons, compact mode, and full-width stretch.
/// </summary>
[ContentProperty(nameof(Items))]
public sealed partial class WinUiSegmentedBar : FrameworkElement
{
    public static readonly DependencyProperty SelectedKeyProperty = DependencyProperty.Register(
        nameof(SelectedKey), typeof(string), typeof(WinUiSegmentedBar),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectedKeyChanged));

    public static readonly DependencyProperty CompactProperty = DependencyProperty.Register(
        nameof(Compact), typeof(bool), typeof(WinUiSegmentedBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StretchItemsProperty = DependencyProperty.Register(
        nameof(StretchItems), typeof(bool), typeof(WinUiSegmentedBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public string SelectedKey
    {
        get => (string)GetValue(SelectedKeyProperty);
        set => SetValue(SelectedKeyProperty, value);
    }

    public bool Compact
    {
        get => (bool)GetValue(CompactProperty);
        set => SetValue(CompactProperty, value);
    }

    public bool StretchItems
    {
        get => (bool)GetValue(StretchItemsProperty);
        set => SetValue(StretchItemsProperty, value);
    }

    public ObservableCollection<WinUiSegmentOption> Items { get; } = [];

    // Reselecting a tab is an explicit navigation gesture. Binding refreshes and
    // focus changes must never dismiss an editor hosted inside that tab.
    internal event Action? Reselected;

    private void ActivateOption(string key)
    {
        if (string.Equals(key, SelectedKey, StringComparison.OrdinalIgnoreCase)) Reselected?.Invoke();
        else SetCurrentValue(SelectedKeyProperty, key);
    }

    private readonly Dictionary<string, Geometry> _iconCache = new(StringComparer.Ordinal);
    private double[] _slotLeft = [];
    private double[] _slotWidth = [];
    private double _pillX, _pillW;
    private double _velX, _velW;
    private double _targetX, _targetW;
    private bool _hasPillPosition;
    private bool _isSpringActive;
    private long _lastTicks;
    private int _hoverIndex = -1;
    private bool _isDragging;
    private double _arrangedWidth = double.NaN;
    private double[] _naturalWidths = [];
    private FormattedText[] _labels = [], _selectedLabels = [], _hoverLabels = [];
    private WpfFontFamily? _font;
    private double _dpi;
    private bool _compact;
    private string? _language;
    private static readonly DependencyProperty LanguageCodeProperty = DependencyProperty.Register(
        "LanguageCode", typeof(string), typeof(WinUiSegmentedBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    private WpfBrush? _primary, _secondary;
    private WpfPen? _outline;
    private WpfPen? _activeIcon, _inactiveIcon;

    // Let WPF invalidate only the bars affected by changed resources.
    private static readonly DependencyProperty PaletteProperty = DependencyProperty.Register(
        "Palette", typeof(WpfBrush), typeof(WinUiSegmentedBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        "Accent", typeof(WpfBrush), typeof(WinUiSegmentedBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty LabelFontProperty = DependencyProperty.Register(
        "LabelFont", typeof(WpfFontFamily), typeof(WinUiSegmentedBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public WinUiSegmentedBar()
    {
        SetResourceReference(PaletteProperty, "NexoTextPrimaryBrush");
        SetResourceReference(AccentProperty, "NexoAccentBrush");
        SetResourceReference(LabelFontProperty, "NexoFontFamily");
        SetResourceReference(LanguageCodeProperty, "Ui.LanguageCode");
        Cursor = System.Windows.Input.Cursors.Hand;
        Focusable = true;
        ClipToBounds = true;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) SyncTargetFromSelectedKey(animate: false);
        };
        Items.CollectionChanged += OnItemsChanged;
        Unloaded += (_, _) => StopSpring();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshItems();

    private void RefreshItems()
    {
        StopSpring();
        if (IsMouseCaptured) ReleaseMouseCapture();
        _hoverIndex = -1;
        _slotLeft = [];
        _slotWidth = [];
        InvalidateSegmentPeers();
        _labels = [];
        InvalidateMeasure();
        InvalidateVisual();
    }

    private static void OnSelectedKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var bar = (WinUiSegmentedBar)d;
        bar.SyncTargetFromSelectedKey(animate: bar.IsVisible && !NexoAnimator.IsReduced);
        bar.RaiseSelectionChanged(e.OldValue as string);
        bar.InvalidateVisual();
    }

    private int GetSelectedIndex()
    {
        for (var i = 0; i < Items.Count; i++)
            if (string.Equals(Items[i].Key, SelectedKey, StringComparison.OrdinalIgnoreCase))
                return i;
        return Items.Count > 0 ? 0 : -1;
    }

    private double BarHeight => Compact ? 34 : 42;
    private double PadX => Compact ? 3 : 4;
    private double PadY => Compact ? 3 : 4;

    // Only reformat on a theme, font, DPI, density or item change. WPF calls
    // ArrangeOverride after InvalidateVisual too, including every spring frame.
    private void EnsureLabels()
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var font = TryFindResource("NexoFontFamily") as WpfFontFamily ?? System.Windows.SystemFonts.MessageFontFamily;
        var primary = ResBrush("NexoTextPrimaryBrush", "#E4000000");
        var secondary = ResBrush("NexoTextSecondaryBrush", "#9E000000");
        var border = ResBrush("NexoBorderBrush", "#14000000");
        if (_language == UiText.LanguageCode && _labels.Length == Items.Count && _dpi == dpi && _compact == Compact && _font == font
            && ReferenceEquals(_primary, primary) && ReferenceEquals(_secondary, secondary)
            && ReferenceEquals(_outline?.Brush, border)) return;

        _arrangedWidth = double.NaN;
        _language = UiText.LanguageCode;
        _dpi = dpi;
        _font = font;
        _compact = Compact;
        _primary = primary;
        _secondary = secondary;
        _outline = new WpfPen(border, 1);
        _activeIcon = IconPen(primary);
        _inactiveIcon = IconPen(secondary);
        var normal = new Typeface(font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var bold = new Typeface(font, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        _labels = new FormattedText[Items.Count];
        _selectedLabels = new FormattedText[Items.Count];
        _hoverLabels = new FormattedText[Items.Count];
        _naturalWidths = new double[Items.Count];
        for (var i = 0; i < Items.Count; i++)
        {
            FormattedText Text(Typeface face, WpfBrush brush) => new(UiText.Get(Items[i].Label),
                CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight,
                face, Compact ? 12 : 12.5, brush, dpi);
            _labels[i] = Text(normal, secondary);
            _selectedLabels[i] = Text(bold, primary);
            _hoverLabels[i] = Text(normal, primary);
            _naturalWidths[i] = Math.Ceiling(_selectedLabels[i].Width) + (Compact ? 22 : 24)
                + (string.IsNullOrEmpty(Items[i].IconData) ? 0 : 20);
        }
    }

    private static WpfPen IconPen(WpfBrush brush) => new(brush, 1.85 * 24 / 14)
    {
        StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
    };

    protected override WpfSize MeasureOverride(WpfSize availableSize)
    {
        EnsureLabels();
        _arrangedWidth = double.NaN;
        var natural = _naturalWidths.Sum() + PadX * 2;
        return new WpfSize(StretchItems && double.IsFinite(availableSize.Width)
            ? availableSize.Width : Math.Min(natural, availableSize.Width), BarHeight);
    }

    protected override WpfSize ArrangeOverride(WpfSize finalSize)
    {
        if (_arrangedWidth != finalSize.Width) ComputeSlots(finalSize.Width);
        return finalSize;
    }

    private void ComputeSlots(double totalWidth)
    {
        _arrangedWidth = totalWidth;
        var count = Items.Count;
        if (_slotLeft.Length != count)
        {
            _slotLeft = new double[count];
            _slotWidth = new double[count];
        }
        if (count == 0) { StopSpring(); return; }
        var inner = Math.Max(1, totalWidth - PadX * 2);
        var sum = _naturalWidths.Sum();
        var scale = Math.Min(1, inner / sum);
        var x = PadX;
        for (var i = 0; i < count; i++)
        {
            _slotLeft[i] = x;
            _slotWidth[i] = StretchItems ? inner / count : _naturalWidths[i] * scale;
            x += _slotWidth[i];
        }
        SyncTargetFromSelectedKey(animate: false);
    }

    private void SyncTargetFromSelectedKey(bool animate)
    {
        var idx = GetSelectedIndex();
        if (idx < 0 || idx >= _slotLeft.Length) return;

        _targetX = _slotLeft[idx];
        _targetW = _slotWidth[idx];

        if (animate && _hasPillPosition && _pillX == _targetX && _pillW == _targetW && !_isSpringActive) return;
        if (!animate || !_hasPillPosition)
        {
            _pillX = _targetX;
            _pillW = _targetW;
            _velX = 0;
            _velW = 0;
            _hasPillPosition = true;
            StopSpring();
        }
        else
        {
            StartSpring();
        }
    }

    private void StartSpring()
    {
        if (_isSpringActive) return;
        _isSpringActive = true;
        _lastTicks = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnSpringFrame;
    }

    private void StopSpring()
    {
        if (!_isSpringActive) return;
        _isSpringActive = false;
        CompositionTarget.Rendering -= OnSpringFrame;
    }

    private void OnSpringFrame(object? sender, EventArgs e)
    {
        if (NexoAnimator.IsReduced || !IsVisible)
        {
            SyncTargetFromSelectedKey(animate: false);
            StopSpring();
            InvalidateVisual();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = Stopwatch.GetElapsedTime(_lastTicks, now).TotalSeconds;
        _lastTicks = now;
        var omega = 30 * 240 / NexoAnimator.ScaleMs(240);
        var decay = Math.Exp(-omega * dt);
        // Analytic critically damped spring stays stable across missed frames.
        void Advance(ref double position, ref double velocity, double target)
        {
            var offset = position - target;
            var step = (velocity + omega * offset) * dt;
            position = target + (offset + step) * decay;
            velocity = (velocity - omega * step) * decay;
        }
        Advance(ref _pillX, ref _velX, _targetX);
        Advance(ref _pillW, ref _velW, _targetW);

        if (Math.Abs(_targetX - _pillX) < 0.25 && Math.Abs(_velX) < 0.8
            && Math.Abs(_targetW - _pillW) < 0.25 && Math.Abs(_velW) < 0.8)
        {
            _pillX = _targetX;
            _pillW = _targetW;
            _velX = 0;
            _velW = 0;
            StopSpring();
        }

        InvalidateVisual();
    }

    private int HitTestIndex(double x)
    {
        for (var i = 0; i < _slotLeft.Length; i++)
            if (x >= _slotLeft[i] && x <= _slotLeft[i] + _slotWidth[i])
                return i;
        return -1;
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);
        var hit = HitTestIndex(pos.X);
        if (_isDragging && hit >= 0 && hit < Items.Count)
        {
            if (!string.Equals(SelectedKey, Items[hit].Key, StringComparison.OrdinalIgnoreCase))
                SetCurrentValue(SelectedKeyProperty, Items[hit].Key);
        }
        if (hit != _hoverIndex)
        {
            _hoverIndex = hit;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var hit = HitTestIndex(e.GetPosition(this).X);
        if (hit >= 0 && hit < Items.Count)
        {
            Focus();
            _isDragging = CaptureMouse();
            ActivateOption(Items[hit].Key);
            e.Handled = true;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_isDragging)
        {
            _isDragging = false;
            ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    protected override void OnLostMouseCapture(System.Windows.Input.MouseEventArgs e)
    {
        _isDragging = false;
        base.OnLostMouseCapture(e);
    }

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Items.Count == 0) return;
        if (e.Key is Key.Enter or Key.Space && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (!e.IsRepeat) ActivateOption(Items[GetSelectedIndex()].Key);
            e.Handled = true;
            return;
        }
        var index = e.Key switch
        {
            Key.Left or Key.Up => Math.Max(0, GetSelectedIndex() - 1),
            Key.Right or Key.Down => Math.Min(Items.Count - 1, GetSelectedIndex() + 1),
            Key.Home => 0,
            Key.End => Items.Count - 1,
            _ => -1
        };
        if (index < 0) return;
        SetCurrentValue(SelectedKeyProperty, Items[index].Key);
        e.Handled = true;
    }

    private WpfBrush ResBrush(string key, string fallbackHex) =>
        TryFindResource(key) as WpfBrush ?? new SolidColorBrush((WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(fallbackHex));

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth <= 1 || ActualHeight <= 1 || Items.Count == 0) return;
        EnsureLabels();
        if (_arrangedWidth != ActualWidth) ComputeSlots(ActualWidth);
        var trayFill = ResBrush("NexoSubtleFillBrush", "#0A000000");
        var cardFill = ResBrush("NexoCardBrush", "#FFFFFF");
        var hoverFill = ResBrush("NexoSubtleHoverBrush", "#0F000000");
        var accent = ResBrush("NexoAccentBrush", "#0067C0");

        var trayRadius = Compact ? 6.0 : 8.0;
        var pillRadius = Compact ? 4.5 : 6.0;

        // Tray background
        dc.DrawRoundedRectangle(trayFill, _outline,
            new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1), trayRadius, trayRadius);

        var selectedIdx = GetSelectedIndex();

        // Hover slot highlight
        if (_hoverIndex >= 0 && _hoverIndex < _slotLeft.Length && _hoverIndex != selectedIdx)
        {
            var hr = new Rect(_slotLeft[_hoverIndex] + 1, PadY, Math.Max(0, _slotWidth[_hoverIndex] - 2), ActualHeight - PadY * 2);
            dc.DrawRoundedRectangle(hoverFill, null, hr, pillRadius, pillRadius);
        }

        // The entire capsule slides to the current option.
        if (_hasPillPosition && _pillW > 2)
        {
            var pr = new Rect(_pillX + 0.5, PadY, Math.Max(0, _pillW - 1), ActualHeight - PadY * 2);
            dc.DrawRoundedRectangle(cardFill, _outline, pr, pillRadius, pillRadius);

            var indW = Math.Clamp(_pillW * 0.42, 16, 28);
            var indRect = new Rect(_pillX + (_pillW - indW) * 0.5, pr.Bottom - 2.6, indW, 2.5);
            dc.DrawRoundedRectangle(accent, null, indRect, 1.25, 1.25);
        }

        for (var i = 0; i < Items.Count && i < _slotLeft.Length; i++)
        {
            var isSelected = i == selectedIdx;
            var ft = isSelected ? _selectedLabels[i] : i == _hoverIndex ? _hoverLabels[i] : _labels[i];
            var hasIcon = !string.IsNullOrEmpty(Items[i].IconData) && _slotWidth[i] >= ft.Width + 24;
            const double iconSize = 14.0;
            const double iconGap = 5.5;
            var contentW = ft.Width + (hasIcon ? iconSize + iconGap : 0);
            var startX = _slotLeft[i] + (_slotWidth[i] - contentW) * 0.5;
            var centerY = ActualHeight * 0.5;

            if (hasIcon)
            {
                var geom = GetCachedIcon(Items[i].IconData!);
                if (geom is not null)
                {
                    var scale = iconSize / 24.0;
                    dc.PushTransform(new TranslateTransform(startX, centerY - iconSize * 0.5));
                    dc.PushTransform(new ScaleTransform(scale, scale));
                    dc.DrawGeometry(null, isSelected || i == _hoverIndex ? _activeIcon : _inactiveIcon, geom);
                    dc.Pop();
                    dc.Pop();
                }
                startX += iconSize + iconGap;
            }

            if (ft.Width > _slotWidth[i] - 2)
            {
                var fit = Math.Max(0.01, (_slotWidth[i] - 2) / Math.Max(ft.Width, 1));
                dc.PushTransform(new ScaleTransform(fit, fit, startX + ft.Width / 2, centerY));
                dc.DrawText(ft, new WpfPoint(startX, centerY - ft.Height * 0.5));
                dc.Pop();
            }
            else dc.DrawText(ft, new WpfPoint(startX, centerY - ft.Height * 0.5));
        }
    }

    private Geometry? GetCachedIcon(string pathData)
    {
        if (_iconCache.TryGetValue(pathData, out var cached)) return cached;
        try
        {
            var g = Geometry.Parse(pathData);
            g.Freeze();
            _iconCache[pathData] = g;
            return g;
        }
        catch
        {
            return null;
        }
    }
}
