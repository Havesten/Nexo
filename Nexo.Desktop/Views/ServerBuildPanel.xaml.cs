using System.ComponentModel;
using System.IO;
using System.Windows;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Desktop.Views;

internal sealed partial class ServerBuildPanel : WorkspacePanel
{
    private sealed class Row(ServerFile item, bool selected)
    {
        public ServerFile Item => item;
        public bool CanChoose => !item.ClientOnly;
        public bool Selected { get; set; } = selected && !item.ClientOnly;
    }

    private readonly IVersionSetupService _setups;
    private readonly ServerBuildOptions _saved;
    private readonly HashSet<string> _excluded;
    private Row[]? _files;
    private bool _loadedOnline;
    private bool Online => Mods.IsChecked == true && DetectClientMods.IsChecked == true;
    private bool _reading, _saving, _loading = true;

    private void RefreshButtons()
    {
        var ready = !_saving && !_reading && !_loading && _job == null && !Lifetime.IsCancellationRequested;
        Create.IsEnabled = ready;
        Extras.IsEnabled = !_reading;
        FilePicker.IsEnabled = !_reading;
        Save.IsEnabled = ready && _folder == null;
        Editor.IsEnabled = !_saving && _job == null && _folder == null;
    }
    private readonly GameInstance _game;
    private readonly IInstanceContentService _content;
    private readonly Func<bool> _canBuild;
    private readonly List<string?> _saves = [null];
    private CancellationTokenSource? _job;
    private string? _folder;

    internal ServerBuildPanel(GameInstance game, IInstanceContentService content, IVersionSetupService setups,
        VersionSetup setup, Func<bool> canBuild) : base("BuildServer")
    {
        var loader = InstanceContentService.ServerLoader(game);
        InitializeComponent();
        _game = game;
        _content = content;
        _canBuild = canBuild;
        GameTitle.Text = game.VersionAndLoadersSummary;
        _setups = setups;
        _saved = setup.ServerOptions ?? new("", MemoryMb: setup.MemoryMode == MemoryAllocationMode.Custom
            ? Math.Max(512, setup.MaxMemoryMb) : 4096, IncludeConfigs: true);
        Memory.Text = _saved.MemoryMb.ToString();
        Port.Text = _saved.Port.ToString();
        Players.Text = _saved.Players.ToString();
        Motd.Text = _saved.Description;
        JavaMode.SelectedIndex = Enum.IsDefined(_saved.JavaMode) ? (int)_saved.JavaMode : 0;
        JavaPath.Text = _saved.JavaPath ?? "";
        Jvm.Text = _saved.JvmArgs ?? "";
        _excluded = new(_saved.ExcludedFiles ?? [], StringComparer.OrdinalIgnoreCase);
        DetectClientMods.IsChecked = _saved.DetectClientMods;
        Mods.IsChecked = _saved.IncludeMods;
        Configs.IsChecked = _saved.IncludeConfigs;
        World.Items.Add(UiText.Get("新世界"));
        World.SelectedIndex = 0;
        Extras.Visibility = Selection.Visibility = loader == null ? Visibility.Collapsed : Visibility.Visible;
        Hint.Text = UiText.Get(loader == null ? "生成原版服务端，不复制客户端组件。" :
            "跳过标为客户端专用的模组。分享前请检查配置和存档中的个人信息。");
        Status.Text = UiText.Get("开启正版验证。首次运行后请阅读并确认 eula.txt。");
        Save.IsEnabled = Create.IsEnabled = false;
        Loaded += LoadWorlds;
    }

    private async void LoadWorlds(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadWorlds;
        try
        {
            var saves = await Task.Run(() => _content.GetSaveTargetsAsync(_game.Id, Lifetime), Lifetime);
            if (Lifetime.IsCancellationRequested) return;
            foreach (var save in saves)
            {
                var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(save.DirectoryPath));
                World.Items.Add(save.Name == folder ? folder : $"{save.Name}（{folder}）");
                _saves.Add(folder);
                if (folder == _saved.SaveFolder) World.SelectedIndex = _saves.Count - 1;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (_job == null && _folder == null) Status.Text = UiText.Get(ex.Message); }
        finally { _loading = false; RefreshButtons(); }
    }

    private void JavaChanged(object sender, RoutedEventArgs e)
    {
        if (CustomJava != null) CustomJava.Visibility = JavaMode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SelectJava(object sender, RoutedEventArgs e)
    {
        var dialog = new LauncherPicker(PickerMode.Open) { Filter = "Java|java.exe;javaw.exe" };
        if (await dialog.ShowAsync(this) == true) JavaPath.Text = dialog.FileName;
    }

    private void CaptureExclusions()
    {
        foreach (var row in _files ?? [])
        {
            if (!row.CanChoose) continue;
            if (row.Selected) _excluded.Remove(row.Item.RelativePath);
            else _excluded.Add(row.Item.RelativePath);
        }
    }

    private void DetectionChanged(object sender, RoutedEventArgs e)
    {
        if (_reading || _saving || _job != null || _folder != null) return;
        if (_files != null && (Mods.IsChecked != true || Online == _loadedOnline))
        {
            Filter(sender, e);
            return;
        }
        CaptureExclusions();
        _files = null;
        Files.ItemsSource = null;
        if (Selection.IsExpanded) LoadFiles(sender, e);
    }

    private void ShowFiles(object sender, RoutedEventArgs e)
    {
        LoadFiles(sender, e);
        Dispatcher.InvokeAsync(() =>
        {
            if (Selection.IsExpanded && !Lifetime.IsCancellationRequested) Selection.BringIntoView();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private async void LoadFiles(object sender, RoutedEventArgs e)
    {
        if (_files != null || _reading || _saving || _job != null || _folder != null) return;
        _reading = true;
        RefreshButtons();
        try
        {
            var online = Online;
            Count.Text = UiText.Get("正在读取文件…");
            var files = await Task.Run(() => _content.ServerFilesAsync(_game.Id, Lifetime, online), Lifetime);
            if (Lifetime.IsCancellationRequested) return;
            _loadedOnline = online;
            _files = files.Select(f => new Row(f, !_excluded.Contains(f.RelativePath))).ToArray();
            Filter(sender, e);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Count.Text = ""; Status.Text = UiText.Get(ex.Message); }
        finally { _reading = false; RefreshButtons(); }
    }

    private bool Included(Row row) => (row.Item.IsMod ? Mods : Configs).IsChecked == true;

    private void Filter(object sender, RoutedEventArgs e)
    {
        if (_files is null) return;
        var query = Search.Text.Trim();
        Files.ItemsSource = _files.Where(row => Included(row) &&
            (row.Item.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.Item.Title.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        UpdateCount(sender, e);
    }

    private void SelectVisible(object sender, RoutedEventArgs e)
    {
        var selected = ((FrameworkElement)sender).Tag as string == "all";
        foreach (var row in Files.Items.OfType<Row>().Where(r => r.CanChoose)) row.Selected = selected;
        Files.Items.Refresh();
        UpdateCount(sender, e);
    }

    private void UpdateCount(object sender, RoutedEventArgs e)
    {
        var size = 0L;
        var count = 0;
        foreach (var row in _files ?? [])
            if (Included(row) && row.Selected) { size += row.Item.Size; ++count; }
        Count.Text = UiText.Text("已选 {0} 个文件（{1} MB）", count, (size / 1048576d).ToString("0.#"));
    }

    private ServerBuildOptions Options()
    {
        if (!int.TryParse(Port.Text, out int port) || !int.TryParse(Players.Text, out int players)
            || !int.TryParse(Memory.Text, out int memory)) throw new ArgumentException("端口、玩家上限和内存需填写整数。");
        CaptureExclusions();
        var options = new ServerBuildOptions(Destination.Text.Trim(), port, players, memory, Motd.Text,
            _saves[World.SelectedIndex], Mods.IsChecked == true, Configs.IsChecked == true, (ServerJavaMode)JavaMode.SelectedIndex,
            JavaPath.Text.Trim(), Jvm.Text.Trim(), [.. _excluded], DetectClientMods.IsChecked == true);
        _ = InstanceContentService.ServerProperties(options);
        _ = InstanceContentService.ServerArguments(options, false);
        return options;
    }

    private Task PersistAsync(ServerBuildOptions options, CancellationToken ct) =>
        _setups.UpdateAsync(_game.Id, s => s with { ServerOptions = options with { Destination = "" } }, ct);

    private async void SaveOptions(object sender, RoutedEventArgs e)
    {
        if (!Save.IsEnabled || Lifetime.IsCancellationRequested) return;
        using var operation = TrackOperation();
        _saving = true;
        RefreshButtons();
        try
        {
            await PersistAsync(Options(), Lifetime);
            Status.Text = UiText.Get("已保存");
        }
        catch (Exception ex) { Status.Text = UiText.Get(ex.Message); }
        finally { _saving = false; RefreshButtons(); }
    }

    private async void Browse(object sender, RoutedEventArgs e)
    {
        var dialog = new LauncherPicker(PickerMode.Folder) { Title = UiText.Get("选择服务端的上级目录") };
        if (await dialog.ShowAsync(this) == true)
            Destination.Text = Path.Combine(dialog.FolderName, Path.GetFileName(_game.Directory) + "-server");
    }

    private void Cancel(object sender, RoutedEventArgs e)
    {
        if (_job == null) Close();
        else { _job.Cancel(); Status.Text = UiText.Get("正在取消…"); }
    }

    private async void Build(object sender, RoutedEventArgs e)
    {
        if (!Create.IsEnabled || _job != null || Lifetime.IsCancellationRequested) return;
        try
        {
            if (_folder != null) { await _content.OpenPathAsync(_folder, Lifetime); return; }
            if (!_canBuild()) { Status.Text = UiText.Get("请先退出游戏并等待下载完成。"); return; }
            if (!Path.IsPathFullyQualified(Destination.Text.Trim())) { Status.Text = UiText.Get("请选择服务端目录。"); return; }
            var options = Options();
            using var operation = TrackOperation();
            using var task = _job = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
            RefreshButtons();
            Back.Content = UiText.Get("取消");
            Bar.Visibility = Visibility.Visible;
            Bar.Value = 0;
            Status.Text = UiText.Get("准备服务端…");
            await PersistAsync(options, task.Token);
            task.Token.ThrowIfCancellationRequested();
            if (!_canBuild()) { Status.Text = UiText.Get("请先退出游戏并等待下载完成。"); return; }
            var progress = new Progress<OperationProgress>(p =>
            {
                if (_job != task || task.IsCancellationRequested) return;
                Bar.IsIndeterminate = p.Ratio == null;
                Bar.Value = Math.Max(Bar.Value, (p.Ratio ?? 0) * 100);
                Status.Text = $"{UiText.Get(p.Stage)}  {p.Message}";
            });
            var result = await Task.Run(() => _content.BuildServerAsync(_game.Id, options, progress, task.Token), task.Token);
            _folder = result.Directory;
            Create.Content = UiText.Get("打开目录");
            Status.Text = UiText.Text("已生成启动脚本。复制 {0} 个模组，跳过 {1} 个。", result.ModsCopied, result.ModsExcluded) +
                string.Join(" ", result.Warnings.Select(UiText.Get));
        }
        catch (OperationCanceledException) { Status.Text = UiText.Get("已取消"); }
        catch (Exception ex) { Status.Text = UiText.Get(ex.Message); }
        finally
        {
            _job = null;
            Bar.Visibility = Visibility.Collapsed;
            Back.Content = UiText.Get("关闭");
            RefreshButtons();
        }
    }
}
