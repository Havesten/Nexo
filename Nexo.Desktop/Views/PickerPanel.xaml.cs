using System.IO;
using System.IO.Enumeration;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using SelectionMode = System.Windows.Controls.SelectionMode;

namespace Nexo.Desktop.Views;

internal sealed partial class PickerPanel : System.Windows.Controls.UserControl, IDisposable
{
    internal sealed record Entry(string FullName, string Name, bool Folder, DateTime Timestamp)
    {
        public string Modified => Timestamp.ToString("g", UiText.Format);
        public string Icon => Folder ? "M1,3 H7 L10,6 H19 V17 H1 Z M1,8 H19"
                                    : "M3,1 H12 L17,6 V19 H3 Z M12,1 V6 H17 M6,10 H14 M6,14 H12";
    }

    private readonly LauncherPicker _options;
    private readonly List<string[]> _filters = [];
    private CancellationTokenSource? _pending;
    private bool _changing, _busy, _disposed;
    private string _current = "";
    private static string? _lastFolder;
    internal DialogCard Card { get; set; } = null!;
    internal string[] Paths { get; private set; } = [];

    internal PickerPanel(LauncherPicker options)
    {
        _options = options;
        InitializeComponent();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        void Place(string name, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var button = new Button { Content = UiText.Get(name), ToolTip = path, Margin = new Thickness(0,0,3,3),
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left };
            button.SetResourceReference(StyleProperty, "WinUiSubtleButton");
            button.Click += async (_, _) => await NavigateAsync(path);
            Places.Children.Add(button);
        }
        Place("桌面", desktop);
        Place("下载", Path.Combine(home, "Downloads"));
        Place("文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        foreach (var drive in Directory.GetLogicalDrives()) Place(drive, drive);

        var parts = options.Filter.Split('|');
        for (int i = 0; i + 1 < parts.Length; i += 2)
        {
            Kinds.Items.Add(UiText.Get(parts[i]));
            _filters.Add(parts[i+1].Split(';', StringSplitOptions.RemoveEmptyEntries));
        }
        if (_filters.Count == 0) { Kinds.Items.Add(UiText.Get("所有文件")); _filters.Add(["*.*"]); }
        Kinds.SelectedIndex = 0;
        Entries.SelectionMode = options.Multiselect ? SelectionMode.Extended : SelectionMode.Single;
        FileRow.Visibility = options.Mode == PickerMode.Folder ? Visibility.Collapsed : Visibility.Visible;
        Choose.Content = UiText.Get(options.Mode switch { PickerMode.Open => "打开", PickerMode.Save => "保存", _ => "选择文件夹" });
        NameInput.Text = options.FileName;
        Loaded += async (_, _) =>
        {
            if (_current.Length > 0 || _disposed) return;
            var path = options.InitialDirectory.Length > 0 ? options.InitialDirectory : _lastFolder ?? desktop;
            await NavigateAsync(path);
            if (!_disposed && _current.Length == 0 && _pending == null) await NavigateAsync(home);
        };
    }

    private string[] Patterns => _filters[Kinds.SelectedIndex];
    internal static bool Matches(string name, string[] patterns) =>
        patterns.Any(p => p == "*.*" || FileSystemName.MatchesSimpleExpression(p, name, true));

    private async Task NavigateAsync(string path)
    {
        if (_disposed || !IsLoaded) return;
        _pending?.Cancel();
        using var request = new CancellationTokenSource();
        _pending = request;
        var ct = request.Token;
        try
        {
            var directory = Resolve(path);
            var patterns = Patterns;
            Empty.Text = UiText.Get("加载中…");
            Entries.ItemsSource = null;
            Status.Text = "";
            Choose.IsEnabled = false;
            var foldersOnly = _options.Mode == PickerMode.Folder;
            var rows = await Task.Run(() =>
            {
                var entries = new List<Entry>();
                foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    bool folder = (item.Attributes & FileAttributes.Directory) != 0;
                    if ((item.Attributes & FileAttributes.System) != 0 || !folder && (foldersOnly || !Matches(item.Name, patterns))) continue;
                    entries.Add(new(item.FullName, item.Name, folder, item.LastWriteTime));
                }
                return entries.OrderByDescending(e => e.Folder).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            }, ct);
            if (ct.IsCancellationRequested) return;
            Address.Text = _current = directory;
            Up.IsEnabled = Directory.GetParent(directory) != null;
            Entries.ItemsSource = rows;
            if (_options.Mode == PickerMode.Open) NameInput.Clear();
            Empty.Text = rows.Length == 0 ? UiText.Get("没有匹配的文件") : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OperationCanceledException)
        {
            if (!ct.IsCancellationRequested)
            {
                Status.Text = ex.Message;
                Empty.Text = "";
                if (_current.Length > 0) Address.Text = _current;
            }
        }
        finally
        {
            if (_pending == request)
            {
                _pending = null;
                Choose.IsEnabled = _current.Length > 0;
            }
        }
    }

    private string Resolve(string raw)
    {
        string path = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
        if (path.Length == 0) throw new ArgumentException(UiText.Get("请输入路径"));
        return Path.GetFullPath(path, _current.Length == 0 ? Environment.CurrentDirectory : _current);
    }

    private async void ParentFolder(object sender, RoutedEventArgs e)
    {
        if (_current.Length > 0 && Directory.GetParent(_current) is { } parent) await NavigateAsync(parent.FullName);
    }

    private async void ChangeFilter(object sender, SelectionChangedEventArgs e)
    {
        if (_current.Length == 0 || Kinds.SelectedIndex < 0) return;
        if (_options.Mode == PickerMode.Save && Path.HasExtension(NameInput.Text) &&
            Patterns[0].StartsWith("*.") && Patterns[0] != "*.*")
            NameInput.Text = Path.ChangeExtension(NameInput.Text, Patterns[0][1..]);
        await NavigateAsync(_current);
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changing) return;
        _changing = true;
        try
        {
            Status.Text = "";
            if (Entries.SelectedItem is not Entry row)
            {
                if (_options.Mode == PickerMode.Open) NameInput.Clear();
                return;
            }
            if (!row.Folder) NameInput.Text = Entries.SelectedItems.Count > 1
                ? string.Join(" ", Entries.SelectedItems.Cast<Entry>().Select(x => "\"" + x.Name + "\"")) : row.Name;
            else if (_options.Mode == PickerMode.Open) NameInput.Clear();
            if (_options.Mode == PickerMode.Folder) Status.Text = row.Name;
        }
        finally { _changing = false; }
    }

    private void TypedName(object sender, TextChangedEventArgs e)
    {
        if (_changing || Entries.SelectedItems.Count == 0) return;
        _changing = true;
        try { Entries.UnselectAll(); }
        finally { _changing = false; }
    }

    private async void OpenEntry(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(Entries, source) is not ListBoxItem { DataContext: Entry row }) return;
        e.Handled = true;
        if (row.Folder) await NavigateAsync(row.FullName);
        else await SubmitAsync();
    }

    private async void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Kinds.IsDropDownOpen)
        {
            if (Address.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                await GoToAddressAsync();
            }
            else if (Entries.IsKeyboardFocusWithin || NameInput.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                if (Entries.IsKeyboardFocusWithin && Entries.SelectedItem is Entry { Folder: true } row)
                    await NavigateAsync(row.FullName);
                else await SubmitAsync();
            }
        }
        else if (e.Key == Key.Back && Entries.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            ParentFolder(sender, e);
        }
    }

    private async Task GoToAddressAsync()
    {
        try
        {
            var path = Resolve(Address.Text);
            if (_options.Mode != PickerMode.Folder && await Task.Run(() => File.Exists(path)))
            {
                await NavigateAsync(Path.GetDirectoryName(path)!);
                if (!_disposed && _current == Path.GetDirectoryName(path)) NameInput.Text = Path.GetFileName(path);
            }
            else await NavigateAsync(path);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void Cancel(object sender, RoutedEventArgs e) => Card.Close();
    private async void ChooseClick(object sender, RoutedEventArgs e) => await SubmitAsync();

    private async Task SubmitAsync()
    {
        if (_busy || _pending != null || _disposed) return;
        _busy = true;
        try
        {
            if (Address.Text != _current)
            {
                var requested = Resolve(Address.Text);
                await GoToAddressAsync();
                if (_options.Mode != PickerMode.Folder || !string.Equals(requested, _current, StringComparison.OrdinalIgnoreCase) || _disposed) return;
            }
            var selected = Entries.SelectedItems.Cast<Entry>().ToArray();
            var folder = _options.Mode == PickerMode.Folder;
            var save = _options.Mode == PickerMode.Save;
            if (!folder && selected is [{ Folder: true } dir]) { await NavigateAsync(dir.FullName); return; }
            if (selected.Length > 1 && selected.Any(x => x.Folder)) throw new IOException(UiText.Get("请选择文件"));
            var paths = selected.Length > 0 ? selected.Select(x => x.FullName).ToArray()
                : new[] { folder ? _current : Resolve(NameInput.Text) };
            var file = paths[0];
            if (!folder && await Task.Run(() => Directory.Exists(file))) { await NavigateAsync(file); return; }
            var patterns = Patterns;
            if (save && _options.AddExtension && !Path.HasExtension(file))
            {
                string ext = patterns[0].StartsWith("*.") && patterns[0] != "*.*" ? patterns[0][1..] : _options.DefaultExt;
                if (ext.Length > 0) file = paths[0] = file + "." + ext.TrimStart('.');
            }
            if (!folder && paths.Any(x => !Matches(Path.GetFileName(x), patterns) ||
                Path.GetFileName(x).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new IOException(UiText.Get("文件格式不符"));
            if (!await Task.Run(() => folder ? Directory.Exists(file) :
                save ? Directory.Exists(Path.GetDirectoryName(file)) : paths.All(File.Exists)))
                throw new IOException(UiText.Get("文件或目录不存在"));
            if (_disposed || Card.Host == null) return;
            if (save && _options.OverwritePrompt && await Task.Run(() => File.Exists(file)) &&
                !await DialogCard.AskAsync(this, "替换文件", UiText.Text("「{0}」已存在，是否替换？", Path.GetFileName(file)), "替换", true)) return;
            _lastFolder = _current;
            Paths = paths;
            Card.Accept();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { _busy = false; }
    }

    private async void NewFolder(object sender, RoutedEventArgs e)
    {
        if (_current.Length == 0 || Card.Host is not { } host || _pending != null) return;
        var input = new TextBox { Tag = UiText.Get("文件夹名称"), MaxLength = 255 };
        var body = new StackPanel();
        body.Children.Add(input);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,5,0,0) };
        error.SetResourceReference(TextBlock.ForegroundProperty, "NexoRedBrush");
        body.Children.Add(error);
        var dialog = new DialogCard(UiText.Get("新建文件夹"), body, 410);
        var buttons = new WrapPanel { HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0,10,0,0) };
        body.Children.Add(buttons);
        var cancel = new Button { Content = UiText.Get("取消"), Margin = new Thickness(0,0,8,0) };
        cancel.SetResourceReference(StyleProperty, "WinUiSecondaryButton");
        cancel.Click += (_, _) => dialog.Close();
        buttons.Children.Add(cancel);
        var create = new Button { Content = UiText.Get("新建") };
        create.SetResourceReference(StyleProperty, "WinUiPrimaryButton");
        buttons.Children.Add(create);
        string? path = null;
        void Make()
        {
            try
            {
                string name = input.Text.Trim();
                if (name.Length == 0 || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new ArgumentException(UiText.Get("文件夹名称无效"));
                path = Path.Combine(_current, name);
                if (Directory.Exists(path)) throw new IOException(UiText.Get("文件夹已存在"));
                Directory.CreateDirectory(path);
                dialog.Accept();
            }
            catch (Exception ex) { error.Text = ex.Message; }
        }
        create.Click += (_, _) => Make();
        input.KeyDown += (_, key) => { if (key.Key == Key.Enter) { key.Handled = true; Make(); } };
        input.Loaded += (_, _) => input.Focus();
        if (await host.PresentDialog(dialog) && path != null) await NavigateAsync(path);
    }

    public void Dispose()
    {
        _disposed = true;
        _pending?.Cancel();
    }
}
