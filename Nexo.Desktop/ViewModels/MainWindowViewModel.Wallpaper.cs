using System.IO;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Storage;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private int _backgroundRequest;
    private bool _wallpaperDirty;
    private string? _displayedBackground;
    [ObservableProperty] private int _backgroundBlur;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomBackground), nameof(HasBackgroundVideo))]
    private Uri? _backgroundVideo;
    public bool HasBackgroundVideo => BackgroundVideo is not null;
    public int BackgroundMode
    {
        get => CurrentAppearance.BackgroundMode;
        set
        {
            if (_syncingSettings || value is < 0 or > 8 || value == BackgroundMode) return;
            _ = UpdateAppearanceAsync(a => a with { BackgroundMode = value });
        }
    }

    public bool LowLoadMode
    {
        get => CurrentAppearance.LowLoadMode;
        set
        {
            if (!_syncingSettings && value != LowLoadMode)
                _ = UpdateAppearanceAsync(a => a with { LowLoadMode = value });
        }
    }

    public bool PauseVideoInGame
    {
        get => CurrentAppearance.PauseVideoInGame;
        set => SetWindowPreference(a => a with { PauseVideoInGame = value });
    }

    private async Task UpdateAppearanceAsync(Func<AppearanceSettings, AppearanceSettings> update)
    {
        var next = update(CurrentAppearance);
        CurrentAppearance = next;
        IsDarkTheme = ResolveIsDark(next.Theme);
        AppearanceChanged?.Invoke(next);
        try
        {
            // Apply the same small change to the most recently persisted profile.
            GlobalSettings = await _settings.UpdateAsync(s => s with { Appearance = update(s.Appearance) });
        }
        catch (Exception ex)
        {
            if (CurrentAppearance == next)
            {
                CurrentAppearance = (await _settings.GetAsync()).Appearance;
                IsDarkTheme = ResolveIsDark(CurrentAppearance.Theme);
                AppearanceChanged?.Invoke(CurrentAppearance);
            }
            ShowToast($"保存界面设置失败：{ex.Message}", true);
        }
    }

    partial void OnCustomBackgroundOpacityPercentChanged(int value)
    {
        OnPropertyChanged(nameof(CustomBackgroundOpacity));
        QueueWallpaperSave();
    }

    partial void OnBackgroundBlurChanged(int value) => QueueWallpaperSave();

    private void QueueWallpaperSave()
    {
        if (_syncingSettings) return;
        _wallpaperDirty = true;
        _ = SaveWallpaperAsync(++_wallpaperRevision);
    }

    private async Task SaveWallpaperAsync(int revision)
    {
        try
        {
            await Task.Delay(200, _lifetime.Token);
            if (revision != _wallpaperRevision || _syncingSettings) return;
            var opacity = CustomBackgroundOpacity;
            var blur = BackgroundBlur;
            var windowOpacity = WindowOpacityTick;
            var title = LauncherTitleText;
            await UpdateAppearanceAsync(a => a with
            {
                CustomBackgroundOpacity = opacity, WindowOpacity = windowOpacity, BackgroundBlur = blur,
                LauncherTitleText = title
            });
            if (revision == _wallpaperRevision) _wallpaperDirty = false;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    // The WPF dispatcher stops delivering delayed slider events when the process exits.
    internal void FlushPendingPreferences()
    {
        if (_windowUpdates.Count > 0)
        {
            try
            {
                var task = WriteWindowPreferences();
                FinishWindowWrite(task, task.GetAwaiter().GetResult());
            }
            catch (Exception ex) { _diag.Record("WARN", "Preferences", $"保存窗口设置失败：{ex.Message}"); }
        }
        if (!_wallpaperDirty && !_logLimitDirty) return;
        var wallpaper = _wallpaperDirty;
        var logs = _logLimitDirty;
        var opacity = CustomBackgroundOpacity;
        var blur = BackgroundBlur;
        var windowOpacity = WindowOpacityTick;
        var title = LauncherTitleText;
        var logLimit = GameLogLimitTick;
        try
        {
            GlobalSettings = _settings.UpdateAsync(s => s with
            {
                Appearance = !wallpaper ? s.Appearance : s.Appearance with
                {
                    CustomBackgroundOpacity = opacity, BackgroundBlur = blur, WindowOpacity = windowOpacity,
                    LauncherTitleText = title
                },
                MaxGameLog = logs ? logLimit : s.MaxGameLog
            }).GetAwaiter().GetResult();
            _wallpaperDirty = _logLimitDirty = false;
        }
        catch (Exception ex) { _diag.Record("WARN", "Preferences", $"保存设置失败：{ex.Message}"); }
    }

    private static string PictureFolder => Path.Combine(NexoPaths.DataRoot, "Pictures");

    [RelayCommand]
    private async Task OpenBackgroundFolderAsync()
    {
        try { await _content.OpenPathAsync(Directory.CreateDirectory(PictureFolder).FullName); }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    [RelayCommand]
    private Task RefreshBackgroundAsync() => ShowBackgroundAsync(PictureFolder, save: true);

    [RelayCommand]
    private Task ClearCustomBackgroundAsync() => ShowBackgroundAsync(null, save: true);

    public Task SetCustomBackgroundAsync(string path) => string.IsNullOrWhiteSpace(path)
        ? Task.CompletedTask : ShowBackgroundAsync(path, save: true);

    private Task LoadCustomBackgroundAsync(string? path) => ShowBackgroundAsync(path, save: false);

    private static bool IsVideo(string file) => Path.GetExtension(file).ToLowerInvariant() is ".mp4" or ".wmv" or ".m4v" or ".avi" or ".mov";
    private static bool IsPicture(string file) => Path.GetExtension(file).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif";

    private async Task ShowBackgroundAsync(string? path, bool save)
    {
        int request = ++_backgroundRequest;
        try
        {
            var full = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
            var previous = _displayedBackground;
            var next = await Task.Run(() =>
            {
                if (full is null) return (File: (string?)null, Bitmap: (BitmapSource?)null);
                var file = full;
                if (Directory.Exists(full) || full.Equals(PictureFolder, StringComparison.OrdinalIgnoreCase))
                {
                    if (full.Equals(PictureFolder, StringComparison.OrdinalIgnoreCase)) Directory.CreateDirectory(full);
                    // Pick a random file in one pass without retaining the entire folder.
                    string? selected = null, repeat = null;
                    int count = 0;
                    foreach (var candidate in Directory.EnumerateFiles(full, "*", new EnumerationOptions
                    {
                        RecurseSubdirectories = true, IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
                    }))
                    {
                        _lifetime.Token.ThrowIfCancellationRequested();
                        if (request != Volatile.Read(ref _backgroundRequest)) return (File: (string?)null, Bitmap: (BitmapSource?)null);
                        if (!IsPicture(candidate) && !IsVideo(candidate)) continue;
                        if (candidate.Equals(previous, StringComparison.OrdinalIgnoreCase)) repeat = candidate;
                        else if (Random.Shared.Next(++count) == 0) selected = candidate;
                    }
                    file = selected ?? repeat ?? throw new InvalidOperationException("请先在背景文件夹中添加图片或视频。");
                }
                if (!File.Exists(file)) throw new FileNotFoundException("找不到背景文件。", file);
                return (File: file, Bitmap: IsVideo(file) ? null : DecodeBackground(file));
            }, _lifetime.Token);
            if (request != _backgroundRequest) return;
            if (save)
            {
                GlobalSettings = await _settings.UpdateAsync(s => s with { Appearance = s.Appearance with { CustomBackgroundPath = full } });
                if (request != _backgroundRequest) return;
                CurrentAppearance = CurrentAppearance with { CustomBackgroundPath = full };
            }
            _displayedBackground = next.File;
            CustomBackgroundBitmap = next.Bitmap;
            BackgroundVideo = next.File is not null && next.Bitmap is null ? new Uri(next.File) : null;
            OnPropertyChanged(nameof(CustomBackgroundLabel));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (request != _backgroundRequest) return;
            if (!save)
            {
                _displayedBackground = null;
                CustomBackgroundBitmap = null;
                BackgroundVideo = null;
            }
            ShowToast($"加载背景失败：{ex.Message}", true);
        }
    }

    private static BitmapSource DecodeBackground(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is <= 0 or > 16 * 1024 * 1024)
            throw new InvalidDataException("背景图片须小于 16 MB。");
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        if (width <= 0 || height <= 0 || (long)width * height > 100_000_000)
            throw new InvalidDataException("背景图片分辨率无效或过大。");
        // Preserve the source size for small tiled images. Bound large images in both axes.
        var scale = Math.Min(1, Math.Min(2560d / width, 1600d / height));
        stream.Position = 0;
        return WpfUiHelper.LoadFrozenBitmap(stream, Math.Max(1, (int)Math.Round(width * scale)));
    }
}
