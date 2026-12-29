using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using Binding = System.Windows.Data.Binding;

namespace Nexo.Desktop;

/// <summary>Reformat a bound value when either the value or the display culture changes.</summary>
public sealed class FormatLabelExtension(string key) : MarkupExtension, IMultiValueConverter
{
    public FormatLabelExtension() : this("") { }

    internal sealed class Notification : INotifyPropertyChanged
    {
        public int Revision { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void Refresh()
        {
            Revision++;
            PropertyChanged?.Invoke(this, new(nameof(Revision)));
        }
    }

    internal static Notification Changes { get; } = new();
    public string Path { get; set; } = ".";
    public bool Fallback { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new MultiBinding { Converter = this, Mode = BindingMode.OneWay };
        // Unloaded item containers have no DataContext. The converter already
        // handles UnsetValue, even when the target property disallows null.
        binding.Bindings.Add(new Binding(Path) { Mode = BindingMode.OneWay });
        binding.Bindings.Add(new Binding(nameof(Notification.Revision)) { Source = Changes });
        return binding.ProvideValue(serviceProvider);
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var value = values[0] == DependencyProperty.UnsetValue ? null : values[0];
        if (key.Length == 0) return value is string label ? UiText.Get(label) : "";
        if (Fallback && value is not null) return value;
        return System.Windows.Application.Current?.TryFindResource("Ui." + key) is not string pattern
            ? "" : Fallback ? pattern : string.Format(UiText.Format, pattern, value);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
