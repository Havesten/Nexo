using System.Collections.Immutable;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Download;
using Clipboard = System.Windows.Clipboard;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    [ObservableProperty] private IReadOnlyList<FavoriteFolder> _favoriteFolders = [];
    [ObservableProperty] private FavoriteFolder? _currentFavoriteFolder;
    [ObservableProperty] private string _favoriteFolderName = "";
    [ObservableProperty] private string _favoriteNote = "";
    [ObservableProperty] private bool _editingFavoriteFolders;
    [ObservableProperty] private bool _confirmDeleteFavoriteFolder;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedResourceFavoriteLabel))] private bool _selectedInFavoriteFolder;
    public string SelectedResourceFavoriteLabel => UiText.Get(SelectedInFavoriteFolder ? "已收藏" : "添加收藏");
    [ObservableProperty] private bool _hasFavoriteSelection;
    [ObservableProperty] private string _favoriteSelectionLabel = "";
    [ObservableProperty] private string _favoriteCategory = "全部分类";
    public IReadOnlyList<string> FavoriteCategories { get; } = ["全部分类", "Mod", "整合包", "资源包", "光影", "数据包", "世界"];
    private bool _loadingFavorites;
    private ResourceSearchItem[] _favoriteSelection = [];

    private async Task RefreshFavoriteFoldersAsync(CancellationToken ct, string? selectedId = null)
    {
        var folders = await _downloads.GetFavoriteFoldersAsync(ct);
        ct.ThrowIfCancellationRequested();
        var id = selectedId ?? CurrentFavoriteFolder?.Id;
        _loadingFavorites = true;
        try
        {
            FavoriteFolders = folders;
            CurrentFavoriteFolder = folders.FirstOrDefault(x => x.Id == id) ?? folders[0];
            SyncFavoriteItem();
        }
        finally { _loadingFavorites = false; }
    }

    partial void OnCurrentFavoriteFolderChanged(FavoriteFolder? value)
    {
        if (value is null || _loadingFavorites) return;
        ConfirmDeleteFavoriteFolder = false;
        FavoriteFolderName = value.Name;
        SyncFavoriteItem();
        if (IsDlFavorites && !IsResourceDetailSubpage) ShowFolderItems();
    }

    partial void OnFavoriteCategoryChanged(string value)
    {
        if (IsDlFavorites && !IsResourceDetailSubpage) ShowFolderItems();
    }

    private void SyncFavoriteItem()
    {
        var favorite = CurrentFavoriteFolder?.Items.FirstOrDefault(f => f.Source == SelectedResource?.Source && f.Id == SelectedResource.Id);
        SelectedInFavoriteFolder = favorite is not null;
        FavoriteNote = favorite?.FavoriteNote ?? "";
    }

    private async Task SyncSelectedResourceFavoriteStateAsync(ResourceSearchItem item)
    {
        try
        {
            await RefreshFavoriteFoldersAsync(_lifetime.Token);
            if (SelectedResource == item) SyncFavoriteItem();
        }
        catch (Exception ex) { ShowToast($"读取收藏失败：{ex.Message}", true); }
    }

    private ImmutableArray<ResourceSearchItem> FilterFolderItems(string keyword)
    {
        var type = FavoriteCategory switch
        {
            "Mod" => "mod", "整合包" => "modpack", "资源包" => "resourcepack", "光影" => "shader",
            "数据包" => "datapack", "世界" => "world", _ => null
        };
        return [.. (CurrentFavoriteFolder?.Items ?? []).Where(x => (type is null || x.Loader == type)
            && (x.DisplayTitle.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || x.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || x.Description.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || x.Author?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true
                || x.FavoriteNote?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true))];
    }

    private void ShowFolderItems()
    {
        if (!IsDlFavorites) return;
        SearchResults.Clear();
        foreach (var item in FilterFolderItems(DownloadKeyword?.Trim() ?? "")) SearchResults.Add(item);
        _hasNextDownloadPage = false;
        NotifyPager();
        DownloadListLoaded?.Invoke();
    }

    internal void SetFavoriteSelection(IEnumerable<ResourceSearchItem> items)
    {
        _favoriteSelection = IsDlFavorites ? items.ToArray() : [];
        HasFavoriteSelection = _favoriteSelection.Length > 0;
        FavoriteSelectionLabel = HasFavoriteSelection ? $"已选 {_favoriteSelection.Length} 项" : "";
        CancelFavoriteBatch();
    }

    [RelayCommand]
    private async Task ToggleFavoriteResourceAsync()
    {
        if (SelectedResource is not { } selected) return;
        try
        {
            if (CurrentFavoriteFolder is null) await RefreshFavoriteFoldersAsync(_lifetime.Token);
            if (CurrentFavoriteFolder is not { } folder || SelectedResource != selected) return;
            var added = await _downloads.ToggleFavoriteInFolderAsync(folder.Id, selected, _lifetime.Token);
            await RefreshFavoriteFoldersAsync(_lifetime.Token);
            ShowToast(added ? $"已添加到「{folder.Name}」" : $"已从「{folder.Name}」移除");
            ShowFolderItems();
        }
        catch (Exception ex) { ShowToast($"收藏操作失败：{ex.Message}", true); }
    }

    [RelayCommand]
    private async Task SaveFavoriteNoteAsync()
    {
        if (CurrentFavoriteFolder is not { } folder || SelectedResource is not { } item) return;
        try
        {
            await _downloads.SetFavoriteNoteAsync(folder.Id, item, FavoriteNote, _lifetime.Token);
            await RefreshFavoriteFoldersAsync(_lifetime.Token);
            ShowFolderItems();
            ShowToast("备注已保存");
        }
        catch (Exception ex) { ShowToast($"备注保存失败：{ex.Message}", true); }
    }

    [RelayCommand]
    private void ToggleFavoriteManager()
    {
        ConfirmDeleteFavoriteFolder = false;
        EditingFavoriteFolders = !EditingFavoriteFolders;
        FavoriteFolderName = CurrentFavoriteFolder?.Name ?? "";
    }

    [RelayCommand]
    private async Task SaveFavoriteFolderAsync(string? mode)
    {
        try
        {
            var id = await _downloads.SaveFavoriteFolderAsync(mode == "new" ? null : CurrentFavoriteFolder?.Id,
                FavoriteFolderName, _lifetime.Token);
            await RefreshFavoriteFoldersAsync(_lifetime.Token, id);
            EditingFavoriteFolders = ConfirmDeleteFavoriteFolder = false;
            ShowFolderItems();
        }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    [RelayCommand]
    private async Task DeleteFavoriteFolderAsync(string? action)
    {
        if (action == "cancel") { ConfirmDeleteFavoriteFolder = false; return; }
        if (CurrentFavoriteFolder is not { } folder) return;
        if (FavoriteFolders.Count <= 1) { ShowToast("请至少保留一个收藏夹。"); return; }
        if (!ConfirmDeleteFavoriteFolder || action != "confirm") { ConfirmDeleteFavoriteFolder = true; return; }
        try
        {
            await _downloads.DeleteFavoriteFolderAsync(folder.Id, _lifetime.Token);
            await RefreshFavoriteFoldersAsync(_lifetime.Token);
            EditingFavoriteFolders = ConfirmDeleteFavoriteFolder = false;
            ShowFolderItems();
        }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    [RelayCommand]
    private async Task RemoveSelectedFavoritesAsync()
    {
        if (CurrentFavoriteFolder is not { } folder || !HasFavoriteSelection) return;
        try
        {
            var count = await _downloads.ChangeFavoritesAsync(folder.Id, _favoriteSelection, false, _lifetime.Token);
            await RefreshFavoriteFoldersAsync(_lifetime.Token);
            ShowFolderItems();
            ShowToast($"已移除 {count} 项收藏");
        }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    [RelayCommand]
    private void CopyFavoriteShareCode()
    {
        var items = HasFavoriteSelection ? _favoriteSelection : CurrentFavoriteFolder?.Items.ToArray() ?? [];
        if (items.Length == 0) { ShowToast("收藏夹为空。"); return; }
        try
        {
            Clipboard.SetText(DownloadCenterService.GetShareCode(items));
            ShowToast($"已复制 {items.Length} 项资源的分享码");
        }
        catch (Exception ex) { ShowToast($"复制失败：{ex.Message}", true); }
    }

    [RelayCommand]
    private async Task ImportFavoriteShareCodeAsync()
    {
        try { await ImportFavoriteTextAsync(Clipboard.GetText()); }
        catch (Exception ex) { ShowToast($"导入收藏失败：{ex.Message}", true); }
    }

    internal async Task ImportFavoriteTextAsync(string text)
    {
        if (CurrentFavoriteFolder is not { } folder) return;
        var links = DownloadCenterService.ParseShareCode(text);
        if (links.IsEmpty) { ShowToast("未识别到有效的分享码。", true); return; }
        if (BeginCancellableOperation("正在获取分享的项目…", 10) is not { } cts) return;
        try
        {
            var items = await _downloads.ResolveProjectsAsync(links, cts.Token);
            if (items.IsEmpty) { ShowToast("未获取到可导入的项目，请检查分享码或网络。", true); return; }
            var count = await _downloads.ChangeFavoritesAsync(folder.Id, items, true, cts.Token);
            await RefreshFavoriteFoldersAsync(_lifetime.Token);
            ShowFolderItems();
            var missing = links.Length - items.Length;
            ShowToast($"已向「{folder.Name}」添加 {count} 项" + (missing > 0 ? $"，{missing} 项未识别" : ""));
        }
        catch (OperationCanceledException) { ShowToast("已取消导入收藏"); }
        finally { EndCancellableOperation(cts); }
    }

    private ResourceSearchItem[] _batchFavorites = [];
    private CancellationTokenSource? _batchOwner;
    [ObservableProperty] private bool _showFavoriteBatch;
    [ObservableProperty] private IReadOnlyList<string> _batchLoaders = [];
    [ObservableProperty] private string? _batchLoader;
    [ObservableProperty] private IReadOnlyList<string> _batchVersions = [];
    [ObservableProperty] private string? _batchVersion;

    partial void OnBatchLoaderChanged(string? value)
    {
        if (value is not null && _batchFavorites.Length != 0) RefreshBatchVersions();
    }

    private void RefreshBatchVersions()
    {
        BatchVersions = ResourceDownloadPolicy.CommonVersions(_batchFavorites, BatchLoader);
        BatchVersion = BatchVersions.FirstOrDefault(x => x == SelectedInstance?.GameVersion) ?? BatchVersions.FirstOrDefault();
    }

    [RelayCommand]
    private void CancelFavoriteBatch()
    {
        _batchOwner?.Cancel();
        _batchOwner = null;
        _batchFavorites = [];
        ShowFavoriteBatch = false;
        BatchVersions = BatchLoaders = [];
        BatchLoader = BatchVersion = null;
    }

    [RelayCommand]
    private async Task PrepareFavoriteBatchAsync()
    {
        if (!HasFavoriteSelection) return;
        var projects = _favoriteSelection.ToArray();
        if (BeginCancellableOperation("正在获取所选项目的版本…", 10) is not { } cts) return;
        _batchOwner = cts;
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, projects.Length), new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(GlobalSettings.Download.MaxConcurrentThreads, 1, 6),
                CancellationToken = cts.Token
            }, async (i, token) =>
            {
                var item = projects[i];
                var files = await _downloads.GetFilesAsync(item, ct: token).ConfigureAwait(false);
                projects[i] = item with { Files = [.. files.Where(f => !string.IsNullOrWhiteSpace(f.DownloadUrl)
                    && ResourceDownloadPolicy.MatchesType(item.Loader, f))] };
            });
            cts.Token.ThrowIfCancellationRequested();
            if (projects.FirstOrDefault(x => x.Files.IsEmpty) is { } missing)
                throw new InvalidDataException($"「{missing.DisplayTitle}」没有可下载的版本。");
            var loaders = ResourceDownloadPolicy.CommonLoaders(projects)
                .Where(loader => ResourceDownloadPolicy.CommonVersions(projects, loader).Count > 0).ToArray();
            if (loaders.Length == 0) throw new InvalidDataException("所选资源没有共同支持的加载器和游戏版本。");
            _batchFavorites = projects;
            BatchLoaders = loaders;
            var preferred = SelectedInstance is null ? null : ResourceDownloadPolicy.CompatibleLoader(SelectedInstance);
            BatchLoader = loaders.FirstOrDefault(x => x.Equals(preferred, StringComparison.OrdinalIgnoreCase)) ?? loaders[0];
            RefreshBatchVersions();
            ShowFavoriteBatch = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowToast(ex.Message, true); }
        finally
        {
            if (ReferenceEquals(_batchOwner, cts)) _batchOwner = null;
            EndCancellableOperation(cts);
        }
    }

    [RelayCommand]
    private async Task SaveFavoriteBatchAsync()
    {
        var picker = new LauncherPicker(PickerMode.Folder) { Title = $"选择 {BatchVersion} 资源保存目录" };
        if (await picker.ShowAsync() != true) return;
        try { await SaveFavoriteBatchToFolderAsync(picker.FolderName); }
        catch (Exception ex) { ShowToast($"批量下载失败：{ex.Message}", true); }
    }

    internal async Task SaveFavoriteBatchToFolderAsync(string folder)
    {
        if (BatchVersion is not { } version || !ShowFavoriteBatch) return;
        var requests = new Dictionary<string, ResourceSearchItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in _batchFavorites)
        {
            var file = ResourceDownloadPolicy.BatchFile(project, BatchLoader, version)
                ?? throw new InvalidOperationException($"「{project.DisplayTitle}」没有兼容的文件。");
            var name = ResourceDownloadPolicy.FormatName(project, file.FileName, GlobalSettings.Download.FileNameFormat);
            var destination = Path.Combine(folder, name);
            if (File.Exists(destination) || Directory.Exists(destination)
                || !requests.TryAdd(destination, ResourceDownloadPolicy.SelectFile(project, file)))
                throw new IOException($"「{name}」已存在或与另一个项目重名，请更换目录或调整选择。");
        }
        CancelFavoriteBatch();
        foreach (var (destination, item) in requests)
            await _downloads.EnqueueResourceSaveAsync(item, destination, _lifetime.Token);
        ShowToast($"已将 {requests.Count} 个资源加入下载队列");
    }
}
