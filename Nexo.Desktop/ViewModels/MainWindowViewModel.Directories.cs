using System.IO;
using System.Security.Cryptography;
using System.Text;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private enum DirectoryChange { Add, Drop, Activate, Forget, Rename, Move, Restore, Recycle }
    private readonly SemaphoreSlim _directoryChangeGate = new(1, 1);
    private readonly Dictionary<string, string> _selectedVersionByRoot = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _selectionWriteGate = new(1, 1);
    private bool _applyingDirectory;
    private bool _applyingInstanceList;

    [ObservableProperty] private MinecraftFolder[] _gameFolders = [];
    [ObservableProperty] private string _directoryNameInput = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowDirectoryEdit))]
    private string _directoryEditPath = "";
    public bool ShowDirectoryEdit => !string.IsNullOrEmpty(DirectoryEditPath);

    private void SyncGameDirectories(DownloadSettings download)
    {
        GlobalMinecraftDir = download.DefaultMinecraftDirectory;
        var folders = MinecraftFolders.Read(download);
        if (!GameFolders.SequenceEqual(folders))
        {
            GameFolders = folders.ToArray();
            MinecraftDirectories.Clear();
            foreach (var folder in folders) MinecraftDirectories.Add(folder.Path);
        }
        QuickMinecraftDirectory = GlobalMinecraftDir;
        OnPropertyChanged(nameof(QuickMinecraftDirectory));
    }

    [RelayCommand]
    private void OpenMinecraftDirectory(string? path)
    {
        if (path is null || !MinecraftDirectories.Contains(path, MinecraftFolders.Comparer)) return;
        try
        {
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException("此游戏目录已不存在。");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { ShowToast($"打开游戏目录失败，{ex.Message}", true); }
    }

    [RelayCommand]
    private void EditMinecraftDirectory(string? path)
    {
        var folder = GameFolders.FirstOrDefault(x => MinecraftFolders.Comparer.Equals(x.Path, path));
        if (folder is null) return;
        CancelDirectoryRemoval();
        DirectoryEditPath = folder.Path;
        DirectoryNameInput = folder.Name;
    }

    [RelayCommand]
    private void CancelDirectoryEdit()
    {
        DirectoryEditPath = "";
        DirectoryNameInput = "";
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowDirectoryRemoval))]
    private string _directoryRemovalPath = "";
    [ObservableProperty] private bool _finalDirectoryCheck;
    public bool ShowDirectoryRemoval => DirectoryRemovalPath.Length > 0;

    [RelayCommand]
    private void RequestDirectoryRemoval(string? path)
    {
        if (!ShowSettingsMainPage || !IsSetupManage || path is null ||
            !MinecraftDirectories.Contains(path, MinecraftFolders.Comparer)) return;
        CancelDirectoryEdit();
        DirectoryRemovalPath = path;
        FinalDirectoryCheck = false;
    }

    [RelayCommand]
    private void CancelDirectoryRemoval()
    {
        DirectoryRemovalPath = "";
        FinalDirectoryCheck = false;
    }

    [RelayCommand]
    private void ReviewDirectoryRemoval()
    {
        if (ShowDirectoryRemoval && IsSetupManage && ShowSettingsMainPage)
            FinalDirectoryCheck = true;
    }

    [RelayCommand]
    private async Task ConfirmDirectoryRemovalAsync()
    {
        if (!ShowDirectoryRemoval || !FinalDirectoryCheck || !IsSetupManage || !ShowSettingsMainPage) return;
        var path = DirectoryRemovalPath;
        CancelDirectoryRemoval();
        await ChangeGameDirectoryAsync(path, DirectoryChange.Recycle);
    }

    [RelayCommand]
    private async Task SaveDirectoryNameAsync()
    {
        var name = DirectoryNameInput.Trim();
        if (!MinecraftFolders.ValidName(name))
        {
            ShowToast("显示名称应为 1 到 30 个字符，不能包含 > 或 |。", true);
            return;
        }
        var path = DirectoryEditPath;
        if (await ChangeGameDirectoryAsync(path, DirectoryChange.Rename, name) && DirectoryEditPath == path)
            CancelDirectoryEdit();
    }

    [RelayCommand]
    private Task ResetDirectoryNameAsync(string? path) => ChangeGameDirectoryAsync(path, DirectoryChange.Rename);
    [RelayCommand]
    private Task MoveDirectoryUpAsync(string? path) => ChangeGameDirectoryAsync(path, DirectoryChange.Move, offset: -1);
    [RelayCommand]
    private Task MoveDirectoryDownAsync(string? path) => ChangeGameDirectoryAsync(path, DirectoryChange.Move, offset: 1);
    [RelayCommand]
    private Task RestoreDefaultDirectoryAsync() => ChangeGameDirectoryAsync(NexoPaths.DefaultMinecraftDirectory, DirectoryChange.Restore);
    internal Task ReorderDirectoryAsync(string from, string to) => ChangeGameDirectoryAsync(from, DirectoryChange.Move, to);

    private async Task<bool> ChangeGameDirectoryAsync(string? raw, DirectoryChange action, string? value = null, int offset = 0)
    {
        if (string.IsNullOrWhiteSpace(raw) || _lifetime.IsCancellationRequested) return false;
        await _directoryChangeGate.WaitAsync();
        try
        {
            var path = action is DirectoryChange.Add or DirectoryChange.Drop
                ? await Task.Run(() => MinecraftFolders.Resolve(raw, action == DirectoryChange.Drop), _lifetime.Token)
                : NexoPaths.NormalizeMinecraftRoot(raw);
            var comparer = MinecraftFolders.Comparer;
            var download = (await _settings.GetAsync(_lifetime.Token)).Download;
            var current = download.DefaultMinecraftDirectory;
            var folders = MinecraftFolders.Read(download);
            var index = folders.FindIndex(x => comparer.Equals(x.Path, path));
            switch (action)
            {
                case DirectoryChange.Rename:
                    if (index < 0) return false;
                    folders[index] = folders[index] with { Alias = value };
                    break;
                case DirectoryChange.Move:
                    if (index < 0) return false;
                    var target = value is null ? index + offset : folders.FindIndex(x => comparer.Equals(x.Path, value));
                    if (target < 0 || target >= folders.Count || target == index) return false;
                    var source = folders[index];
                    folders.RemoveAt(index);
                    folders.Insert(target, source);
                    break;
                case DirectoryChange.Recycle:
                case DirectoryChange.Forget:
                    if (index < 0) return false;
                    if (action == DirectoryChange.Recycle && (HasActiveDownloadTasks || IsGameRunning || IsOperationBusy || IsLaunching))
                        throw new IOException("请先关闭游戏并等待当前任务完成。");
                    if (action == DirectoryChange.Forget && folders.Count == 1 && comparer.Equals(path, NexoPaths.DefaultMinecraftDirectory))
                    {
                        ShowToast("请先添加其他游戏目录。", true);
                        return false;
                    }
                    folders.RemoveAt(index);
                    if (folders.Count == 0) folders.Add(new(NexoPaths.DefaultMinecraftDirectory));
                    if (comparer.Equals(path, current))
                    {
                        current = folders[Math.Min(index, folders.Count - 1)].Path;
                        if (!comparer.Equals(current, path))
                            await Task.Run(() => NexoPaths.EnsureMinecraftStructure(current), _lifetime.Token);
                    }
                    if (action == DirectoryChange.Recycle)
                    {
                        await _instances.RecycleMinecraftDirectoryAsync(path, _lifetime.Token);
                        _selectedVersionByRoot.Remove(path);
                        if (comparer.Equals(current, path)) await Task.Run(() => NexoPaths.EnsureMinecraftStructure(current));
                    }
                    break;
                default:
                    if (index < 0 && action == DirectoryChange.Activate) return false;
                    await Task.Run(() => NexoPaths.EnsureMinecraftStructure(path), _lifetime.Token);
                    if (index < 0) folders.Add(new(path));
                    if (action != DirectoryChange.Add) current = path;
                    break;
            }

            // Keep the order when switching. Merge roots discovered by a concurrent migration.
            GlobalSettings = await _settings.UpdateAsync(latest =>
            {
                var original = MinecraftFolders.Read(download).Select(x => x.Path).ToHashSet(comparer);
                var extra = MinecraftFolders.Read(latest.Download).Where(x => !original.Contains(x.Path) && !comparer.Equals(x.Path, path));
                foreach (var item in extra)
                    if (!folders.Any(x => comparer.Equals(x.Path, item.Path))) folders.Add(item);
                return latest with { Download = MinecraftFolders.Apply(latest.Download, folders, current) };
            }, _lifetime.Token);
            SyncGameDirectories(GlobalSettings.Download);
            CancelDirectoryRemoval();
            if (comparer.Equals(DirectoryEditPath, path) && action is DirectoryChange.Forget or DirectoryChange.Rename or DirectoryChange.Recycle)
                CancelDirectoryEdit();
            if (!comparer.Equals(download.DefaultMinecraftDirectory, current) ||
                action is DirectoryChange.Drop or DirectoryChange.Activate or DirectoryChange.Restore or DirectoryChange.Recycle)
                await ResetInstanceFiltersAsync();
            if (action == DirectoryChange.Add) NewMinecraftDirectory = "";
            if (action != DirectoryChange.Move)
                ShowToast(action switch
                {
                    DirectoryChange.Add => index < 0 ? "游戏目录已添加，可在启动页直接切换。" : "此游戏目录已在列表中。",
                    DirectoryChange.Forget => "已从列表移除，游戏文件已保留。",
                    DirectoryChange.Recycle => "已将游戏目录移到回收站。",
                    DirectoryChange.Rename => "已更新游戏目录的显示名称。",
                    _ => $"已切换游戏目录：{current}"
                });
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            QuickMinecraftDirectory = GlobalMinecraftDir;
            ShowToast($"无法更改游戏目录：{ex.Message}", isError: true);
            return false;
        }
        finally { _directoryChangeGate.Release(); }
    }

    private async Task ResetInstanceFiltersAsync()
    {
        _instanceSearchRefreshCts?.Cancel();
        _applyingDirectory = true;
        try
        {
            InstanceSearch = "";
            InstanceFavoritesOnly = false;
            InstanceCategoryFilter = 0;
        }
        finally { _applyingDirectory = false; }
        await RescanInstancesAsync();
    }

    internal static string ReadSelectedVersion(string root)
    {
        try
        {
            if (LauncherStore.Read(NexoPaths.SelectionFile(root)) is { Length: <= 1024 } own) return own.Trim();
            var other = new FileInfo(Path.Combine(root, "PCL.ini"));
            if (!other.Exists || other.Length > 4 * 1024 * 1024) return "";
            foreach (var line in File.ReadLines(other.FullName))
            {
                var split = line.IndexOfAny([':', '=']);
                if (split > 0 && line[..split].Trim().Equals("Version", StringComparison.OrdinalIgnoreCase))
                    return line[(split + 1)..].Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return "";
    }

    private void RememberVersion(GameInstance? instance)
    {
        if (instance is null || instance.IsHidden || _applyingInstanceList || string.IsNullOrWhiteSpace(GlobalMinecraftDir)) return;
        var root = instance.MinecraftRoot(GlobalMinecraftDir);
        if (!root.Equals(GlobalMinecraftDir, StringComparison.OrdinalIgnoreCase)) return;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(instance.Directory));
        if (_selectedVersionByRoot.TryGetValue(root, out var previous) && previous == name) return;
        _selectedVersionByRoot[root] = name;
        _ = SaveSelectionAsync(root, name);
    }

    private async Task SaveSelectionAsync(string root, string name)
    {
        var file = NexoPaths.SelectionFile(root);
        await _selectionWriteGate.WaitAsync();
        try
        {
            if (_selectedVersionByRoot.GetValueOrDefault(root) != name) return;
            await LauncherStore.WriteAsync(file, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _diag.Record("WARN", "Instance", $"无法保存上次选择的版本：{ex.Message}");
        }
        finally { _selectionWriteGate.Release(); }
    }
}
