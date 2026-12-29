using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Desktop.ViewModels;

/// <summary>
/// Modular PCL 1:1 parity workflows: grouped Minecraft version catalog, hedged parallel loader
/// pre-fetch with full PCLCE multi-component combinations (Forge+OptiFine, Fabric+Fabric API+OptiFabric,
/// Legacy Fabric+Legacy Fabric API, Forge+LiteLoader), community resource sort/tag/pagination/MC百科,
/// Jar-in-Jar inspector, Mod list export & local file import, and instance note editing.
/// </summary>
public sealed partial class MainWindowViewModel
{
    // ==================== PCL 1:1 Grouped Game Version Catalog ====================
    private ResourceSearchItem[] _versionIndex = [];
    private ImmutableArray<GameVersionManifestItem> _versionManifest = [];
    private int _gameCatalogRequest;
    public ObservableCollection<GameVersionGroup> GameVersionGroups { get; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoMatchingGameVersions))]
    private IReadOnlyList<ResourceSearchItem> _filteredGameVersions = [];
    public bool NoMatchingGameVersions => IsSearchingGameVersions && FilteredGameVersions.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchingGameVersions), nameof(ShowGroupedGameVersions), nameof(NoMatchingGameVersions))]
    private string _gameVersionSearchKeyword = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGroupedGameVersions), nameof(IsSearchingGameVersions), nameof(NoMatchingGameVersions))]
    private bool _isLoadingGameVersions;

    public bool IsSearchingGameVersions => !IsLoadingGameVersions && !string.IsNullOrWhiteSpace(GameVersionSearchKeyword);
    public bool ShowGroupedGameVersions => !IsLoadingGameVersions && string.IsNullOrWhiteSpace(GameVersionSearchKeyword);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGameInstallNameError), nameof(CanStartGameInstall))]
    private string _gameInstallNameError = "";

    public bool HasGameInstallNameError => !string.IsNullOrWhiteSpace(GameInstallNameError);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartGameInstall))]
    private bool _isInstallIsolationWarningVisible;

    public string GameInstallSelectionSummary
    {
        get
        {
            if (string.IsNullOrWhiteSpace(GameInstallTargetVersion)) return "";
            var chosen = GameInstallLoaders
                .Where(s => s.IsVisible && s.HasSelection)
                .Select(s => $"{s.DisplayName} {s.SelectedDisplayVersion ?? s.SelectedVersion}")
                .ToArray();
            return chosen.Length == 0
                ? $"Minecraft {GameInstallTargetVersion}（原版）"
                : $"Minecraft {GameInstallTargetVersion}  |  {string.Join("  |  ", chosen)}";
        }
    }

    // ==================== PCL 1:1 Community Resource Sort / Tag / Pagination ====================
    public ObservableCollection<string> DownloadSortFilters { get; } =
        ["默认排序", "按相关性", "按下载量", "按收藏数", "最新发布", "最近更新"];

    public ObservableCollection<string> DownloadTagFilters { get; } = ["全部标签"];

    [ObservableProperty] private string _downloadSortFilter = "默认排序";
    [ObservableProperty] private string _downloadTagFilter = "全部标签";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoPrevDownloadPage), nameof(DownloadPageLabel))]
    private int _downloadPageNumber = 1;

    public bool CanGoPrevDownloadPage => DownloadPageNumber > 1 && !IsSearchingDownloads;
    public bool CanGoNextDownloadPage => _hasNextDownloadPage && !IsSearchingDownloads && DownloadCategory != "Favorites";
    public string DownloadPageLabel => UiText.Text("第 {0} 页", DownloadPageNumber);

    // ==================== PCL 1:1 Instance Note, Permanent Delete & Jar-in-Jar ====================
    [ObservableProperty] private string _instanceNoteInput = "";
    [ObservableProperty] private bool _deleteInstanceFiles;
    [ObservableProperty] private bool _isEmbeddedModsOpen;
    [ObservableProperty] private string _embeddedModsParentName = "";

    // ==================== PCL 1:1 Mod Management Parity Helpers ====================
    [ObservableProperty] private string _modSortMode = "name";
    public string ModSortButtonLabel => UiText.Get(ModSortMode switch
    {
        "time" => "排序：修改时间",
        "state" => "排序：启用状态",
        _ => "排序：名称"
    });

    public bool ShowVanillaNoModLoaderBanner => SelectedInstance is { SupportsMods: false };

    partial void OnGameVersionSearchKeywordChanged(string value) => ApplyGameVersionSearchFilter();


    [RelayCommand]
    private void ToggleGameVersionGroup(GameVersionGroup? group)
    {
        if (group is not null) group.IsExpanded = !group.IsExpanded;
    }

    [RelayCommand]
    private Task RefreshGameVersionGroupsAsync() => LoadGameVersionGroupsAsync(forceRefresh: true);

    private async Task LoadGameVersionGroupsAsync(bool forceRefresh = false)
    {
        if (!forceRefresh && (IsLoadingGameVersions || _versionIndex.Length > 0)) return;
        var request = ++_gameCatalogRequest;
        IsLoadingGameVersions = true;
        try
        {
            var manifest = forceRefresh
                ? await _downloads.RefreshGameVersionsAsync()
                : await _downloads.GetGameVersionsAsync(includeSnapshots: true);
            if (request != _gameCatalogRequest) return;
            _versionManifest = manifest;
            RebuildGameVersionGroups(manifest);
            _ = RunPageTaskAsync(() => RecordGameVersionNoticesAsync(manifest));
            ApplyGameVersionSearchFilter();
        }
        catch (Exception ex)
        {
            ShowToast($"获取游戏版本列表失败：{ex.Message}", isError: true);
        }
        finally
        {
            if (request == _gameCatalogRequest) IsLoadingGameVersions = false;
        }
    }

    private static ResourceSearchItem ToGameCoreItem(GameVersionManifestItem v, string? badgeOverride = null)
    {
        var label = badgeOverride ?? (GameVersionClassifier.IsAprilFools(v) ? "愚人节版"
            : GameVersionClassifier.IsOldVersion(v) ? "远古版"
            : v.IsPreview ? "快照版"
            : "正式版");
        return new ResourceSearchItem(
            v.Id,
            $"Minecraft {v.Id}",
            label,
            v.ReleaseTime == DateTimeOffset.MinValue ? UiText.Get("离线版本列表") :
                UiText.Text("发布于 {0}", v.ReleaseTime.ToLocalTime().ToString("yyyy-MM-dd")) +
                (v.IsUnlisted ? UiText.Get("（UVMC 特供下载）") : ""),
            v.Id,
            "gamecore",
            0,
            null,
            null,
            null,
            [label]);
    }

    private void RebuildGameVersionGroups(ImmutableArray<GameVersionManifestItem> manifest)
    {
        var ordered = manifest.DistinctBy(v => v.Id, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(v => v.ReleaseTime).ToArray();
        _versionIndex = new ResourceSearchItem[ordered.Length];
        var index = 0;
        var releases = new List<ResourceSearchItem>();
        var snapshots = new List<ResourceSearchItem>();
        var olds = new List<ResourceSearchItem>();
        var aprilFools = new List<ResourceSearchItem>();

        GameVersionManifestItem? latestRelease = null;
        GameVersionManifestItem? latestSnapshot = null;

        foreach (var v in ordered)
        {
            var item = _versionIndex[index++] = ToGameCoreItem(v);
            if (GameVersionClassifier.IsAprilFools(v)) aprilFools.Add(item);
            else if (GameVersionClassifier.IsOldVersion(v)) olds.Add(item);
            else if (v.IsPreview)
            {
                if (!v.IsUnlisted) latestSnapshot ??= v;
                snapshots.Add(item);
            }
            else
            {
                latestRelease ??= v;
                releases.Add(item);
            }
        }

        GameVersionGroups.Clear();

        var latestList = new List<ResourceSearchItem>();
        if (latestRelease is not null) latestList.Add(ToGameCoreItem(latestRelease, "最新正式版"));
        if (latestSnapshot is not null && (latestRelease is null || latestSnapshot.ReleaseTime > latestRelease.ReleaseTime))
            latestList.Add(ToGameCoreItem(latestSnapshot, "最新快照版"));
        if (latestList.Count > 0)
            GameVersionGroups.Add(new("latest", "最新版本", "最新发布的正式版与预览版", isExpanded: true, latestList));

        if (releases.Count > 0)
            GameVersionGroups.Add(new("release", "正式版", "稳定可玩的主线版本", isExpanded: true, releases));

        if (snapshots.Count > 0)
            GameVersionGroups.Add(new("snapshot", "预览版 / 快照版", "每周快照与预发布版本", isExpanded: false, snapshots));

        if (olds.Count > 0)
            GameVersionGroups.Add(new("old", "远古版", "早期 Beta / Alpha 历史版本", isExpanded: false, olds));

        if (aprilFools.Count > 0)
            GameVersionGroups.Add(new("april", "愚人节版", "官方特别娱乐版本", isExpanded: false, aprilFools));
    }

    private void ApplyGameVersionSearchFilter()
    {
        var keyword = GameVersionSearchKeyword.Trim();
        FilteredGameVersions = keyword.Length == 0 ? [] : MatchGameVersions(_versionIndex, keyword);
    }

    internal static ResourceSearchItem[] MatchGameVersions(IEnumerable<ResourceSearchItem> versions, string keyword)
    {
        // Keep release order within each group. Exact IDs must precede lookalikes
        // such as 1.21.10 and 1.21.11 when searching for 1.21.1.
        var term = keyword.Trim();
        return versions.Where(item => item.Id.Contains(term, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => VersionMatchRank(item.Id, term)).ToArray();
    }

    private static int VersionMatchRank(string id, string term)
    {
        if (id.Equals(term, StringComparison.OrdinalIgnoreCase)) return 0;
        if (!id.StartsWith(term, StringComparison.OrdinalIgnoreCase)) return 3;
        return id.Length > term.Length && id[term.Length] is '-' or '.' or '_' ? 1 : 2;
    }

    // ==================== PCL 1:1 Loader Slot Matrix Builder ====================
    internal static List<GameInstallLoaderSlot> CreatePclLoaderSlotsForMcVersion(
        string mcVersion,
        IReadOnlyDictionary<LoaderType, string>? installedMap = null)
    {
        var slots = new List<GameInstallLoaderSlot>();

        // Exact PCLCE PageDownloadInstall / PageInstanceInstall component order:
        // Forge → Cleanroom → NeoForge → Fabric → Fabric API → Legacy Fabric → Legacy Fabric API → Quilt → OptiFine → OptiFabric → LiteLoader → LabyMod
        if (MinecraftVersionHelper.IsStandardReleaseOrPreFormat(mcVersion)
            && MinecraftVersionHelper.IsAtLeast(mcVersion, "1.1", snapshotDefault: false))
        {
            slots.Add(new(LoaderType.Forge, "Forge", "经典模组加载器（可搭配 OptiFine / LiteLoader）", isPrimaryModLoader: true)
            {
                InstalledVersion = installedMap?.GetValueOrDefault(LoaderType.Forge),
                IsLoaded = !MinecraftVersionHelper.IsAtLeast(mcVersion, "1.5.2", snapshotDefault: false)
            });
        }

        if (string.Equals(mcVersion, "1.12.2", StringComparison.OrdinalIgnoreCase))
        {
            slots.Add(new(LoaderType.Cleanroom, "Cleanroom", "面向 1.12.2 的现代 Forge 分支，0.5 及以上需要 Java 25", isPrimaryModLoader: true)
            {
                InstalledVersion = installedMap?.GetValueOrDefault(LoaderType.Cleanroom)
            });
        }

        if (MinecraftVersionHelper.IsAtLeast(mcVersion, "1.20.1", snapshotDefault: false))
        {
            slots.Add(new(LoaderType.NeoForge, "NeoForge", "适用于 1.20.1+ 与 26.x 的主流模组加载器", isPrimaryModLoader: true)
            {
                InstalledVersion = installedMap?.GetValueOrDefault(LoaderType.NeoForge)
            });
        }

        if (MinecraftVersionHelper.IsAtLeast(mcVersion, "1.14", snapshotDefault: false))
        {
            slots.Add(new(LoaderType.Fabric, "Fabric", "轻量现代模组加载器（高频更新，支持快照）", isPrimaryModLoader: true)
            {
                InstalledVersion = installedMap?.GetValueOrDefault(LoaderType.Fabric)
            });
            slots.Add(new(LoaderType.Fabric, "Fabric API", "绝大多数 Fabric 模组必需的前置 API（自动装入 mods/）", isPrimaryModLoader: false, companionKind: "fabric-api")
            {
                IsVisible = false
            });
        }

        if (MinecraftVersionHelper.IsLegacyFabricSupportedRange(mcVersion))
        {
            slots.Add(new(LoaderType.LegacyFabric, "Legacy Fabric", "适用于 1.3 ~ 1.13.2 旧版客户端的 Fabric 加载器", isPrimaryModLoader: true)
            {
                InstalledVersion = installedMap?.GetValueOrDefault(LoaderType.LegacyFabric)
            });
            slots.Add(new(LoaderType.LegacyFabric, "Legacy Fabric API", "Legacy Fabric 常用前置 API（自动装入 mods/）", isPrimaryModLoader: false, companionKind: "legacy-fabric-api")
            {
                IsVisible = false
            });
        }

        if (MinecraftVersionHelper.IsAtLeast(mcVersion, "1.14", snapshotDefault: false))
        {
            slots.Add(new(LoaderType.Quilt, "Quilt", "兼容多数 Fabric 模组的分支加载器", isPrimaryModLoader: true)
            {
                InstalledVersion = installedMap?.GetValueOrDefault(LoaderType.Quilt)
            });
        }

        if (MinecraftVersionHelper.IsAtLeast(mcVersion, "1.7.2", snapshotDefault: false))
        {
            slots.Add(new(LoaderType.OptiFine, "OptiFine", "高清修复与光影支持（可单独安装，或搭配兼容版本的 Forge / Fabric）", isPrimaryModLoader: false)
            {
                InstalledVersion = installedMap?.GetValueOrDefault(LoaderType.OptiFine)
            });
            if (MinecraftVersionHelper.IsAtLeast(mcVersion, "1.14", snapshotDefault: false)
                && !MinecraftVersionHelper.IsAtLeast(mcVersion, "1.20.5", snapshotDefault: true))
            {
                slots.Add(new(LoaderType.Fabric, "OptiFabric", "在 Fabric 环境下加载 OptiFine 所需的桥接模组（自动装入 mods/）", isPrimaryModLoader: false, companionKind: "optifabric")
                {
                    IsVisible = false
                });
            }
        }

        if (MinecraftVersionHelper.IsLiteLoaderSupportedRange(mcVersion))
        {
            slots.Add(new(LoaderType.LiteLoader, "LiteLoader", "适用于 1.5.2 ~ 1.12.2 的轻量客户端加载器（可与 Forge / OptiFine 共存）", isPrimaryModLoader: false)
            {
                InstalledVersion = installedMap?.GetValueOrDefault(LoaderType.LiteLoader)
            });
        }

        if (MinecraftVersionHelper.IsStandardReleaseOrPreFormat(mcVersion)
            && MinecraftVersionHelper.IsAtLeast(mcVersion, "1.8.9", snapshotDefault: false))
            slots.Add(new(LoaderType.LabyMod, "LabyMod", "独立客户端，启动需要 Microsoft 游戏账户", isPrimaryModLoader: true)
            {
                InstalledVersion = installedMap?.GetValueOrDefault(LoaderType.LabyMod)
            });
        return slots;
    }

    // ==================== PCL 1:1 Parallel Loader Pre-fetch & Multi-Component Install ====================
    private void ValidateGameInstallInstanceName()
    {
        var name = GameInstallInstanceName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name))
        {
            GameInstallNameError = "请输入版本名称。";
            return;
        }
        try
        {
            VersionProfile.RequireName(name);
            var root = GlobalSettings.Download.DefaultMinecraftDirectory;
            if (!string.IsNullOrWhiteSpace(root))
            {
                var path = Path.GetFullPath(Path.Combine(root, "versions", name));
                LaunchCompatibility.ValidatePath(path);
                if (GameInstallWorkspace.IsReserved(path))
                {
                    GameInstallNameError = UiText.Text("版本「{0}」正在安装或修改，请稍后重试。", name);
                    return;
                }
                if (Directory.Exists(path) || File.Exists(path) || _instanceCache.Any(instance =>
                        string.Equals(Path.TrimEndingDirectorySeparator(instance.Directory), path, StringComparison.OrdinalIgnoreCase)))
                {
                    GameInstallNameError = UiText.Text("版本「{0}」已存在于当前游戏目录，请修改名称。", name);
                    return;
                }
            }
            GameInstallNameError = "";
        }
        catch (InvalidDataException ex) { GameInstallNameError = ex.Message; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            GameInstallNameError = "版本路径无效，请检查游戏目录与版本名称。";
        }
    }

    [RelayCommand]
    private void EnterGameInstallPage(ResourceSearchItem? item)
    {
        if (item is null || !item.Loader.Equals("gamecore", StringComparison.OrdinalIgnoreCase)) return;
        _loaderVersionsCts?.Cancel();
        _loaderVersionsCts?.Dispose();
        _loaderVersionsCts = new CancellationTokenSource();
        var ct = _loaderVersionsCts.Token;

        IsInstallIsolationWarningVisible = false;
        _gameInstallSourceItem = item;
        GameInstallTargetVersion = item.MinecraftVersion;
        GameInstallTargetReleaseDate = item.Description;
        _isGameInstallNameUserEdited = false;
        SetGameInstallInstanceNameAuto(item.MinecraftVersion);

        GameInstallLoaders.Clear();
        foreach (var slot in CreatePclLoaderSlotsForMcVersion(item.MinecraftVersion))
            GameInstallLoaders.Add(slot);

        UpdateLoaderCollectionCompatibility(GameInstallLoaders, item.MinecraftVersion);
        UpdateGameInstallHints();
        ValidateGameInstallInstanceName();
        IsGameInstallPageOpen = true;
        OnPropertyChanged(nameof(CanStartGameInstall));
        OnPropertyChanged(nameof(GameInstallSelectionSummary));

        _ = LoadInstallEstimateAsync(item.MinecraftVersion, false, ct);
        _ = PrefetchLoaderCollectionAsync(GameInstallLoaders, item.MinecraftVersion, forceRefresh: false, isExistingInstance: false, ct);
    }

    [RelayCommand]
    private Task RefreshGameInstallLoadersAsync()
    {
        if (!IsGameInstallPageOpen || string.IsNullOrWhiteSpace(GameInstallTargetVersion)) return Task.CompletedTask;
        _loaderVersionsCts?.Cancel();
        _loaderVersionsCts?.Dispose();
        _loaderVersionsCts = new CancellationTokenSource();
        _ = LoadInstallEstimateAsync(GameInstallTargetVersion, false, _loaderVersionsCts.Token);
        return PrefetchLoaderCollectionAsync(GameInstallLoaders, GameInstallTargetVersion, forceRefresh: true, isExistingInstance: false, _loaderVersionsCts.Token);
    }

    private async Task PrefetchLoaderCollectionAsync(
        ObservableCollection<GameInstallLoaderSlot> collection,
        string mcVersion,
        bool forceRefresh,
        bool isExistingInstance,
        CancellationToken ct)
    {
        var slots = collection.Where(slot =>
            (slot.Type != LoaderType.Forge || MinecraftVersionHelper.IsAtLeast(mcVersion, "1.5.2", snapshotDefault: false))
            && !(slot.IsOptiFabric && NeedsOptiFabricOrigins(mcVersion))).ToArray();
        await Task.WhenAll(slots.Select(slot =>
            LoadSingleInstallSlotAsync(collection, slot, mcVersion, forceRefresh, isExistingInstance, ct)));
    }

    private async Task LoadSingleInstallSlotAsync(
        ObservableCollection<GameInstallLoaderSlot> ownerCollection,
        GameInstallLoaderSlot slot,
        string mcVersion,
        bool forceRefresh,
        bool isExistingInstance,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        var revision = slot.BeginRequest();
        if (slot.IsCompanionMod && slot.IsVisible)
            NotifyInstallSelection(ownerCollection, mcVersion, isExistingInstance);

        try
        {
            var options = slot.IsCompanionMod
                ? await _content.GetCompanionModVersionsAsync(slot.CompanionKind!, mcVersion, forceRefresh, ct)
                : await _content.GetDetailedLoaderVersionsAsync(slot.Type, mcVersion, forceRefresh, ct);

            if (ct.IsCancellationRequested || !slot.IsCurrentRequest(revision) || !ownerCollection.Contains(slot)) return;
            slot.SetLoadedOptions(options);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            if (!slot.IsCurrentRequest(revision) || !ownerCollection.Contains(slot)) return;
            slot.IsLoaded = true;
            slot.HasFailed = true;
        }
        catch (Exception) when (ct.IsCancellationRequested) { return; }
        finally
        {
            if (slot.IsCurrentRequest(revision)) slot.IsLoading = false;
        }

        TryAutoSelectCompanionMods(ownerCollection, mcVersion);
        NotifyInstallSelection(ownerCollection, mcVersion, isExistingInstance);
    }

    private static bool WaitingForCompanions(IEnumerable<GameInstallLoaderSlot> slots) =>
        slots.Any(s => s.IsVisible && s.IsCompanionMod && !s.IsBlocked && !s.AutoSelectedOnce && !s.HasSelection
            && (!s.IsLoaded || s.IsLoading)
            && slots.Any(parent => !parent.IsCompanionMod && parent.HasSelection &&
                (parent.Type == s.Type || s.IsOptiFabric && parent.Type == LoaderType.OptiFine)));

    private void NotifyInstallSelection(ObservableCollection<GameInstallLoaderSlot> slots,
        string mcVersion, bool isExistingInstance)
    {
        if (isExistingInstance)
        {
            NotifyInstanceInstallSelection(mcVersion);
        }
        else
        {
            UpdateLoaderCollectionCompatibility(slots, mcVersion);
            UpdateGameInstallHints();
            OnPropertyChanged(nameof(CanStartGameInstall));
            OnPropertyChanged(nameof(GameInstallSelectionSummary));
        }
    }

    [RelayCommand]
    private void ExitGameInstallPage()
    {
        _loaderVersionsCts?.Cancel();
        _loaderVersionsCts?.Dispose();
        _loaderVersionsCts = null;
        _gameInstallSourceItem = null;
        IsInstallIsolationWarningVisible = false;
        IsGameInstallPageOpen = false;
        GameInstallLoaders.Clear();
        OnPropertyChanged(nameof(CanStartGameInstall));
    }

    [RelayCommand]
    private async Task ToggleGameInstallLoaderAsync(GameInstallLoaderSlot? slot)
    {
        if (!IsGameInstallPageOpen || slot is not { IsVisible: true, CanInteract: true }
            || !GameInstallLoaders.Contains(slot) || string.IsNullOrWhiteSpace(GameInstallTargetVersion)) return;

        if (slot.HasFailed)
        {
            foreach (var other in GameInstallLoaders)
                if (!ReferenceEquals(other, slot)) other.IsExpanded = false;
            slot.IsExpanded = true;
            _loaderVersionsCts ??= new CancellationTokenSource();
            await LoadSingleInstallSlotAsync(GameInstallLoaders, slot, GameInstallTargetVersion, forceRefresh: true, isExistingInstance: false, _loaderVersionsCts.Token);
            return;
        }

        if (slot.IsLoaded && !slot.IsLoading && slot.TotalRawCount == 0) return;

        var nextExpanded = !slot.IsExpanded;
        foreach (var other in GameInstallLoaders)
            if (!ReferenceEquals(other, slot)) other.IsExpanded = false;
        slot.IsExpanded = nextExpanded;

        if (nextExpanded && !slot.IsLoaded && !slot.IsLoading)
        {
            _loaderVersionsCts ??= new CancellationTokenSource();
            await LoadSingleInstallSlotAsync(GameInstallLoaders, slot, GameInstallTargetVersion, forceRefresh: false, isExistingInstance: false, _loaderVersionsCts.Token);
        }
    }

    [RelayCommand]
    private void QuickSelectGameInstallRecommended(GameInstallLoaderSlot? slot)
    {
        if (slot?.RecommendedChoice is { } rec)
            SelectGameInstallLoaderVersion(rec);
    }

    [RelayCommand]
    private void SelectGameInstallLoaderVersion(GameInstallLoaderVersionChoice? choice)
    {
        if (!IsGameInstallPageOpen || choice is null || !GameInstallLoaders.Contains(choice.Slot) || !choice.Slot.CanChoose(choice)) return;
        IsInstallIsolationWarningVisible = false;
        ApplySlotSelection(GameInstallLoaders, choice.Slot, choice.Option, GameInstallTargetVersion);
        UpdateGameInstallAutoName();
        UpdateGameInstallHints();
        OnPropertyChanged(nameof(CanStartGameInstall));
        OnPropertyChanged(nameof(GameInstallSelectionSummary));
    }

    [RelayCommand]
    private void ClearGameInstallLoader(GameInstallLoaderSlot? slot)
    {
        if (!IsGameInstallPageOpen || slot is null || !GameInstallLoaders.Contains(slot)) return;
        IsInstallIsolationWarningVisible = false;
        ClearSlotSelection(GameInstallLoaders, slot, GameInstallTargetVersion);
        UpdateGameInstallAutoName();
        UpdateGameInstallHints();
        OnPropertyChanged(nameof(CanStartGameInstall));
        OnPropertyChanged(nameof(GameInstallSelectionSummary));
    }

    private void ApplySlotSelection(
        ObservableCollection<GameInstallLoaderSlot> collection,
        GameInstallLoaderSlot slot,
        LoaderVersionOption option,
        string mcVersion)
    {
        if (slot.IsCompanionMod)
        {
            slot.AutoSelectedOnce = true;
            slot.SelectOption(option);
            slot.IsExpanded = false;
            UpdateLoaderCollectionCompatibility(collection, mcVersion);
            return;
        }

        // PCLCE 1:1 Coexistence Rules:
        // 1. Primary mod loaders (Forge / Cleanroom / NeoForge / Fabric / LegacyFabric / Quilt) are mutually exclusive.
        // 2. OptiFine can run with compatible Forge, (Legacy) Fabric with the matching bridge, and LiteLoader.
        // 3. LiteLoader coexists with Vanilla, Forge, Fabric, and OptiFine (incompatible with Cleanroom / LegacyFabric).
        if (slot.IsPrimaryModLoader)
        {
            foreach (var other in collection)
            {
                if (ReferenceEquals(other, slot)) continue;
                if (other.IsPrimaryModLoader)
                    other.SelectOption(null);

                if (other.IsFabricApi && slot.Type != LoaderType.Fabric)
                {
                    other.SelectOption(null);
                    other.AutoSelectedOnce = false;
                }
                if (other.IsLegacyFabricApi && slot.Type != LoaderType.LegacyFabric)
                {
                    other.SelectOption(null);
                    other.AutoSelectedOnce = false;
                }
                if (other.IsOptiFabric && slot.Type != LoaderType.Fabric)
                {
                    other.SelectOption(null);
                    other.AutoSelectedOnce = false;
                }

                if (other.Type == LoaderType.OptiFine && !other.IsCompanionMod)
                {
                    var canKeepOpti = slot.Type == LoaderType.Forge
                        ? !IsForge113To1143(mcVersion)
                          && (other.SelectedOption is null
                              || MinecraftVersionHelper.IsOptiFineCompatibleWithForge(other.SelectedOption.RequiredForgeVersion, other.SelectedOption.HasForgeMetadata, option.Version))
                        : slot.Type == LoaderType.LegacyFabric || slot.Type == LoaderType.Fabric
                          && !MinecraftVersionHelper.IsAtLeast(mcVersion, "1.20.5", snapshotDefault: true);
                    if (!canKeepOpti)
                        other.SelectOption(null);
                }

                if (other.Type == LoaderType.LiteLoader && slot.Type is LoaderType.Cleanroom or LoaderType.LegacyFabric or LoaderType.LabyMod)
                    other.SelectOption(null);
            }
        }
        else if (slot.Type == LoaderType.OptiFine)
        {
            foreach (var other in collection)
            {
                if (ReferenceEquals(other, slot) || !other.HasSelection) continue;
                if (other.IsPrimaryModLoader)
                {
                    var compatible = other.Type == LoaderType.Forge
                        ? !IsForge113To1143(mcVersion)
                          && MinecraftVersionHelper.IsOptiFineCompatibleWithForge(option.RequiredForgeVersion, option.HasForgeMetadata, other.SelectedVersion)
                        : other.Type == LoaderType.LegacyFabric || other.Type == LoaderType.Fabric
                          && !MinecraftVersionHelper.IsAtLeast(mcVersion, "1.20.5", snapshotDefault: true);
                    if (!compatible)
                        other.SelectOption(null);
                }
            }
        }
        else if (slot.Type == LoaderType.LiteLoader)
        {
            foreach (var other in collection)
            {
                if (other.IsPrimaryModLoader && other.Type is LoaderType.Cleanroom or LoaderType.LegacyFabric or LoaderType.LabyMod)
                    other.SelectOption(null);
            }
        }

        slot.SelectOption(option);
        slot.IsExpanded = false;

        TryAutoSelectCompanionMods(collection, mcVersion);
        UpdateLoaderCollectionCompatibility(collection, mcVersion);
    }

    private void ClearSlotSelection(
        ObservableCollection<GameInstallLoaderSlot> collection,
        GameInstallLoaderSlot slot,
        string mcVersion)
    {
        slot.SelectOption(null);
        if (slot.IsCompanionMod) slot.AutoSelectedOnce = true;
        if (slot.Type == LoaderType.Fabric && !slot.IsCompanionMod)
        {
            foreach (var c in collection.Where(s => s.IsFabricApi || s.IsOptiFabric))
            {
                c.SelectOption(null);
                c.AutoSelectedOnce = false;
            }
        }
        else if (slot.Type == LoaderType.LegacyFabric && !slot.IsCompanionMod)
        {
            foreach (var c in collection.Where(s => s.IsLegacyFabricApi))
            {
                c.SelectOption(null);
                c.AutoSelectedOnce = false;
            }
        }
        else if (slot.Type == LoaderType.OptiFine && !slot.IsCompanionMod)
        {
            foreach (var c in collection.Where(s => s.IsOptiFabric))
            {
                c.SelectOption(null);
                c.AutoSelectedOnce = false;
            }
        }

        UpdateLoaderCollectionCompatibility(collection, mcVersion);
    }

    private static void TryAutoSelectCompanionMods(ObservableCollection<GameInstallLoaderSlot> collection, string mcVersion)
    {
        var fabricSelected = collection.Any(s => !s.IsCompanionMod && s.Type == LoaderType.Fabric && s.HasSelection);
        var legacyFabricSelected = collection.Any(s => !s.IsCompanionMod && s.Type == LoaderType.LegacyFabric && s.HasSelection);
        var optiFineSelected = collection.Any(s => !s.IsCompanionMod && s.Type == LoaderType.OptiFine && s.HasSelection);

        foreach (var companion in collection)
        {
            if (!companion.IsCompanionMod || companion.AutoSelectedOnce || companion.HasSelection
                || !companion.IsLoaded || companion.HasFailed || companion.IsLoading) continue;
            var shouldSelect = companion.IsFabricApi && fabricSelected
                || companion.IsLegacyFabricApi && legacyFabricSelected
                || companion.IsOptiFabric && optiFineSelected && fabricSelected
                    && !NeedsOptiFabricOrigins(mcVersion)
                    && !MinecraftVersionHelper.IsAtLeast(mcVersion, "1.20.5", snapshotDefault: true);
            if (!shouldSelect || companion.RecommendedChoice is not { } recommended) continue;
            companion.AutoSelectedOnce = true;
            companion.SelectOption(recommended.Option);
        }
    }

    private static bool NeedsOptiFabricOrigins(string version) =>
        MinecraftVersionHelper.TryParseReleaseNumbers(version, out var major, out var minor, out _)
        && major == 1 && minor is 14 or 15;

    private static bool IsForge113To1143(string mcVersion) =>
        MinecraftVersionHelper.TryParseReleaseNumbers(mcVersion, out _, out _, out _)
        && MinecraftVersionHelper.CompareRelease(mcVersion, "1.13") >= 0
        && MinecraftVersionHelper.CompareRelease(mcVersion, "1.14.3") <= 0;

    private static void UpdateLoaderCollectionCompatibility(
        ObservableCollection<GameInstallLoaderSlot> collection, string mcVersion)
    {
        var primary = collection.FirstOrDefault(s => s.IsPrimaryModLoader && s.HasSelection);
        var optiFineSlot = collection.FirstOrDefault(s => !s.IsCompanionMod && s.Type == LoaderType.OptiFine);
        var hasOptiFine = optiFineSlot?.HasSelection == true;
        var hasLiteLoader = collection.Any(s => !s.IsCompanionMod && s.Type == LoaderType.LiteLoader && s.HasSelection);
        var selectedForgeVer = primary?.Type == LoaderType.Forge ? primary.SelectedVersion : null;
        var selectedOptiFineOpt = optiFineSlot?.SelectedOption;

        // Cross-filter Forge <-> OptiFine before evaluating conflicts!
        foreach (var s in collection)
        {
            if (!s.IsCompanionMod && (s.Type == LoaderType.Forge || s.Type == LoaderType.OptiFine))
                s.ApplyCrossLoaderFilter(selectedForgeVer, selectedOptiFineOpt);
        }

        var is1205Plus = MinecraftVersionHelper.IsAtLeast(mcVersion, "1.20.5", snapshotDefault: true);
        var isForge113Range = IsForge113To1143(mcVersion);

        foreach (var slot in collection)
        {
            if (slot.IsFabricApi)
            {
                slot.IsVisible = primary?.Type == LoaderType.Fabric;
                slot.ConflictReason = null;
                if (!slot.IsVisible) slot.IsExpanded = false;
                continue;
            }
            if (slot.IsLegacyFabricApi)
            {
                slot.IsVisible = primary?.Type == LoaderType.LegacyFabric;
                slot.ConflictReason = null;
                if (!slot.IsVisible) slot.IsExpanded = false;
                continue;
            }
            if (slot.IsOptiFabric)
            {
                slot.IsVisible = primary?.Type == LoaderType.Fabric && hasOptiFine && !is1205Plus;
                slot.ConflictReason = NeedsOptiFabricOrigins(mcVersion) ? "请使用 OptiFabric Origins" : null;
                if (!slot.IsVisible) slot.IsExpanded = false;
                continue;
            }

            // Primary mod loaders
            if (slot.IsPrimaryModLoader)
            {
                if (primary is not null && !ReferenceEquals(slot, primary))
                {
                    slot.ConflictReason = $"与 {primary.DisplayName} 不兼容";
                    slot.IsExpanded = false;
                    continue;
                }
                if (hasOptiFine)
                {
                    if (slot.Type is LoaderType.NeoForge or LoaderType.Cleanroom or LoaderType.LabyMod or LoaderType.Quilt)
                    {
                        slot.ConflictReason = "与 OptiFine 不兼容";
                        slot.IsExpanded = false;
                        continue;
                    }
                    if (slot.Type == LoaderType.Fabric && is1205Plus)
                    {
                        slot.ConflictReason = "1.20.5+ 暂无 OptiFabric，与 OptiFine 不兼容";
                        slot.IsExpanded = false;
                        continue;
                    }
                    if (slot.Type == LoaderType.Forge)
                    {
                        if (isForge113Range)
                        {
                            slot.ConflictReason = "1.13 ~ 1.14.3 的 Forge 与 OptiFine 不兼容";
                            slot.IsExpanded = false;
                            continue;
                        }
                        if (selectedOptiFineOpt is not null && slot is { IsLoaded: true, IsLoading: false, HasFailed: false, TotalRawCount: > 0, CompatibleCount: 0 })
                        {
                            slot.ConflictReason = "没有与所选 OptiFine 兼容的 Forge 版本";
                            slot.IsExpanded = false;
                            continue;
                        }
                        if (selectedOptiFineOpt is { HasForgeMetadata: true, RequiredForgeVersion: null })
                        {
                            slot.ConflictReason = "当前所选 OptiFine 标记为不兼容 Forge";
                            slot.IsExpanded = false;
                            continue;
                        }
                    }
                }
                if (hasLiteLoader && slot.Type is LoaderType.Cleanroom or LoaderType.LegacyFabric or LoaderType.LabyMod)
                {
                    slot.ConflictReason = "与 LiteLoader 不兼容";
                    slot.IsExpanded = false;
                    continue;
                }
                slot.ConflictReason = null;
                continue;
            }

            // OptiFine
            if (slot.Type == LoaderType.OptiFine)
            {
                if (primary is not null)
                {
                    if (primary.Type is LoaderType.NeoForge or LoaderType.Cleanroom or LoaderType.LabyMod or LoaderType.Quilt)
                    {
                        slot.ConflictReason = $"与 {primary.DisplayName} 不兼容";
                        slot.IsExpanded = false;
                        continue;
                    }
                    if (primary.Type == LoaderType.Fabric && is1205Plus)
                    {
                        slot.ConflictReason = "1.20.5+ 暂无 OptiFabric，与 Fabric 不兼容";
                        slot.IsExpanded = false;
                        continue;
                    }
                    if (primary.Type == LoaderType.Forge)
                    {
                        if (isForge113Range)
                        {
                            slot.ConflictReason = "1.13 ~ 1.14.3 的 Forge 与 OptiFine 不兼容";
                            slot.IsExpanded = false;
                            continue;
                        }
                        if (slot is { IsLoaded: true, IsLoading: false, HasFailed: false, TotalRawCount: > 0, CompatibleCount: 0 } && !string.IsNullOrWhiteSpace(selectedForgeVer))
                        {
                            slot.ConflictReason = $"与所选 Forge {selectedForgeVer} 不兼容（仅特定 Forge 版本可用）";
                            slot.IsExpanded = false;
                            continue;
                        }
                    }
                }
                slot.ConflictReason = null;
                continue;
            }

            // LiteLoader
            if (slot.Type == LoaderType.LiteLoader)
            {
                if (primary is not null && primary.Type is LoaderType.Cleanroom or LoaderType.LegacyFabric or LoaderType.LabyMod)
                {
                    slot.ConflictReason = $"与 {primary.DisplayName} 不兼容";
                    slot.IsExpanded = false;
                    continue;
                }
                slot.ConflictReason = null;
                continue;
            }

            slot.ConflictReason = null;
        }
    }

    private void SetGameInstallInstanceNameAuto(string value)
    {
        _updatingGameInstallNameInternally = true;
        try { GameInstallInstanceName = value; }
        finally { _updatingGameInstallNameInternally = false; }
        ValidateGameInstallInstanceName();
    }

    private void UpdateGameInstallAutoName()
    {
        if (_isGameInstallNameUserEdited || string.IsNullOrWhiteSpace(GameInstallTargetVersion)) return;
        var primary = GameInstallLoaders.FirstOrDefault(s => s.IsPrimaryModLoader && s.HasSelection);
        var lite = GameInstallLoaders.FirstOrDefault(s => !s.IsCompanionMod && s.Type == LoaderType.LiteLoader && s.HasSelection);
        var opti = GameInstallLoaders.FirstOrDefault(s => !s.IsCompanionMod && s.Type == LoaderType.OptiFine && s.HasSelection);

        // Exact PCLCE GetSelectName() naming pattern
        var name = GameInstallTargetVersion;
        if (primary is not null)
        {
            var tag = primary.Type == LoaderType.LegacyFabric ? "LegacyFabric" : primary.DisplayName;
            var ver = primary.Type switch
            {
                LoaderType.LegacyFabric => primary.SelectedVersion,
                LoaderType.Fabric => primary.SelectedVersion?.Replace("+build", "", StringComparison.OrdinalIgnoreCase),
                LoaderType.LabyMod => primary.SelectedDisplayVersion?.Split(' ')[0] +
                    (primary.SelectedOption?.Branch == "snapshot" ? "_Snapshot" : "_Production"),
                _ => (primary.SelectedDisplayVersion ?? primary.SelectedVersion ?? "").Split(' ')[0]
            };
            name += $"-{tag}_{ver}";
        }
        if (lite is not null)
            name += "-LiteLoader";
        if (opti is not null)
        {
            var optiVer = (opti.SelectedDisplayVersion ?? opti.SelectedVersion ?? "").Replace("HD U ", "").Replace('/', '_').Replace(' ', '_');
            name += $"-OptiFine_{optiVer}";
        }
        SetGameInstallInstanceNameAuto(name);
    }

    private void UpdateGameInstallHints()
    {
        OnPropertyChanged(nameof(GameInstallEstimate));
        var primary = GameInstallLoaders.FirstOrDefault(s => s.IsPrimaryModLoader && s.HasSelection);
        var api = GameInstallLoaders.FirstOrDefault(s => s.IsFabricApi && s.HasSelection);
        var legacyApi = GameInstallLoaders.FirstOrDefault(s => s.IsLegacyFabricApi && s.HasSelection);
        var opti = GameInstallLoaders.FirstOrDefault(s => !s.IsCompanionMod && s.Type == LoaderType.OptiFine && s.HasSelection);
        var optiFabric = GameInstallLoaders.FirstOrDefault(s => s.IsOptiFabric && s.HasSelection);

        if (WaitingForCompanions(GameInstallLoaders))
            GameInstallHintText = "正在获取配套模组版本，完成后将自动选择推荐版本。";
        else if (primary?.Type == LoaderType.LegacyFabric && opti is not null)
            GameInstallHintText = "安装后请在模组下载中搜索并安装 LegacyOptiFabric，否则 OptiFine 无法加载。";
        else if (primary?.Type == LoaderType.Fabric && opti is not null && NeedsOptiFabricOrigins(GameInstallTargetVersion))
            GameInstallHintText = "安装后请在模组下载中搜索并安装 OptiFabric Origins，否则 OptiFine 无法加载。";
        else if (GameInstallLoaders.FirstOrDefault(s => s.IsVisible && s.IsCompanionMod && s.HasFailed && !s.HasSelection) is { } failed)
            GameInstallHintText = $"未能获取 {failed.DisplayName}，可以点击重试或不含该模组继续安装。";
        else if (primary?.Type == LoaderType.Fabric && opti is not null && optiFabric is null)
            GameInstallHintText = "Fabric 与 OptiFine 同时安装时需要 OptiFabric，否则 OptiFine 无法加载。";
        else if (primary?.Type == LoaderType.Fabric && api is null)
            GameInstallHintText = "提示：大多数 Fabric 模组需要 Fabric API，建议在下方「Fabric API」卡片中选择对应版本一并安装。";
        else if (primary?.Type == LoaderType.LegacyFabric && legacyApi is null)
            GameInstallHintText = "提示：建议同时勾选「Legacy Fabric API」以兼容大部分旧版 Fabric 模组。";
        else if (primary?.Type == LoaderType.Forge && opti is not null)
            GameInstallHintText = "已组合 Forge + OptiFine，安装时会将 OptiFine 自动作为模组写入该实例 mods/ 目录。";
        else if (primary?.Type == LoaderType.Cleanroom)
            GameInstallHintText = "Cleanroom 0.5 及以上需要 Java 25，早期版本需要 Java 21。";
        else if (primary?.Type == LoaderType.LabyMod)
            GameInstallHintText = "启动 LabyMod 需要 Microsoft 游戏账户和 Java 21 或更高版本。";
        else if (opti is not null && primary is not null && MinecraftVersionHelper.IsAtLeast(GameInstallTargetVersion, "1.16", snapshotDefault: true))
            GameInstallHintText = "提示：在 1.16+ 模组环境下，OptiFine 与部分现代模组可能存在渲染冲突；若遇兼容问题可改用 Sodium / Embeddium + Iris / Oculus。";
        else
            GameInstallHintText = "";
    }

    [RelayCommand]
    private Task StartGameInstallFromSubpageAsync() =>
        IsInstallIsolationWarningVisible ? Task.CompletedTask : SubmitGameInstallAsync(false);

    [RelayCommand]
    private void CancelInstallWithoutIsolation() => IsInstallIsolationWarningVisible = false;

    [RelayCommand]
    private Task ConfirmInstallWithoutIsolationAsync()
    {
        if (!IsInstallIsolationWarningVisible) return Task.CompletedTask;
        IsInstallIsolationWarningVisible = false;
        return SubmitGameInstallAsync(true);
    }

    private async Task SubmitGameInstallAsync(bool confirmed)
    {
        if (!IsGameInstallPageOpen || _gameInstallSourceItem is not { } source || IsEnqueueingResource
            || WaitingForCompanions(GameInstallLoaders)) return;
        ValidateGameInstallInstanceName();
        if (HasGameInstallNameError)
        {
            ShowToast(GameInstallNameError, isError: true);
            return;
        }
        var customName = GameInstallInstanceName.Trim();


        var primary = GameInstallLoaders.FirstOrDefault(s => s.IsPrimaryModLoader && s.HasSelection);
        var lite = GameInstallLoaders.FirstOrDefault(s => !s.IsCompanionMod && s.Type == LoaderType.LiteLoader && s.HasSelection);
        var opti = GameInstallLoaders.FirstOrDefault(s => !s.IsCompanionMod && s.Type == LoaderType.OptiFine && s.HasSelection);

        var mainSlot = primary ?? lite ?? opti;
        var mainLoaderType = mainSlot?.Type ?? LoaderType.Vanilla;
        var mainLoaderVer = mainSlot?.SelectedVersion;

        var secondary = primary is not null ? lite : null;
        var optiAsMod = mainSlot != opti ? opti?.SelectedVersion : null;

        var companions = GameInstallLoaders
            .Where(s => s.IsCompanionMod && s.IsVisible && s.HasSelection && s.SelectedOption is { DownloadUrl.Length: > 0, FileName.Length: > 0 })
            .Select(s => new CompanionModDownload(s.DisplayName, s.SelectedOption!.DownloadUrl!, s.SelectedOption!.FileName!,
                s.SelectedOption.DownloadSha1, s.SelectedOption.DownloadSize))
            .ToList();

        var fabricApiOpt = GameInstallLoaders.FirstOrDefault(s => s.IsFabricApi && s.HasSelection)?.SelectedOption;

        // Installing files in mods/ forces isolation during commit. Warn only
        // when the new loader would really share its game directory.
        if (!confirmed && primary is not null && mainLoaderType != LoaderType.LabyMod
            && companions.Count == 0 && optiAsMod is null)
        {
            var target = new GameInstance(Guid.Empty, customName, source.MinecraftVersion, "", null,
                false, null, TimeSpan.Zero, [new(mainLoaderType, mainLoaderVer!)]);
            if (!InstanceService.ResolveEffectiveIsolation(target, new VersionSetup(), GlobalSettings))
            {
                IsInstallIsolationWarningVisible = true;
                return;
            }
        }

        var item = source with
        {
            Title = customName,
            SelectedLoader = mainLoaderType.ToString(),
            SelectedLoaderVersion = mainLoaderVer,
            CustomInstanceName = customName,
            SecondaryLoader = secondary?.Type.ToString(),
            SecondaryLoaderVersion = secondary?.SelectedVersion,
            FabricApiDownloadUrl = fabricApiOpt?.DownloadUrl,
            FabricApiFileName = fabricApiOpt?.FileName,
            CompanionMods = companions.ToImmutableArray(),
            InstallOptiFineAsMod = optiAsMod is not null,
            AdditionalOptiFineVersion = optiAsMod
        };

        IsEnqueueingResource = true;
        try
        {
            await _downloads.EnqueueInstallAsync(item, SelectedInstance?.Id, _lifetime.Token);
            if (!IsGameInstallPageOpen || !ReferenceEquals(_gameInstallSourceItem, source)) return;
            ClearSubpages();
            DownloadCenterSection = "queue";
            NotifyPclNavigationState();
            ShowToast($"已开始下载并安装：{customName}");
        }
        catch (Exception ex)
        {
            ValidateGameInstallInstanceName();
            ShowToast($"创建安装任务失败：{ex.Message}", isError: true);
        }
        finally
        {
            IsEnqueueingResource = false;
        }
    }

    // ==================== PCL 1:1 Community Resource Pagination, Reset & Links ====================
    private ResourceSortOrder ResolveDownloadSortOrder() => DownloadSortFilter switch
    {
        "按相关性" => ResourceSortOrder.Relevance,
        "按下载量" => ResourceSortOrder.Downloads,
        "按收藏数" => ResourceSortOrder.Follows,
        "最新发布" => ResourceSortOrder.Newest,
        "最近更新" => ResourceSortOrder.Updated,
        _ => ResourceSortOrder.Default
    };


    [RelayCommand]
    private async Task PrevDownloadPageAsync()
    {
        if (!CanGoPrevDownloadPage) return;
        DownloadPageNumber--;
        await ExecuteSearchDownloadsAsync(forceRefresh: false);
    }

    [RelayCommand]
    private async Task NextDownloadPageAsync()
    {
        if (!CanGoNextDownloadPage) return;
        DownloadPageNumber++;
        await ExecuteSearchDownloadsAsync(forceRefresh: false);
    }


    public string? GetSelectedResourceWebUrl() => GetResourceWebUrl(SelectedResource);

    internal static string? GetResourceWebUrl(Nexo.Core.Contracts.Downloads.ResourceSearchItem? r)
    {
        if (r is null || !Nexo.Core.Download.ResourceProjectLink.ValidIdentifier(r.Id)) return null;
        if (string.Equals(r.Source, "Modrinth", StringComparison.OrdinalIgnoreCase))
            return $"https://modrinth.com/project/{r.Id}";
        if (string.Equals(r.Source, "CurseForge", StringComparison.OrdinalIgnoreCase) && r.TranslationKey is { } slug
            && Nexo.Core.Download.ResourceProjectLink.ValidIdentifier(slug))
        {
            var section = r.Loader.ToLowerInvariant() switch
            {
                "modpack" => "modpacks",
                "shader" => "shaders",
                "resourcepack" => "texture-packs",
                "datapack" => "data-packs",
                "world" => "worlds",
                _ => "mc-mods"
            };
            return $"https://www.curseforge.com/minecraft/{section}/{r.TranslationKey}";
        }
        return null;
    }

    [RelayCommand]
    private void OpenSelectedResourceMcMod()
    {
        if (SelectedResource is null) return;
        try
        {
            var url = Nexo.Core.Download.DownloadCenterService.ValidWikiUrl(SelectedResource.WikiUrl)
                ?? $"https://search.mcmod.cn/s?key={Uri.EscapeDataString(SelectedResource.Title)}";
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { }
    }

    internal async Task PreviewSelectedPackAsync(System.Windows.FrameworkElement owner)
    {
        if (!IsSelectedModpack || !CanInstallSelectedResource || SelectedResource is not { } project ||
            SelectedDownloadFile is not { } file) return;
        var pack = Nexo.Core.Download.ResourceDownloadPolicy.SelectFile(project, file, ResolveSelectedLoader(file));
        await ImportLocalModpackFromPathAsync(null, owner, pack);
    }

    public async Task<bool> ImportLocalModpackFromPathAsync(string? archivePath, System.Windows.FrameworkElement? owner = null,
        Nexo.Core.Contracts.Downloads.ResourceSearchItem? remote = null, bool showQueue = true)
    {
        if (string.IsNullOrWhiteSpace(archivePath) && remote is null) return false;
        try
        {
            if (owner is not null)
            {
                if (!owner.IsVisible || _lifetime.IsCancellationRequested) return false;
                var preview = new Nexo.Desktop.Views.PackPreviewPanel(_content, _downloads, _resourceHttp, archivePath, remote);
                if (!await preview.OpenAsync(owner) || preview.Result is not { } pack) return false;
                using (pack)
                    await _downloads.EnqueuePackPreviewAsync(pack, preview.InstanceName, _lifetime.Token);
            }
            else await _downloads.EnqueueModpackImportAsync(archivePath!, _lifetime.Token);
            if (showQueue)
            {
                ClearSubpages();
                DownloadCenterSection = "queue";
                ActivePage = "download";
                NotifyPclNavigationState();
            }
            ShowToast($"整合包「{remote?.DisplayTitle ?? Path.GetFileName(archivePath)}」已加入下载队列");
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast($"导入整合包失败：{ex.Message}", isError: true); }
        return false;
    }

    // ==================== PCL 1:1 Instance Context Actions, Note, Mod Utilities & Jar-in-Jar ====================
    [RelayCommand]
    private async Task LaunchSpecificInstanceAsync(GameInstance? instance)
    {
        if (instance is null) return;
        if (IsLaunching || IsOperationBusy || !Instances.Any(g => g.Id == instance.Id)) return;
        SelectedInstance = instance;
        if (SelectedGameSession.HasValue) { ShowToast("这个版本已在运行。"); return; }
        ClearSubpages();
        ActiveInstanceTab = "overview";
        await LaunchInstanceCoreAsync(null);
    }

    [RelayCommand]
    private void OpenSpecificInstanceTab(string? tabAndOrCurrent)
    {
        if (string.IsNullOrWhiteSpace(tabAndOrCurrent)) return;
        if (IsVersionSelectSubpage) OpenInstanceManagePage();
        ActiveInstanceTab = tabAndOrCurrent;
    }

    [RelayCommand]
    private Task ToggleFavoriteSpecificInstanceAsync(GameInstance? instance) => ChangeFavoriteAsync(instance);

    [RelayCommand]
    private async Task OpenSpecificInstanceFolderAsync(GameInstance? instance)
    {
        if (instance is null) return;
        await _instances.OpenDirectoryAsync(instance.Id);
    }

    [RelayCommand]
    private async Task DuplicateSpecificInstanceAsync(GameInstance? instance)
    {
        if (instance is null) return;
        SelectedInstance = instance;
        await DuplicateSelectedInstanceAsync();
    }

    [RelayCommand]
    private async Task RepairSpecificInstanceAsync(GameInstance? instance)
    {
        if (instance is null) return;
        SelectedInstance = instance;
        await RepairSelectedInstanceAsync();
    }

    [RelayCommand]
    private void RequestDeleteSpecificInstance(GameInstance? instance)
    {
        if (instance is null) return;
        SelectedInstance = instance;
        ActiveInstanceTab = "overview";
        IsConfirmDeleteOpen = true;
    }

    [RelayCommand]
    private void CycleModSortMode()
    {
        ModSortMode = ModSortMode switch
        {
            "name" => "time",
            "time" => "state",
            _ => "name"
        };
        OnPropertyChanged(nameof(ModSortButtonLabel));
        ApplyModFilter();
    }

    [RelayCommand]
    private void SearchModOnMcMod(ModEntry? mod)
    {
        if (mod is null) return;
        try
        {
            var query = Uri.EscapeDataString(mod.DisplayName);
            Process.Start(new ProcessStartInfo { FileName = $"https://search.mcmod.cn/s?key={query}", UseShellExecute = true });
        }
        catch { }
    }

    [RelayCommand]
    private void SearchModInDownloadHub(ModEntry? mod)
    {
        if (mod is null) return;
        OpenDownloadCategory("Mod");
        DownloadKeyword = mod.DisplayName;
        _ = RefreshDownloadsAsync();
    }

    [RelayCommand]
    private void RevealModFileInExplorer(ModEntry? mod)
    {
        if (mod is null || string.IsNullOrWhiteSpace(mod.FilePath) || !File.Exists(mod.FilePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{mod.FilePath}\"",
                UseShellExecute = true
            });
        }
        catch { }
    }

    public Task ImportLocalInstanceFilesFromDialogAsync(IEnumerable<string> paths)
        => ImportDroppedFilesAsync(paths);

    public Task ExportModListSummaryToFileAsync(string outputPath) => ExportLocalResourceListAsync(outputPath, mods: true);

    [RelayCommand]
    private async Task SaveInstanceNoteAsync()
    {
        if (SelectedInstance is null) return;
        try
        {
            await _instances.SetSummaryNoteAsync(SelectedInstance.Id, InstanceNoteInput);
            await RescanInstancesAsync();
            ShowToast("已保存版本描述");
        }
        catch (Exception ex) { ShowToast($"保存描述失败：{ex.Message}", isError: true); }
    }
}
