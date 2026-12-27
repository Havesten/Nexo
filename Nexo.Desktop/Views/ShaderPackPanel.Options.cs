using System.IO;
using System.Windows;
using System.Windows.Input;
using Nexo.Core.Content;

namespace Nexo.Desktop.Views;

internal sealed partial class ShaderPackPanel
{
    private void RefreshProfiles()
    {
        var options = _pack is { Presets.Length: > 0 } && _pack.ConfigurationFiles[0].Path == _selectedConfigurationPath;
        PresetBar.Visibility = options ? Visibility.Visible : Visibility.Collapsed;
        Presets.ItemsSource = options ? _pack!.Presets : null;
        if (options) Presets.SelectedIndex = 0;
    }

    private void ChoosePreset(object sender, RoutedEventArgs e)
    {
        if (Presets.SelectedItem is not ShaderPreset preset || _operation != null) return;
        try
        {
            var text = preset.Apply(Editor.Text);
            if (text == Editor.Text) { Status.Text = "已是当前预设。"; return; }
            Editor.BeginChange();
            try { Editor.SelectAll(); Editor.SelectedText = text; Editor.Select(0, 0); }
            finally { Editor.EndChange(); }
            Editor.ScrollToHome();
            Status.Text = "预设已填入，保存后生效。";
        }
        catch (InvalidDataException ex) { Status.Text = ex.Message; }
    }

    private void ConfigSearchKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchOption.Focus();
            SearchOption.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.F3 || e.Key == Key.Enter && SearchOption.IsKeyboardFocusWithin)
        {
            FindOption(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            e.Handled = true;
        }
    }

    private void NextOption(object sender, RoutedEventArgs e) => FindOption(false);
    private void PreviousOption(object sender, RoutedEventArgs e) => FindOption(true);

    private void FindOption(bool previous)
    {
        var term = SearchOption.Text.Trim();
        if (term.Length == 0) { SearchOption.Focus(); return; }
        var text = Editor.Text;
        var start = previous ? Editor.SelectionStart : Math.Min(text.Length, Editor.SelectionStart + Editor.SelectionLength);
        const StringComparison mode = StringComparison.OrdinalIgnoreCase;
        int index = previous ? text.AsSpan(0, start).LastIndexOf(term.AsSpan(), mode) : text.IndexOf(term, start, mode);
        if (index < 0) index = previous ? text.LastIndexOf(term, mode) : text.IndexOf(term, mode);
        if (index < 0) { Status.Text = "未找到匹配项。"; return; }
        Editor.Select(index, term.Length);
        int line = Editor.GetLineIndexFromCharacterIndex(index);
        if (line >= 0) Editor.ScrollToLine(line);
        Editor.ScrollToHorizontalOffset(0);
        var bounds = Editor.GetRectFromCharacterIndex(index);
        if (!bounds.IsEmpty && bounds.Left > Editor.ViewportWidth - 36)
            Editor.ScrollToHorizontalOffset(Math.Max(0, bounds.Left - 32));
        Status.Text = line < 0 ? "" : $"第 {line + 1} 行";
    }
}
