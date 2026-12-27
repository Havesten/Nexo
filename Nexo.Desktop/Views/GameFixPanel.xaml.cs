using System.IO;
using System.Net.Http;
using Nexo.Core.Content;
using System.Windows.Input;
using System.Windows;
using System.Windows.Media.Imaging;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Nexo.Desktop.Controls;

namespace Nexo.Desktop.Views;

internal sealed partial class GameFixPanel : WorkspacePanel
{
    private readonly HttpClient _http;
    private readonly Func<GameFixOptions?, CancellationToken, Task> _save;
    private byte[]? _skinBytes, _capeBytes;
    private string? _skin, _cape;
    private readonly GameFixOptions _defaults;
    private GameFixOptions _local;
    private byte[]? _localSkin, _localCape;
    private int _previewRevision;

    internal GameFixPanel(GameInstance instance, IVersionSetupService setups, GameFixOptions? stored, HttpClient http,
        GameFixOptions? defaults = null)
        : this(instance, stored, defaults, http, (options, token) =>
            setups.UpdateAsync(instance.Id, setup => setup with { GameFixes = options }, token)) { }

    internal GameFixPanel(GameFixOptions? defaults, HttpClient http, Func<GameFixOptions?, CancellationToken, Task> save)
        : this(null, defaults, null, http, save) { }

    private GameFixPanel(GameInstance? instance, GameFixOptions? stored, GameFixOptions? defaults, HttpClient http,
        Func<GameFixOptions?, CancellationToken, Task> save) : base("GameFixes")
    {
        InitializeComponent();
        _save = save;
        _http = http;
        Follow.Visibility = instance != null && (stored != null || defaults != null) ? Visibility.Visible : Visibility.Collapsed;
        Follow.IsChecked = instance != null && stored == null && defaults != null;
        _defaults = defaults ?? new();
        _local = stored ?? _defaults;
        InstanceName.Text = instance == null ? UiText.Get("全局默认启动选项") : $"{instance.Name}（Minecraft {instance.GameVersion}）";
        InputFix.IsChecked = instance == null || GameFixes.SupportsChineseInput(instance.GameVersion);
        Protect.IsEnabled = instance == null || !GameFixes.NeedsLoggingProtection(instance.GameVersion);
        ApplyScope();
        Loaded += LoadPreviews;
    }

    private GameFixOptions ReadOptions() => new(InputFix.IsChecked == true, Protect.IsChecked == true, _skin, _cape,
        Slim.IsChecked == true, OnlyMissing.IsChecked == true);

    private void ChangeScope(object sender, RoutedEventArgs e)
    {
        if (Follow.IsChecked == true)
        {
            _local = ReadOptions();
            (_localSkin, _localCape) = (_skinBytes, _capeBytes);
        }
        ApplyScope();
        LoadPreviews(sender, e);
    }

    private void ApplyScope()
    {
        var inherit = Follow.IsChecked == true;
        var values = inherit ? _defaults : _local;
        // Read each option's own availability before disabling the inherited group.
        Options.IsEnabled = true;
        OnlyMissing.IsChecked = values.OnlyMissing;
        Protect.IsChecked = !Protect.IsEnabled || values.ProtectLog4j;
        Slim.IsChecked = values.Slim;
        (_skin, _cape) = (values.Skin, values.Cape);
        _skinBytes = inherit ? null : _localSkin;
        _capeBytes = inherit ? null : _localCape;
        Skin.Source = Decode(_skinBytes);
        Cape.Source = Decode(_capeBytes);
        Info.Visibility = Visibility.Collapsed;
        Notice.Text = "";
        Options.IsEnabled = !inherit;
        FollowHint.Visibility = inherit ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void LoadPreviews(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadPreviews;
        var revision = ++_previewRevision;
        foreach (var cape in new[] { false, true })
        {
            try
            {
                if ((cape ? _capeBytes : _skinBytes) is not null) continue;
                var id = cape ? _cape : _skin;
                if (GameFixes.TexturePath(id) is not { } path) continue;
                var image = await Task.Run(() => LocalImage.Read(path, 160, 160), Lifetime);
                if (Lifetime.IsCancellationRequested || revision != _previewRevision) return;
                if (cape && id == _cape && _capeBytes is null) Cape.Source = image;
                if (!cape && id == _skin && _skinBytes is null) Skin.Source = image;
            }
            catch (Exception ex) { if (!Lifetime.IsCancellationRequested && revision == _previewRevision) Notice.Text = UiText.Get(ex.Message); }
        }
    }

    private void PlayerKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (!e.IsRepeat && Fetch.IsEnabled) FetchPlayer(sender, e);
    }

    private async void FetchPlayer(object sender, RoutedEventArgs e)
    {
        if (!Appearance.IsEnabled || Lifetime.IsCancellationRequested) return;
        var player = Player.Text.Trim();
        Follow.IsEnabled = Appearance.IsEnabled = Confirm.IsEnabled = Quick.IsEnabled = false;
        Notice.Text = "";
        Info.Visibility = Visibility.Visible;
        Info.Text = UiText.Get("加载中…");
        try
        {
            var result = await LauncherTools.GetPlayerAppearanceAsync(_http, player, Lifetime);
            // Preview the pair atomically. A failed request never clears an earlier selection.
            var images = await Task.Run(() => (Skin: Decode(result.Skin), Cape: Decode(result.Cape)), Lifetime);
            if (Lifetime.IsCancellationRequested) return;
            if (images.Skin != null)
            {
                _skinBytes = result.Skin;
                Skin.Source = images.Skin;
                Slim.IsChecked = result.Slim;
            }
            if (images.Cape != null) { _capeBytes = result.Cape; Cape.Source = images.Cape; }
            Info.Text = UiText.Get(images.Cape == null ? "已读取皮肤，保留原披风。" :
                images.Skin == null ? "已读取披风，保留原皮肤。" : "已读取皮肤和披风。");
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Info.Visibility = Visibility.Collapsed;
            Notice.Text = ex is OperationCanceledException or HttpRequestException ? UiText.Get("外观加载失败，请稍后重试。") : UiText.Get(ex.Message);
        }
        finally { Follow.IsEnabled = Appearance.IsEnabled = Confirm.IsEnabled = Quick.IsEnabled = true; }
    }

    private static BitmapImage? Decode(byte[]? bytes)
    {
        if (bytes is null) return null;
        using var data = new MemoryStream(bytes, false);
        return WpfUiHelper.LoadFrozenBitmap(data, 128);
    }

    private async void PickTexture(object sender, RoutedEventArgs e)
    {
        var cape = ((FrameworkElement)sender).Tag as string == "cape";
        var picker = new LauncherPicker(PickerMode.Open) { Filter = "PNG (*.png)|*.png" };
        if (await picker.ShowAsync(this) != true) return;
        try
        {
            using var stream = File.OpenRead(picker.FileName);
            if (stream.Length > 4194304) throw new IOException("图片不能超过 4 MB。");
            var png = new byte[(int)stream.Length];
            stream.ReadExactly(png);
            GameFixes.ValidateImage(png, cape);
            var image = Decode(png);
            Info.Visibility = Visibility.Collapsed;
            if (cape) { Cape.Source = image; _capeBytes = png; }
            else { Skin.Source = image; _skinBytes = png; }
            Notice.Text = "";
        }
        catch (Exception ex) { Notice.Text = UiText.Get(ex.Message); }
    }

    private void ClearTexture(object sender, RoutedEventArgs e)
    {
        Info.Visibility = Visibility.Collapsed;
        if (((FrameworkElement)sender).Tag as string == "cape") { _cape = null; _capeBytes = null; Cape.Source = null; }
        else { _skin = null; _skinBytes = null; Skin.Source = null; Slim.IsChecked = false; }
        Notice.Text = "";
    }

    private void Dismiss(object sender, RoutedEventArgs e) => Close();

    private void ApplyRecommended(object sender, RoutedEventArgs e)
    {
        Protect.IsChecked = true;
        Save(sender, e);
    }

    private async void Save(object sender, RoutedEventArgs e)
    {
        if (!IsEnabled || (Follow.IsChecked != true && !Appearance.IsEnabled)) return;
        using var operation = TrackOperation();
        IsEnabled = false;
        try
        {
            GameFixOptions? options = null;
            if (Follow.IsChecked != true)
            {
                if (_capeBytes is not null) _cape = await GameFixes.StoreTextureAsync(_capeBytes, true, Lifetime);
                if (_skinBytes is not null) _skin = await GameFixes.StoreTextureAsync(_skinBytes, false, Lifetime);
                options = ReadOptions();
            }
            await _save(options, Lifetime);
            if (!Lifetime.IsCancellationRequested) Complete();
        }
        catch (Exception ex) { Notice.Text = UiText.Get(ex.Message); }
        finally { IsEnabled = true; }
    }
}
