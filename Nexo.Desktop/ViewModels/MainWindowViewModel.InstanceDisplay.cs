using System.Collections.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Nexo.Desktop.Controls;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private ImmutableArray<GameInstance> _instanceCache = [];
    private string? _instanceCacheRoot;
    private string? _pendingArtwork;

    private readonly Dictionary<Guid, long> _sessionLaunchCounts = [];

    private readonly HashSet<Guid> _savingFavorites = [];

    private async Task ChangeFavoriteAsync(GameInstance? target)
    {
        if (target is null || _instanceCache.FirstOrDefault(x => x.Id == target.Id) is not { } game ||
            !_savingFavorites.Add(game.Id)) return;
        var root = _instanceCacheRoot;
        try
        {
            var next = !game.IsFavorite;
            await _instances.SetFavoriteAsync(game.Id, next, _lifetime.Token);
            if (_lifetime.IsCancellationRequested || !string.Equals(root, GlobalMinecraftDir, StringComparison.OrdinalIgnoreCase)) return;

            // Changing a star only affects grouping. Reuse hydrated counts, paths and artwork.
            // If a concurrent disk query took an older snapshot, supersede it with a fresh one.
            if (_activeVersionQueries > 0 || _refreshingWatchedVersions)
                await RescanInstancesAsync(_lifetime.Token);
            else
            {
                var changed = _instanceCache.Select(x => x.Id == game.Id ? x with { IsFavorite = next } : x);
                _instanceCache = [.. InstanceCatalog.Sorted(InstanceCatalog.Classify(changed))];
                FilterCachedInstances();
            }
            if (Instances.FirstOrDefault(x => x.Id == game.Id) is { } updated && updated.IsFavorite == next)
                VersionFavoriteChanged?.Invoke(updated);
            else if (!next && InstanceFavoritesOnly) ShowToast("已取消收藏");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast($"收藏失败，{ex.Message}", true); }
        finally { _savingFavorites.Remove(game.Id); }
    }

    public string InstanceOverviewSummary
    {
        get
        {
            if (SelectedInstance is not { } game) return "";
            if (!string.IsNullOrWhiteSpace(game.ProfileError)) return game.ProfileError;
            var parts = new List<string> { "Minecraft " + game.GameVersion };
            if (!game.Loaders.IsDefaultOrEmpty)
                foreach (var loader in game.Loaders.Where(x => x.Type != LoaderType.Vanilla).DistinctBy(x => x.Type))
                {
                    var name = loader.Type == LoaderType.LegacyFabric ? "Legacy Fabric" : loader.Type.ToString();
                    parts.Add(string.IsNullOrEmpty(loader.Version) ? name : name + " " + loader.Version);
                }
            var count = _sessionLaunchCounts.GetValueOrDefault(game.Id, game.LaunchCount);
            parts.Add(count <= 0 ? UiText.Get("从未启动") : UiText.Text("已启动 {0} 次", count));
            if (!string.IsNullOrWhiteSpace(game.ModpackVersion))
                parts.Add(UiText.Text("整合包版本 {0}", game.ModpackVersion));
            return string.Join("　", parts);
        }
    }

    public string ModpackProjectLabel => SelectedInstance?.Modpack is { } project
        ? $"{project.Title ?? project.Id}（{project.Source}）" : "";

    [RelayCommand]
    private async Task OpenInstalledModpackAsync()
    {
        if (!ShowLaunchMainPage || !IsOverviewTab ||
            SelectedInstance is not { Modpack: { } project } game) return;
        var seq = _detailSeq;
        try
        {
            var item = await _downloads.GetProjectAsync(new(project.Source, "modpack", project.Id), _lifetime.Token);
            if (_lifetime.IsCancellationRequested || seq != _detailSeq || !ShowLaunchMainPage ||
                SelectedInstance?.Id != game.Id) return;
            if (item is not { Loader: "modpack" }) { ShowToast(UiText.Get("未找到此整合包。"), true); return; }
            OpenResourceDetailSubpage(item);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (seq == _detailSeq && SelectedInstance?.Id == game.Id && ShowLaunchMainPage)
                ShowToast($"读取整合包信息失败，{ex.Message}", true);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowingHiddenInstances))]
    private int _instanceCategoryFilter;
    [ObservableProperty] private int _editInstanceCategory;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomInstanceIcon))]
    private int _editInstanceIcon;
    public bool IsCustomInstanceIcon => EditInstanceIcon == 1;
    public bool ShowingHiddenInstances => InstanceCategoryFilter == 1;
    private bool VersionSearchActive => InstanceFavoritesOnly || !string.IsNullOrWhiteSpace(InstanceSearch) || InstanceCategoryFilter > 1;

    public string EmptyVersionTitle => UiText.Get(VersionSearchActive ? "没有符合筛选条件的版本" :
        ShowingHiddenInstances ? "没有隐藏的版本" : "还没有已安装的游戏版本");
    public string EmptyVersionMessage => UiText.Get(ShowingHiddenInstances ? "按 F11 返回普通版本列表。" :
        VersionSearchActive ? "请清空搜索框或更改筛选条件。" : "选择游戏版本并开始下载，完成后会自动加入左侧版本列表。");

    partial void OnInstanceCategoryFilterChanged(int value)
    {
        if (value >= 0 && !_applyingDirectory) FilterCachedInstances();
    }

    [RelayCommand]
    private void ToggleHiddenInstances()
    {
        var hidden = !ShowingHiddenInstances;
        _instanceSearchRefreshCts?.Cancel();
        _applyingDirectory = true;
        try
        {
            InstanceFavoritesOnly = false;
            InstanceSearch = "";
            InstanceCategoryFilter = hidden ? 1 : 0;
            if (hidden) IsInstancePaneOpen = true;
        }
        finally { _applyingDirectory = false; }
        FilterCachedInstances();
    }

    [RelayCommand]
    private async Task ChooseInstanceIconAsync()
    {
        var dialog = new LauncherPicker(PickerMode.Open)
        {
            Title = UiText.Get("自定义版本图标"),
            Filter = "PNG / JPEG / GIF / BMP|*.png;*.jpg;*.jpeg;*.gif;*.bmp"
        };
        if (await dialog.ShowAsync() == true) _pendingArtwork = dialog.FileName;
    }

    [RelayCommand]
    private async Task SaveInstanceDisplayAsync()
    {
        if (SelectedInstance is not { } target || EditInstanceCategory is < 0 or > 5 ||
            EditInstanceIcon < 0 || EditInstanceIcon >= InstanceArtwork.Icons.Length + 2) return;
        var category = (InstanceCategory)EditInstanceCategory;
        var iconIndex = EditInstanceIcon;
        try
        {
            var icon = iconIndex switch { 0 => null, 1 => target.Icon, _ => InstanceArtwork.Icons[iconIndex - 2] };
            if (iconIndex == 1)
            {
                if (_pendingArtwork is null && InstanceArtwork.IconIndex(target.Icon) != 1)
                {
                    await ChooseInstanceIconAsync();
                    if (_pendingArtwork is null || SelectedInstance?.Id != target.Id) return;
                }
                if (_pendingArtwork is { } file) icon = await InstanceArtwork.ImportAsync(file, _lifetime.Token);
            }
            await _instances.SetDisplayAsync(target.Id, category, icon, _lifetime.Token);
            if (SelectedInstance?.Id == target.Id && target.IsHidden && category != InstanceCategory.Hidden)
                ToggleHiddenInstances();
            await RescanInstancesAsync();
            if (Instances.FirstOrDefault(x => x.Id == target.Id) is { } changed) SelectedInstance = changed;
            ShowToast(category == InstanceCategory.Hidden ? $"已隐藏「{target.Name}」，按 F11 可查看隐藏版本。" : "已保存版本显示设置。");
        }
        catch (Exception ex) { ShowToast($"无法保存显示设置，{ex.Message}", true); }
    }
}
