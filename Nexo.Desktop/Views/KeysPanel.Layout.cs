using System.Windows;
using System.Windows.Controls;
using Nexo.Core.Minecraft;
using Nexo.Desktop.Controls;
using Button = System.Windows.Controls.Button;
using BindingRow = Nexo.Core.Minecraft.GameKeyBindings.Binding;
using Orientation = System.Windows.Controls.Orientation;

namespace Nexo.Desktop.Views;

internal sealed partial class KeysPanel
{
    internal static readonly DependencyProperty LayoutModeProperty = DependencyProperty.Register(
        nameof(LayoutMode), typeof(string), typeof(KeysPanel), new PropertyMetadata("list",
            (element, _) => ((KeysPanel)element).ChangeLayout()));

    public string LayoutMode
    {
        get => (string)GetValue(LayoutModeProperty);
        set => SetValue(LayoutModeProperty, value);
    }

    private readonly Dictionary<string, Button> _buttons = [];
    private string? _selectedKey;
    private bool _showExtraKeys;
    private static readonly (string Main, string Extra)[] KeyboardRows =
    [
        ("escape:1.3 _:0.8 f1 f2 f3 f4 _:0.45 f5 f6 f7 f8 _:0.45 f9 f10 f11 f12", "print.screen:1.25 scroll.lock:1.25 pause:1.25"),
        ("grave.accent 1 2 3 4 5 6 7 8 9 0 minus equal backspace:2", "insert:1.25 home:1.25 page.up:1.25 _:0.4 num.lock:1.3 keypad.divide keypad.multiply keypad.subtract"),
        ("tab:1.5 q w e r t y u i o p left.bracket right.bracket backslash:1.5", "delete:1.25 end:1.25 page.down:1.25 _:0.4 keypad.7 keypad.8 keypad.9 keypad.add:1.3"),
        ("caps.lock:1.8 a s d f g h j k l semicolon apostrophe enter:2.2", "_:4.15 keypad.4 keypad.5 keypad.6"),
        ("left.shift:2.3 z x c v b n m comma period slash right.shift:2.7", "_:1.25 up:1.25 _:1.65 keypad.1 keypad.2 keypad.3 keypad.enter:1.3"),
        ("left.control:1.4 left.win:1.25 left.alt:1.25 space:6 right.alt:1.25 right.win:1.25 menu:1.2 right.control:1.4", "left:1.25 down:1.25 right:1.25 _:0.4 keypad.0:2 keypad.decimal")
    ];

    private static string Caption(string name) => name switch
    {
        "escape" => "Esc", "grave.accent" => "`", "minus" => "−", "equal" => "=", "backspace" => "⌫",
        "tab" => "Tab", "left.bracket" => "[", "right.bracket" => "]", "backslash" => "\\",
        "caps.lock" => "Caps", "semicolon" => ";", "apostrophe" => "'", "enter" => "Enter",
        "left.shift" or "right.shift" => "Shift", "comma" => ",", "period" => ".", "slash" => "/",
        "left.control" or "right.control" => "Ctrl", "left.alt" or "right.alt" => "Alt",
        "left.win" or "right.win" => "Win", "space" => UiText.Get("空格"), "menu" => "☰",
        "left" => "←", "up" => "↑", "right" => "→", "down" => "↓",
        "page.up" => "PgUp", "page.down" => "PgDn", "print.screen" => "PrtSc",
        "scroll.lock" => "ScrLk", "pause" => "Pause", "insert" => "Ins", "delete" => "Del", "home" => "Home", "end" => "End",
        "num.lock" => "Num", "keypad.divide" => "/", "keypad.multiply" => "×", "keypad.subtract" => "−",
        "keypad.add" => "+", "keypad.enter" => "↵", "keypad.decimal" => ".",
        _ => name.StartsWith("keypad.") ? name[7..] : name.ToUpperInvariant()
    };

    internal static string BindingCaption(string key)
    {
        if (key.StartsWith("key.mouse.", StringComparison.Ordinal)) return key[10..] switch
        {
            "left" => UiText.Get("鼠标左键"), "middle" => UiText.Get("鼠标中键"),
            "right" => UiText.Get("鼠标右键"), var button => UiText.Text("鼠标 {0}", button)
        };
        if (!key.StartsWith("key.keyboard.", StringComparison.Ordinal)) return UiText.Text("键码 {0}", key);
        var name = key[13..];
        return name switch
        {
            "left.shift" or "left.control" or "left.alt" or "left.win" => UiText.Text("左 {0}", Caption(name)),
            "right.shift" or "right.control" or "right.alt" or "right.win" => UiText.Text("右 {0}", Caption(name)),
            "keypad.enter" => UiText.Text("小键盘 {0}", "Enter"),
            "keypad.equal" => UiText.Text("小键盘 {0}", "="),
            _ when name.StartsWith("keypad.", StringComparison.Ordinal) => UiText.Text("小键盘 {0}", Caption(name)),
            _ => Caption(name)
        };
    }

    private void SwitchKeyboardSection(object sender, RoutedEventArgs e)
    {
        _showExtraKeys = !_showExtraKeys;
        ArrangeKeys();
    }

    // Keep the same buttons and selection as the version list opens or the window resizes.
    private void ArrangeKeys()
    {
        if (LayoutMode == "list")
        {
            SwitchKeys.Visibility = Visibility.Collapsed;
            return;
        }
        var compact = ActualWidth < 640;
        var split = compact && LayoutMode == "keyboard";
        KeyView.MaxHeight = Math.Clamp(ActualHeight * .30, 144, 204);
        MapHint.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SwitchKeys.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        SwitchKeys.SetResourceReference(ContentProperty, _showExtraKeys ? "Ui.KeyMainSection" : "Ui.KeyExtraSection");
        KeyPanel.Orientation = compact && LayoutMode == "mouse" ? Orientation.Vertical : Orientation.Horizontal;
        PrimaryKeys.Visibility = split && _showExtraKeys ? Visibility.Collapsed : Visibility.Visible;
        ExtraKeys.Visibility = split && !_showExtraKeys ? Visibility.Collapsed : Visibility.Visible;
        ExtraKeys.Margin = LayoutMode == "keyboard" && !split ? new Thickness(15, 0, 0, 0) : default;
    }

    private void ChangeLayout()
    {
        if (KeyPanel == null || _document.Bindings.Count == 0) return;
        _selectedKey = null;
        _buttons.Clear();
        _showExtraKeys = false;
        PrimaryKeys.Children.Clear();
        ExtraKeys.Children.Clear();
        KeyView.Visibility = MapHint.Visibility = LayoutMode == "list" ? Visibility.Collapsed : Visibility.Visible;
        if (LayoutMode == "keyboard")
        {
            foreach (var (main, extra) in KeyboardRows)
            {
                AddKeys(NewRow(PrimaryKeys), main);
                AddKeys(NewRow(ExtraKeys), extra);
            }
        }
        else if (LayoutMode == "mouse")
        {
            var first = NewRow(PrimaryKeys);
            var second = NewRow(ExtraKeys);
            foreach (var id in new[] { "left", "middle", "right", "4", "5", "6", "7", "8" })
                Add(first.Children.Count < 4 ? first : second, "key.mouse." + id, id switch
                {
                    "left" => UiText.Get("左键"), "middle" => UiText.Get("中键"), "right" => UiText.Get("右键"),
                    _ => UiText.Text("鼠标 {0}", id)
                }, 96);
        }
        ArrangeKeys();
        Refresh();
        if (KeyView.IsVisible) NexoAnimator.PlaySlideFadeIn(KeyView, 5, 150);

        static StackPanel NewRow(StackPanel section)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            section.Children.Add(row);
            return row;
        }

        void AddKeys(StackPanel row, string line)
        {
            foreach (var spec in line.Split(' '))
            {
                var pair = spec.Split(':');
                var width = 39 * (pair.Length > 1 ? double.Parse(pair[1], System.Globalization.CultureInfo.InvariantCulture) : 1);
                if (pair[0] == "_") row.Children.Add(new Border { Width = width });
                else Add(row, "key.keyboard." + pair[0], Caption(pair[0]), width);
            }
        }

        void Add(StackPanel panel, string key, string caption, double width)
        {
            var button = new Button
            {
                Style = (Style)FindResource("WinUiSecondaryButton"), Tag = key, Content = caption,
                Padding = new(0), Margin = new(2), Width = width - 4, Height = LayoutMode == "mouse" ? 44 : 30,
                FontSize = LayoutMode == "mouse" ? 13 : 14, HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center
            };
            System.Windows.Automation.AutomationProperties.SetName(button, key);
            _buttons.Add(key, button);
            panel.Children.Add(button);
            button.Click += PickKey;
        }
    }

    private void PickKey(object sender, RoutedEventArgs e)
    {
        string key = (string)((Button)sender).Tag;
        if (LayoutMode == "keyboard") _showExtraKeys = ExtraKeys.IsAncestorOf((Button)sender);
        if (_capture != null)
        {
            Accept(key == "key.keyboard.escape" ? GameKeyBindings.Unbound : key);
            return;
        }
        _selectedKey = _selectedKey == key ? null : key;
        Refresh();
    }

    private void ClearSelection(object sender, RoutedEventArgs e)
    {
        _selectedKey = null;
        Refresh();
    }

    private void CandidateChanged(object sender, SelectionChangedEventArgs e) => Bind.IsEnabled = Candidates.SelectedItem != null;

    private void Assign(object sender, RoutedEventArgs e)
    {
        if (_selectedKey == null || Candidates.SelectedItem is not BindingRow binding) return;
        if (!binding.Set(_selectedKey, "NONE")) { Refresh(UiText.Get("当前版本不支持这个按键。")); return; }
        Refresh();
        if (Rows.Items.Contains(binding)) { Rows.SelectedItem = binding; Rows.ScrollIntoView(binding); }
    }

    private BindingRow[] FilterByKey(BindingRow[] visible)
    {
        Assignment.Visibility = _selectedKey == null ? Visibility.Collapsed : Visibility.Visible;
        CopyActions.Visibility = _selectedKey == null && _targets.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_buttons.Count == 0) return visible;
        var index = visible.Where(b => b.IsBound).ToLookup(b => b.Key);
        foreach (var (key, button) in _buttons)
        {
            var selected = key == _selectedKey;
            var bindings = index[key];
            var used = bindings.Any();
            var conflict = used && bindings.Any(b => b.Conflict);
            button.SetResourceReference(BackgroundProperty, selected ? "NexoAccentSoftBrush" : "NexoControlFillBrush");
            button.SetResourceReference(ForegroundProperty, conflict ? "NexoRedBrush" :
                selected || used ? "NexoAccentBrush" : "NexoTextSecondaryBrush");
            button.SetResourceReference(BorderBrushProperty, selected ? "NexoAccentBrush" :
                conflict ? "NexoRedBrush" : "NexoBorderStrongBrush");
            button.FontWeight = used || selected ? FontWeights.Bold : FontWeights.Regular;
            button.BorderThickness = new Thickness(selected ? 2 : 1);
            button.ToolTip = used ? string.Join("\n", bindings.Take(8).Select(b => b.Choice)) : UiText.Get("未绑定");
        }
        if (_selectedKey == null) { Candidates.ItemsSource = null; return visible; }
        ChosenKey.Text = BindingCaption(_selectedKey);
        Candidates.ItemsSource = visible.Where(b => b.Key != _selectedKey).ToArray();
        Candidates.SelectedIndex = -1;
        Bind.IsEnabled = false;
        return [.. index[_selectedKey]];
    }
}
