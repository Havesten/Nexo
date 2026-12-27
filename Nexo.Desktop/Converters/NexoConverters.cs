using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaColor = System.Windows.Media.Color;
using MediaColorConverter = System.Windows.Media.ColorConverter;
using MediaBrush = System.Windows.Media.SolidColorBrush;

namespace Nexo.Desktop.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value switch
        {
            bool b => b,
            int i => i != 0,
            string s => !string.IsNullOrWhiteSpace(s),
            null => false,
            _ => true
        };
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility v && (Invert ? v != Visibility.Visible : v == Visibility.Visible);
}

public sealed class HexToBrushConverter : IValueConverter
{
    public byte Alpha { get; set; } = 255;

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string hex && !string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                if (MediaColorConverter.ConvertFromString(hex) is MediaColor parsed)
                {
                    var brush = new MediaBrush(MediaColor.FromArgb(Alpha, parsed.R, parsed.G, parsed.B));
                    brush.Freeze();
                    return brush;
                }
            }
            catch { }
        }
        return DependencyProperty.UnsetValue;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BoolToModStateConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? "已启用" : "已禁用";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

public sealed class StringNullOrEmptyToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasText = value is string s && !string.IsNullOrWhiteSpace(s);
        if (Invert) hasText = !hasText;
        return hasText ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ServerFaviconConverter : IValueConverter
{
    private const string Prefix = "data:image/png;base64,";
    private const int MaxDataUriLength = 100_000;
    private const int MaxCachedIcons = 96;
    private static readonly ConcurrentDictionary<string, BitmapImage> Cache = new(StringComparer.Ordinal);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string dataUri
            || !dataUri.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            || dataUri.Length > MaxDataUriLength)
            return null;

        if (Cache.TryGetValue(dataUri, out var cached)) return cached;

        try
        {
            var bytes = System.Convert.FromBase64String(dataUri[Prefix.Length..]);
            if (bytes.Length is < 24 or > 64 * 1024) return null;
            using var stream = new MemoryStream(bytes, writable: false);
            var bitmap = WpfUiHelper.LoadFrozenBitmap(stream);
            if (Cache.Count >= MaxCachedIcons) return bitmap;
            return Cache.GetOrAdd(dataUri, bitmap);
        }
        catch
        {
            return null;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
