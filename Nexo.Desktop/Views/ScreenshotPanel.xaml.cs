using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Storage;
using Nexo.Desktop.Controls;

namespace Nexo.Desktop.Views;

internal sealed partial class ScreenshotPanel : WorkspacePanel
{
    private InstanceResourceEntry[] _files = [];
    private readonly Func<InstanceResourceEntry?, CancellationToken, Task<InstanceResourceEntry[]>>? _refresh;
    private bool _refreshing, _sync;
    private readonly ListImages _images;
    private readonly SemaphoreSlim _decode = new(1, 1);
    private int _index;
    private int _revision;
    private BitmapSource? _full;
    private InstanceResourceEntry Current => _files[_index];

    internal ScreenshotPanel(InstanceResourceEntry[] files, int index, BitmapSource preview,
        Func<InstanceResourceEntry?, CancellationToken, Task<InstanceResourceEntry[]>> refresh, ListImages? images = null) : this(images ?? new ListImages())
    {
        _files = files;
        _refresh = refresh;
        _index = index;
        SyncSidebar();
        Prev.IsEnabled = Next.IsEnabled = files.Length > 1;
        Photo.Source = preview;
        Photo.Width = preview.PixelWidth;
        Photo.Height = preview.PixelHeight;
    }

    private ScreenshotPanel(ListImages images) : base("ViewScreens")
    {
        _images = images;
        InitializeComponent();
        Surface.ScaleChanged += _ => ShowSize();
        Prev.IsEnabled = Next.IsEnabled = CopyImage.IsEnabled = SaveImage.IsEnabled = false;
        Loaded += Start;
        SizeChanged += (_, _) => AdaptSidebar();
        Closed += (_, _) => { ++_revision; _full = null; Photo.Source = null; };
    }

    private void ThumbnailLoaded(object sender, RoutedEventArgs e) => _images.Load((System.Windows.Controls.Image)sender);
    private void ThumbnailChanged(object sender, DependencyPropertyChangedEventArgs e) => _images.Load((System.Windows.Controls.Image)sender);

    private void SyncSidebar()
    {
        _sync = true;
        try
        {
            Files.Visibility = ShowFiles.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            System.Collections.IEnumerable rows = Remote ? _photos : _files;
            if (!ReferenceEquals(Files.ItemsSource, rows)) Files.ItemsSource = rows;
            Files.SelectedIndex = _index;
            if (Files.Visibility == Visibility.Visible) Files.ScrollIntoView(Files.SelectedItem);
        }
        finally { _sync = false; }
    }

    private bool? _sidebarPreference;
    private void AdaptSidebar()
    {
        if (Total == 0 || Lifetime.IsCancellationRequested) return;
        var visible = _sidebarPreference ?? (ActualWidth >= 700 && Total > 1);
        Files.Width = Math.Clamp(ActualWidth * 0.25, 118, 184);
        if (ShowFiles.IsChecked == visible) return;
        ShowFiles.IsChecked = visible;
        SyncSidebar();
    }

    private void ToggleSidebar(object sender, RoutedEventArgs e)
    {
        _sidebarPreference = ShowFiles.IsChecked;
        SyncSidebar();
        if (Files.IsVisible) NexoAnimator.PlayHorizontalSlideIn(Files, -8, 155);
    }

    private async void ChooseFile(object sender, RoutedEventArgs e)
    {
        if (_sync || _refreshing || Files.SelectedIndex < 0 || Files.SelectedIndex == _index) return;
        await ChangeAsync(Files.SelectedIndex - _index);
    }

    private async void Start(object sender, RoutedEventArgs e)
    {
        Loaded -= Start;
        if (Lifetime.IsCancellationRequested) return;
        AdaptSidebar();
        Surface.Focus();
        if (Remote) await LoadGalleryAsync();
        else await ChangeAsync(0, true);
    }

    internal async Task ChangeAsync(int step, bool initial = false)
    {
        if (Total == 0 || Lifetime.IsCancellationRequested) return;
        var revision = ++_revision;
        _index = (_index + step + Total) % Total;
        var web = Remote ? _photos[_index] : null;
        _currentDownload?.Cancel();
        using var request = Remote ? CancellationTokenSource.CreateLinkedTokenSource(Lifetime) : null;
        _currentDownload = request;
        var ct = request?.Token ?? Lifetime;
        SyncSidebar();
        Caption.Text = web?.Name ?? Current.Name;
        Caption.ToolTip = web?.Description ?? Caption.Text;
        Counter.Text = $"{_index + 1} / {Total}";
        _full = null;
        CopyImage.IsEnabled = SaveImage.IsEnabled = false;
        if (!initial) Photo.Source = null;
        Status.Text = UiText.Get("正在读取截图…");
        try
        {
            await _decode.WaitAsync(ct);
            try
            {
                if (revision != _revision) return;
                var source = web?.Original;
                var path = Remote ? null : Current.FilePath;
                var image = source != null ? await DownloadPictureAsync(_http!, source, false, ct) :
                    await Task.Run(() => LocalImage.Read(path!, 32768, 32768), ct);
                if (revision != _revision || ct.IsCancellationRequested) return;
                _full = image;
                var dpi = VisualTreeHelper.GetDpi(this);
                Photo.Width = image.PixelWidth / dpi.DpiScaleX;
                Photo.Height = image.PixelHeight / dpi.DpiScaleY;
                Photo.Source = image;
                Surface.Fit();
                ShowSize();
                CopyImage.IsEnabled = true;
                SaveImage.IsEnabled = !Remote;
            }
            finally { _decode.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (revision == _revision) Status.Text = Remote ? UiText.Get("截图加载失败，按 F5 重试。") : UiText.Get(ex.Message);
        }
        finally { if (ReferenceEquals(_currentDownload, request)) _currentDownload = null; }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_full == null) return;
        Photo.Width = _full.PixelWidth / newDpi.DpiScaleX;
        Photo.Height = _full.PixelHeight / newDpi.DpiScaleY;
    }

    private void ShowSize()
    {
        if (_full == null) return;
        var label = Remote ? _photos[_index].Description : Current.SizeLabel;
        var size = $"{_full.PixelWidth} × {_full.PixelHeight}（{Surface.Scale:P0}）";
        Status.Text = string.IsNullOrEmpty(label) ? size : $"{size}　{label}";
    }

    private void PhotoClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        if (Math.Abs(Surface.Scale - 1) < 0.001) Surface.Fit();
        else Surface.Zoom(1, e.GetPosition(Surface));
        e.Handled = true;
    }

    private async void ActivateAction(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string action }) await RunAsync(action);
    }

    protected override async void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        string? action = (Keyboard.Modifiers, e.Key) switch
        {
            (ModifierKeys.Control, Key.C) => "copy", (ModifierKeys.Control, Key.S) => "save",
            (_, Key.Left or Key.PageUp) => "prev", (_, Key.Right or Key.PageDown) => "next",
            (ModifierKeys.None, Key.Delete) => "trash",
            (_, Key.Home) => "first", (_, Key.End) => "last", (_, Key.F5) => "reload",
            (_, Key.D0 or Key.NumPad0) => "fit", (_, Key.D1 or Key.NumPad1) => "actual",
            (_, Key.Add or Key.OemPlus) => "in", (_, Key.Subtract or Key.OemMinus) => "out",
            _ => null
        };
        if (action == null) return;
        e.Handled = true;
        if (!e.IsRepeat || action is "prev" or "next" or "in" or "out") await RunAsync(action);
    }

    private async Task ReloadAsync(bool delete)
    {
        if (_refresh == null) return;
        var current = Current;
        if (delete && !await DialogCard.AskAsync(this, "移至回收站", UiText.Text("将「{0}」移入回收站？", current.Name), "移至回收站", true))
            return;
        if (Lifetime.IsCancellationRequested) return;
        using var operation = delete ? TrackOperation() : null;
        _refreshing = true;
        Files.IsEnabled = false;
        try
        {
            var entries = await _refresh(delete ? current : null, Lifetime);
            if (Lifetime.IsCancellationRequested) return;
            if (entries.Length == 0) { Close(); return; }
            var selected = Array.FindIndex(entries, e => e.FilePath.Equals(current.FilePath, StringComparison.OrdinalIgnoreCase));
            _index = selected < 0 ? Math.Min(_index, entries.Length - 1) : selected;
            _files = entries;
            Prev.IsEnabled = Next.IsEnabled = entries.Length > 1;
            await ChangeAsync(0);
        }
        finally { _refreshing = false; Files.IsEnabled = true; }
    }

    private async Task RunAsync(string action)
    {
        if (_refreshing && action != "close") return;
        try
        {
            if (Remote && action is "trash" or "folder" or "save") return;
            if (Remote && Total == 0 && action == "reload") { await LoadGalleryAsync(); return; }
            if (Total == 0 && action != "close") return;
            switch (action)
            {
                case "original" when Remote && Nexo.Core.Contracts.Downloads.ProjectPicture.IsAllowed(_photos[_index].Original):
                    Process.Start(new ProcessStartInfo(_photos[_index].Original.AbsoluteUri) { UseShellExecute = true })?.Dispose();
                    break;
                case "prev" or "next" when Total > 1: await ChangeAsync(action == "prev" ? -1 : 1); break;
                case "first": await ChangeAsync(-_index); break;
                case "last": await ChangeAsync(Total - _index - 1); break;
                case "reload" when Remote: await ChangeAsync(0); break;
                case "reload": await ReloadAsync(false); break;
                case "trash": await ReloadAsync(true); break;
                case "fit": Surface.Fit(); break;
                case "actual": Surface.Zoom(1); break;
                case "in" or "out": Surface.Zoom(Surface.Scale * (action == "in" ? 1.25 : 0.8)); break;
                case "close": Close(); break;
                case "copy" when _full != null:
                    System.Windows.Clipboard.SetImage(_full);
                    Status.Text = UiText.Get("已复制");
                    break;
                case "save" when _full != null:
                    var source = Current.FilePath;
                    var ext = Path.GetExtension(source);
                    var dialog = new LauncherPicker(PickerMode.Save)
                    {
                        FileName = Path.GetFileName(source), DefaultExt = ext, Filter = $"*{ext}|*{ext}", OverwritePrompt = true
                    };
                    if (await dialog.ShowAsync(this) != true || Lifetime.IsCancellationRequested ||
                        source.Equals(dialog.FileName, StringComparison.OrdinalIgnoreCase)) break;
                    var revision = _revision;
                    using (TrackOperation()) await SaveCopyAsync(source, dialog.FileName, Lifetime);
                    if (_revision == revision) Status.Text = UiText.Get("已保存");
                    break;
                case "folder":
                    Process.Start(new ProcessStartInfo(Path.GetDirectoryName(Current.FilePath)!) { UseShellExecute = true })?.Dispose();
                    break;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    internal static async Task SaveCopyAsync(string source, string destination, CancellationToken ct)
    {
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await GameTransfer.CopyFileAsync(new(source), temp, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, destination, true);
        }
        finally { File.Delete(temp); }
    }
}
