using System.Windows;
using System.Windows.Input;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using BindingRow = Nexo.Core.Minecraft.GameKeyBindings.Binding;

namespace Nexo.Desktop.Views;

internal sealed partial class KeysPanel : WorkspacePanel
{
    private readonly GameKeyBindings _document;
    private readonly GameKeyBindings.CopyTarget[] _targets;
    private readonly Func<bool> _canWrite;
    private BindingRow? _capture;
    private Key? _modifier;
    internal bool IsRecording => _capture != null;

    internal KeysPanel(GameInstance item, GameKeyBindings document, IEnumerable<GameInstance> instances, Func<bool> canWrite)
        : base("KeyBindings")
    {
        _document = document;
        foreach (var binding in document.Bindings)
        {
            binding.KeyCaption = BindingCaption;
            if (binding.Group == "Minecraft")
                binding.CustomTitle = binding.Id.StartsWith("key.hotbar.", StringComparison.Ordinal)
                    ? UiText.Text("快捷栏 {0}", binding.Id["key.hotbar.".Length..]) : UiText.Get(binding.Title);
            else if (binding.Group is "其他" or "debug")
                binding.CustomGroup = UiText.Get(binding.Group == "debug" ? "调试" : "其他");
        }
        _canWrite = canWrite;
        _targets = document.Targets(instances);
        InitializeComponent();
        Version.Text = item.Name;
        if (_document.Bindings.Count == 0)
        {
            Empty.Visibility = Visibility.Visible;
            KeyControls.Visibility = EditActions.Visibility = Visibility.Collapsed;
            return;
        }
        CopySource.ItemsSource = _targets;
        CopySource.DisplayMemberPath = nameof(GameKeyBindings.CopyTarget.Title);
        CopySource.SelectedIndex = 0;
        SizeChanged += (_, _) => ArrangeKeys();
        PopulateGroups();
        Loaded += ReadNames;
        IsKeyboardFocusWithinChanged += (_, args) => { if (args.NewValue is false && IsRecording) Refresh(); };
        Refresh();
    }

    private bool _sync;
    private sealed record Category(string? Id, string Title);

    private void PopulateGroups()
    {
        _sync = true;
        try
        {
            var selected = (Group.SelectedItem as Category)?.Id;
            var categories = _document.Bindings.DistinctBy(x => x.Group).Select(x =>
                new Category(x.Group, x.Group == "其他" ? UiText.Get("其他") : x.GroupTitle))
                .OrderBy(x => x.Id switch { "Minecraft" => 0, "debug" => 1, "其他" => 3, _ => 2 })
                .ThenBy(x => x.Title).Prepend(new(null, UiText.Get("全部"))).ToArray();
            Group.DisplayMemberPath = nameof(Category.Title);
            Group.ItemsSource = categories;
            Group.SelectedItem = categories.FirstOrDefault(x => x.Id == selected) ?? categories[0];
        }
        finally { _sync = false; }
    }

    private async void ReadNames(object sender, RoutedEventArgs e)
    {
        Loaded -= ReadNames;
        try
        {
            var names = await _document.ReadNamesAsync(UiText.LanguageCode, Lifetime);
            if (Lifetime.IsCancellationRequested || names.Actions.Count == 0) return;
            _document.ApplyNames(names);
            PopulateGroups();
            if (_capture == null) Refresh();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException) { }
    }

    private void Refresh(string? notice = null)
    {
        _capture = null;
        CancelCapture.Visibility = Visibility.Collapsed;
        _modifier = null;
        _document.CheckConflicts();
        var query = Search.Text.Trim();
        var category = (Group.SelectedItem as Category)?.Id;
        bool Match(string value) => value.Contains(query, StringComparison.OrdinalIgnoreCase);
        var visible = _document.Bindings.Where(x => (Conflicts.IsChecked != true || x.Conflict)
            && (category == null || category == x.Group)
            && (query.Length == 0 || Match(x.Title) || Match(x.Id) || Match(x.Label) || Match(x.Key) || Match(x.Group) || Match(x.GroupTitle))).ToArray();
        var selected = Rows.SelectedItem;
        Rows.ItemsSource = FilterByKey(visible);
        if (selected != null && Rows.Items.Contains(selected)) Rows.SelectedItem = selected;
        Notice.Text = notice ?? (_document.Bindings.Count == 0 ? UiText.Get("请先在游戏中设置按键。") :
            UiText.Text("{0} 项，{1} 项冲突，{2} 项已修改", Rows.Items.Count,
                _document.Bindings.Count(x => x.Conflict), _document.Bindings.Count(x => x.Changed)));
    }

    private void Filter(object sender, RoutedEventArgs e) { if (!_sync && Rows is not null) Refresh(); }
    private void Dismiss(object sender, RoutedEventArgs e) => Close();
    private void Undo(object sender, RoutedEventArgs e)
    {
        foreach (var row in _document.Bindings) row.Reset();
        Refresh();
    }

    private void Unbind(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is BindingRow row) row.Set(GameKeyBindings.Unbound);
        Refresh();
    }

    private void ResetRow(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is BindingRow row) row.Reset();
        Refresh();
    }

    private async void CopyKeys(object sender, RoutedEventArgs e)
    {
        if (CopySource.SelectedItem is not GameKeyBindings.CopyTarget item) { Notice.Text = UiText.Get("没有其他独立版本。"); return; }
        IsEnabled = false;
        try
        {
            var source = await Task.Run(() => GameKeyBindings.Open(System.IO.Path.GetDirectoryName(item.File)!), Lifetime);
            if (Lifetime.IsCancellationRequested) return;
            var count = _document.CopyFrom(source);
            Refresh(UiText.Text("已匹配 {0} 项，保存后生效。", count));
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Notice.Text = UiText.Get(ex.Message); }
        finally { IsEnabled = true; }
    }

    private async void CopyTo(object sender, RoutedEventArgs e)
    {
        if (!_canWrite()) { Refresh(UiText.Get("请先退出游戏并等待下载完成。")); return; }
        var copy = new KeyCopyPanel(_document, _targets, _canWrite);
        if (await copy.OpenAsync(this) && !Lifetime.IsCancellationRequested) Refresh(UiText.Text("已更新 {0} 个位置。", copy.Copied));
    }

    private void CancelRecording(object sender, RoutedEventArgs e) => Refresh();

    private void CaptureKey(object sender, RoutedEventArgs e)
    {
        _capture = ((FrameworkElement)sender).DataContext as BindingRow;
        _modifier = null;
        CancelCapture.Visibility = Visibility.Visible;
        Notice.Text = UiText.Text("{0}，按下新按键或鼠标键，Esc 解除绑定", _capture?.Title);
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        if (_capture is null) return;
        // Let the virtual keyboard and the cancel button receive a normal click.
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is System.Windows.Media.Visual hit &&
            (KeyPanel.IsAncestorOf(hit) || hit == SwitchKeys || SwitchKeys.IsAncestorOf(hit) ||
             hit == CancelCapture || CancelCapture.IsAncestorOf(hit))) return;
        e.Handled = true;
        Accept("key.mouse." + (e.ChangedButton switch
        {
            MouseButton.Left => "left", MouseButton.Middle => "middle", MouseButton.Right => "right",
            MouseButton.XButton1 => "4", _ => "5"
        }));
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (_capture is null) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.F4 && Keyboard.Modifiers == ModifierKeys.Alt) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        if (_capture.Suffixed && key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift)
        {
            _modifier = key;
            return;
        }
        Accept(KeyName(key));
    }

    protected override void OnPreviewKeyUp(System.Windows.Input.KeyEventArgs e)
    {
        base.OnPreviewKeyUp(e);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_capture is null || _modifier != key) return;
        _modifier = null;
        e.Handled = true;
        Accept(KeyName(key));
    }

    private void Accept(string key)
    {
        var combo = _modifier switch
        {
            Key.LeftAlt or Key.RightAlt => "ALT", Key.LeftShift or Key.RightShift => "SHIFT",
            Key.LeftCtrl or Key.RightCtrl => "CONTROL", _ => "NONE"
        };
        Refresh(_capture?.Set(key, combo) == true ? null : UiText.Get("当前版本不支持这个按键。"));
    }

    internal static string KeyName(Key key) => "key.keyboard." + (key switch
    {
        Key.Escape => "unknown", Key.Return => "enter", Key.Back => "backspace",
        Key.LeftCtrl => "left.control", Key.RightCtrl => "right.control", Key.LeftShift => "left.shift", Key.RightShift => "right.shift",
        Key.LeftAlt => "left.alt", Key.RightAlt => "right.alt", Key.LWin => "left.win", Key.RWin => "right.win",
        Key.Prior => "page.up", Key.Next => "page.down", Key.Capital => "caps.lock", Key.NumLock => "num.lock",
        Key.Scroll => "scroll.lock", Key.Snapshot => "print.screen", Key.Apps => "menu",
        Key.OemMinus => "minus", Key.OemPlus => "equal", Key.OemOpenBrackets => "left.bracket", Key.OemCloseBrackets => "right.bracket",
        Key.OemPipe => "backslash", Key.OemSemicolon => "semicolon", Key.OemQuotes => "apostrophe", Key.OemTilde => "grave.accent",
        Key.OemComma => "comma", Key.OemPeriod => "period", Key.OemQuestion => "slash",
        >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "keypad." + ((int)key - (int)Key.NumPad0),
        Key.Multiply or Key.Divide or Key.Add or Key.Decimal or Key.Subtract => "keypad." + key.ToString().ToLowerInvariant(),
        _ => key.ToString().ToLowerInvariant()
    });

    private async void Save(object sender, RoutedEventArgs e)
    {
        if (!_document.Bindings.Any(x => x.Changed)) { Close(); return; }
        if (!_canWrite()) { Refresh(UiText.Get("请先退出游戏并等待下载完成。")); return; }
        using var operation = TrackOperation();
        IsEnabled = false;
        try
        {
            await Task.Run(() => _document.SaveAsync(Lifetime), Lifetime);
            if (!Lifetime.IsCancellationRequested) Complete();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Notice.Text = UiText.Get(ex.Message); }
        finally { IsEnabled = true; }
    }
}
