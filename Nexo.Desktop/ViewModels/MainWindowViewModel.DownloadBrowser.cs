using System.Collections.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int CommunityPageSize = 40;

    private static readonly Dictionary<string, Dictionary<string, string>> CategoryTags = new()
    {
        ["Mod"] = new()
        {
            ["世界元素"] = "406/worldgen",
            ["生物群系"] = "407/",
            ["维度"] = "410/",
            ["矿物与资源"] = "408/",
            ["天然结构"] = "409/",
            ["科技"] = "412/technology",
            ["管道与物流"] = "415/",
            ["自动化"] = "4843/",
            ["能源"] = "417/",
            ["红石"] = "4558/",
            ["食物与烹饪"] = "436/food",
            ["农业"] = "416/",
            ["游戏机制"] = "/game-mechanics",
            ["运输"] = "414/transportation",
            ["仓储"] = "420/storage",
            ["魔法"] = "419/magic",
            ["冒险"] = "422/adventure",
            ["装饰"] = "424/decoration",
            ["生物"] = "411/mobs",
            ["实用"] = "5191/utility",
            ["装备与工具"] = "434/equipment",
            ["创造模式"] = "9026/",
            ["性能优化"] = "6814/optimization",
            ["信息显示"] = "423/",
            ["服务器"] = "435/social",
            ["支持库"] = "421/library",
        },
        ["Modpack"] = new()
        {
            ["多人"] = "4484/",
            ["性能优化"] = "/optimization",
            ["硬核"] = "4479/challenging",
            ["战斗"] = "4483/combat",
            ["任务"] = "4478/quests",
            ["科技"] = "4472/technology",
            ["魔法"] = "4473/magic",
            ["冒险"] = "4475/adventure",
            ["水槽包"] = "/kitchen-sink",
            ["探索"] = "4476/",
            ["小游戏"] = "4477/",
            ["科幻"] = "4471/",
            ["空岛"] = "4736/",
            ["原版改良"] = "5128/",
            ["FTB"] = "4487/",
            ["基于地图"] = "4480/",
            ["轻量整合"] = "4481/lightweight",
            ["大型整合"] = "4482/",
        },
        ["DataPack"] = new()
        {
            ["世界元素"] = "/worldgen",
            ["科技"] = "6951/technology",
            ["游戏机制"] = "/game-mechanics",
            ["运输"] = "/transportation",
            ["仓储"] = "/storage",
            ["魔法"] = "6952/magic",
            ["冒险"] = "6948/adventure",
            ["幻想"] = "6949/",
            ["装饰"] = "/decoration",
            ["生物"] = "/mobs",
            ["实用"] = "6953/utility",
            ["装备与工具"] = "/equipment",
            ["性能优化"] = "/optimization",
            ["服务器"] = "/social",
            ["支持库"] = "6950/library",
            ["模组相关"] = "6946/",
        },
        ["ResourcePack"] = new()
        {
            ["原版风"] = "403/vanilla-like",
            ["写实风"] = "400/realistic",
            ["现代风"] = "401/",
            ["中世纪"] = "402/",
            ["蒸汽朋克"] = "399/",
            ["主题化"] = "/themed",
            ["简洁"] = "/simplistic",
            ["装饰"] = "/decoration",
            ["战斗"] = "/combat",
            ["实用"] = "/utility",
            ["改良"] = "/tweaks",
            ["鬼畜"] = "/cursed",
            ["含实体"] = "/entities",
            ["含声音"] = "/audio",
            ["含字体"] = "5244/fonts",
            ["含模型"] = "/models",
            ["含语言"] = "/locale",
            ["含 UI"] = "/gui",
            ["核心着色器"] = "/core-shaders",
            ["动态效果"] = "404/",
            ["兼容模组"] = "4465/modded",
            ["8x 或更低"] = "/8x-",
            ["16x"] = "393/16x",
            ["32x"] = "394/32x",
            ["48x"] = "/48x",
            ["64x"] = "395/64x",
            ["128x"] = "396/128x",
            ["256x"] = "397/256x",
            ["512x 或更高"] = "398/512x+",
        },
        ["Shader"] = new()
        {
            ["原版风"] = "6555/vanilla-like",
            ["幻想风"] = "6554/fantasy",
            ["写实风"] = "6553/realistic",
            ["半写实风"] = "/semi-realistic",
            ["卡通风"] = "/cartoon",
            ["彩色光照"] = "/colored-lighting",
            ["路径追踪"] = "/path-tracing",
            ["PBR"] = "/pbr",
            ["反射"] = "/reflections",
            ["极低"] = "/potato",
            ["低"] = "/low",
            ["中"] = "/medium",
            ["高"] = "/high",
        },
        ["World"] = new()
        {
            ["冒险"] = "248/",
            ["创造"] = "249/",
            ["小游戏"] = "250/",
            ["跑酷"] = "251/",
            ["解谜"] = "252/",
            ["生存"] = "253/",
            ["模组世界"] = "4464/",
        },
    };

    private sealed record BrowseState(string Keyword = "", string Version = "全部版本",
        string Loader = "全部加载器", string Source = "全部来源", string Sort = "默认排序",
        string Tag = "全部标签", string Shader = "全部光影加载器", int Page = 1, bool Snapshots = false);
    private readonly Dictionary<string, BrowseState> _browseStates = new();
    private bool _restoringFilters;
    private bool _hasNextDownloadPage;
    private string? _submittedKeyword;
    public bool ShowLoaderFilter => IsDlMod || IsDlModpack;
    public bool ShowOnlineFilters => ShowDlModFilters && !IsDlFavorites;
    public bool ShowSourceFilter => ShowOnlineFilters && !IsDlWorld;
    public IReadOnlyList<string> ShaderLoaderFilters { get; } = ["全部光影加载器", "Iris", "OptiFine"];
    [ObservableProperty] private string _shaderLoaderFilter = "全部光影加载器";
    [ObservableProperty] private string? _downloadSourceWarning;
    [ObservableProperty] private bool _includeWiki = true;
    [ObservableProperty] private string? _searchStep;
    public bool CanIncludeWiki => ShowSourceFilter && DownloadSourceFilter == "全部来源"
        && (!IsDlShader || ShaderLoaderFilter is not ("Iris" or "OptiFine"))
        && ResolveDownloadTagSlug() == null && ResolveDownloadSortOrder() is ResourceSortOrder.Default or ResourceSortOrder.Relevance;

    partial void OnIncludeWikiChanged(bool value) => OnBrowserFilterChanged();

    private static string StageLabel(SearchStage step)
    {
        if (step.Target == "direct") return UiText.Get("正在直连两个下载站…");
        var name = step.Target switch
        {
            "mcmod" => UiText.Get("MC 百科"), "modrinth" => "Modrinth", "curseforge" => "CurseForge",
            _ => "Modrinth + CurseForge"
        };
        return step.Count is { } count ? UiText.Text("{0} 找到 {1} 项", name, count) : UiText.Text("正在搜索 {0}…", name);
    }

    private BrowseState CurrentBrowseState() =>
        new(DownloadKeyword, DownloadVersionFilter, DownloadLoaderFilter, DownloadSourceFilter,
            DownloadSortFilter, DownloadTagFilter, ShaderLoaderFilter, DownloadPageNumber, DownloadIncludeSnapshots);

    private void RestoreBrowseState(BrowseState state)
    {
        _restoringFilters = true;
        try
        {
            DownloadKeyword = state.Keyword;
            _submittedKeyword = state.Keyword;
            DownloadVersionFilter = state.Version;
            DownloadLoaderFilter = state.Loader;
            DownloadSourceFilter = IsDlWorld ? "仅 CurseForge" : state.Source;
            DownloadSortFilter = state.Sort;
            DownloadTagFilters.Clear();
            DownloadTagFilters.Add("全部标签");
            if (CategoryTags.TryGetValue(DownloadCategory, out var tags))
                foreach (var tag in tags.Keys) DownloadTagFilters.Add(tag);
            DownloadTagFilter = DownloadTagFilters.Contains(state.Tag) ? state.Tag : DownloadTagFilters[0];
            ShaderLoaderFilter = state.Shader;
            DownloadIncludeSnapshots = state.Snapshots;
            DownloadPageNumber = state.Page;
        }
        finally { _restoringFilters = false; OnPropertyChanged(nameof(CanIncludeWiki)); }
    }

    private string? ResolveDownloadTagSlug() =>
        CategoryTags.TryGetValue(DownloadCategory, out var tags) && DownloadTagFilter is { } tag
            ? tags.GetValueOrDefault(tag) : null;

    private void OnBrowserFilterChanged()
    {
        if (_restoringFilters || !ShowDlModFilters) return;
        OnPropertyChanged(nameof(CanIncludeWiki));
        DownloadPageNumber = 1;
        _ = SearchDownloadsAsync();
    }

    partial void OnShaderLoaderFilterChanged(string value) => OnBrowserFilterChanged();
    partial void OnDownloadVersionFilterChanged(string value) => OnBrowserFilterChanged();
    partial void OnDownloadLoaderFilterChanged(string value) => OnBrowserFilterChanged();
    partial void OnDownloadSourceFilterChanged(string value) => OnBrowserFilterChanged();
    partial void OnDownloadIncludeSnapshotsChanged(bool value) => OnBrowserFilterChanged();
    partial void OnDownloadSortFilterChanged(string value) => OnBrowserFilterChanged();
    partial void OnDownloadTagFilterChanged(string value)
    {
        OnPropertyChanged(nameof(ShowLoaderFilter));
        OnBrowserFilterChanged();
    }

    [RelayCommand]
    private Task FirstDownloadPageAsync()
    {
        if (!CanGoPrevDownloadPage) return Task.CompletedTask;
        DownloadPageNumber = 1;
        return SearchDownloadsAsync();
    }

    [RelayCommand]
    private Task RefreshDownloadsAsync()
    {
        DownloadPageNumber = 1;
        return ExecuteSearchDownloadsAsync(forceRefresh: true);
    }

    [RelayCommand]
    private Task ResetDownloadFiltersAsync()
    {
        RestoreBrowseState(new());
        return ExecuteSearchDownloadsAsync(forceRefresh: true);
    }

    [RelayCommand]
    private Task SearchDownloadsAsync() => ExecuteSearchDownloadsAsync(forceRefresh: false);

    [RelayCommand]
    private void StopSearch()
    {
        CancelResourceSearch();
        DownloadSourceWarning = "搜索已取消。";
        NotifyPager();
    }

    private void CancelResourceSearch()
    {
        ++_searchSeq;
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        SearchStep = null;
        IsSearchingDownloads = false;
    }

    private async Task ExecuteSearchDownloadsAsync(bool forceRefresh)
    {
        if (IsDlGameCore)
        {
            await LoadGameVersionGroupsAsync(forceRefresh);
            return;
        }
        CancelResourceSearch();
        _searchCts = new CancellationTokenSource();
        var ct = _searchCts.Token;
        var seq = _searchSeq;
        var keyword = DownloadKeyword?.Trim() ?? "";
        if (!string.Equals(keyword, _submittedKeyword, StringComparison.Ordinal))
            DownloadPageNumber = 1;
        _submittedKeyword = keyword;
        SelectedResource = null;
        SearchResults.Clear();
        _hasNextDownloadPage = false;
        IsSearchingDownloads = true;
        DownloadSourceWarning = null;
        NotifyPager();
        try
        {
            ResourceSearchPage page;
            if (IsDlFavorites)
            {
                await _downloads.ResolveImportedFavoritesAsync(ct);
                await RefreshFavoriteFoldersAsync(ct);
                page = new(FilterFolderItems(keyword), false);
            }
            else
            {
                if (!Enum.TryParse<ResourceCategory>(DownloadCategory, out var category)) return;
                var source = DownloadSourceFilter switch
                {
                    "仅 Modrinth" => Core.Contracts.Downloads.DownloadSourceFilter.Modrinth,
                    "仅 CurseForge" => Core.Contracts.Downloads.DownloadSourceFilter.CurseForge,
                    _ => Core.Contracts.Downloads.DownloadSourceFilter.All
                };
                var query = new ResourceSearchQuery(keyword, category,
                    DownloadVersionFilter is "全部版本" or "" ? null : DownloadVersionFilter,
                    ShowLoaderFilter && DownloadLoaderFilter != "全部加载器" ? DownloadLoaderFilter : null,
                    CommunityPageSize, DownloadIncludeSnapshots, source, ResolveDownloadTagSlug(),
                    ResolveDownloadSortOrder(), DownloadPageNumber,
                    IsDlShader && ShaderLoaderFilter is "Iris" or "OptiFine" ? ShaderLoaderFilter : null);
                // The manifest is auxiliary; a slow game metadata source must not block a resource search.
                _ = LoadFilterVersionsAsync(DownloadIncludeSnapshots, ct);
                if (IncludeWiki && CanIncludeWiki && Nexo.Core.Download.DownloadCenterService.SupportsIndex(query))
                {
                    var updates = new Progress<SearchStage>(step =>
                    {
                        if (seq == _searchSeq && IsSearchingDownloads && !ct.IsCancellationRequested)
                            SearchStep = StageLabel(step);
                    });
                    page = await _downloads.SearchIndexedAsync(query, forceRefresh, updates, ct);
                }
                else page = await _downloads.SearchPageAsync(query, forceRefresh, ct);
            }
            if (seq != _searchSeq || ct.IsCancellationRequested) return;
            _hasNextDownloadPage = page.HasNext;
            DownloadSourceWarning = page.SourceWarning;
            foreach (var item in page.Items) SearchResults.Add(item);
            DownloadListLoaded?.Invoke();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (seq == _searchSeq) DownloadSourceWarning = $"资源加载失败，点击搜索重试。{ex.Message}";
        }
        finally
        {
            if (seq == _searchSeq)
            {
                SearchStep = null;
                IsSearchingDownloads = false;
                NotifyPager();
            }
        }
    }

    private async Task LoadFilterVersionsAsync(bool snapshots, CancellationToken ct)
    {
        try { await EnsureDownloadVersionFiltersAsync(snapshots, ct); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _diag.Record("WARN", "Download", ex.Message); }
    }

    private void NotifyPager()
    {
        OnPropertyChanged(nameof(HasNoSearchResults));
        OnPropertyChanged(nameof(HasSearchResults));
        OnPropertyChanged(nameof(CanGoPrevDownloadPage));
        OnPropertyChanged(nameof(CanGoNextDownloadPage));
    }

    private void NotifyDownloadNavigation()
    {
        OnPropertyChanged(nameof(IsDlNavGameCore));
        OnPropertyChanged(nameof(ShowCommunityResourceBrowser));
        OnPropertyChanged(nameof(ShowOnlineFilters));
        OnPropertyChanged(nameof(ShowSourceFilter));
        OnPropertyChanged(nameof(ShowLoaderFilter));
        OnPropertyChanged(nameof(IsDlNavMod));
        OnPropertyChanged(nameof(IsDlNavModpack));
        OnPropertyChanged(nameof(IsDlNavDataPack));
        OnPropertyChanged(nameof(IsDlNavResourcePack));
        OnPropertyChanged(nameof(IsDlNavShader));
        OnPropertyChanged(nameof(IsDlNavWorld));
        OnPropertyChanged(nameof(IsDlNavFavorites));
        OnPropertyChanged(nameof(IsDlNavQueue));
    }
}
