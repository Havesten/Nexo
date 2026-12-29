using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Accounts;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Download;
using Nexo.Core.Storage;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private LauncherToolState? _toolState;
    private string? _suggestedDownloadName;
    private string? _toolSkinPath;
    private CancellationTokenSource? _toolRequest;
    private string _lastAchievement = "";
    private byte[]? _achievementBytes;
    [ObservableProperty] private bool _showLaunchCountDialog;
    public string LaunchCountText => _toolState is null ? UiText.Get("正在读取启动记录…") : UiText.Text("已启动 {0} 次", _toolState.LaunchCount);
    [ObservableProperty] private bool _showShortcutOptions;
    [ObservableProperty] private string _toolDownloadUrl = "";
    [ObservableProperty] private string _toolDownloadFolder = "";
    [ObservableProperty] private string _toolDownloadName = "";
    [ObservableProperty] private string _toolPlayer = "";
    [ObservableProperty] private string _toolServer = "";
    [ObservableProperty] private string _toolServerResult = "";
    [ObservableProperty] private string _achievementItem = "";
    [ObservableProperty] private string _achievementTitle = "";
    [ObservableProperty] private string _achievementLine = "";
    [ObservableProperty] private string _achievementExtra = "";
    [ObservableProperty] private BitmapSource? _toolAvatar;
    [ObservableProperty] private BitmapSource? _toolAchievement;
    [ObservableProperty] private int _toolAvatarSize;
    [ObservableProperty] private bool _isToolBusy;
    public bool IsToolsPage => ActivePage == "tools";
    public bool ShowToolsMainPage => !IsInSubpage && IsToolsPage;
    public bool CanStartToolDownload => CustomDownload.TrySource(ToolDownloadUrl, out _) &&
        CustomDownload.IsValidName(ToolDownloadName) && Path.IsPathFullyQualified(ToolDownloadFolder.Trim());
    public bool CanSavePlayerSkin => GameAuthenticationService.IsValidPlayerName(ToolPlayer.Trim());
    public bool CanGenerateAchievement
    {
        get
        {
            try { LauncherTools.AchievementUri(AchievementItem, AchievementTitle, AchievementLine, AchievementExtra); return true; }
            catch (ArgumentException) { return false; }
        }
    }

    private Task? _toolInitialization;
    private Task LoadToolStateAsync() => _toolInitialization ??= InitializeToolsAsync();

    private async Task InitializeToolsAsync()
    {
        _toolState = await LauncherTools.UpdateStateAsync(increment: true, ct: _lifetime.Token);
        OnPropertyChanged(nameof(LaunchCountText));
        if (string.IsNullOrEmpty(ToolDownloadFolder))
            ToolDownloadFolder = _toolState.DownloadFolder ?? Path.Combine(NexoPaths.DataRoot, "downloads");
    }

    partial void OnToolDownloadUrlChanged(string value)
    {
        var next = CustomDownload.SuggestedName(value);
        if (string.IsNullOrWhiteSpace(ToolDownloadName) || ToolDownloadName == _suggestedDownloadName)
            ToolDownloadName = next;
        _suggestedDownloadName = next;
        OnPropertyChanged(nameof(CanStartToolDownload));
    }

    partial void OnToolDownloadFolderChanged(string value) => OnPropertyChanged(nameof(CanStartToolDownload));
    partial void OnToolDownloadNameChanged(string value) => OnPropertyChanged(nameof(CanStartToolDownload));
    partial void OnToolPlayerChanged(string value) => OnPropertyChanged(nameof(CanSavePlayerSkin));
    partial void OnAchievementItemChanged(string value) => InvalidateAchievement();
    partial void OnAchievementTitleChanged(string value) => InvalidateAchievement();
    partial void OnAchievementLineChanged(string value) => InvalidateAchievement();
    partial void OnAchievementExtraChanged(string value) => InvalidateAchievement();

    private void InvalidateAchievement()
    {
        ToolAchievement = null;
        OnPropertyChanged(nameof(CanGenerateAchievement));
    }

    [RelayCommand]
    private async Task ShowLaunchCountAsync()
    {
        ShowLaunchCountDialog = true;
        try { await LoadToolStateAsync(); }
        catch (OperationCanceledException) { ShowLaunchCountDialog = false; }
        catch (Exception)
        {
            ShowLaunchCountDialog = false;
            _toolInitialization = null;
            ShowToast("无法读取启动记录。", true);
        }
    }

    [RelayCommand]
    private void CloseLaunchCount() => ShowLaunchCountDialog = false;

    [RelayCommand]
    private void ToggleShortcutOptions() => ShowShortcutOptions = !ShowShortcutOptions;

    [RelayCommand]
    private void CreateLauncherShortcut(string location)
    {
        try
        {
            var folder = Environment.GetFolderPath(location == "start" ?
                Environment.SpecialFolder.Programs : Environment.SpecialFolder.DesktopDirectory);
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("未找到目标目录。");
            var file = Path.Combine(folder, "Nexo Open.lnk");
            WriteShortcut(file, "", "启动 Nexo");
            ShowShortcutOptions = false;
            ShowToast(location == "start" ? "已在开始菜单创建快捷方式。" : "已在桌面创建快捷方式。");
        }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    private static void WriteShortcut(string file, string arguments, string description)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            throw new InvalidOperationException("无法定位当前启动器可执行文件路径。");
        if (File.Exists(file)) throw new IOException("同名快捷方式已存在。");
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("当前系统不支持创建快捷方式。");
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic link = shell.CreateShortcut(file);
        link.TargetPath = exe;
        link.Arguments = arguments;
        link.WorkingDirectory = Path.GetDirectoryName(exe) ?? "";
        link.IconLocation = $"{exe},0";
        link.Description = description;
        link.Save();
    }

    private bool CanCleanFiles()
    {
        if (!IsGameRunning && !IsLaunching && !IsOperationBusy && !HasActiveDownloadTasks) return true;
        ShowToast("请先退出游戏，并等待下载、安装和更新任务结束。");
        return false;
    }

    [RelayCommand]
    private async Task ChooseToolDownloadFolderAsync()
    {
        var dialog = new LauncherPicker(PickerMode.Folder) { Title = "选择保存目录" };
        if (Directory.Exists(ToolDownloadFolder)) dialog.InitialDirectory = ToolDownloadFolder;
        if (await dialog.ShowAsync() == true) ToolDownloadFolder = dialog.FolderName;
    }

    [RelayCommand]
    private async Task StartToolDownloadAsync()
    {
        if (!CanStartToolDownload) return;
        var folder = ToolDownloadFolder.Trim();
        var address = ToolDownloadUrl.Trim();
        var name = ToolDownloadName;
        try
        {
            await _downloads.EnqueueCustomDownloadAsync(address, folder, name, _lifetime.Token);
            if (ToolDownloadUrl.Trim() == address && ToolDownloadName == name)
                ToolDownloadName = ToolDownloadUrl = "";
            ShowToast($"已将 {name} 加入下载队列。");
            try { _toolState = await LauncherTools.UpdateStateAsync(downloadFolder: folder, ct: _lifetime.Token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { ShowToast("任务已入队，保存目录未能记住。", true); }
        }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    [RelayCommand]
    private void OpenToolFolder()
    {
        try
        {
            var folder = ToolDownloadFolder.Trim();
            if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
                throw new DirectoryNotFoundException("保存目录不存在，请先选择目录。");
            Process.Start(new ProcessStartInfo(Path.GetFullPath(folder)) { UseShellExecute = true });
        }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    [RelayCommand]
    private void OpenToolQueue()
    {
        DownloadCenterSection = "queue";
        SelectMainTab("download");
    }

    [RelayCommand]
    private void CancelToolRequest() => _toolRequest?.Cancel();

    private async Task RunToolAsync(Func<CancellationToken, Task> action)
    {
        if (_toolRequest is not null) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _toolRequest = request;
        IsToolBusy = true;
        try { await action(request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (OperationCanceledException) { ShowToast("请求超时，请检查网络后重试。", true); }
        catch (Exception ex) { ShowToast(ex.Message, true); }
        finally
        {
            _toolRequest = null;
            IsToolBusy = false;
        }
    }

    [RelayCommand]
    private Task QueryToolServerAsync() => RunToolAsync(async ct =>
    {
        var address = ToolServer.Trim();
        if (address.Length == 0) { ShowToast("请输入服务器地址。"); return; }
        ToolServerResult = "正在获取服务器状态…";
        try
        {
            var result = await _content.PingServerAsync(new ServerEntry(address, address, false), ct);
            ct.ThrowIfCancellationRequested();
            ToolServerResult = result.IsOnline ? $"{result.PlayersSummary}（{result.LatencyMs} ms）\n{result.DetailsLabel}" :
                result.PlayersSummary ?? "服务器离线或超时。";
        }
        catch { ToolServerResult = ""; throw; }
    });

    [RelayCommand]
    private Task SavePlayerSkinAsync() => RunToolAsync(async ct =>
    {
        var player = ToolPlayer.Trim();
        var bytes = await LauncherTools.GetPlayerSkinAsync(_http, player, ct);
        ct.ThrowIfCancellationRequested();
        using var stream = new MemoryStream(bytes, writable: false);
        _ = WpfUiHelper.LoadFrozenBitmap(stream);
        await SaveToolPngAsync(bytes, player, ct);
    });

    [RelayCommand]
    private Task GenerateAchievementAsync(string mode) => RunToolAsync(async ct =>
    {
        var key = LauncherTools.AchievementUri(AchievementItem, AchievementTitle, AchievementLine, AchievementExtra).AbsoluteUri;
        if (_achievementBytes is null || key != _lastAchievement)
        {
            var bytes = await LauncherTools.GetAchievementAsync(_http, AchievementItem, AchievementTitle, AchievementLine, AchievementExtra, ct);
            ct.ThrowIfCancellationRequested();
            _achievementBytes = bytes;
            _lastAchievement = key;
        }
        if (!CanGenerateAchievement || key != LauncherTools.AchievementUri(AchievementItem, AchievementTitle, AchievementLine, AchievementExtra).AbsoluteUri) return;
        using var stream = new MemoryStream(_achievementBytes, writable: false);
        ToolAchievement = WpfUiHelper.LoadFrozenBitmap(stream);
        if (mode == "save") await SaveToolPngAsync(_achievementBytes, AchievementTitle, ct);
    });

    partial void OnToolAvatarSizeChanged(int value)
    {
        if (_toolSkinPath is { } path) LoadAvatar(path);
    }

    [RelayCommand]
    private async Task ChooseAvatarSkinAsync()
    {
        var dialog = new LauncherPicker(PickerMode.Open) { Filter = "Minecraft 皮肤|*.png", Title = "选择皮肤文件" };
        if (await dialog.ShowAsync() == true) LoadAvatar(dialog.FileName);
    }

    internal void LoadAvatar(string file)
    {
        try
        {
            if (new FileInfo(file).Length > 4 * 1024 * 1024) throw new InvalidDataException("皮肤图片过大。");
            using var input = File.OpenRead(file);
            Span<byte> header = stackalloc byte[33];
            input.ReadExactly(header);
            LauncherTools.CheckPng(header, 1024, 1024, skin: true);
            ToolAvatar = WpfUiHelper.LoadMinecraftAvatarHeadFromFile(file, ToolAvatarSize switch { 1 => 96, 2 => 128, _ => 64 });
            _toolSkinPath = file;
        }
        catch (Exception ex) { ToolAvatar = null; _toolSkinPath = null; ShowToast("无法读取皮肤。" + ex.Message, true); }
    }

    [RelayCommand]
    private async Task SaveAvatarAsync()
    {
        if (ToolAvatar is null) { ShowToast("请先选择皮肤文件。"); return; }
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(ToolAvatar));
            using var output = new MemoryStream();
            encoder.Save(output);
            await SaveToolPngAsync(output.ToArray(), "头像", _lifetime.Token);
        }
        catch (Exception ex) { ShowToast("保存头像失败。" + ex.Message, true); }
    }

    private async Task SaveToolPngAsync(byte[] bytes, string name, CancellationToken ct)
    {
        var clean = string.Concat(name.Split(Path.GetInvalidFileNameChars())).Trim();
        var dialog = new LauncherPicker(PickerMode.Save)
        {
            Filter = "PNG 图片|*.png", FileName = (CustomDownload.IsValidName(clean) ? clean : "Nexo") + ".png",
            DefaultExt = ".png", AddExtension = true, OverwritePrompt = true
        };
        if (await dialog.ShowAsync() != true) return;
        var tmp = dialog.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tmp, bytes, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(tmp, dialog.FileName, true);
            ShowToast("图片已保存。");
        }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
    }
}
