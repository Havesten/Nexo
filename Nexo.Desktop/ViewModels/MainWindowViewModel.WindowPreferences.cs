using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Storage;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static readonly ConcurrentDictionary<string, string[]> Tips = new();
    private int _windowPrefRevision;
    private readonly Dictionary<string, Func<AppearanceSettings, AppearanceSettings>> _windowUpdates = [];
    private Task<GlobalSettings>? _windowWrite;
    private int _writingWindowRevision;
    private bool _readingFonts, _loadedFonts;
    [ObservableProperty] private string[] _availableFonts = ["System", "Segoe UI", "Microsoft YaHei UI", "Arial", "Consolas"];
    public string InterfaceFont
    {
        get => CurrentAppearance.FontFamily;
        set
        {
            if (!_syncingSettings && value != null && value != InterfaceFont && AvailableFonts.Contains(value))
                _ = UpdateAppearanceAsync(a => a with { FontFamily = value });
        }
    }

    public string ServerFont
    {
        get => CurrentAppearance.MotdFontFamily;
        set
        {
            if (!_syncingSettings && value != null && value != ServerFont && AvailableFonts.Contains(value))
                _ = UpdateAppearanceAsync(a => a with { MotdFontFamily = value });
        }
    }

    private void SyncFontSelection(AppearanceSettings appearance)
    {
        foreach (var font in new[] { appearance.FontFamily, appearance.MotdFontFamily })
            if (!AvailableFonts.Contains(font) && AppearanceSettings.LocalFont(font) == font)
                AvailableFonts = [.. AvailableFonts, font];
        OnPropertyChanged(nameof(InterfaceFont));
        OnPropertyChanged(nameof(ServerFont));
    }

    internal async Task LoadSystemFontsAsync()
    {
        if (_readingFonts || _loadedFonts) return;
        _readingFonts = true;
        try
        {
            var names = await Task.Run(() => System.Windows.Media.Fonts.SystemFontFamilies
                .Select(font => font.Source).Where(name => AppearanceSettings.LocalFont(name) == name)
                .Order(StringComparer.CurrentCultureIgnoreCase).ToArray(), _lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            AvailableFonts = AvailableFonts.Concat(names).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            SyncFontSelection(CurrentAppearance);
            _loadedFonts = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _diag.Record("WARN", "Font", $"读取字体列表失败，{ex.Message}");
        }
        catch (OperationCanceledException) { }
        finally { _readingFonts = false; }
    }

    [ObservableProperty] private int _windowOpacityTick = 600;
    public double WindowAlpha => (400 + Math.Clamp(WindowOpacityTick, 0, 600)) / 1000d;
    public string WindowAlphaLabel => WindowAlpha.ToString("P1");
    partial void OnWindowOpacityTickChanged(int value)
    {
        OnPropertyChanged(nameof(WindowAlpha));
        OnPropertyChanged(nameof(WindowAlphaLabel));
        QueueWallpaperSave();
    }

    private static string TitleImagePath => Path.Combine(NexoPaths.DataRoot, "Logo.png");
    private int _titleImageRevision;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDefaultTitle))]
    [NotifyPropertyChangedFor(nameof(HasTitleImage))]
    private BitmapSource? _launcherTitleImage;
    [ObservableProperty] private bool _savingTitleImage;
    [ObservableProperty] private string _launcherTitleText = "";

    public int LauncherTitleMode
    {
        get => CurrentAppearance.LauncherTitleMode;
        set
        {
            if (value is >= 0 and <= 3) SetWindowPreference(a => a with { LauncherTitleMode = value });
        }
    }

    public bool LeftAlignToolbar
    {
        get => CurrentAppearance.LeftAlignToolbar;
        set => SetWindowPreference(a => a with { LeftAlignToolbar = value });
    }

    public bool HideLauncherTitle => LauncherTitleMode == 0;
    public bool ShowDefaultTitle => LauncherTitleMode == 1 || ShowImageTitle && !HasTitleImage;
    public bool ShowTextTitle => LauncherTitleMode == 2;
    public bool ShowImageTitle => LauncherTitleMode == 3;
    public bool HasTitleImage => LauncherTitleImage is not null;
    public bool CenterToolbar => HideLauncherTitle && !LeftAlignToolbar;

    partial void OnLauncherTitleTextChanged(string value) => QueueWallpaperSave();

    private void SyncLauncherTitle(AppearanceSettings? previous, AppearanceSettings current)
    {
        if (previous?.LeftAlignToolbar != current.LeftAlignToolbar)
            OnPropertyChanged(nameof(LeftAlignToolbar));
        if (previous?.LauncherTitleMode != current.LauncherTitleMode || previous?.LeftAlignToolbar != current.LeftAlignToolbar)
            OnPropertyChanged(nameof(CenterToolbar));
        if (previous?.LauncherTitleMode == current.LauncherTitleMode) return;
        OnPropertyChanged(nameof(LauncherTitleMode));
        OnPropertyChanged(nameof(HideLauncherTitle));
        OnPropertyChanged(nameof(ShowDefaultTitle));
        OnPropertyChanged(nameof(ShowTextTitle));
        OnPropertyChanged(nameof(ShowImageTitle));
        var revision = ++_titleImageRevision;
        if (ShowImageTitle && !HasTitleImage && !SavingTitleImage)
            _ = LoadTitleImageAsync(revision);
    }

    private async Task LoadTitleImageAsync(int revision)
    {
        var path = TitleImagePath;
        try
        {
            var image = await Task.Run(() => File.Exists(path) ? Controls.LocalImage.Read(path, 720, 120) : null, _lifetime.Token);
            if (revision == _titleImageRevision && !_lifetime.IsCancellationRequested) LauncherTitleImage = image;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (revision == _titleImageRevision) _diag.Record("WARN", "Logo", $"读取标题图片失败，{ex.GetType().Name}");
        }
    }

    internal async Task SetTitleImageAsync(string source)
    {
        if (SavingTitleImage || string.IsNullOrWhiteSpace(source)) return;
        SavingTitleImage = true;
        ++_titleImageRevision;
        var output = TitleImagePath;
        var token = _lifetime.Token;
        try
        {
            LauncherTitleImage = await Task.Run(() =>
            {
                var image = Controls.LocalImage.Read(source, 720, 120);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                var temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        encoder.Save(stream);
                    token.ThrowIfCancellationRequested();
                    if (new FileInfo(output).LinkTarget is not null) throw new IOException("标题图片不能指向文件链接。");
                    File.Move(temp, output, overwrite: true);
                    return image;
                }
                finally { try { File.Delete(temp); } catch (IOException) { } }
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _diag.Record("WARN", "Logo", $"更换标题图片失败，{ex.GetType().Name}");
            ShowToast("无法读取标题图片，请选择有效的图片文件。", true);
        }
        finally { SavingTitleImage = false; }
    }

    [RelayCommand]
    private void RemoveTitleImage()
    {
        if (SavingTitleImage || !ShowImageTitle || !HasTitleImage) return;
        try
        {
            ++_titleImageRevision;
            if (new FileInfo(TitleImagePath).LinkTarget is not null) throw new IOException("标题图片不能指向文件链接。");
            File.Delete(TitleImagePath);
            LauncherTitleImage = null;
            LauncherTitleMode = 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ShowToast(ex.Message, true); }
    }

    public bool DisplayStartupLogo
    {
        get => CurrentAppearance.ShowStartupLogo;
        set => SetWindowPreference(a => a with { ShowStartupLogo = value });
    }
    public bool LockWindowSize
    {
        get => CurrentAppearance.LockWindowSize;
        set => SetWindowPreference(a => a with { LockWindowSize = value });
    }
    public bool DisplayLaunchHints
    {
        get => CurrentAppearance.ShowLaunchingHint;
        set => SetWindowPreference(a => a with { ShowLaunchingHint = value });
    }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLaunchingHint))]
    private string _launchingHint = "";
    public bool ShowLaunchingHint => DisplayLaunchHints && IsLaunching && !IsLaunchPromptOpen && LaunchingHint.Length > 0;
    partial void OnIsLaunchingChanged(bool value)
    {
        if (!value) LaunchingHint = "";
        OnPropertyChanged(nameof(ShowLaunchingHint));
    }

    private void SetWindowPreference(Func<AppearanceSettings, AppearanceSettings> update,
        [System.Runtime.CompilerServices.CallerMemberName] string field = "")
    {
        var next = update(CurrentAppearance);
        if (_syncingSettings || next == CurrentAppearance) return;
        CurrentAppearance = next;
        _windowUpdates[field] = update;
        _ = SaveWindowPreferenceAsync(++_windowPrefRevision);
    }

    private async Task SaveWindowPreferenceAsync(int revision)
    {
        try
        {
            await Task.Delay(180, _lifetime.Token);
            if (revision == _windowPrefRevision) await FlushWindowPreferencesAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (revision == _windowPrefRevision) ShowToast($"保存窗口设置失败：{ex.Message}", true);
        }
    }

    // Snapshot the pending fields on the dispatcher. Apply them to the newest
    // stored settings so a simultaneous theme or wallpaper edit is preserved.
    private Task<GlobalSettings> WriteWindowPreferences()
    {
        if (_windowWrite is { IsFaulted: false, IsCanceled: false } active && _writingWindowRevision == _windowPrefRevision)
            return active;
        var edits = _windowUpdates.Values.ToArray();
        _writingWindowRevision = _windowPrefRevision;
        return _windowWrite = _settings.UpdateAsync(s => s with
        {
            Appearance = edits.Aggregate(s.Appearance, (a, edit) => edit(a))
        });
    }

    private void FinishWindowWrite(Task<GlobalSettings> task, GlobalSettings settings)
    {
        if (_windowWrite != task || _writingWindowRevision != _windowPrefRevision) return;
        _windowWrite = null;
        _windowUpdates.Clear();
        GlobalSettings = settings;
    }

    private async Task FlushWindowPreferencesAsync()
    {
        while (_windowUpdates.Count > 0)
        {
            var task = WriteWindowPreferences();
            FinishWindowWrite(task, await task);
        }
    }

    private async Task LoadLaunchingHintAsync(CancellationTokenSource request)
    {
        var language = UiText.LanguageCode;
        var hint = await Task.Run(() => GetLaunchTip(language, NexoPaths.DataRoot));
        if (ReferenceEquals(_launchCts, request) && !request.IsCancellationRequested && IsLaunching)
            LaunchingHint = hint;
    }

    internal static string GetLaunchTip(string language, string root)
    {
        static string[] Read(Stream stream)
        {
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var brief = lines.Where(s => s.Length < 50).ToArray();
            return brief.Length > 0 ? brief : lines.Where(s => s.Length <= 240).ToArray();
        }
        static string RandomLine(string[] lines) => lines.Length == 0 ? "" : lines[Random.Shared.Next(lines.Length)];
        try
        {
            var file = new FileInfo(Path.Combine(root, "hints.txt"));
            if (file is { Exists: true, Length: > 0 and <= 1048576, LinkTarget: null })
            {
                using var input = file.OpenRead();
                if (Read(input) is { Length: > 0 } custom) return RandomLine(custom);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        try
        {
            var code = language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-CN" : "en-US";
            return RandomLine(Tips.GetOrAdd(code, key =>
                EmbeddedCatalog.Read(typeof(MainWindowViewModel).Assembly, key + ".txt", Read)));
        }
        catch (Exception e) when (e is IOException or InvalidDataException) { return ""; }
    }
}
