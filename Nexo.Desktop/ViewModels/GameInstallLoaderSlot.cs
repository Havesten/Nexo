using CommunityToolkit.Mvvm.ComponentModel;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Desktop.ViewModels;

public sealed record GameInstallLoaderVersionChoice(
    GameInstallLoaderSlot Slot,
    LoaderVersionOption Option,
    bool MatchesSelectedOptiFine = false,
    bool IsInstalledOnInstance = false)
{
    public string Version => Option.Version;
    public string DisplayVersion => Option.DisplayVersion;
    public bool IsRecommended => Option.IsRecommended;
    public bool IsStable => Option.IsStable;
    public string BadgeText => Option.ChannelBadge;
    public bool HasBadge => !string.IsNullOrWhiteSpace(Option.ChannelBadge);
    public bool IsRecommendedBadge => Option.IsRecommended;
    public bool IsPreviewBadge => !Option.IsStable && !Option.IsRecommended;
    public bool IsStableBadge => Option.IsStable && !Option.IsRecommended && HasBadge;

    public string ReleaseDate => Option.ReleaseDate ?? "";
    public bool HasReleaseDate => !string.IsNullOrWhiteSpace(Option.ReleaseDate);

    public string ForgeCompatText => MatchesSelectedOptiFine
        ? "兼容已选 OptiFine"
        : Option.ForgeCompatibilityLabel;
    public bool HasForgeCompatText => !string.IsNullOrWhiteSpace(ForgeCompatText);
    public bool IsForgeIncompatibleTag => Option.HasForgeMetadata && Option.RequiredForgeVersion is null;

    public bool IsSelected => string.Equals(Slot.SelectedVersion, Option.Version, StringComparison.OrdinalIgnoreCase);
    public string ActionLabel => IsSelected ? "已选 ✓" : (IsInstalledOnInstance ? "重装 / 选定" : "选择");
}

/// <summary>
/// Represents one PCL-style expandable loader/API card on the Game Install subpage
/// and Instance Auto-Install tab (Forge, Cleanroom, NeoForge, Fabric, Fabric API,
/// Legacy Fabric, Legacy Fabric API, Quilt, OptiFine, OptiFabric, LiteLoader).
/// Supports immediate expansion while loading, 1-click recommended pick, search & stable filter,
/// retry on error, and automatic Forge ↔ OptiFine compatibility pairing.
/// </summary>
public sealed partial class GameInstallLoaderSlot : ObservableObject
{
    private IReadOnlyList<LoaderVersionOption> _rawOptions = [];
    private IReadOnlyList<LoaderVersionOption> _compatibleOptions = [];
    private int _requestRevision;

    internal int BeginRequest()
    {
        IsLoading = true;
        HasFailed = false;
        return ++_requestRevision;
    }

    internal bool IsCurrentRequest(int revision) => revision == _requestRevision;

    internal bool CanChoose(GameInstallLoaderVersionChoice choice) =>
        IsVisible && !IsBlocked && ShowVersionList && ReferenceEquals(choice.Slot, this)
        && Versions.Any(current => ReferenceEquals(current, choice));
    private string? _filterByForgeVersion;
    private LoaderVersionOption? _filterByOptiFineOption;

    public LoaderType Type { get; }
    public string DisplayName { get; }
    public string Subtitle { get; }
    public bool IsPrimaryModLoader { get; }
    public string? CompanionKind { get; }
    public bool IsCompanionMod => !string.IsNullOrWhiteSpace(CompanionKind);
    public bool IsFabricApi => string.Equals(CompanionKind, "fabric-api", StringComparison.OrdinalIgnoreCase);
    public bool IsLegacyFabricApi => string.Equals(CompanionKind, "legacy-fabric-api", StringComparison.OrdinalIgnoreCase);
    public bool IsOptiFabric => string.Equals(CompanionKind, "optifabric", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<GameInstallLoaderVersionChoice> Versions { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandGlyph))]
    private bool _isExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderStatus), nameof(ShowEmptyState), nameof(CanInteract), nameof(ExpandGlyph), nameof(CanQuickSelectRecommended), nameof(ShowFilterBar), nameof(ShowVersionList))]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState), nameof(CanInteract), nameof(HeaderStatus), nameof(ExpandGlyph), nameof(CanQuickSelectRecommended), nameof(ShowFilterBar), nameof(ShowVersionList))]
    private bool _isLoaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderStatus), nameof(CanInteract), nameof(ExpandGlyph), nameof(ShowEmptyState), nameof(ShowVersionList), nameof(CanQuickSelectRecommended), nameof(ShowFilterBar), nameof(CanRetry))]
    private bool _hasFailed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(HeaderStatus), nameof(CanQuickSelectRecommended))]
    private string? _selectedVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderStatus))]
    private string? _selectedDisplayVersion;

    [ObservableProperty]
    private LoaderVersionOption? _selectedOption;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInstalledVersion), nameof(HeaderStatus))]
    private string? _installedVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderStatus), nameof(CanInteract), nameof(IsBlocked), nameof(ExpandGlyph), nameof(CanQuickSelectRecommended), nameof(CanRetry))]
    private string? _conflictReason;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderStatus))]
    private string _statusHint = "正在获取版本列表…";

    [ObservableProperty]
    private bool _isVisible = true;

    [ObservableProperty]
    private string _searchKeyword = "";

    [ObservableProperty]
    private bool _onlyStable;

    [ObservableProperty]
    private bool _autoSelectedOnce;

    public GameInstallLoaderSlot(
        LoaderType type,
        string displayName,
        string subtitle,
        bool isPrimaryModLoader,
        string? companionKind = null)
    {
        Type = type;
        DisplayName = displayName;
        Subtitle = subtitle;
        IsPrimaryModLoader = isPrimaryModLoader;
        CompanionKind = companionKind;
    }

    partial void OnSearchKeywordChanged(string value) => RebuildFilteredVersions();
    partial void OnOnlyStableChanged(bool value) => RebuildFilteredVersions();
    partial void OnSelectedVersionChanged(string? value) => RebuildFilteredVersions();

    public int TotalRawCount => _rawOptions.Count;
    public int CompatibleCount => _compatibleOptions.Count;
    public bool HasUnstableVersions { get; private set; }
    public bool CanRetry => HasFailed && !IsBlocked;
    public bool HasSelection => !string.IsNullOrWhiteSpace(SelectedVersion);
    public bool HasInstalledVersion => !string.IsNullOrWhiteSpace(InstalledVersion);
    public bool IsBlocked => !string.IsNullOrWhiteSpace(ConflictReason);

    // Allow clicking immediately even while loading (expands card to show progress) or when failed (to retry)!
    public bool CanInteract => !IsBlocked && (IsLoading || HasFailed || !IsLoaded || _rawOptions.Count > 0);
    public string ExpandGlyph => IsBlocked || (IsLoaded && !IsLoading && !HasFailed && _rawOptions.Count == 0)
        ? ""
        : (IsExpanded ? "▴" : "▾");

    public bool ShowFilterBar => IsLoaded && !IsLoading && !HasFailed && (_rawOptions.Count > 6 || HasUnstableVersions
        || OnlyStable || !string.IsNullOrEmpty(SearchKeyword));
    public bool ShowEmptyState => IsLoaded && !IsLoading && !HasFailed && Versions.Count == 0;
    public bool ShowVersionList => IsLoaded && !IsLoading && !HasFailed && Versions.Count > 0;
    public string EmptyStateText => _rawOptions.Count == 0
        ? UiText.Get("当前 Minecraft 版本暂无可用构建")
        : UiText.Get("没有匹配当前筛选条件的版本");

    public GameInstallLoaderVersionChoice? RecommendedChoice =>
        Versions.FirstOrDefault(x => x.IsRecommended)
        ?? Versions.FirstOrDefault(x => x.IsStable)
        ?? Versions.FirstOrDefault();

    public bool CanQuickSelectRecommended =>
        !IsBlocked && !IsLoading && IsLoaded && !HasFailed && !HasSelection && RecommendedChoice is not null;

    public string QuickSelectLabel => RecommendedChoice is { } rec
        ? UiText.Text("选推荐 ({0})", rec.DisplayVersion)
        : UiText.Get("选推荐");

    public string FilterSummaryLabel => _rawOptions.Count == Versions.Count
        ? UiText.Text("共 {0} 个版本", Versions.Count)
        : UiText.Text("显示 {0} / {1}", Versions.Count, _rawOptions.Count);

    public string HeaderStatus => HasSelection
        ? UiText.Text("已选 {0}", SelectedDisplayVersion ?? SelectedVersion)
        : IsBlocked
            ? ConflictReason!
            : HasFailed
                ? UiText.Get("获取失败（点击重试）")
                : HasInstalledVersion
                    ? (IsLoading
                        ? UiText.Text("已安装 {0}，正在刷新…", InstalledVersion)
                        : (IsLoaded && Versions.Count > 0 ? UiText.Text("已安装 {0}（共 {1} 个可切换）", InstalledVersion, Versions.Count) : UiText.Text("已安装 {0}", InstalledVersion)))
                    : IsLoading
                        ? UiText.Get("正在获取版本列表…")
                        : IsLoaded
                            ? (Versions.Count > 0
                                ? UiText.Text("可添加（{0} 个版本）", Versions.Count)
                                : (CompatibleCount > 0 ? UiText.Get("没有匹配筛选条件的版本")
                                    : _rawOptions.Count > 0 ? UiText.Get("当前组合下无兼容版本") : UiText.Get("无可用版本")))
                            : UiText.Get(StatusHint);

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(EmptyStateText));
        OnPropertyChanged(nameof(QuickSelectLabel));
        OnPropertyChanged(nameof(FilterSummaryLabel));
        OnPropertyChanged(nameof(HeaderStatus));
    }

    public IReadOnlyList<LoaderVersionOption> RawOptions => _rawOptions;

    internal string? InstalledSha1 { get; set; }

    internal bool IsInstalled(LoaderVersionOption option) => IsCompanionMod
        ? InstalledSha1 is not null && string.Equals(InstalledSha1, option.DownloadSha1, StringComparison.OrdinalIgnoreCase)
        : HasInstalledVersion && (string.Equals(InstalledVersion, option.Version, StringComparison.OrdinalIgnoreCase)
            || string.Equals(InstalledVersion, option.DisplayVersion, StringComparison.OrdinalIgnoreCase));

    public void SetLoadedOptions(IEnumerable<LoaderVersionOption> options)
    {
        _rawOptions = options.ToArray();
        // Replace the local placeholder with the full catalogue entry, preserving an
        // explicit clear or a selection the user made while the list was loading.
        if (SelectedOption is { } current && _rawOptions.FirstOrDefault(option =>
                option.Version == current.Version || IsInstalled(current) && IsInstalled(option)) is { } matching)
            SelectOption(matching);
        HasUnstableVersions = _rawOptions.Any(x => !x.IsStable);
        if (!HasUnstableVersions) OnlyStable = false;
        HasFailed = false;
        IsLoaded = true;
        RebuildCompatibleOptions();
        OnPropertyChanged(nameof(TotalRawCount));
        OnPropertyChanged(nameof(HasUnstableVersions));
    }

    public void ApplyCrossLoaderFilter(string? selectedForgeVersion, LoaderVersionOption? selectedOptiFineOption)
    {
        if (string.Equals(_filterByForgeVersion, selectedForgeVersion, StringComparison.OrdinalIgnoreCase)
            && Equals(_filterByOptiFineOption, selectedOptiFineOption))
            return;
        _filterByForgeVersion = selectedForgeVersion;
        _filterByOptiFineOption = selectedOptiFineOption;
        RebuildCompatibleOptions();
    }

    // Search text and release-channel filters must never disable a compatible card.
    private void RebuildCompatibleOptions()
    {
        _compatibleOptions = _rawOptions;
        if (Type == LoaderType.OptiFine && !string.IsNullOrWhiteSpace(_filterByForgeVersion))
            _compatibleOptions = _rawOptions.Where(opt =>
                MinecraftVersionHelper.IsOptiFineCompatibleWithForge(opt.RequiredForgeVersion, opt.HasForgeMetadata, _filterByForgeVersion)).ToArray();
        else if (Type == LoaderType.Forge && _filterByOptiFineOption is { HasForgeMetadata: true } opti)
            _compatibleOptions = _rawOptions.Where(forge =>
                MinecraftVersionHelper.IsOptiFineCompatibleWithForge(opti.RequiredForgeVersion, true, forge.Version)).ToArray();
        OnPropertyChanged(nameof(CompatibleCount));
        RebuildFilteredVersions();
    }

    private void RebuildFilteredVersions()
    {
        var kw = SearchKeyword?.Trim();
        IEnumerable<LoaderVersionOption> query = _compatibleOptions;
        if (OnlyStable)
            query = query.Where(x => x.IsStable);

        if (!string.IsNullOrWhiteSpace(kw))
        {
            query = query.Where(x =>
                x.DisplayVersion.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || x.Version.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || (x.ReleaseDate?.Contains(kw, StringComparison.OrdinalIgnoreCase) == true)
                || (x.RequiredForgeVersion?.Contains(kw, StringComparison.OrdinalIgnoreCase) == true));
        }

        var matchesOptiFine = Type == LoaderType.Forge
            && _filterByOptiFineOption is { HasForgeMetadata: true, RequiredForgeVersion.Length: > 0 };
        Versions = query.Select(opt => new GameInstallLoaderVersionChoice(this, opt, matchesOptiFine, IsInstalled(opt))).ToArray();
        OnPropertyChanged(nameof(Versions));
        OnPropertyChanged(nameof(HeaderStatus));
        OnPropertyChanged(nameof(CanInteract));
        OnPropertyChanged(nameof(ExpandGlyph));
        OnPropertyChanged(nameof(ShowFilterBar));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowVersionList));
        OnPropertyChanged(nameof(EmptyStateText));
        OnPropertyChanged(nameof(RecommendedChoice));
        OnPropertyChanged(nameof(CanQuickSelectRecommended));
        OnPropertyChanged(nameof(QuickSelectLabel));
        OnPropertyChanged(nameof(FilterSummaryLabel));
    }

    public void SelectOption(LoaderVersionOption? option)
    {
        SelectedOption = option;
        SelectedVersion = option?.Version;
        SelectedDisplayVersion = option?.DisplayVersion;
    }
}
