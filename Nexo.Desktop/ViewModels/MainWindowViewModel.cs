using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Accounts;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.News;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Contracts.Launcher;
using Nexo.Core.Storage;
using Nexo.Core.Download;
using LaunchTarget = Nexo.Core.Minecraft.LaunchTarget;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MicrosoftCapeOption(string? id, string? alias, bool isActive, string? url = null) : ObservableObject
{
    public string? Id { get; } = id;
    public string? Alias { get; } = alias;
    public bool IsActive { get; } = isActive;
    internal string? Url { get; } = url;
    public string DisplayName => UiText.CapeName(Alias);
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPreview))] private BitmapSource? _preview;
    public bool HasPreview => Preview is not null;
    internal void RefreshName() => OnPropertyChanged(nameof(DisplayName));
}

public sealed partial class MainWindowViewModel : ObservableObject
{
    public string LauncherVersion => Core.LauncherRelease.Version;
    public string LauncherVersionShort => typeof(MainWindowViewModel).Assembly.GetName().Version!.ToString(2);
    public sealed record RepositoryLink(string Name, string Url);

    public RepositoryLink ProjectRepository { get; } = new("GitHub", "https://github.com/Havesten/Nexo");
    public IReadOnlyList<RepositoryLink> ComponentRepositories { get; } =
    [
        new("WPF (.NET Windows Desktop)", "https://github.com/dotnet/wpf"),
        new("CommunityToolkit.Mvvm", "https://github.com/CommunityToolkit/dotnet"),
        new("CmlLib.Core", "https://github.com/CmlLib/CmlLib.Core"),
        new("fNbt", "https://github.com/mstefarov/fNbt"),
        new("Microsoft.Extensions.DependencyInjection · .NET Runtime", "https://github.com/dotnet/runtime"),
        new("Microsoft.Data.Sqlite", "https://github.com/dotnet/efcore"),
        new("SQLitePCLRaw", "https://github.com/ericsink/SQLitePCL.raw"),
        new("SQLite3 Multiple Ciphers", "https://github.com/utelle/SQLite3MultipleCiphers"),
        new("Mesa Loader Windows", "https://github.com/HMCL-dev/mesa-loader-windows"),
        new("B Launcher", "https://github.com/bi-software/b-launcher"),
        new("Java Launch Wrapper", "https://github.com/00ll00/java_launch_wrapper"),
        new("LegacyFix", "https://github.com/betacraftuk/legacyfix"),
        new("LWJGL Unsafe Agent", "https://github.com/HMCL-dev/lwjgl-unsafe-agent"),
    ];


    private readonly IInstanceService _instances;
    private readonly IVersionSetupService _setups;
    private readonly IInstanceContentService _content;
    private readonly IJavaManagerService _java;
    private readonly IDownloadCenterService _downloads;
    private readonly IGameAuthenticationService _gameAuth;
    private readonly IGlobalSettingsService _settings;
    private readonly IGameFolderMigrationService _migration;
    private readonly IDiagnosticsService _diag;
    private readonly ILauncherNewsService _launcherNews;
    private readonly HttpClient _http;
    private readonly HttpClient _resourceHttp;
    internal HttpClient ThumbnailClient => _resourceHttp;
    private readonly HashSet<Guid> _removedDownloadTaskIds = [];

    private readonly CancellationTokenSource _lifetime = new();

    internal void StopPendingOperations()
    {
        FinishVersionWrites();
        StopVersionWatch();
        StopLocalWatch();
        StopServerChecks();
        _downloadUiTimer?.Stop();
        foreach (var source in new[] { _lifetime, _launchCts, _operationCts, _instanceInstallCts, _msLoginCts,
                     _microsoftCosmeticsCts, _loaderVersionsCts, _resourceCts, _manualRequest,
                     _searchCts, _downloadFilesCts, _detailCts, _newsLoadCts, _toastCts, _instanceSearchRefreshCts })
        {
            try { source?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private CancellationTokenSource? _toastCts;
    private CancellationTokenSource? _msLoginCts;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _downloadFilesCts;
    private CancellationTokenSource? _detailCts;
    private CancellationTokenSource? _resourceCts;
    private CancellationTokenSource? _newsLoadCts;
    private readonly SemaphoreSlim _newsImageSemaphore = new(3, 3);
    private bool _newsLoaded;
    private int _searchSeq;
    private int _detailSeq;
    private int _resourceSeq;
    private bool _syncingSettings;
    private int _wallpaperRevision;
    private CancellationTokenSource? _instanceSearchRefreshCts;
    private CancellationTokenSource? _microsoftCosmeticsCts;
    private bool _devicePageOpened;
    private Guid? _microsoftCosmeticsAccountId;
    private long _instanceRefreshSequence;
    private long _datapackWorldRefreshSequence;
    private bool? _downloadVersionFiltersIncludeSnapshots;
    private readonly SemaphoreSlim _downloadVersionFilterLock = new(1, 1);
    private readonly Dictionary<Guid, Guid> _gameSessions = new();
    private readonly HashSet<Guid> _stoppingSessions = [];
    private Guid? SelectedGameSession => SelectedInstance is { } instance && _gameSessions.TryGetValue(instance.Id, out var session)
        ? session : null;
    public bool ReopenAfterGame { get; private set; }
    private Guid? _lastEndedSessionId;
    private GameProcessInfo? _earlyExit;
    private CancellationTokenSource? _launchCts;
    private readonly SemaphoreSlim _launchPromptGate = new(1, 1);
    private enum LaunchDecision { Cancel, Continue, Remember }
    private TaskCompletionSource<LaunchDecision>? _launchPrompt;
    [ObservableProperty] private bool _isPathWarning;
    public bool ShowOperationPanel => IsOperationBusy || IsLaunchPromptOpen;
    public bool ShowOperationProgress => IsOperationBusy && !IsLaunchPromptOpen;
    partial void OnIsOperationBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowOperationPanel));
        OnPropertyChanged(nameof(ShowOperationProgress));
        OnPropertyChanged(nameof(HasInstanceInstallSelection));
        OnPropertyChanged(nameof(CanResetSelectedInstanceToVanilla));
    }
    partial void OnIsLaunchPromptOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowOperationPanel));
        OnPropertyChanged(nameof(ShowOperationProgress));
        OnPropertyChanged(nameof(ShowOperationDetails));
        OnPropertyChanged(nameof(ShowLaunchingHint));
    }
    [ObservableProperty] private bool _isLaunchPromptOpen;
    [ObservableProperty] private string _launchPromptAction = "";
    [ObservableProperty] private string _launchPromptMessage = "";
    private CancellationTokenSource? _operationCts;

    public event Action<AppearanceSettings>? AppearanceChanged;
    public event Action? DownloadListLoaded;
    public event Action? ResourceListLoaded;
    public event Action? InstanceListLoaded;

    // Navigation & Shell
    [ObservableProperty] private string _activePage = "launch";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNewsError), nameof(ShowNewsList))]
    private bool _isLoadingNews;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNewsError), nameof(ShowNewsList))]
    private string _newsErrorMessage = "";
    private int _newsPage = 1;
    [ObservableProperty] private bool _isLoadingMoreNews;
    [ObservableProperty] private bool _hasMoreNews;
    public bool HasNewsError => !IsLoadingNews && !string.IsNullOrWhiteSpace(NewsErrorMessage);
    public bool ShowNewsList => LauncherNews.Count != 0 || !IsLoadingNews && string.IsNullOrWhiteSpace(NewsErrorMessage);
    [ObservableProperty] private bool _isInstancePaneOpen = true;
    [ObservableProperty] private string _activeInstanceTab = "overview";
    [ObservableProperty] private string _activeSetupTab = "g_launch";

    // Floating WinUI 3 InfoBar Toast Notification
    [ObservableProperty] private bool _isToastVisible;
    [ObservableProperty] private string _toastMessage = "";
    [ObservableProperty] private bool _isToastError;

    // Busy / Progress Indicator (for launch, download, java install, export)
    [ObservableProperty] private bool _isOperationBusy;
    [ObservableProperty] private string _operationStage = "";
    [ObservableProperty] private double _operationPercent;
    [ObservableProperty] private bool _canCancelOperation;

    // Appearance
    [ObservableProperty] private AppearanceSettings _currentAppearance = new();
    [ObservableProperty] private bool _isDarkTheme;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundImage))]
    private BitmapSource? _customBackgroundBitmap;
    public bool HasBackgroundImage => CustomBackgroundBitmap is not null;
    [ObservableProperty] private int _customBackgroundOpacityPercent = 22;
    public string CustomBackgroundLabel => string.IsNullOrWhiteSpace(CurrentAppearance.CustomBackgroundPath)
        ? UiText.Get("未设置自定义背景")
        : Path.GetFileName(_displayedBackground ?? CurrentAppearance.CustomBackgroundPath);
    public bool HasCustomBackground => CustomBackgroundBitmap is not null || BackgroundVideo is not null;
    public bool CanRemoveBackground => !string.IsNullOrWhiteSpace(CurrentAppearance.CustomBackgroundPath);
    public double CustomBackgroundOpacity => Math.Clamp(CustomBackgroundOpacityPercent, 0, 100) / 100d;

    // Instances, Filtering, Creation & Accounts
    public IReadOnlyList<GameInstance> Instances { get; private set; } = [];
    public ObservableCollection<WorldSaveEntry> DownloadDatapackWorlds { get; } = [];
    public ObservableCollection<GameAccount> GameAccounts { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedInstanceId))]
    private GameInstance? _selectedInstance;

    // Selectors briefly clear SelectedItem when a directory rescan replaces the rows.
    // Bind all three selectors to the stable id so that refresh isn't a user deselection.
    public Guid? SelectedInstanceId
    {
        get => SelectedInstance?.Id;
        set
        {
            if (!_applyingInstanceList && value.HasValue && value != SelectedInstance?.Id &&
                Instances.FirstOrDefault(i => i.Id == value.Value) is { } selected)
                SelectedInstance = selected;
        }
    }
    [ObservableProperty] private GameAccount? _selectedGameAccount;
    [ObservableProperty] private string _instanceSearch = "";
    [ObservableProperty] private bool _instanceFavoritesOnly;
    [ObservableProperty] private string _renameInstanceInput = "";

    // Microsoft game profiles and device authorization
    [ObservableProperty] private bool _isAccountSwitcherOpen;
    [ObservableProperty] private bool _isRenamingPlayer;
    [ObservableProperty] private bool _isPlayerNameConfirmationOpen;
    [ObservableProperty] private string _playerNameDraft = "";
    [ObservableProperty] private string _playerNameNotice = "";
    private Guid? _renamingAccountId;
    private string? _confirmedPlayerName;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowMicrosoftSignIn), nameof(ShowMinecraftLinks))] private bool _isMsLoginActive;
    [ObservableProperty] private string _msDeviceUserCode = "";
    [ObservableProperty] private string _msDeviceVerifyUri = "";
    [ObservableProperty] private string _msLoginStatusText = "";
    [ObservableProperty] private string? _importedPlayerHint;
    public ObservableCollection<MicrosoftCapeOption> MicrosoftCapeOptions { get; } = [];
    [ObservableProperty] private MicrosoftCapeOption? _selectedMicrosoftCapeOption;
    [ObservableProperty] private int _microsoftSkinVariantIndex;
    [ObservableProperty] private bool _isMicrosoftCosmeticsBusy;
    [ObservableProperty] private string _microsoftCosmeticsStatus = "选择微软正版账户后，可管理皮肤和披风。";
    private BitmapSource? _microsoftSkinPreview;
    public BitmapSource? MicrosoftSkinPreview
    {
        get => _microsoftSkinPreview;
        private set
        {
            if (ReferenceEquals(_microsoftSkinPreview, value)) return;
            SetProperty(ref _microsoftSkinPreview, value);
        }
    }

    // Live Game Log Console
    [ObservableProperty] private IReadOnlyList<string> _liveGameLogs = Array.Empty<string>();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGameLogFilterAll), nameof(IsGameLogFilterWarn), nameof(IsGameLogFilterError))]
    private string _gameLogFilter = "all"; // all | warn | error
    public bool IsGameLogFilterAll => GameLogFilter == "all";
    public bool IsGameLogFilterWarn => GameLogFilter == "warn";
    public bool IsGameLogFilterError => GameLogFilter == "error";
    [ObservableProperty] private bool _isGameLogPanelOpen;

    // Launch / Game Process State & Crash Diagnosis
    [ObservableProperty] private bool _isLaunching;
    [ObservableProperty] private bool _isGameRunning;
    [ObservableProperty] private string _launchButtonText = "启动游戏";
    [ObservableProperty] private bool _isConfirmDeleteOpen;
    [ObservableProperty] private CrashAnalysis? _lastCrashAnalysis;
    [ObservableProperty] private bool _isCrashBannerVisible;

    // Version Setup (PCL-Complete)
    public ObservableCollection<string> JavaChoices { get; } = [AutomaticJava];
    [ObservableProperty] private int _verIsolationIndex;
    [ObservableProperty] private string _verJavaPath = AutomaticJava;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVersionTitleEmpty))]
    private string _verWindowTitle = "Minecraft {vername}";
    [ObservableProperty] private bool _verKeepOriginalTitle;
    public bool IsVersionTitleEmpty => string.IsNullOrWhiteSpace(VerWindowTitle);
    [ObservableProperty] private int _verWindowModeIndex; // 0=FollowGlobal,1=Maximized,2=Fullscreen,3=Custom,4=Launcher
    [ObservableProperty] private int _verWindowWidth = 854;
    [ObservableProperty] private int _verWindowHeight = 480;
    [ObservableProperty] private string _verCustomInfo = "";
    [ObservableProperty] private int _verMemoryModeIndex = 2; // 0=Global,1=Auto,2=Custom
    [ObservableProperty] private double _verMaxMemoryGb = 4;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VerInitialMemoryLabel))]
    private double _verInitialMemoryGb; // 0 = auto
    public string VerInitialMemoryLabel => VerInitialMemoryGb <= 0 ? UiText.Get("自动") : $"{VerInitialMemoryGb:0.#} GB";
    [ObservableProperty] private string _verExtraClasspath = "";
    [ObservableProperty] private bool _verUseDebugLog4j;
    [ObservableProperty] private bool _verDisableJavaWrapper;
    [ObservableProperty] private bool _verDisableLegacyFix;
    [ObservableProperty] private bool _verDisableLwjglUnsafeAgent;
    [ObservableProperty] private string _verAutoJoinServer = "";
    [ObservableProperty] private int _verRendererIndex; // 0=Default,1=Vulkan(Zink),2=ANGLE,3=Software(llvmpipe)
    [ObservableProperty] private bool _verAdvancedOpen = true;
    [ObservableProperty] private string _verJvmPrefix = "-XX:+UseG1GC -XX:+UnlockExperimentalVMOptions";
    [ObservableProperty] private string _verGameSuffix = "";
    [ObservableProperty] private string _verPreLaunchCmd = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImportedOptions))]
    private ImportedLaunchOptions? _importedOptions;
    public bool HasImportedOptions => ImportedOptions is not null;
    private Guid? _loadedSetupId;

    [RelayCommand]
    private void ReviewPackArguments()
    {
        if (ImportedOptions is not { } options || !CanEditVersionSettings) return;
        _reviewingArguments = true;
        if (!string.IsNullOrWhiteSpace(options.JvmArguments)) VerJvmPrefix = options.JvmArguments;
        if (!string.IsNullOrWhiteSpace(options.GameArguments)) VerGameSuffix = options.GameArguments;
        if (!string.IsNullOrWhiteSpace(options.PreLaunchCommand)) VerPreLaunchCmd = options.PreLaunchCommand;
        ImportedOptions = null;
        ShowToast("已填入整合包参数。请核对下方内容，保存版本设置后才会生效。");
    }

    [RelayCommand]
    private void IgnorePackArguments()
    {
        if (ImportedOptions is null || !CanEditVersionSettings) return;
        ImportedOptions = null;
        QueueVersionEdit(SelectedInstance!.Id, nameof(ImportedOptions), static s => s with { PendingImport = null });
    }
    [ObservableProperty] private bool _verWaitPreCmd = true;
    [ObservableProperty] private bool _verDisableVerify;
    [ObservableProperty] private bool _verIgnoreJavaCheck;
    [ObservableProperty] private bool _verDisableModUpdate;
    [ObservableProperty] private double _ramTotalGb = 16;
    [ObservableProperty] private double _ramUsedGb = 6;
    [ObservableProperty] private double _ramFreeGb = 6;

    // Instance Content (Mods / Components / Saves / Resources / Servers / Export)
    [ObservableProperty] private IReadOnlyList<ModEntry> _mods = [];
    public ObservableCollection<LoaderComponentState> Components { get; } = [];
    [ObservableProperty] private IReadOnlyList<WorldSaveEntry> _saves = [];
    private List<WorldSaveEntry> _allSaves = [];
    [ObservableProperty] private string _saveSearchKeyword = "";
    [ObservableProperty] private string _saveSortMode = "time"; // time | name | size
    public string SaveSortButtonLabel => UiText.Get(SaveSortMode switch
    {
        "name" => "排序：名称",
        "size" => "排序：大小",
        _ => "排序：最近游玩"
    });
    [ObservableProperty] private string _saveRenameDraft = "";
    [ObservableProperty] private ServerEntry? _editingServer;
    [ObservableProperty] private string _editServerName = "";
    [ObservableProperty] private string _editServerAddress = "";
    public bool IsEditingServer => EditingServer is not null;
    [ObservableProperty] private IReadOnlyList<SaveBackupEntry> _saveBackups = [];
    public IReadOnlyList<InstanceResourceEntry> SelectedSaveDatapacks => IsSaveDatapacksOpen ? Resources : [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSaveDatapacksOpen))]
    private WorldSaveEntry? _activeDatapackSave;
    public bool IsSaveDatapacksOpen => ActiveDatapackSave is not null;
    public bool HasNoSelectedSaveDatapacks => IsSaveDatapacksOpen && !IsLoadingResources && Resources.Count == 0;
    public ObservableCollection<LauncherNewsCard> LauncherNews { get; } = [];
    public IReadOnlyList<string> SaveDifficultyLabels { get; } = ["和平", "简单", "普通", "困难"];
    [ObservableProperty] private IReadOnlyList<InstanceResourceEntry> _resources = [];
    private List<InstanceResourceEntry> _allResources = [];
    [ObservableProperty] private string _resourceSearchKeyword = "";
    public ObservableCollection<ServerEntry> Servers { get; } = [];
    private List<ModEntry> _allMods = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowingModPreview))] private string[] _pendingModFiles = [];
    public bool ShowingModPreview => PendingModFiles.Length != 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanEditModList))] private string _modScanStatus = "";
    public bool CanEditModList => !IsLoadingTabContent && ModScanStatus.Length == 0;
    [ObservableProperty] private double _modScanRatio;
    private ImmutableArray<ModEntry> _lastModRead;
    private string[] _scanNames = [];
    private void ClearModPreview()
    {
        _scanNames = [];
        PendingModFiles = [];
        ModScanStatus = "";
        ModScanRatio = 0;
    }

    private void FilterModPreview()
    {
        var term = ModSearchKeyword.Trim();
        PendingModFiles = term.Length == 0 ? _scanNames :
            _scanNames.Where(name => name.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private async Task<ImmutableArray<ModEntry>> ReadModListAsync(Guid id, int revision, CancellationToken ct)
    {
        if (_content is not Core.Content.InstanceContentService service)
            return await _content.GetModsAsync(id, ct);
        var started = Environment.TickCount64;
        bool active = true;
        void Report(Core.Content.InstanceContentService.ModScanProgress p)
        {
            if (!active || RevisionChanged() || p.Done < ModScanRatio * p.Total) return;
            if (ModScanStatus.Length == 0 && _allMods.Count * 2 <= p.Total) FilterModPreview();
            ModScanRatio = (double)p.Done / p.Total;
            ModScanStatus = UiText.Text("正在读取模组 {0}/{1}", p.Done, p.Total);
        }
        bool RevisionChanged() => revision != _detailSeq || ct.IsCancellationRequested || !IsModsTab;
        Core.Content.InstanceContentService.ModScanProgress? latest = null;
        var progress = new Progress<Core.Content.InstanceContentService.ModScanProgress>(p =>
        {
            if (!active || RevisionChanged()) return;
            if (p.Names != null) _scanNames = p.Names;
            if (latest == null || p.Done >= latest.Done) latest = p;
            if (Environment.TickCount64 - started >= 65) Report(latest);
        });
        try
        {
            var scan = service.GetModsAsync(id, progress, ct, CurrentAppearance.LowLoadMode);
            if (!scan.IsCompleted)
            {
                var threshold = Task.Delay(65, ct);
                if (await Task.WhenAny(scan, threshold) == threshold && latest != null) Report(latest);
            }
            return await scan;
        }
        finally { active = false; }
    }
    private List<ModEntry> _selectedModsBatch = [];
    public bool HasSelectedModsBatch => _selectedModsBatch.Count > 0;
    public bool HasSelectedModUpdates => _selectedModsBatch.Any(m => m.HasUpdate);
    public string SelectedModsBatchLabel => $"已选 {_selectedModsBatch.Count} 个 Mod";
    [ObservableProperty] private bool _isResourcePreviewOpen;
    [ObservableProperty] private WorldSaveDetails? _selectedSaveDetails;
    [ObservableProperty] private bool _isSaveDetailsOpen;
    [ObservableProperty] private bool _isSaveDetailsBusy;
    [ObservableProperty] private int _saveDifficultyDraft;
    [ObservableProperty] private bool _saveCommandsDraft;
    [ObservableProperty] private bool _saveLockDifficultyDraft;
    private BitmapSource? _resourcePreviewBitmap;
    [ObservableProperty] private string _resourcePreviewTitle = "截图预览";
    public BitmapSource? ResourcePreviewBitmap
    {
        get => _resourcePreviewBitmap;
        private set => SetProperty(ref _resourcePreviewBitmap, value);
    }
    public bool HasResourcePreviewBitmap => ResourcePreviewBitmap is not null;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsModFilterAll), nameof(IsModFilterEnabled), nameof(IsModFilterDisabled), nameof(IsModFilterUpdates), nameof(IsModFilterErrors), nameof(IsModFilterDuplicate))]
    private string _modFilterMode = "all"; // all | enabled | disabled | updates | errors
    [ObservableProperty] private string _modSearchKeyword = "";
    [ObservableProperty] private string _activeResourceKind = "Screenshot"; // Screenshot | ResourcePack | ShaderPack | Schematic
    [ObservableProperty] private string _newServerName = "";
    [ObservableProperty] private string _newServerAddress = "";

    // Download Center (PCL-Style Categories + Filters + Favorites + Queue)
    public ObservableCollection<ResourceSearchItem> SearchResults { get; } = [];
    public ObservableCollection<DownloadSourceInfo> DownloadSources { get; } = [];
    public ObservableCollection<string> DownloadVersionFilters { get; } = ["全部版本", "1.21.4", "1.21.1", "1.20.4", "1.20.1", "1.19.2", "1.12.2"];
    public ObservableCollection<string> DownloadLoaderFilters { get; } = ["全部加载器", "Fabric", "NeoForge", "Forge", "Quilt", "LiteLoader"];
    public ObservableCollection<string> DownloadSourceFilters { get; } = ["全部来源", "仅 Modrinth", "仅 CurseForge"];
    [ObservableProperty] private IReadOnlyList<ResourceFileVersion> _downloadFileVersions = Array.Empty<ResourceFileVersion>();
    private IReadOnlyList<ResourceFileVersion> _allDownloadFileVersions = [];
    [ObservableProperty] private IReadOnlyList<string> _detailFileMcVersions = ["全部版本"];
    [ObservableProperty] private IReadOnlyList<string> _detailFileLoaders = ["全部加载器"];
    public ObservableCollection<string> DetailFileChannels { get; } = ["全部通道", "正式版", "测试版", "开发版"];
    [ObservableProperty] private string _detailFileMcVersionFilter = "全部版本";
    [ObservableProperty] private string _detailFileLoaderFilter = "全部加载器";
    [ObservableProperty] private string _detailFileChannelFilter = "全部通道";
    public bool HasAnyRawDownloadFiles => _allDownloadFileVersions.Count > 0;
    public ObservableCollection<DownloadTaskRow> DownloadTasks { get; } = [];
    [ObservableProperty] private string _downloadCenterSection = "resources";
    [ObservableProperty] private bool _isEnqueueingResource;
    [ObservableProperty] private ResourceSearchItem? _selectedResource;
    [ObservableProperty] private ResourceFileVersion? _selectedDownloadFile;
    [ObservableProperty] private WorldSaveEntry? _selectedDatapackWorld;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstallSelectedResource))]
    private bool _isDependencyPromptOpen;
    public ObservableCollection<GameInstallLoaderSlot> GameInstallLoaders { get; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGameCoreVersionList), nameof(ShowGameInstallPage))]
    private bool _isGameInstallPageOpen;
    [ObservableProperty] private string _gameInstallTargetVersion = "";
    [ObservableProperty] private string _gameInstallTargetReleaseDate = "";
    [ObservableProperty] private string _gameInstallInstanceName = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGameInstallHint))]
    private string _gameInstallHintText = "";
    private bool _isGameInstallNameUserEdited;
    private bool _updatingGameInstallNameInternally;
    private ResourceSearchItem? _gameInstallSourceItem;
    private CancellationTokenSource? _loaderVersionsCts;

    [ObservableProperty] private string _downloadCategory = "GameCore"; // GameCore | Modpack | Mod | Shader | ResourcePack | DataPack | World | Favorites
    [ObservableProperty] private string _downloadKeyword = "";
    [ObservableProperty] private string _downloadVersionFilter = "全部版本";
    [ObservableProperty] private string _downloadLoaderFilter = "全部加载器";
    [ObservableProperty] private string _downloadSourceFilter = "全部来源";
    [ObservableProperty] private bool _downloadIncludeSnapshots;
    [ObservableProperty] private bool _isSearchingDownloads;
    [ObservableProperty] private bool _isLoadingDownloadFiles;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanEditModList))] private bool _isLoadingTabContent;
    [ObservableProperty] private bool _isLoadingResources;
    [ObservableProperty] private string _downloadQueueSummary = "没有正在进行的下载";
    [ObservableProperty] private double _downloadQueuePercent;

    // Global Settings (10 Categories)
    public ObservableCollection<JavaRuntimeInfo> JavaRuntimes { get; } = [];
    public ObservableCollection<JavaInstallOption> JavaInstallOptions { get; } = [];
    [ObservableProperty] private GlobalSettings _globalSettings = GlobalSettings.CreateDefault();
    [ObservableProperty] private int _globalIsolationIndex;
    [ObservableProperty] private int _globalPostLaunchIndex;
    [ObservableProperty] private int _globalProcessPriorityIndex;
    [ObservableProperty] private int _globalMemModeIndex;
    [ObservableProperty] private double _globalMaxMemGb = 4;
    [ObservableProperty] private string _globalDefaultWindowTitle = "Minecraft {vername}";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGlobalCustomWindowSize))]
    private int _globalDefaultWindowModeIndex;
    public bool IsGlobalCustomWindowSize => GlobalDefaultWindowModeIndex == 3;
    [ObservableProperty] private int _globalDefaultWindowWidth = 854;
    [ObservableProperty] private int _globalDefaultWindowHeight = 480;
    [ObservableProperty] private int _globalPreferredIpStackIndex; // 0=IPv4, 1=JavaDefault, 2=IPv6
    [ObservableProperty] private string _globalDefaultCustomInfo = "";
    [ObservableProperty] private string _globalDefaultJvmPrefix = "-XX:+UseG1GC -XX:-UseAdaptiveSizePolicy -XX:-OmitStackTraceInFastThrow -Djdk.lang.Process.allowAmbiguousCommands=true -Dfml.ignoreInvalidMinecraftCertificates=True -Dfml.ignorePatchDiscrepancies=True -Dlog4j2.formatMsgNoLookups=true";
    [ObservableProperty] private string _globalDefaultGameSuffix = "";
    [ObservableProperty] private int _globalRendererIndex;
    [ObservableProperty] private int _globalInitialMemoryMb;
    [ObservableProperty] private bool _globalLockMemory;
    [ObservableProperty] private string _globalPreLaunchCommand = "";
    [ObservableProperty] private bool _globalWaitPreLaunch = true;
    [ObservableProperty] private bool _globalUseJavaExe;
    [ObservableProperty] private bool _globalDisableJavaWrapper = true;
    [ObservableProperty] private bool _globalDisableLegacyFix;
    [ObservableProperty] private bool _globalDisableLwjglUnsafeAgent;
    [ObservableProperty] private bool _globalSetGpuPreference = true;
    [ObservableProperty] private bool _globalFixAuthlib = true;
    [ObservableProperty] private bool _globalDisableCrashAnalysis;
    [ObservableProperty] private bool _globalAutoChangeLanguage = true;
    public bool LastGameExitCrashed { get; private set; }
    [ObservableProperty] private int _globalThreads = 64;
    [ObservableProperty] private int _globalDownloadBandwidthLimitKbps;
    public string DownloadBandwidthLimitLabel => GlobalDownloadBandwidthLimitKbps <= 0
        ? "不限速"
        : GlobalDownloadBandwidthLimitKbps >= 1024 ? $"{GlobalDownloadBandwidthLimitKbps / 1024d:0.##} MB/s"
        : $"{GlobalDownloadBandwidthLimitKbps} KB/s";
    [ObservableProperty] private bool _globalPreferZhMod = true;
    [ObservableProperty] private bool _globalAutoSelectInstance = true;
    [ObservableProperty] private int _globalFileNameFormat = 1;
    [ObservableProperty] private int _globalModNameStyle;
    [ObservableProperty] private int _globalQuickDownloadBehavior;
    [ObservableProperty] private bool _globalHideQuilt = true;
    [ObservableProperty] private bool _globalAutoInstallDependencies = true;
    [ObservableProperty] private bool _globalReadClipboard;
    [ObservableProperty] private bool _globalReleaseNotice;
    [ObservableProperty] private bool _globalSnapshotNotice;
    [ObservableProperty] private int _globalFileConnectionLimit = 8;

    [ObservableProperty] private int _globalFileSource = 1;
    [ObservableProperty] private int _globalVersionListSource = 1;
    [ObservableProperty] private int _globalCommunitySource;
    [ObservableProperty] private int _globalHttpMode;
    [ObservableProperty] private string _globalMinecraftDir = "";
    [ObservableProperty] private string _quickMinecraftDirectory = "";
    [ObservableProperty] private string _newMinecraftDirectory = "";
    public ObservableCollection<string> MinecraftDirectories { get; } = [];
    [ObservableProperty] private int _globalProxyModeIndex; // 0=System, 1=Direct, 2=Manual
    [ObservableProperty] private string _globalProxyAddress = "";
    [ObservableProperty] private string _globalProxyUsername = "";
    [ObservableProperty] private string _globalProxyPassword = "";
    [ObservableProperty] private bool _globalDisableHwAccel;
    [ObservableProperty] private bool _globalDebugLogging;
    [ObservableProperty] private bool _globalSkipFileReuse;
    [ObservableProperty] private bool _globalAddRandomDelay;
    [ObservableProperty] private bool _globalDohEnabled = true;
    [ObservableProperty] private bool _globalAutoMigrate = true;
    [ObservableProperty] private string _manualJavaPathInput = "";
    [ObservableProperty] private string _cacheSizeLabel = "0.0 MB";
    [ObservableProperty] private string _migrationStatusLabel = "检测中...";

    // Computed UI Properties
    public bool IsLaunchPage => ActivePage == "launch";
    public bool IsDownloadPage => ActivePage == "download";
    public bool IsNewsPage => ActivePage == "news";
    public bool IsSettingsPage => ActivePage == "settings";

    public bool HasInstances => Instances.Count > 0;
    public bool IsEmptyLaunchState => IsLaunchPage && !HasInstances;
    public bool ShowLaunchOverview => !HasInstances || IsOverviewTab;
    public bool IsOverviewTab => HasInstances && ActiveInstanceTab == "overview";
    public bool IsVersionSetupTab => HasInstances && ActiveInstanceTab == "setup";
    public bool IsModsTab => HasInstances && ActiveInstanceTab == "mods";
    public bool IsInstallTab => HasInstances && ActiveInstanceTab == "install";
    public bool IsSavesTab => HasInstances && ActiveInstanceTab == "saves";
    public bool IsResourcesTab => HasInstances && ActiveInstanceTab == "resources";
    public bool IsServersTab => HasInstances && ActiveInstanceTab == "servers";
    public bool IsExportTab => HasInstances && ActiveInstanceTab == "export";

    public bool IsSetupLaunch => ActiveSetupTab == "g_launch";
    public bool IsSetupJava => ActiveSetupTab == "g_java";
    public bool IsSetupManage => ActiveSetupTab == "g_manage";
    public bool IsSetupSource => ActiveSetupTab == "g_source";
    public bool IsSetupUi => ActiveSetupTab == "g_ui";
    public bool IsSetupLang => ActiveSetupTab == "g_lang";
    public bool IsSetupMisc => ActiveSetupTab == "g_misc";
    public bool IsSetupMigration => ActiveSetupTab == "g_migration";
    public bool IsSetupLog => ActiveSetupTab == "g_log";
    public bool IsSetupAbout => ActiveSetupTab == "g_about";

    public bool IsDlGameCore => DownloadCategory == "GameCore";
    public bool ShowGameCoreVersionList => IsDlGameCore && !IsGameInstallPageOpen;
    public bool ShowGameInstallPage => IsDlGameCore && IsGameInstallPageOpen;
    public bool ShowResourceSplitView => !IsDlGameCore;
    public bool HasGameInstallHint => !string.IsNullOrWhiteSpace(GameInstallHintText);
    public bool CanStartGameInstall => IsGameInstallPageOpen && !IsEnqueueingResource && _gameInstallSourceItem is not null
        && !IsInstallIsolationWarningVisible && !WaitingForCompanions(GameInstallLoaders)
        && !string.IsNullOrWhiteSpace(GameInstallInstanceName) && !HasGameInstallNameError;
    public bool IsDlModpack => DownloadCategory == "Modpack";
    public bool IsDlMod => DownloadCategory == "Mod";
    public bool IsDlShader => DownloadCategory == "Shader";
    public bool IsDlResourcePack => DownloadCategory == "ResourcePack";
    public bool IsDlDataPack => DownloadCategory == "DataPack";
    public bool IsDlWorld => DownloadCategory == "World";
    public bool IsSelectedDatapack => SelectedResource?.Loader.Equals("datapack", StringComparison.OrdinalIgnoreCase) == true;
    public bool IsSelectedMod => SelectedResource?.Loader == "mod";
    public bool IsSelectedModpack => SelectedResource?.Loader.Equals("modpack", StringComparison.OrdinalIgnoreCase) == true;
    public bool IsSelectedWorld => SelectedResource?.Loader.Equals("world", StringComparison.OrdinalIgnoreCase) == true;
    public bool IsDlFavorites => DownloadCategory == "Favorites";
    public bool ShowDlModFilters => DownloadCategory is "Modpack" or "Mod" or "Shader" or "ResourcePack" or "DataPack" or "World" or "Favorites";
    private bool RequiresResourceTarget => SelectedResource is { } resource
        && !resource.Loader.Equals("gamecore", StringComparison.OrdinalIgnoreCase)
        && !resource.Loader.Equals("modpack", StringComparison.OrdinalIgnoreCase);
    public bool IsDownloadResourcesSection => DownloadCenterSection == "resources";
    public bool IsDownloadQueueSection => DownloadCenterSection == "queue";
    public bool HasDownloadTasks => DownloadTasks.Count > 0;
    public bool HasFinishedDownloadTasks => DownloadTasks.Any(task => task.IsCompleted);
    public bool HasFailedDownloadTasks => DownloadTasks.Any(task => task.IsFailed);
    public bool HasDownloadFileVersions => DownloadFileVersions.Count > 0;
    public bool IsNoDownloadFiles => SelectedResource is not null
        && !SelectedResource.Loader.Equals("gamecore", StringComparison.OrdinalIgnoreCase)
        && !IsLoadingDownloadFiles
        && DownloadFileVersions.Count == 0;
    public bool HasDownloadDatapackWorlds => DownloadDatapackWorlds.Count > 0;
    public bool CanManageMicrosoftCosmetics => SelectedGameAccount?.IsMicrosoftProfile == true;
    public string GameAccountName => SelectedGameAccount is { IsMicrosoftProfile: true } account ? account.Username : UiText.Get("未登录");
    public string SelectedGameAccountInitial
    {
        get
        {
            var name = CanManageMicrosoftCosmetics ? SelectedGameAccount?.Username?.Trim() : null;
            return string.IsNullOrEmpty(name) ? "" : char.ToUpperInvariant(name[0]).ToString();
        }
    }
    public bool CanApplyMicrosoftCape => SelectedMicrosoftCapeOption is { IsActive: false } cape
        && MicrosoftCapeOptions.Contains(cape) && !IsMicrosoftCosmeticsBusy;
    public int ActiveDownloadTaskCount => DownloadTasks.Count(x => x.IsActive);
    public bool HasActiveDownloadTasks => ActiveDownloadTaskCount > 0;
    public bool HasNoSearchResults => !IsSearchingDownloads && SearchResults.Count == 0;
    public bool HasSearchResults => !IsSearchingDownloads && SearchResults.Count > 0;
    public bool IsManualProxyMode => GlobalProxyModeIndex == 2;
    public string SelectedResourceDisplayTitle => SelectedResource?.DisplayTitle ?? "";
    public bool CanOpenSelectedResourceWebPage => !string.IsNullOrWhiteSpace(GetSelectedResourceWebUrl());
    public bool CanInstallSelectedResource => !IsEnqueueingResource && !IsDependencyPromptOpen && SelectedResource is not null
        && !SelectedResource.Loader.Equals("gamecore", StringComparison.OrdinalIgnoreCase)
        && !IsLoadingDownloadFiles && HasDownloadFileVersions && SelectedDownloadFile is not null
        && (IsSelectedModpack || SelectedInstance is not null)
        && IsSelectedDownloadFileCompatible()
        && (!IsSelectedDatapack || SelectedDatapackWorld is not null);
    public string SelectedFileCompatibilityNotice => GetSelectedFileCompatibilityNotice();
    public bool HasSelectedFileCompatibilityNotice => !string.IsNullOrWhiteSpace(SelectedFileCompatibilityNotice);
    public string SelectedDownloadFileLabel => SelectedDownloadFile is null
        ? "请选择具体文件版本"
        : $"{SelectedDownloadFile.DisplayName}（{SelectedDownloadFile.Channel}，{FormatBytes(SelectedDownloadFile.SizeBytes)}）";
    public bool HasSelectedResourceDependencies => !string.IsNullOrWhiteSpace(SelectedResourceDependenciesLabel);
    public string SelectedResourceDependenciesLabel
    {
        get
        {
            var deps = SelectedDownloadFile is not null
                ? SelectedDownloadFile.Dependencies
                : SelectedResource?.Dependencies ?? ImmutableArray<ResourceDependency>.Empty;
            if (deps.IsDefault) deps = ImmutableArray<ResourceDependency>.Empty;
            var required = deps.Where(x => x.IsRequired).DistinctBy(x => (x.Source, x.Id, x.VersionId, x.Name)).ToArray();
            if (required.Length == 0) return "";
            var manual = required.Where(x => !DependencyLinks.Any(link =>
                    link.Dependency.Id == x.Id && x.Id.Length != 0 || !string.IsNullOrEmpty(x.VersionId) && x.VersionId == link.Dependency.VersionId))
                .Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return UiText.Text("所需前置（{0}）", required.Length) + (manual.Length == 0 ? "" : " " + string.Join("、", manual));
        }
    }

    public string SelectedResourceDownloadsLabel => SelectedResource is null || SelectedResource.Downloads <= 0
        ? ""
        : SelectedResource.Downloads >= 1_000_000
            ? $"{SelectedResource.Downloads / 1_000_000d:0.0}M 次下载"
            : SelectedResource.Downloads >= 1_000
                ? $"{SelectedResource.Downloads / 1_000d:0.0}K 次下载"
                : $"{SelectedResource.Downloads} 次下载";

    public bool IsResShader => ActiveResourceKind == "ShaderPack";
    public bool IsResPack => ActiveResourceKind == "ResourcePack";
    public bool IsResSchematic => ActiveResourceKind == "Schematic";
    public bool IsResScreenshot => ActiveResourceKind == "Screenshot";

    public bool HasNoMods => !IsLoadingTabContent && Mods.Count == 0;
    public bool HasModUpdates => _allMods.Any(m => m.HasUpdate);
    public bool HasModConflicts => _allMods.Any(m => m.HasConflict);
    public bool IsModFilterAll => ModFilterMode == "all";
    public bool IsModFilterEnabled => ModFilterMode == "enabled";
    public bool IsModFilterDisabled => ModFilterMode == "disabled";
    public bool IsModFilterUpdates => ModFilterMode == "updates";
    public bool IsModFilterErrors => ModFilterMode == "errors";
    public bool IsModFilterDuplicate => ModFilterMode == "duplicate";
    public bool CanToggleResourceActive => ActiveResourceKind is "ShaderPack" or "ResourcePack";
    public bool ShowResourceDownloadButton => ActiveResourceKind is "ShaderPack" or "ResourcePack";
    public bool IsScreenshotKind => ActiveResourceKind == "Screenshot";
    public bool HasNoSaves => !IsLoadingTabContent && Saves.Count == 0;
    partial void OnSaveBackupsChanged(IReadOnlyList<SaveBackupEntry> value) => OnPropertyChanged(nameof(BackupUsage));
    public bool HasNoSaveBackups => !IsLoadingTabContent && SaveBackups.Count == 0;
    public bool HasSelectedSaveSeed => SelectedSaveDetails?.Seed is not null;
    public bool IsSelectedSaveHardcore => SelectedSaveDetails?.IsHardcore == true;
    public bool HasNoResources => !IsLoadingResources && Resources.Count == 0;
    public bool HasNoServers => !IsLoadingTabContent && Servers.Count == 0;

    public string InstancePaneToggleText => UiText.Get(IsInstancePaneOpen ? "收起列表" : "展开列表");
    public bool ShowCollapsedInstanceSwitcher => IsLaunchPage && !IsInstancePaneOpen;
    public bool IsCustomWindowSize => VerWindowModeIndex == 3;
    public bool IsCustomMemoryMode => VerMemoryModeIndex == 2;
    public bool IsGlobalCustomMem => GlobalMemModeIndex == 1;
    public string SelectedInstanceFavoriteLabel => UiText.Get(SelectedInstance?.IsFavorite == true ? "已收藏" : "添加收藏");


    public bool IsMonochrome => CurrentAppearance.Monochrome;
    public bool IsGradient => !IsMonochrome;

    [RelayCommand]
    private Task SetSurfaceAsync(string mode) => UpdateAppearanceAsync(a => a with { Monochrome = mode == "mono" });

    public bool IsThemeLight => CurrentAppearance.Theme == ThemePreference.Light;
    public bool IsThemeDark => CurrentAppearance.Theme == ThemePreference.Dark;
    public bool IsThemeSystem => CurrentAppearance.Theme == ThemePreference.System;
    public bool IsAccentGraphite => CurrentAppearance.Accent == AccentTint.Graphite;
    public bool IsAccentPine => CurrentAppearance.Accent == AccentTint.Pine;
    public bool IsAccentOcean => CurrentAppearance.Accent == AccentTint.Ocean;
    public bool IsAnimationFast => CurrentAppearance.Animation == AnimationSpeed.Fast;
    public bool IsAnimationNormal => CurrentAppearance.Animation == AnimationSpeed.Normal;
    public bool IsAnimationReduced => CurrentAppearance.Animation == AnimationSpeed.Reduced;

    public MainWindowViewModel(
        IInstanceService instances,
        IVersionSetupService setups,
        IInstanceContentService content,
        IJavaManagerService java,
        IDownloadCenterService downloads,
        IGameAuthenticationService gameAuth,
        IGlobalSettingsService settings,
        IGameFolderMigrationService migration,
        IDiagnosticsService diag,
        ILauncherNewsService launcherNews,
        HttpClient http,
        [Microsoft.Extensions.DependencyInjection.FromKeyedServices("resources")] HttpClient? resourceHttp = null)
    {
        _instances = instances;
        _setups = setups;
        PropertyChanged += TrackVersionSetting;
        _content = content;
        _java = java;
        _downloads = downloads;
        _gameAuth = gameAuth;
        _settings = settings;
        _migration = migration;
        _diag = diag;
        _launcherNews = launcherNews;
        _http = http;
        _resourceHttp = resourceHttp ?? http;
        foreach (var opt in _java.GetInstallOptions()) JavaInstallOptions.Add(opt);
    }

    public void ShowToast(string message, bool isError = false)
    {
        WpfUiHelper.Post(() =>
        {
            _toastCts?.Cancel();
            _toastCts = new CancellationTokenSource();
            var ct = _toastCts.Token;
            ToastMessage = UiText.Get(message);
            IsToastError = isError;
            IsToastVisible = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(isError ? 4000 : 2400, ct).ConfigureAwait(false);
                    WpfUiHelper.Post(() => IsToastVisible = false);
                }
                catch { }
            });
        });
    }

    partial void OnActivePageChanged(string value)
    {
        RestoreHomeModules();
        if (value != "launch")
        {
            if (_loadedSetupId is { } id) _ = SaveVersionInBackgroundAsync(id);
            StopHomePlay();
            if (IsModsTab)
            {
                _detailCts?.Cancel();
                ClearModPreview();
            }
            CancelInstanceInstall();
            CancelGamePatch();
            IsAccountSwitcherOpen = false;
            CloseResourcePreview();
            CloseSaveDetails();
            StopLocalWatch();
            LeaveServers();
            CloseEmbeddedMods();
            CancelModDelete();
        }
        if (ShowQuickDownload) CancelQuickDownload();
        if (value != "settings")
        {
            CancelDirectoryEdit();
            CancelDirectoryRemoval();
            CancelNodeTest();
            CancelSettingsImport();
        }
        if (IsInSubpage) ClearSubpages();
        if (value == "launch" && IsGameLogPanelOpen) RebuildFilteredGameLogs();
        if (value == "launch" && IsOverviewTab) _ = RunPageTaskAsync(LoadSelectedInstanceDetailsAsync);
        if (value == "settings" && IsSetupUi) _ = EnsureHomeSettingsAsync();
        if (value == "launch" && ActiveInstanceTab is "mods" or "saves" or "resources" or "servers")
            _ = RunPageTaskAsync(LoadSelectedInstanceDetailsAsync);
        OnPropertyChanged(nameof(IsLaunchPage));
        OnPropertyChanged(nameof(IsDownloadPage));
        OnPropertyChanged(nameof(IsNewsPage));
        OnPropertyChanged(nameof(IsToolsPage));
        if (value != "tools")
        {
            CancelToolRequest();
            ShowShortcutOptions = false;
        }
        OnPropertyChanged(nameof(IsSettingsPage));
        OnPropertyChanged(nameof(IsEmptyLaunchState));
        OnPropertyChanged(nameof(ShowCollapsedInstanceSwitcher));
        NotifyPclNavigationState();
        if (value == "settings")
        {
            if (IsSetupLog) _ = RefreshLogsAsync();
            if (IsSetupSource) ReloadDownloadNodes();
            _ = RunPageTaskAsync(RefreshSettingsAuxAsync);
        }
        else CancelLogCleanup();
        if (value != "news")
        {
            _newsLoadCts?.Cancel();
            _newsLoadCts?.Dispose();
            _newsLoadCts = null;
            IsLoadingNews = IsLoadingMoreNews = false;
        }
        else if (!_newsLoaded) _ = LoadLauncherNewsAsync();
        if (value == "download")
        {
            if (IsManualDownloadSection)
            {
                if (_manualRequest is null && _manualCatalogue.Count == 0) _ = LoadManualCatalogueAsync();
            }
            else if (IsDownloadResourcesSection)
                EnsureDownloadResourcesLoaded();
        }
    }

    partial void OnIsInstancePaneOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(InstancePaneToggleText));
        OnPropertyChanged(nameof(ShowCollapsedInstanceSwitcher));
    }

    partial void OnActiveInstanceTabChanged(string value)
    {
        RestoreHomeModules();
        if (value != "overview") StopHomePlay();
        CancelInstanceInstall();
        CancelGamePatch();
        CloseEmbeddedMods();
        LeaveServers();
        CancelModDelete();
        CancelSaveAction();
        if (value != "saves" && IsSaveDatapacksOpen) CloseSaveDatapacks();
        if (value != "resources") { SchematicFolder = ""; CancelResourceView(); }
        CloseResourcePreview();
        CloseSaveDetails();
        if (value != "overview") IsAccountSwitcherOpen = false;
        if (IsOverviewTab && IsGameLogPanelOpen) RebuildFilteredGameLogs();
        OnPropertyChanged(nameof(ShowLaunchOverview));
        OnPropertyChanged(nameof(IsOverviewTab));
        OnPropertyChanged(nameof(IsVersionSetupTab));
        OnPropertyChanged(nameof(IsModsTab));
        OnPropertyChanged(nameof(IsInstallTab));
        OnPropertyChanged(nameof(IsSavesTab));
        OnPropertyChanged(nameof(IsResourcesTab));
        OnPropertyChanged(nameof(IsServersTab));
        OnPropertyChanged(nameof(IsExportTab));
        NotifyPclNavigationState();
        _ = LoadSelectedInstanceDetailsAsync();
    }

    partial void OnActiveSetupTabChanged(string value)
    {
        if (value != "g_manage") { CancelDirectoryEdit(); CancelDirectoryRemoval(); }
        OnPropertyChanged(nameof(IsSetupLaunch));
        OnPropertyChanged(nameof(IsSetupJava));
        OnPropertyChanged(nameof(IsSetupManage));
        OnPropertyChanged(nameof(IsSetupSource));
        OnPropertyChanged(nameof(IsSetupUi));
        if (IsSettingsPage && IsSetupUi) _ = EnsureHomeSettingsAsync();
        OnPropertyChanged(nameof(IsSetupLang));
        OnPropertyChanged(nameof(IsSetupMisc));
        OnPropertyChanged(nameof(IsSetupMigration));
        OnPropertyChanged(nameof(IsSetupLog));
        OnPropertyChanged(nameof(IsSetupAbout));
        if (value == "g_source") ReloadDownloadNodes();
        else CancelNodeTest();
        if (value == "g_lang" && UiLanguageOptions.Length == 0) SyncLanguageSettings(GlobalSettings);
        if (value == "g_log") _ = RefreshLogsAsync();
        else CancelLogCleanup();
        if (value != "g_misc")
        {
            CancelSettingsImport();
        }
    }

    private void EnsureDownloadResourcesLoaded()
    {
        if (IsDlGameCore) _ = LoadGameVersionGroupsAsync();
        else if (SearchResults.Count == 0 && !IsSearchingDownloads) _ = SearchDownloadsAsync();
        else if (SelectedResource is not null && !IsLoadingDownloadFiles && DownloadFileVersions.Count == 0)
            _ = LoadDownloadFilesAsync(SelectedResource);
    }

    partial void OnDownloadCenterSectionChanged(string value)
    {
        if (ShowQuickDownload) CancelQuickDownload();
        OnPropertyChanged(nameof(IsDownloadResourcesSection));
        OnPropertyChanged(nameof(IsDownloadQueueSection));
        OnPropertyChanged(nameof(IsManualDownloadSection));
        if (IsManualDownloadSection) _ = LoadManualCatalogueAsync();
        else
        {
            var previous = _manualRequest;
            _manualRequest = null;
            previous?.Cancel();
        }
        NotifyDownloadNavigation();
    }

    partial void OnIsEnqueueingResourceChanged(bool value)
    {
        OnPropertyChanged(nameof(HasInstanceInstallSelection));
        OnPropertyChanged(nameof(CanResetSelectedInstanceToVanilla));
        OnPropertyChanged(nameof(CanSaveResourceFile));
        OnPropertyChanged(nameof(CanInstallSelectedResource));
        OnPropertyChanged(nameof(CanStartGameInstall));
    }

    partial void OnGameInstallInstanceNameChanged(string value)
    {
        if (!_updatingGameInstallNameInternally)
            _isGameInstallNameUserEdited = true;
        IsInstallIsolationWarningVisible = false;
        ValidateGameInstallInstanceName();
        OnPropertyChanged(nameof(CanStartGameInstall));
    }

    partial void OnIsLoadingDownloadFilesChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSaveResourceFile));
        OnPropertyChanged(nameof(IsNoDownloadFiles));
        OnPropertyChanged(nameof(CanInstallSelectedResource));
        OnPropertyChanged(nameof(SelectedFileCompatibilityNotice));
        OnPropertyChanged(nameof(HasSelectedFileCompatibilityNotice));
    }

    partial void OnDownloadCategoryChanged(string? oldValue, string newValue)
    {
        if (ShowQuickDownload) CancelQuickDownload();
        var value = newValue;
        if (oldValue == "Favorites")
        {
            EditingFavoriteFolders = ConfirmDeleteFavoriteFolder = false;
            SetFavoriteSelection([]);
        }
        if (IsGameInstallPageOpen) ExitGameInstallPage();
        CancelResourceSearch();
        if (oldValue is not null) _browseStates[oldValue] = CurrentBrowseState();
        RestoreBrowseState(_browseStates.GetValueOrDefault(value) ?? new());
        NotifyDownloadNavigation();
        OnPropertyChanged(nameof(IsDlGameCore));
        OnPropertyChanged(nameof(ShowGameCoreVersionList));
        OnPropertyChanged(nameof(ShowGameInstallPage));
        OnPropertyChanged(nameof(ShowResourceSplitView));
        OnPropertyChanged(nameof(IsDlModpack));
        OnPropertyChanged(nameof(IsDlMod));
        OnPropertyChanged(nameof(IsDlShader));
        OnPropertyChanged(nameof(IsDlResourcePack));
        OnPropertyChanged(nameof(IsDlDataPack));
        OnPropertyChanged(nameof(IsDlWorld));
        OnPropertyChanged(nameof(IsDlFavorites));
        OnPropertyChanged(nameof(ShowDlModFilters));
        if (value == "DataPack")
            _ = RefreshDownloadDatapackWorldsAsync();
        else
        {
            DownloadDatapackWorlds.Clear();
            SelectedDatapackWorld = null;
            OnPropertyChanged(nameof(HasDownloadDatapackWorlds));
        }
        if (value == "GameCore")
            _ = LoadGameVersionGroupsAsync();
        else
            _ = SearchDownloadsAsync();
    }

    partial void OnSelectedDownloadFileChanged(ResourceFileVersion? value)
    {
        CancelDependencyCheck();
        ResetDependencyLinks();
        OnPropertyChanged(nameof(CanSaveResourceFile));
        OnPropertyChanged(nameof(SelectedDownloadFileLabel));
        OnPropertyChanged(nameof(SelectedFileCompatibilityNotice));
        OnPropertyChanged(nameof(HasSelectedFileCompatibilityNotice));
        OnPropertyChanged(nameof(SelectedResourceDependenciesLabel));
        OnPropertyChanged(nameof(CanInstallSelectedResource));
        OnPropertyChanged(nameof(HasSelectedResourceDependencies));
    }
    partial void OnSelectedResourceChanged(ResourceSearchItem? value)
    {
        if (value is null) _previousResources.Clear();
        CancelDependencyCheck();
        OnPropertyChanged(nameof(CanSaveResourceFile));
        OnPropertyChanged(nameof(IsSelectedDatapack));
        OnPropertyChanged(nameof(IsSelectedMod));
        OnPropertyChanged(nameof(IsSelectedModpack));
        OnPropertyChanged(nameof(IsSelectedWorld));
        NotifyResourceTarget();
        OnPropertyChanged(nameof(IsNoDownloadFiles));
        OnPropertyChanged(nameof(SelectedResourceDownloadsLabel));
        OnPropertyChanged(nameof(SelectedResourceDisplayTitle));
        OnPropertyChanged(nameof(CanOpenSelectedResourceWebPage));
        OnPropertyChanged(nameof(CanInstallSelectedResource));
        OnPropertyChanged(nameof(SelectedResourceDependenciesLabel));
        OnPropertyChanged(nameof(HasSelectedResourceDependencies));
        _ = LoadDownloadFilesAsync(value);
        if (IsSelectedDatapack) _ = RefreshDownloadDatapackWorldsAsync();
    }
    partial void OnSelectedDatapackWorldChanged(WorldSaveEntry? value) =>
        OnPropertyChanged(nameof(CanInstallSelectedResource));
    partial void OnSelectedSaveDetailsChanged(WorldSaveDetails? value)
    {
        OnPropertyChanged(nameof(HasSelectedSaveSeed));
        OnPropertyChanged(nameof(IsSelectedSaveHardcore));
    }
    partial void OnGlobalProxyModeIndexChanged(int value) => OnPropertyChanged(nameof(IsManualProxyMode));

    partial void OnActiveResourceKindChanged(string value)
    {
        SchematicFolder = "";
        CloseResourcePreview();
        OnPropertyChanged(nameof(IsResShader));
        OnPropertyChanged(nameof(IsResPack));
        OnPropertyChanged(nameof(IsResSchematic));
        OnPropertyChanged(nameof(IsResScreenshot));
        OnPropertyChanged(nameof(CanToggleResourceActive));
        OnPropertyChanged(nameof(ShowResourceDownloadButton));
        OnPropertyChanged(nameof(IsScreenshotKind));
        NotifyPclNavigationState();
        if (IsResourcesTab) _ = LoadResourcesAsync();
    }

    partial void OnInstanceSearchChanged(string value)
    {
        if (!_applyingDirectory) ScheduleInstanceSearchRefresh();
    }
    partial void OnInstanceFavoritesOnlyChanged(bool value)
    {
        if (!_applyingDirectory) FilterCachedInstances();
    }
    partial void OnModSearchKeywordChanged(string value)
    {
        if (_scanNames.Length != 0 && _allMods.Count * 2 <= _scanNames.Length) FilterModPreview();
        ApplyModFilter();
    }
    partial void OnModFilterModeChanged(string value) => ApplyModFilter();
    partial void OnResourceSearchKeywordChanged(string value) => ApplyResourceFilter();
    partial void OnDetailFileMcVersionFilterChanged(string value) => ApplyDetailFileFilters();
    partial void OnDetailFileLoaderFilterChanged(string value) => ApplyDetailFileFilters();
    partial void OnDetailFileChannelFilterChanged(string value) => ApplyDetailFileFilters();
    partial void OnSaveSearchKeywordChanged(string value) => ApplySaveFilter();
    partial void OnSaveSortModeChanged(string value)
    {
        OnPropertyChanged(nameof(SaveSortButtonLabel));
        ApplySaveFilter();
    }
    partial void OnEditingServerChanged(ServerEntry? value) => OnPropertyChanged(nameof(IsEditingServer));

    [RelayCommand]
    private void SelectModFilter(string mode) => ModFilterMode = mode;

    partial void OnSelectedInstanceChanged(GameInstance? oldValue, GameInstance? newValue)
    {
        if (oldValue?.Id != newValue?.Id || oldValue?.GameDirectory != newValue?.GameDirectory ||
            oldValue?.GameVersion != newValue?.GameVersion || oldValue != null && newValue != null &&
            !oldValue.Loaders.SequenceEqual(newValue.Loaders))
        {
            (TrialMessage, CanReportTrial) = ("", false);
        }
        CancelGamePatch();
        if (oldValue?.Id != newValue?.Id) InstalledGamePatch = null;
        OnPropertyChanged(nameof(GamePatchLabel));
        OnPropertyChanged(nameof(InstanceOverviewSummary));
        OnPropertyChanged(nameof(ModpackProjectLabel));
        CancelModDelete();
        if (oldValue?.Id == newValue?.Id && oldValue is not null && newValue is not null &&
            (oldValue.GameVersion != newValue.GameVersion || oldValue.Directory != newValue.Directory ||
                oldValue.SharedDirectory != newValue.SharedDirectory || !oldValue.Loaders.SequenceEqual(newValue.Loaders)))
            ResetInstanceInstallLoaders();
        if (oldValue?.Id != newValue?.Id)
        {
            StopHomePlay();
            ResetInstanceInstallLoaders();
            SelectInstanceLog(newValue?.Id);
            CloseEmbeddedMods();
            CancelSaveAction();
            LeaveServers();
            Servers.Clear();
            SchematicFolder = "";
            CloseResourcePreview();
            CloseSaveDetails();
            _allSaves = [];
            Saves = [];
            SaveBackups = [];
            FailedWorlds = [];
            BackupStatus = PerformanceSummary = PlanName = "";
            PlanNames = [];
            SnapshotSlot = 0;
            CloseSaveDatapacks();
            CancelResourceView();
            SelectedDatapackWorld = null;
            _requestedWorld = null;
            if (_modsInstanceId != newValue?.Id)
            {
                _allMods = [];
                _lastModRead = default;
                _modsInstanceId = null;
                _modIndex.Clear();
                Mods = [];
                SetSelectedModsBatch([]);
            }
        }
        CancelDependencyCheck();
        UpdateLaunchButton();
        RememberVersion(newValue);
        RenameInstanceInput = newValue?.Name ?? "";
        InstanceNoteInput = newValue?.SummaryNote ?? "";
        EditInstanceCategory = (int)(newValue?.Category ?? InstanceCategory.Automatic);
        EditInstanceIcon = Controls.InstanceArtwork.IconIndex(newValue?.Icon);
        _pendingArtwork = null;
        if (_loadedSetupId != newValue?.Id)
        {
            if (_loadedSetupId is { } previous) _ = SaveVersionInBackgroundAsync(previous);
            _loadedSetupId = null;
            ShowHomeOverride(null);
            _reviewingArguments = false;
            OnPropertyChanged(nameof(CanEditVersionSettings));
            ImportedOptions = null;
        }
        DeleteInstanceFiles = false;
        IsConfirmDeleteOpen = false;
        OnPropertyChanged(nameof(SelectedInstanceFavoriteLabel));
        OnPropertyChanged(nameof(CanInstallSelectedResource));
        OnPropertyChanged(nameof(SelectedFileCompatibilityNotice));
        OnPropertyChanged(nameof(HasSelectedFileCompatibilityNotice));
        OnPropertyChanged(nameof(ShowVanillaNoModLoaderBanner));
        OnPropertyChanged(nameof(CanResetSelectedInstanceToVanilla));
        OnPropertyChanged(nameof(InstanceInstallSummaryLabel));
        NotifyPclNavigationState();
        _ = LoadSelectedInstanceDetailsAsync();
        if (IsSettingsPage && IsSetupUi) _ = EnsureHomeSettingsAsync();
        if (ActivePage == "download" && SelectedResource is { Loader: not "gamecore" }
            && !IsLoadingDownloadFiles && HasAnyRawDownloadFiles)
        {
            _settingDetailFilters = true;
            try { SetInstanceDetailFilters(); }
            finally { _settingDetailFilters = false; }
            ApplyDetailFileFilters();
        }
        if (IsSelectedDatapack || IsDlDataPack) _ = RefreshDownloadDatapackWorldsAsync();
    }

    partial void OnSelectedGameAccountChanged(GameAccount? value)
    {
        if (_renamingAccountId is not null && _renamingAccountId != value?.Id) ClosePlayerRename();
        OnPropertyChanged(nameof(CanManageMicrosoftCosmetics));
        OnPropertyChanged(nameof(ShowMinecraftLinks));
        OnPropertyChanged(nameof(SelectedGameAccountInitial));
        OnPropertyChanged(nameof(GameAccountName));
        UpdateLaunchButton();
        NotifyPclNavigationState();
        if (value?.IsMicrosoftProfile == true && _microsoftCosmeticsAccountId == value.Id) return;
        _microsoftCosmeticsAccountId = value?.IsMicrosoftProfile == true ? value.Id : null;
        CancelMicrosoftCosmetics();
        StopCapePreviews();
        MicrosoftSkinVariantIndex = 0;
        MicrosoftCapeOptions.Clear();
        SelectedMicrosoftCapeOption = null;
        MicrosoftSkinPreview = null;
        if (value?.IsMicrosoftProfile == true)
            _ = LoadMicrosoftCosmeticsAsync(value.Id);
        else
            MicrosoftCosmeticsStatus = "选择微软正版账户后，可管理皮肤和披风。";
    }

    partial void OnSelectedMicrosoftCapeOptionChanged(MicrosoftCapeOption? value) =>
        OnPropertyChanged(nameof(CanApplyMicrosoftCape));

    partial void OnIsMicrosoftCosmeticsBusyChanged(bool value) =>
        OnPropertyChanged(nameof(CanApplyMicrosoftCape));

    partial void OnVerWindowModeIndexChanged(int value) => OnPropertyChanged(nameof(IsCustomWindowSize));

    partial void OnCurrentAppearanceChanged(AppearanceSettings? oldValue, AppearanceSettings newValue)
    {
        if (oldValue?.HiddenHomeModules != newValue.HiddenHomeModules || oldValue?.HomeOrder != newValue.HomeOrder) RefreshHomeModules();
        SyncLauncherTitle(oldValue, newValue);
        if (oldValue?.FontFamily != newValue.FontFamily || oldValue?.MotdFontFamily != newValue.MotdFontFamily)
            SyncFontSelection(newValue);
        OnPropertyChanged(nameof(DisplayStartupLogo));
        if (oldValue?.LowLoadMode != newValue.LowLoadMode) OnPropertyChanged(nameof(LowLoadMode));
        OnPropertyChanged(nameof(LockWindowSize));
        OnPropertyChanged(nameof(DisplayLaunchHints));
        OnPropertyChanged(nameof(ShowLaunchingHint));
        OnPropertyChanged(nameof(IsMonochrome));
        OnPropertyChanged(nameof(IsGradient));
        OnPropertyChanged(nameof(IsThemeLight));
        OnPropertyChanged(nameof(IsThemeDark));
        OnPropertyChanged(nameof(IsThemeSystem));
        OnPropertyChanged(nameof(IsAccentGraphite));
        OnPropertyChanged(nameof(IsAccentPine));
        OnPropertyChanged(nameof(IsAccentOcean));
        OnPropertyChanged(nameof(AnimationTick));
        OnPropertyChanged(nameof(AnimationRateLabel));
        OnPropertyChanged(nameof(IsAnimationFast));
        OnPropertyChanged(nameof(IsAnimationNormal));
        OnPropertyChanged(nameof(IsAnimationReduced));
        OnPropertyChanged(nameof(CustomBackgroundLabel));
        OnPropertyChanged(nameof(CanRemoveBackground));
        OnPropertyChanged(nameof(PauseVideoInGame));
        OnPropertyChanged(nameof(BackgroundMode));
    }

    partial void OnIsDarkThemeChanged(bool value) => OnPropertyChanged(nameof(IsThemeLight));
    partial void OnCustomBackgroundBitmapChanged(BitmapSource? value) => OnPropertyChanged(nameof(HasCustomBackground));


    public async Task InitializeAsync()
    {
        try
        {
            GlobalSettings = await _settings.GetAsync();
            SyncFromGlobalSettings(GlobalSettings);
            await LoadCustomBackgroundAsync(GlobalSettings.Appearance.CustomBackgroundPath);

            if (GlobalSettings.Compatibility.AutoMigrateLegacyOnFirstRun)
            {
                try
                {
                    var migration = await _migration.MigrateFromLegacyAsync();
                    MigrationStatusLabel = migration.Summary;
                    if (migration.GameFoldersImported > 0)
                    {
                        GlobalSettings = await _settings.GetAsync();
                        SyncGameDirectories(GlobalSettings.Download);
                    }
                }
                catch (Exception ex)
                {
                    MigrationStatusLabel = $"关联游戏目录失败：{ex.Message}";
                    _diag.Record("WARN", "Migration", ex.Message);
                }
            }
            else
            {
                MigrationStatusLabel = "可手动关联旧版游戏目录，原目录和登录文件会保留。";
            }
            _ = RunPageTaskAsync(LoadToolStateAsync);
            StartDownloadQueueWatcher();
            _ = RunPageTaskAsync(RecoverDownloadsAsync);
            StartProcessWatcher();
            StartGameLogWatcher();

            // IPC launch requests only depend on the local instances and accounts.
            await RunPageTaskAsync(() => Task.Run(() => NexoPaths.EnsureMinecraftStructure(GlobalMinecraftDir)));
            await Task.WhenAll(RescanInstancesAsync(), RefreshGameAccountsAsync());
            _ = RunPageTaskAsync(ScanJavaSilentAsync);
            _ = RunPageTaskAsync(CheckMinecraftUpdatesAsync);
        }
        catch (Exception ex)
        {
            ShowToast($"初始化异常：{ex.Message}", isError: true);
            _diag.Record("ERROR", "UI", ex.Message);
        }
    }

    private async Task RunPageTaskAsync(Func<Task> work)
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _diag.Record("WARN", "UI", ex.Message); }
    }

    // Navigation Commands
    [RelayCommand] private void Navigate(string page) => SelectMainTab(page);
    [RelayCommand] private void ToggleInstancePane() => IsInstancePaneOpen = !IsInstancePaneOpen;
    [RelayCommand] private void SelectInstanceTab(string tab) { ActiveInstanceTab = tab; }
    [RelayCommand] private void SelectSetupTab(string tab) { ActiveSetupTab = tab; }

    [RelayCommand]
    private void OpenRepository(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
            return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address.AbsoluteUri)
            {
                UseShellExecute = true
            })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            ShowToast("无法打开 GitHub 仓库。", isError: true);
        }
    }
    [RelayCommand]
    private void OpenDownloadSourceSettings()
    {
        ActiveSetupTab = "g_source";
        ActivePage = "settings";
    }

    [RelayCommand]
    private void OpenGlobalLaunchSettings()
    {
        ActiveSetupTab = "g_launch";
        ActivePage = "settings";
    }

    [RelayCommand]
    private async Task ClearPinnedDownloadSourceAsync()
    {
        await _downloads.SetPinnedSourceAsync(null);
        await RefreshSourceSettingsAsync();
        ShowToast("已恢复自动选择下载源");
    }

    public void SetSelectedModsBatch(IEnumerable<ModEntry> selected)
    {
        _selectedModsBatch = selected.ToList();
        if (ShowModDeleteConfirm) CancelModDelete();
        OnPropertyChanged(nameof(HasSelectedModUpdates));
        OnPropertyChanged(nameof(HasSelectedModsBatch));
        OnPropertyChanged(nameof(SelectedModsBatchLabel));
    }

    [RelayCommand]
    private void ResetDetailFileFilters()
    {
        _settingDetailFilters = true;
        try
        {
            DetailFileMcVersionFilter = "全部版本";
            DetailFileLoaderFilter = "全部加载器";
            DetailFileChannelFilter = "全部通道";
        }
        finally { _settingDetailFilters = false; }
        ApplyDetailFileFilters();
    }
    [RelayCommand] private void SelectDownloadCategory(string cat) => DownloadCategory = cat;
    [RelayCommand] private void SelectResourceKind(string kind) { ActiveResourceKind = kind; }
    [RelayCommand]
    private void ToggleAccountSwitcher()
    {
        if (IsAccountSwitcherOpen && ShowLaunchMainPage && ShowLaunchOverview)
            IsAccountSwitcherOpen = false;
        else RevealGameAccounts();
    }
    [RelayCommand] private void ToggleGameLogPanel() => IsGameLogPanelOpen = !IsGameLogPanelOpen;
    [RelayCommand]
    private void SelectGameLogFilter(string filter)
    {
        GameLogFilter = filter;
        RebuildFilteredGameLogs();
    }
    [RelayCommand] private void ToggleFavoritesFilter() => InstanceFavoritesOnly = !InstanceFavoritesOnly;
    [RelayCommand] private void ToggleAdvancedSetup() => VerAdvancedOpen = !VerAdvancedOpen;
    [RelayCommand]
    private void RequestDeleteInstance()
    {
        CancelInstanceInstall();
        CancelGamePatch();
        IsConfirmDeleteOpen = SelectedInstance is not null;
    }
    [RelayCommand] private void CancelDeleteInstance() => IsConfirmDeleteOpen = false;
    [RelayCommand]
    private void DismissCrashBanner()
    {
        IsCrashBannerVisible = false;
        if (!HasImportedReport) return;
        LastCrashAnalysis = null;
        ImportedReportName = "";
    }

    internal CancellationTokenSource? BeginCancellableOperation(string stage, double initialPercent = 10)
    {
        if (_lifetime.IsCancellationRequested) return null;
        if (_operationCts is not null)
        {
            ShowToast(UiText.Get("请先等待当前操作完成，或将它取消。"));
            return null;
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _operationCts = cts;
        OperationStage = stage;
        OperationPercent = initialPercent;
        CanCancelOperation = true;
        IsOperationBusy = true;
        return cts;
    }

    internal void EndCancellableOperation(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_operationCts, cts))
        {
            _operationCts = null;
            CanCancelOperation = false;
            OperationContext = OperationSpeed = "";
            IsOperationBusy = false;
        }
        try { cts.Dispose(); } catch { }
    }

    [RelayCommand]
    private void CancelOperation()
    {
        CanCancelOperation = false;
        if (IsLaunching && _launchCts is { IsCancellationRequested: false } lcts)
        {
            OperationStage = "正在取消游戏启动...";
            LaunchButtonText = UiText.Get("正在取消...");
            try { lcts.Cancel(); } catch { }
        }
        if (_operationCts is { IsCancellationRequested: false } octs)
        {
            try { octs.Cancel(); } catch { }
        }
    }

    [RelayCommand]
    private async Task DuplicateSelectedInstanceAsync()
    {
        if (SelectedInstance is null) return;
        if (BeginCancellableOperation($"正在克隆实例 {SelectedInstance.Name}...", 40) is not { } cts) return;
        try
        {
            var target = SelectedInstance.Id;
            await FlushVersionEditsAsync(target);
            var cloned = await _instances.DuplicateAsync(target, ct: cts.Token);
            await RescanInstancesAsync();
            SelectedInstance = Instances.FirstOrDefault(x => x.Id == cloned.Id);
            ShowToast($"已克隆为新实例「{cloned.Name}」");
        }
        catch (OperationCanceledException) { ShowToast("已取消实例克隆"); }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
        finally { EndCancellableOperation(cts); }
    }

    [RelayCommand]
    private async Task ConfirmDeleteInstanceAsync()
    {
        if (SelectedInstance is null) return;
        var name = SelectedInstance.Name;
        var id = SelectedInstance.Id;
        var deleteFiles = DeleteInstanceFiles;
        IsConfirmDeleteOpen = false;
        DeleteInstanceFiles = false;
        try
        {
            await FlushVersionEditsAsync(id);
            await _instances.DeleteAsync(id, deleteFiles, _lifetime.Token);
            await RescanInstancesAsync();
            ShowToast(deleteFiles ? $"已将「{name}」的版本文件夹移入回收站。" : $"已隐藏「{name}」，按 F11 可查看隐藏版本。");
        }
        catch (Exception ex) { ShowToast($"移除失败，{ex.Message}", true); }
    }

    public async Task ImportDroppedFilesAsync(IEnumerable<string> paths, System.Windows.FrameworkElement? owner = null)
    {
        try
        {
            var incoming = paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (incoming is [var folder] && Directory.Exists(folder) &&
                (ShowLaunchMainPage && (ShowLaunchOverview || IsVersionSelectSubpage) || ShowSettingsMainPage && IsSetupManage))
            {
                await ChangeGameDirectoryAsync(folder, DirectoryChange.Drop);
                return;
            }
            var target = SelectedInstance;
            var dropPage = (ActivePage, ActiveSubpage, ActiveInstanceTab, ActiveSetupTab, DownloadCenterSection, DownloadCategory);
            bool StillHere() => !_lifetime.IsCancellationRequested && (owner is null ||
                owner.IsVisible && target?.Id == SelectedInstance?.Id &&
                dropPage == (ActivePage, ActiveSubpage, ActiveInstanceTab, ActiveSetupTab, DownloadCenterSection, DownloadCategory));
            var location = IsLaunchPage && IsResourcesTab ? CurrentResourceLocation() : null;
            var import = new LocalFileImport(location?.Kind, location?.Schematic, EnableMods: true);
            if (IsSavesTab && ActivePage == "launch" && incoming.Any(Directory.Exists))
            {
                await ImportSaveFoldersAsync(incoming.Where(Directory.Exists).ToArray());
                if (target?.Id != SelectedInstance?.Id) return;
            }
            var filePaths = incoming.Where(File.Exists).ToArray();
            if (filePaths.Length == 0)
            {
                if (!IsSavesTab || !IsLaunchPage) ShowToast("请拖入有效的本地文件。", true);
                return;
            }
            if (ActivePage == "launch" && IsExportTab && filePaths.Length == 1 && filePaths[0].EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                await LoadExportConfigAsync(filePaths[0]);
                return;
            }
            var toSaves = ActivePage == "launch" && ActiveInstanceTab == "saves";
            if (toSaves && IsSaveDatapacksOpen && filePaths.All(p => p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                || p.EndsWith(".zip.disabled", StringComparison.OrdinalIgnoreCase)))
            {
                await ImportActiveDatapacksAsync(filePaths);
                return;
            }
            var modpackPaths = await Task.Run(() => filePaths.Where(Nexo.Core.Content.InstanceContentService.IsModpackArchive)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), _lifetime.Token);
            var remainingPaths = filePaths.Except(modpackPaths, StringComparer.OrdinalIgnoreCase).ToArray();
            // Keep all previews in the original workspace. Cancelling one ends the drop,
            // including any ordinary files that have not yet been copied.
            for (var i = 0; i < modpackPaths.Length; ++i)
            {
                var last = i + 1 == modpackPaths.Length && remainingPaths.Length == 0;
                if (!StillHere() || !await ImportLocalModpackFromPathAsync(modpackPaths[i], owner, showQueue: last)) return;
            }

            if (remainingPaths.Length == 0 || !StillHere()) return;
            if (owner is not null)
            {
                var mods = remainingPaths.Where(Nexo.Core.Content.InstanceContentService.IsModFile).Select(Path.GetFullPath).ToArray();
                if (mods.Length != 0)
                {
                    var preview = new Nexo.Desktop.Views.ModGraphPanel(_content, target, mods);
                    if (!await preview.OpenAsync(owner) || !StillHere()) return;
                }
            }
            if (filePaths.Length == 1 && await TryAnalyzeDroppedReportAsync(remainingPaths[0], _lifetime.Token)) return;
            if (!StillHere()) return;
            if (target is null)
            {
                ShowToast("请先选择一个目标游戏实例", isError: true);
                return;
            }

            var importedSaves = 0;
            if (toSaves)
            {
                var saveArchives = remainingPaths.Where(path => string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase)).ToArray();
                foreach (var archive in saveArchives)
                    await _content.ImportSaveArchiveAsync(target.Id, archive, ct: _lifetime.Token);
                importedSaves = saveArchives.Length;
                remainingPaths = remainingPaths.Except(saveArchives, StringComparer.OrdinalIgnoreCase).ToArray();
            }

            var importedFiles = remainingPaths.Length == 0
                ? 0
                : await Task.Run(() => _content.ImportLocalFilesAsync(target.Id, remainingPaths, _lifetime.Token, import), _lifetime.Token);
            var totalImported = importedSaves + importedFiles;
            if (totalImported > 0)
            {
                await RescanInstancesAsync();
                await LoadSelectedInstanceDetailsAsync();
                ShowToast($"已导入 {totalImported} 项至「{target.Name}」");
            }
            else if (modpackPaths.Length == 0)
            {
                ShowToast("未识别到支持的 .jar / .mrpack / .zip / .litematic 文件", isError: true);
            }
        }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }

    public async Task ImportSaveArchiveAsync(string archivePath)
    {
        if (SelectedInstance is null)
        {
            ShowToast("请先选择一个目标游戏版本。", isError: true);
            return;
        }
        try
        {
            var name = Path.GetFileNameWithoutExtension(archivePath);
            await _content.ImportSaveArchiveAsync(SelectedInstance.Id, archivePath);
            await LoadSelectedInstanceDetailsAsync();
            await RescanInstancesAsync();
            ShowToast($"已导入世界存档「{name}」");
        }
        catch (Exception ex) { ShowToast($"导入存档失败：{ex.Message}", isError: true); }
    }

    [RelayCommand]
    private async Task SelectGameAccountAsync(GameAccount? account)
    {
        if (account is not { IsMicrosoftProfile: true } || !GameAccounts.Contains(account)) return;
        try
        {
            if (IsMsLoginActive) CancelMicrosoftLogin();
            await _gameAuth.SelectAccountAsync(account.Id);
            await RefreshGameAccountsAsync();
            IsAccountSwitcherOpen = false;
            ShowToast($"已切换游戏账户：{account.Username}");
        }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }

    partial void OnIsAccountSwitcherOpenChanged(bool value)
    {
        UpdateLaunchButton();
        if (value) return;
        StopCapePreviews();
        DismissMicrosoftHelp();
        ClosePlayerRename();
        CancelAccountRemoval();
        if (IsMsLoginActive) CancelMicrosoftLogin();
    }

    [RelayCommand]
    private void OpenPlayerRename()
    {
        if (SelectedGameAccount?.Kind != GameAccountKind.Microsoft) return;
        CancelAccountRemoval();
        _renamingAccountId = SelectedGameAccount.Id;
        _confirmedPlayerName = null;
        PlayerNameDraft = SelectedGameAccount.Username;
        IsPlayerNameConfirmationOpen = false;
        IsRenamingPlayer = true;
        PlayerNameNotice = "请输入 3 至 16 个英文字母、数字或下划线。";
    }

    [RelayCommand]
    private void ClosePlayerRename()
    {
        _renamingAccountId = null;
        _confirmedPlayerName = null;
        IsRenamingPlayer = IsPlayerNameConfirmationOpen = false;
        PlayerNameDraft = PlayerNameNotice = "";
    }

    [RelayCommand]
    private async Task RenamePlayerAsync()
    {
        if (SelectedGameAccount is not { Kind: GameAccountKind.Microsoft } account ||
            account.Id != _renamingAccountId || !IsRenamingPlayer) return;
        var proposed = PlayerNameDraft.Trim();
        if (!Nexo.Core.Accounts.GameAuthenticationService.IsValidPlayerName(proposed) || proposed == account.Username)
        {
            PlayerNameNotice = "请输入与当前 ID 不同的新名称，长度为 3 至 16 个英文字母、数字或下划线。";
            return;
        }
        if (!IsPlayerNameConfirmationOpen || proposed != _confirmedPlayerName)
        {
            _confirmedPlayerName = proposed;
            PlayerNameNotice = $"确认将「{account.Username}」改为「{proposed}」？修改后 30 天内不能再次更改。";
            IsPlayerNameConfirmationOpen = true;
            return;
        }

        PlayerNameNotice = "正在确认玩家 ID 是否可用…";
        try
        {
            var updated = await _gameAuth.RenameMicrosoftPlayerAsync(account.Id, proposed);
            if (_renamingAccountId == account.Id) ClosePlayerRename();
            await RefreshGameAccountsAsync();
            ShowToast($"玩家 ID 已更新为 {updated.Username}");
        }
        catch (Exception ex)
        {
            if (_renamingAccountId == account.Id)
            {
                IsPlayerNameConfirmationOpen = false;
                _confirmedPlayerName = null;
                PlayerNameNotice = ex.Message;
            }
            else ShowToast(ex.Message, isError: true);
        }
    }

    [RelayCommand]
    private void OpenMicrosoftPasswordPage()
    {
        if (!CanManageMicrosoftCosmetics) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://account.live.com/password/Change", UseShellExecute = true
            });
        }
        catch (Exception ex) { ShowToast($"无法打开账户管理页面：{ex.Message}", isError: true); }
    }

    private int _activeVersionQueries;

    internal event Action? VersionRefreshStarted;
    internal event Action? VersionListRefreshed;
    internal event Action<GameInstance>? VersionFavoriteChanged;

    [RelayCommand]
    private async Task RefreshInstancesAsync(CancellationToken cancellationToken)
    {
        VersionRefreshStarted?.Invoke();
        await RescanInstancesAsync(cancellationToken, manual: true);
    }

    private async Task RescanInstancesAsync(CancellationToken cancellationToken = default, bool manual = false)
    {
        _activeVersionQueries++;
        try { await QueryInstancesAsync(cancellationToken, manual: manual); }
        finally { _activeVersionQueries--; }
    }

    private async Task QueryInstancesAsync(CancellationToken cancellationToken, LocalFolderWatch? source = null, bool manual = false)
    {
        // A disk notification never supersedes an explicit switch, install, import or refresh.
        var sequence = source is null ? Interlocked.Increment(ref _instanceRefreshSequence)
            : Volatile.Read(ref _instanceRefreshSequence);
        var root = GlobalMinecraftDir;
        var items = await _instances.QueryAsync(
            new InstanceQuery(MinecraftDirectory: root, IncludeHidden: true), cancellationToken);
        if (cancellationToken.IsCancellationRequested || sequence != Volatile.Read(ref _instanceRefreshSequence)) return;
        if (!string.IsNullOrWhiteSpace(root) && !_selectedVersionByRoot.ContainsKey(root) && !items.IsEmpty)
        {
            var saved = await Task.Run(() => ReadSelectedVersion(root), cancellationToken);
            if (cancellationToken.IsCancellationRequested || sequence != Volatile.Read(ref _instanceRefreshSequence)) return;
            _selectedVersionByRoot.TryAdd(root, saved);
        }
        if (source is not null)
        {
            if (source != _versionWatch || _lifetime.IsCancellationRequested) return;
            if (VersionRefreshBlocked) { source.Schedule(1200); return; }
        }
        if (!string.Equals(root, GlobalMinecraftDir, StringComparison.OrdinalIgnoreCase)) return;
        _instanceCache = items;
        _instanceCacheRoot = root;
        var previous = VersionRows;
        FilterCachedInstances();
        UpdateVersionWatch();
        if (manual || source != null && previous != VersionRows) VersionListRefreshed?.Invoke();
    }

    private void FilterCachedInstances()
    {
        if (!string.Equals(_instanceCacheRoot, GlobalMinecraftDir, StringComparison.OrdinalIgnoreCase)) return;
        var query = new InstanceQuery(Search: InstanceSearch, FavoritesOnly: InstanceFavoritesOnly,
            HiddenOnly: ShowingHiddenInstances, Category: InstanceCategoryFilter is >= 2 and <= 6 ? (InstanceCategory)InstanceCategoryFilter : null);
        var items = Core.Minecraft.InstanceCatalog.Filter(_instanceCache, query).ToImmutableArray();
        var selectedId = SelectedInstance?.Id;
        var remembered = _selectedVersionByRoot.GetValueOrDefault(GlobalMinecraftDir);
        _applyingInstanceList = true;
        try
        {
            var itemsChanged = !Instances.SequenceEqual(items);
            GroupVersionList(items, itemsChanged);
            if (itemsChanged)
            {
                Instances = items;
                OnPropertyChanged(nameof(Instances));
            }
            if (!HasInstances) RestoreHomeModules();
            OnPropertyChanged(nameof(HasInstances));
            NotifyResourceTarget();
            OnPropertyChanged(nameof(EmptyVersionTitle));
            OnPropertyChanged(nameof(EmptyVersionMessage));
            OnPropertyChanged(nameof(ShowLaunchOverview));
            OnPropertyChanged(nameof(IsEmptyLaunchState));
            OnPropertyChanged(nameof(IsOverviewTab));
            OnPropertyChanged(nameof(IsVersionSetupTab));
            OnPropertyChanged(nameof(IsModsTab));
            OnPropertyChanged(nameof(IsInstallTab));
            OnPropertyChanged(nameof(IsSavesTab));
            OnPropertyChanged(nameof(IsResourcesTab));
            OnPropertyChanged(nameof(IsServersTab));
            OnPropertyChanged(nameof(IsExportTab));
            SelectedInstance = Instances.FirstOrDefault(x => !string.IsNullOrEmpty(remembered) &&
                string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(x.Directory)), remembered, StringComparison.OrdinalIgnoreCase))
                ?? Instances.FirstOrDefault(x => x.Id == selectedId) ?? Instances.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedInstanceId));
        }
        finally { _applyingInstanceList = false; }
    }

    private async Task RefreshDownloadDatapackWorldsAsync()
    {
        var sequence = Interlocked.Increment(ref _datapackWorldRefreshSequence);
        var instance = SelectedInstance;
        if ((!IsDlDataPack && !IsSelectedDatapack) || instance is null)
        {
            DownloadDatapackWorlds.Clear();
            SelectedDatapackWorld = null;
            OnPropertyChanged(nameof(HasDownloadDatapackWorlds));
            OnPropertyChanged(nameof(CanInstallSelectedResource));
            return;
        }

        var previousPath = _requestedWorld ?? SelectedDatapackWorld?.DirectoryPath;
        try
        {
            var worlds = await _content.GetSaveTargetsAsync(instance.Id, _lifetime.Token);
            if (sequence != Volatile.Read(ref _datapackWorldRefreshSequence)
                || (!IsDlDataPack && !IsSelectedDatapack) || SelectedInstance?.Id != instance.Id)
                return;

            DownloadDatapackWorlds.Clear();
            foreach (var world in worlds) DownloadDatapackWorlds.Add(world);
            SelectedDatapackWorld = DownloadDatapackWorlds.FirstOrDefault(world =>
                string.Equals(world.DirectoryPath, previousPath, StringComparison.OrdinalIgnoreCase))
                ?? (_requestedWorld is null ? DownloadDatapackWorlds.FirstOrDefault() : null);
            if (_requestedWorld is not null && SelectedDatapackWorld is null)
                ShowToast("原存档已不存在，请重新选择下载目标。", true);
            _requestedWorld = null;
            OnPropertyChanged(nameof(HasDownloadDatapackWorlds));
            OnPropertyChanged(nameof(CanInstallSelectedResource));
        }
        catch (Exception ex)
        {
            if (sequence != Volatile.Read(ref _datapackWorldRefreshSequence)) return;
            DownloadDatapackWorlds.Clear();
            SelectedDatapackWorld = null;
            OnPropertyChanged(nameof(HasDownloadDatapackWorlds));
            OnPropertyChanged(nameof(CanInstallSelectedResource));
            ShowToast($"读取世界存档失败：{ex.Message}", isError: true);
        }
    }

    private void ScheduleInstanceSearchRefresh()
    {
        _instanceSearchRefreshCts?.Cancel();
        _instanceSearchRefreshCts?.Dispose();
        _instanceSearchRefreshCts = new CancellationTokenSource();
        _ = DebounceInstanceSearchRefreshAsync(_instanceSearchRefreshCts.Token);
    }

    private async Task DebounceInstanceSearchRefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(string.IsNullOrWhiteSpace(InstanceSearch) ? 50 : 75, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            FilterCachedInstances();
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand]
    private void OpenDownloadCategory(string category)
    {
        if (string.IsNullOrWhiteSpace(category)) return;
        ClearSubpages();
        DownloadCenterSection = "resources";
        var sameCategory = string.Equals(DownloadCategory, category, StringComparison.Ordinal);
        DownloadCategory = category;
        ActivePage = "download";
        if (sameCategory && SearchResults.Count == 0)
            _ = SearchDownloadsAsync();
    }

    [RelayCommand]
    private void OpenCurrentResourceDownload()
    {
        var category = ActiveResourceKind switch
        {
            "ShaderPack" => "Shader",
            "ResourcePack" => "ResourcePack",
            _ => "ResourcePack"
        };
        OpenDownloadCategory(category);
    }

    [RelayCommand]
    private async Task StartNewGameDownloadAsync()
    {
        try
        {
            ClearSubpages();
            GameVersionSearchKeyword = "";
            DownloadCenterSection = "resources";
            DownloadCategory = "GameCore";
            ActivePage = "download";
            await LoadGameVersionGroupsAsync();
        }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }

    [RelayCommand]
    private Task ToggleFavoriteInstanceAsync() => ChangeFavoriteAsync(SelectedInstance);

    [RelayCommand]
    private async Task RenameSelectedInstanceAsync()
    {
        if (SelectedInstance is null || string.IsNullOrWhiteSpace(RenameInstanceInput)) return;
        var id = SelectedInstance.Id;
        var name = RenameInstanceInput.Trim();
        try
        {
            await _instances.RenameAsync(id, name, _lifetime.Token);
            if (SelectedInstance?.Id == id && !string.IsNullOrWhiteSpace(InstanceSearch))
                InstanceSearch = "";
            await RescanInstancesAsync();
            if (Instances.FirstOrDefault(x => x.Id == id) is { } renamed)
            {
                SelectedInstance = renamed;
                RememberVersion(renamed);
            }
            ShowToast($"版本已重命名为「{name}」");
        }
        catch (Exception ex) { ShowToast($"重命名失败，{ex.Message}", true); }
    }

    [RelayCommand]
    private async Task RepairSelectedInstanceAsync()
    {
        if (SelectedInstance is null) return;
        if (BeginCancellableOperation($"正在补全 {SelectedInstance.Name} 核心与资产...", 10) is not { } cts) return;
        try
        {
            using var prog = new GameOperationProgress(this, cts, SelectedInstance.Name, p =>
            {
                OperationStage = p.Message ?? p.Stage;
                if (p.Ratio is { } r) OperationPercent = Math.Max(OperationPercent, r * 100);
            });
            var target = SelectedInstance.Id;
            await FlushVersionEditsAsync(target);
            await _instances.RepairAsync(target, prog, cts.Token);
            ShowToast("核心与依赖文件已完整补全");
        }
        catch (OperationCanceledException) { ShowToast("已取消文件补全"); }
        catch (Exception ex) { ShowToast($"补全失败：{ex.Message}", isError: true); }
        finally { EndCancellableOperation(cts); }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task LaunchOrStopGameAsync()
    {
        if (IsLaunching)
        {
            CancelOperation();
            return;
        }
        if (SelectedGameSession is { } sid)
        {
            await StopSessionAsync(sid);
            return;
        }
        await LaunchInstanceCoreAsync(null);
    }

    [RelayCommand]
    private async Task TestLaunchGameAsync()
    {
        ActiveInstanceTab = "overview";
        SelectInstanceLog(SelectedInstance?.Id);
        IsGameLogPanelOpen = true;
        if (SelectedGameSession is null && !IsLaunching)
            await LaunchInstanceCoreAsync(null, test: true);
    }

    [RelayCommand]
    private async Task OpenActiveResourceSubfolderAsync()
    {
        if (SelectedInstance is null) return;
        var folder = ActiveResourceKind switch
        {
            "ShaderPack" => "shaderpacks",
            "ResourcePack" => "resourcepacks",
            "Schematic" when HasSchematicParent => Path.Combine("schematics", SchematicFolder),
            "Schematic" => "schematics",
            "Screenshot" => "screenshots",
            _ => "resourcepacks"
        };
        try { await _content.OpenSubFolderAsync(SelectedInstance.Id, folder); }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    [RelayCommand]
    private async Task CopyScreenshotToClipboardAsync(InstanceResourceEntry? res)
    {
        if (res is null || !File.Exists(res.FilePath)) return;
        try
        {
            var bmp = await Task.Run(() => Controls.LocalImage.Read(res.FilePath, 32768, 32768), _lifetime.Token);
            if (_lifetime.IsCancellationRequested || !IsLaunchPage || !IsScreenshotKind || !Resources.Contains(res)) return;
            System.Windows.Clipboard.SetImage(bmp);
            ShowToast($"已将截图「{res.Name}」复制到剪贴板");
        }
        catch (Exception ex) { ShowToast($"复制截图失败：{ex.Message}", isError: true); }
    }

    [RelayCommand]
    private async Task LaunchAndJoinServerAsync(ServerEntry? server)
    {
        if (server is null || !Servers.Contains(server)) return;
        ActiveInstanceTab = "overview";
        await LaunchInstanceCoreAsync(server.Address);
    }

    public async Task HandleExternalLaunchRequestAsync(string instanceName)
    {
        if (string.IsNullOrWhiteSpace(instanceName) || IsLaunching) return;
        try
        {
            var identified = LaunchTarget.TryParse(instanceName, out var target);
            if (identified)
            {
                var item = await _instances.GetAsync(target.InstanceId);
                if (item is null) throw new InvalidOperationException("快捷方式对应的游戏版本已被移除。");
                var directory = item.MinecraftRoot(GlobalMinecraftDir);
                if (!directory.Equals(GlobalMinecraftDir, StringComparison.OrdinalIgnoreCase))
                {
                    if (!MinecraftDirectories.Contains(directory, StringComparer.OrdinalIgnoreCase) || !Directory.Exists(directory))
                        throw new InvalidOperationException("该版本的游戏目录已移除或不可用，请先添加原目录。");
                    if (!await ChangeGameDirectoryAsync(directory, DirectoryChange.Activate)) return;
                }
            }
            await ResetInstanceFiltersAsync();
            var match = identified ? Instances.FirstOrDefault(x => x.Id == target.InstanceId) :
                Instances.FirstOrDefault(x => string.Equals(x.Name, instanceName, StringComparison.OrdinalIgnoreCase));
            if (match is null) throw new InvalidOperationException("未找到快捷方式对应的游戏版本。");
            SelectedInstance = match;
            ActivePage = "launch";
            ActiveInstanceTab = "overview";
            if (target.AccountId is { } account)
            {
                var selected = GameAccounts.FirstOrDefault(x => x.Id == account && x.IsMicrosoftProfile);
                if (selected is null)
                {
                    RevealGameAccounts();
                    throw new InvalidOperationException("启动脚本中的游戏账户不可用，请登录 Microsoft 游戏账户后重新导出。");
                }
                SelectedGameAccount = selected;
            }
            if (SelectedGameSession is null && !IsLaunching) await LaunchInstanceCoreAsync(null);
        }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }

    [RelayCommand]
    private void CreateInstanceShortcut() => CreateSpecificInstanceShortcut(SelectedInstance);

    [RelayCommand]
    private void CreateSpecificInstanceShortcut(GameInstance? instance)
    {
        if (instance is null) return;
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                throw new InvalidOperationException("无法定位当前启动器可执行文件路径。");
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var safeName = string.Concat(instance.Name.Split(Path.GetInvalidFileNameChars())).Trim();
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "Minecraft";
            var lnkPath = Path.Combine(desktop, $"{safeName} - Nexo Open.lnk");
            if (File.Exists(lnkPath)) lnkPath = Path.Combine(desktop, $"{safeName} - Nexo ({instance.Id.ToString("N")[..8]}).lnk");

            WriteShortcut(lnkPath, $"--launch {new LaunchTarget(instance.Id)}",
                $"使用 Nexo 启动 {instance.Name} ({instance.VersionAndLoadersSummary})");

            ShowToast($"已在桌面创建快捷方式：{Path.GetFileName(lnkPath)}");
        }
        catch (Exception ex)
        {
            ShowToast($"创建桌面快捷方式失败：{ex.Message}", isError: true);
        }
    }

    [RelayCommand]
    private async Task LaunchSaveWorldAsync(WorldSaveEntry? save)
    {
        if (SelectedInstance is null || save is null) return;
        var folderName = Path.GetFileName(save.DirectoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        // Resolve Quick Play against the installed game's release date, including inherited profiles.
        await LaunchInstanceCoreAsync(null, folderName);
    }

    [RelayCommand]
    private void ConfirmLaunchPrompt() => _launchPrompt?.TrySetResult(LaunchDecision.Continue);

    [RelayCommand]
    private void RememberLaunchPath()
    {
        if (IsPathWarning) _launchPrompt?.TrySetResult(LaunchDecision.Remember);
    }

    [RelayCommand]
    private void DeclineLaunchPrompt() => _launchPrompt?.TrySetResult(LaunchDecision.Cancel);

    internal Task<bool> ConfirmInstallerJavaAsync(JavaRuntimeRequiredException requirement, CancellationToken ct) =>
        RequestJavaAsync(requirement, "安装", ct);

    internal async Task ConfirmLaunchJavaAsync(JavaRuntimeRequiredException requirement, CancellationToken ct)
    {
        if (!await RequestJavaAsync(requirement, "启动", ct)) throw new JavaInstallDeclinedException();
    }

    private async Task<bool> RequestJavaAsync(JavaRuntimeRequiredException requirement, string operation, CancellationToken ct)
    {
        var action = requirement.NeedsDownload
            ? $"下载 Java {requirement.MajorVersion} 并继续{operation}"
            : $"本次使用 Java {requirement.MajorVersion} 启动";
        return await RequestLaunchDecisionAsync(requirement.Message, action, false, ct) != LaunchDecision.Cancel;
    }

    private async Task<LaunchDecision> RequestLaunchDecisionAsync(string message, string action, bool pathWarning, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        await _launchPromptGate.WaitAsync(lifetime.Token);
        try
        {
            var decision = new TaskCompletionSource<LaunchDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
            _launchPrompt = decision;
            LaunchPromptMessage = message;
            LaunchPromptAction = action;
            IsPathWarning = pathWarning;
            IsLaunchPromptOpen = true;
            return await decision.Task.WaitAsync(lifetime.Token);
        }
        finally
        {
            _launchPrompt = null;
            IsLaunchPromptOpen = false;
            IsPathWarning = false;
            _launchPromptGate.Release();
        }
    }

    private async Task CheckLaunchDirectoryAsync(GameInstance game, CancellationToken ct)
    {
        Core.Minecraft.LaunchCompatibility.ValidatePath(game.Directory);
        Core.Minecraft.LaunchCompatibility.ValidatePath(game.GameDirectory);
        if (!Core.Minecraft.LaunchCompatibility.NeedsPathWarning(game, GlobalSettings.Launch)) return;
        var message = UiText.Text("版本「{0}」的路径含有非 ASCII 字符，部分模组或旧版 Java 可能无法正常加载。如果启动后闪退，可以尝试更改游戏目录。", game.Name);
        var choice = await RequestLaunchDecisionAsync(message, UiText.Get("继续启动"), true, ct);
        ct.ThrowIfCancellationRequested();
        if (choice == LaunchDecision.Cancel) throw new OperationCanceledException(ct);
        if (choice != LaunchDecision.Remember) return;
        GlobalSettings = await _settings.UpdateAsync(s => s with
        {
            Launch = s.Launch with { SuppressNonAsciiPathWarning = true }
        }, ct);
    }

    private async Task LaunchInstanceCoreAsync(string? serverAddress, string? worldName = null, bool test = false)
    {
        if (IsLaunching) return;
        if (SelectedGameSession.HasValue)
        {
            ShowToast("这个版本已在运行。");
            return;
        }
        if (SelectedInstance is null)
        {
            ShowToast("请先选择游戏版本。", isError: true);
            return;
        }
        if (SelectedGameAccount is not { IsMicrosoftProfile: true })
        {
            RevealGameAccounts();
            ShowToast(UiText.Get(Core.Minecraft.InstanceService.MicrosoftAccountRequired));
            return;
        }

        LauncherWindowMetrics? metrics = null;
        if (System.Windows.Application.Current?.MainWindow is { ActualWidth: > 0, ActualHeight: > 30 } window)
        {
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(window);
            metrics = new((int)Math.Round(window.ActualWidth * dpi.DpiScaleX),
                (int)Math.Round((window.ActualHeight - 29.5) * dpi.DpiScaleY), dpi.DpiScaleX);
        }
        var request = new LaunchRequest(SelectedInstance.Id, SelectedGameAccount.Id, serverAddress, worldName,
            LauncherWindow: metrics);
        var initialStage = string.IsNullOrWhiteSpace(worldName)
            ? $"正在准备启动 {SelectedInstance.Name}..."
            : $"正在准备快速进入世界「{worldName}」...";
        if (BeginCancellableOperation(initialStage, 8) is not { } cts) return;
        _launchCts = cts;
        _earlyExit = null;
        _lastEndedSessionId = null;
        ++_reportRevision;
        ImportedReportName = "";
        LastCrashAnalysis = null;
        IsCrashBannerVisible = false;
        if (!IsGameRunning) ReopenAfterGame = false;
        LastGameExitCrashed = false;
        IsLaunching = true;
        if (DisplayLaunchHints) _ = LoadLaunchingHintAsync(cts);
        LaunchButtonText = UiText.Get("取消启动");
        try
        {
            using var prog = new GameOperationProgress(this, cts, LaunchContext(SelectedInstance.Name, SelectedGameAccount), p =>
            {
                OperationStage = p.Message ?? p.Stage;
                OperationPercent = LaunchPercent(OperationPercent, p);
            });
            var target = SelectedInstance;
            await FlushVersionEditsAsync(target.Id);
            await CheckLaunchDirectoryAsync(target, cts.Token);
            GameProcessInfo proc;
            try { proc = await _instances.LaunchAsync(request, prog, cts.Token); }
            catch (JavaRuntimeRequiredException missing)
            {
                await ConfirmLaunchJavaAsync(missing, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                if (missing.NeedsDownload)
                {
                    await _java.InstallManagedAsync(missing.MajorVersion, prog.JavaPreparation(), cts.Token);
                    SyncJavaList(await _java.ScanAsync(ct: cts.Token));
                }
                OperationStage = initialStage;
                OperationPercent = Math.Max(OperationPercent, 27);
                proc = await _instances.LaunchAsync(request with { UseAutomaticJavaOnce = true }, prog, cts.Token);
            }
            if (cts.IsCancellationRequested)
            {
                await _instances.StopAsync(proc.SessionId);
                throw new OperationCanceledException(cts.Token);
            }
            if (proc.State == GameProcessState.Running) OperationPercent = 100;
            IsLaunching = false;
            HandleGameStarted(proc, test);
            if (!test && _gameSessions.GetValueOrDefault(proc.InstanceId) == proc.SessionId &&
                (!string.IsNullOrWhiteSpace(worldName) || !string.IsNullOrWhiteSpace(serverAddress)))
                await RememberHomePlayAsync(proc.InstanceId, worldName, serverAddress);
        }
        catch (MicrosoftAccountException ex)
        {
            if (IsGameRunning) ReopenAfterGame = true;
            if (!cts.IsCancellationRequested && SelectedGameAccount?.Id == request.AccountId)
                ShowMicrosoftHelp(ex);
        }
        catch (OperationCanceledException)
        {
            if (IsGameRunning) ReopenAfterGame = true;
            ShowToast("已取消游戏启动");
        }
        catch (Exception ex)
        {
            if (IsGameRunning) ReopenAfterGame = true;
            ShowToast($"启动失败：{ex.Message}", isError: true);
        }
        finally
        {
            if (ReferenceEquals(_launchCts, cts))
                _launchCts = null;
            IsLaunching = false;
            UpdateLaunchButton();
            EndCancellableOperation(cts);
            await SyncMicrosoftProfileAsync(request.AccountId, _lifetime.Token, refreshAvatar: true);
        }
    }

    [RelayCommand]
    private async Task OpenInstanceFolderAsync()
    {
        if (SelectedInstance is not null)
            await _instances.OpenDirectoryAsync(SelectedInstance.Id);
    }

    [RelayCommand]
    private async Task OpenInstanceSubFolderAsync(string folder)
    {
        if (SelectedInstance is not null)
            await _content.OpenSubFolderAsync(SelectedInstance.Id, folder);
    }

    // Content Management (Mods / Components / Saves / Servers / Export)
    [RelayCommand]
    private async Task CheckModUpdatesAsync()
    {
        if (SelectedInstance is null) return;
        if (!LocalUpdatesAllowed) return;
        if (BeginCancellableOperation("正在校验模组更新...", 35) is not { } cts) return;
        try
        {
            var id = SelectedInstance.Id;
            var checkedMods = await _content.CheckModUpdatesAsync(id, cts.Token);
            if (SelectedInstance?.Id != id || ActiveInstanceTab != "mods") return;
            _lastModRead = default;
            _allMods = [.. checkedMods];
            ApplyModFilter();
            OnPropertyChanged(nameof(HasModUpdates));
            var count = _allMods.Count(m => m.HasUpdate);
            var identified = _allMods.Count(m => m.ProjectId is not null || m.HasUpdate);
            ShowToast(count > 0 ? $"发现 {count} 个模组可更新" : identified == 0
                ? "未识别出可检查更新的模组，请确认网络与资源来源。"
                : $"已识别 {identified} 个模组，没有找到兼容的新版本。");
        }
        catch (OperationCanceledException) { ShowToast("已取消模组更新检查"); }
        catch (Exception ex) { ShowToast($"检查更新失败：{ex.Message}", isError: true); }
        finally { EndCancellableOperation(cts); }
    }

    [RelayCommand]
    private async Task UpdateModAsync(ModEntry? mod)
    {
        if (SelectedInstance is null || mod is null || !mod.HasUpdate) return;
        if (BeginCancellableOperation($"正在更新模组 {mod.DisplayName}...", 45) is not { } cts) return;
        try
        {
            await _content.UpdateModAsync(SelectedInstance.Id, mod, ct: cts.Token);
            await LoadSelectedInstanceDetailsAsync();
            ShowToast($"模组 {mod.DisplayName} 已更新至 {mod.AvailableUpdateVersion}");
        }
        catch (OperationCanceledException) { ShowToast("已取消模组更新"); }
        catch (Exception ex) { ShowToast($"更新失败：{ex.Message}", isError: true); }
        finally { EndCancellableOperation(cts); }
    }

    [RelayCommand]
    private async Task UpdateAllModsAsync()
    {
        if (SelectedInstance is null) return;
        if (BeginCancellableOperation("正在批量更新可升级模组...", 15) is not { } cts) return;
        try
        {
            var prog = new Progress<OperationProgress>(p =>
            {
                if (!ReferenceEquals(cts, _operationCts) || cts.IsCancellationRequested) return;
                OperationStage = p.Message ?? p.Stage;
                OperationPercent = (p.Ratio ?? 0.5) * 100;
            });
            var updated = await _content.UpdateAllModsAsync(SelectedInstance.Id, prog, cts.Token);
            await LoadSelectedInstanceDetailsAsync();
            ShowToast(updated > 0 ? $"已更新 {updated} 个模组" : "没有需要更新的模组");
        }
        catch (OperationCanceledException) { ShowToast("已取消批量模组更新"); }
        catch (Exception ex) { ShowToast($"批量更新失败：{ex.Message}", isError: true); }
        finally { EndCancellableOperation(cts); }
    }

    [RelayCommand]
    private void CopyServerAddress(ServerEntry? server)
    {
        if (server is null || string.IsNullOrWhiteSpace(server.Address)) return;
        try
        {
            System.Windows.Clipboard.SetText(server.Address);
            ShowToast($"已复制服务器地址：{server.Address}");
        }
        catch { }
    }

    [RelayCommand]
    private async Task InstallComponentAsync(LoaderComponentState? comp)
    {
        if (SelectedInstance is null || comp is null || comp.IsLocked) return;
        if (BeginCancellableOperation($"正在配置 {comp.DisplayName}...", 20) is not { } cts) return;
        try
        {
            var prog = new Progress<OperationProgress>(p =>
            {
                if (!ReferenceEquals(cts, _operationCts) || cts.IsCancellationRequested) return;
                OperationStage = p.Message ?? p.Stage;
                if (p.Ratio is { } r) OperationPercent = Math.Clamp(r * 100d, 1, 100);
            });
            await _content.InstallOrUpdateComponentAsync(SelectedInstance.Id, comp.Type, comp.LatestVersion ?? "latest", prog, cts.Token);
            await LoadSelectedInstanceDetailsAsync();
            ShowToast($"{comp.DisplayName} 已更新就绪");
        }
        catch (OperationCanceledException) { ShowToast($"已取消安装 {comp.DisplayName}"); }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
        finally { EndCancellableOperation(cts); }
    }

    [RelayCommand]
    private async Task BackupSaveAsync(WorldSaveEntry? save)
    {
        if (SelectedInstance is null || save is null) return;
        try
        {
            var instanceId = SelectedInstance.Id;
            var zip = await _content.BackupSaveAsync(instanceId, save.DirectoryPath, _lifetime.Token);
            var backups = await _content.GetSaveBackupsAsync(instanceId, _lifetime.Token);
            if (SelectedInstance?.Id != instanceId || !IsSavesTab) return;
            SaveBackups = backups;
            OnPropertyChanged(nameof(HasNoSaveBackups));
            ShowToast($"存档「{save.Name}」已备份至 {Path.GetFileName(zip)}");
        }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }

    [RelayCommand]
    private void CycleSaveSortMode()
    {
        SaveSortMode = SaveSortMode switch
        {
            "time" => "name",
            "name" => "size",
            _ => "time"
        };
    }

    [RelayCommand]
    private async Task ExportSaveZipAsync(WorldSaveEntry? save)
    {
        if (SelectedInstance is null || save is null) return;
        try
        {
            var safe = string.Concat(save.Name.Split(Path.GetInvalidFileNameChars())).Trim();
            if (string.IsNullOrWhiteSpace(safe)) safe = "world";
            var dlg = new LauncherPicker(PickerMode.Save)
            {
                Title = "导出世界存档",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                FileName = $"{safe}.zip",
                Filter = "ZIP 存档 (*.zip)|*.zip"
            };
            if (await dlg.ShowAsync() != true || string.IsNullOrWhiteSpace(dlg.FileName)) return;
            if (BeginCancellableOperation($"正在导出「{save.Name}」…", 5) is not { } cts) return;
            try { await _content.ExportSaveZipAsync(SelectedInstance.Id, save.DirectoryPath, dlg.FileName, cts.Token); }
            catch (OperationCanceledException) { ShowToast("已取消导出"); return; }
            finally { EndCancellableOperation(cts); }
            ShowToast($"已导出世界存档：{Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex) { ShowToast($"导出存档失败：{ex.Message}", isError: true); }
    }

    [RelayCommand]
    private async Task RenameSelectedSaveAsync()
    {
        if (SelectedInstance is null || SelectedSaveDetails is null || string.IsNullOrWhiteSpace(SaveRenameDraft)) return;
        try
        {
            var newDir = await _content.RenameSaveAsync(SelectedInstance.Id, SelectedSaveDetails.DirectoryPath, SaveRenameDraft.Trim());
            SelectedSaveDetails = await _content.GetSaveDetailsAsync(SelectedInstance.Id, newDir);
            SaveRenameDraft = SelectedSaveDetails.Name;
            await LoadSelectedInstanceDetailsAsync();
            ShowToast($"存档已重命名为「{SelectedSaveDetails.Name}」");
        }
        catch (Exception ex) { ShowToast($"重命名存档失败：{ex.Message}", isError: true); }
    }

    [RelayCommand]
    private void SearchMissingModDependency(ModEntry? mod)
    {
        if (mod is null || !mod.HasMissingDependencies) return;
        BrowseMod(mod.MissingDependencies[0].Id);
    }

    private void BrowseMod(string depId)
    {
        if (string.IsNullOrWhiteSpace(depId)) return;
        OpenDownloadCategory("Mod");
        DownloadKeyword = depId;
        if (SelectedInstance is { } inst)
        {
            if (DownloadVersionFilters.Contains(inst.GameVersion, StringComparer.OrdinalIgnoreCase))
                DownloadVersionFilter = inst.GameVersion;
            var loader = inst.Loaders.LastOrDefault(l => l.Type is LoaderType.Fabric or LoaderType.NeoForge or LoaderType.Forge or LoaderType.Quilt)?.Type.ToString();
            if (!string.IsNullOrWhiteSpace(loader) && DownloadLoaderFilters.Contains(loader, StringComparer.OrdinalIgnoreCase))
                DownloadLoaderFilter = loader;
        }
        _ = RefreshDownloadsAsync();
    }

    [RelayCommand]
    private async Task ExportLaunchScriptAsync()
    {
        if (SelectedInstance is null || SelectedGameAccount is not { IsMicrosoftProfile: true })
        {
            if (SelectedInstance is not null) RevealGameAccounts();
            ShowToast(SelectedInstance is null ? "请先选择游戏版本。" : UiText.Get(Core.Minecraft.InstanceService.MicrosoftAccountRequired), isError: true);
            return;
        }
        try
        {
            var safeName = string.Concat(SelectedInstance.Name.Split(Path.GetInvalidFileNameChars())).Trim();
            var picker = new LauncherPicker(PickerMode.Save)
            {
                Title = "导出启动脚本", Filter = "Windows 批处理文件|*.bat", DefaultExt = ".bat",
                FileName = $"启动-{safeName}.bat", OverwritePrompt = true
            };
            var target = SelectedInstance.Id;
            var account = SelectedGameAccount.Id;
            if (await picker.ShowAsync() != true) return;
            await FlushVersionEditsAsync(target);
            await _instances.ExportLaunchScriptAsync(target, account, picker.FileName);
            ShowToast($"已导出启动脚本：{Path.GetFileName(picker.FileName)}");
        }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }

    [RelayCommand]
    private async Task OpenSaveFolderAsync(WorldSaveEntry? save)
    {
        if (save is not null) await _content.OpenPathAsync(save.DirectoryPath);
    }

    [RelayCommand]
    private async Task OpenSaveDetailsAsync(WorldSaveEntry? save)
    {
        if (SelectedInstance is null || save is null) return;
        IsSaveDetailsOpen = true;
        IsSaveDetailsBusy = true;
        SelectedSaveDetails = null;
        try
        {
            var details = await _content.GetSaveDetailsAsync(SelectedInstance.Id, save.DirectoryPath);
            SelectedSaveDetails = details;
            SaveRenameDraft = details.Name;
            SaveCommandsDraft = details.AllowCommands;
            SaveDifficultyDraft = details.Difficulty is { } difficulty ? (int)difficulty : (int)WorldSaveDifficulty.Normal;
            SaveLockDifficultyDraft = details.IsDifficultyLocked;
        }
        catch (Exception ex)
        {
            IsSaveDetailsOpen = false;
            ShowToast($"读取存档信息失败：{ex.Message}", isError: true);
        }
        finally { IsSaveDetailsBusy = false; }
    }

    [RelayCommand]
    private async Task ApplySaveDetailsAsync()
    {
        if (SelectedInstance is null || SelectedSaveDetails is null || IsSaveDetailsBusy) return;
        var details = SelectedSaveDetails;
        var changes = new WorldSaveChanges(
            AllowCommands: details.CanEditCommands ? SaveCommandsDraft : null,
            Difficulty: details.CanEditDifficulty ? (WorldSaveDifficulty)SaveDifficultyDraft : null,
            LockDifficulty: details.CanEditDifficulty ? (!details.IsHardcore && SaveLockDifficultyDraft) : null);
        if (changes.IsEmpty)
        {
            IsSaveDetailsOpen = false;
            return;
        }

        IsSaveDetailsBusy = true;
        try
        {
            var updated = await _content.ApplySaveChangesAsync(SelectedInstance.Id, details.DirectoryPath, changes);
            if (!updated)
            {
                ShowToast("此存档格式不支持修改所选设置。", isError: true);
                return;
            }
            SelectedSaveDetails = await _content.GetSaveDetailsAsync(SelectedInstance.Id, details.DirectoryPath);
            SaveCommandsDraft = SelectedSaveDetails.AllowCommands;
            SaveDifficultyDraft = SelectedSaveDetails.Difficulty is { } difficulty
                ? (int)difficulty
                : (int)WorldSaveDifficulty.Normal;
            SaveLockDifficultyDraft = SelectedSaveDetails.IsDifficultyLocked;
            await LoadSelectedInstanceDetailsAsync();
            IsSaveDetailsOpen = false;
            ShowToast($"已保存「{details.Name}」的设置");
        }
        catch (Exception ex) { ShowToast($"保存存档设置失败：{ex.Message}", isError: true); }
        finally { IsSaveDetailsBusy = false; }
    }

    [RelayCommand]
    private void CloseSaveDetails() => IsSaveDetailsOpen = false;

    [RelayCommand]
    private void OpenSaveSeedMap()
    {
        if (SelectedSaveDetails?.Seed is not { } seed) return;
        var versionName = SelectedSaveDetails.VersionName;
        if (string.IsNullOrWhiteSpace(versionName) || versionName.Any(char.IsLetter))
        {
            ShowToast("无法从当前存档识别正式版游戏版本，暂时不能打开种子地图。", isError: true);
            return;
        }
        var usedVersion = versionName.StartsWith("1.21", StringComparison.Ordinal)
            ? versionName.Replace('.', '_')
            : versionName.Contains('.')
                ? string.Join("_", versionName.Split('.').Take(2))
                : versionName.Replace('.', '_');
        var url = $"https://www.chunkbase.com/apps/seed-map#seed={seed}&platform=java_{usedVersion}&dimension=overworld";
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true }); }
        catch (Exception ex) { ShowToast($"无法打开种子地图：{ex.Message}", isError: true); }
    }

    [RelayCommand]
    private async Task OpenSaveDatapacksAsync(WorldSaveEntry? save)
    {
        if (SelectedInstance is null || save is null) return;
        ActiveDatapackSave = save;
        await LoadResourcesAsync();
    }

    [RelayCommand]
    private async Task OpenSaveDatapacksFolderAsync(WorldSaveEntry? save)
    {
        var target = save ?? ActiveDatapackSave;
        if (target is null) return;
        var dp = Path.Combine(target.DirectoryPath, "datapacks");
        Directory.CreateDirectory(dp);
        await _content.OpenPathAsync(dp);
    }

    [RelayCommand]
    private void CloseSaveDatapacks()
    {
        if (ActiveDatapackSave is null) return;
        ActiveDatapackSave = null;
        UpdateLocalWatch();
        CancelResourceView();
    }

    [RelayCommand]
    private async Task OpenResourceFileAsync(InstanceResourceEntry? res)
    {
        if (res is not null) await _content.OpenPathAsync(res.FilePath);
    }

    private int _previewRevision;
    internal string? PreviewScreenshotPath { get; private set; }

    [RelayCommand]
    private async Task PreviewResourceFileAsync(InstanceResourceEntry? res)
    {
        if (res is null || res.Kind != InstanceResourceKind.Screenshot || !File.Exists(res.FilePath)) return;
        try
        {
            var sequence = ++_previewRevision;
            var bitmap = await Task.Run(() => Controls.LocalImage.Read(res.FilePath, 1720, 1160), _lifetime.Token);
            if (sequence != _previewRevision || _lifetime.IsCancellationRequested || !ShowLaunchMainPage
                || !IsResourcesTab || !IsScreenshotKind || !Resources.Contains(res)) return;
            ResourcePreviewBitmap = bitmap;
            PreviewScreenshotPath = res.FilePath;
            ResourcePreviewTitle = res.Name;
            IsResourcePreviewOpen = true;
            OnPropertyChanged(nameof(HasResourcePreviewBitmap));
        }
        catch (Exception ex)
        {
            ShowToast($"无法预览截图：{ex.Message}", isError: true);
        }
    }

    [RelayCommand]
    private void CloseResourcePreview()
    {
        ++_previewRevision;
        IsResourcePreviewOpen = false;
        PreviewScreenshotPath = null;
        ResourcePreviewBitmap = null;
        OnPropertyChanged(nameof(HasResourcePreviewBitmap));
    }

    [RelayCommand]
    private async Task PinDownloadSourceAsync(DownloadSourceInfo? src)
    {
        if (src is null) return;
        await _downloads.SetPinnedSourceAsync(src.IsPinned ? null : src.Id);
        await RefreshSourceSettingsAsync();
        ShowToast(src.IsPinned ? "已恢复自动选择下载源" : $"已优先使用：{src.Name}");
    }

    private void SyncSourceSettings(DownloadSettings download)
    {
        GlobalFileSource = DownloadNetworkPolicy.SourceSelection(download);
        GlobalVersionListSource = DownloadNetworkPolicy.SourceSelection(download, catalogue: true);
        GlobalCommunitySource = DownloadNetworkPolicy.CommunityMode(download);
    }

    private async Task RefreshSourceSettingsAsync()
    {
        GlobalSettings = await _settings.GetAsync();
        SyncSourceSettings(GlobalSettings.Download);
        ReloadDownloadNodes();
        _downloadVersionFiltersIncludeSnapshots = null;
        await RefreshSourceListAsync(false);
    }

    [RelayCommand]
    private async Task SaveDownloadSourcesAsync()
    {
        try
        {
            var file = GlobalFileSource;
            var catalogue = GlobalVersionListSource;
            var community = GlobalCommunitySource;
            GlobalSettings = await _settings.UpdateAsync(latest =>
            {
                var download = latest.Download;
                var changed = DownloadNetworkPolicy.SourceSelection(download) != file
                    || DownloadNetworkPolicy.SourceSelection(download, catalogue: true) != catalogue
                    || DownloadNetworkPolicy.CommunityMode(download) != community;
                if (changed) download = download with
                {
                    FileSource = file, VersionListSource = catalogue,
                    CommunitySource = community, SourceStrategy = "Auto", PinnedSourceId = null
                };
                return latest with { Download = download };
            });
            await RefreshSourceSettingsAsync();
            ShowToast("下载源设置已保存");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
        {
            ShowToast(ex.Message, true);
        }
    }

    private async Task EnsureDownloadVersionFiltersAsync(bool includeSnapshots, CancellationToken ct)
    {
        if (_downloadVersionFiltersIncludeSnapshots == includeSnapshots) return;
        await _downloadVersionFilterLock.WaitAsync(ct);
        try
        {
            if (_downloadVersionFiltersIncludeSnapshots == includeSnapshots) return;
            var selected = DownloadVersionFilter;
            var versions = await _downloads.GetGameVersionsAsync(includeSnapshots, ct);
            ct.ThrowIfCancellationRequested();

            _restoringFilters = true;
            try
            {
                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                DownloadVersionFilters.Clear();
                DownloadVersionFilters.Add("全部版本");
                if (!string.IsNullOrEmpty(selected) && selected != "全部版本" && known.Add(selected))
                    DownloadVersionFilters.Add(selected);
                foreach (var version in versions)
                    if (known.Add(version.Id)) DownloadVersionFilters.Add(version.Id);
                DownloadVersionFilter = string.IsNullOrEmpty(selected) ? "全部版本" : selected;
                _downloadVersionFiltersIncludeSnapshots = includeSnapshots;
            }
            finally { _restoringFilters = false; }
        }
        finally { _downloadVersionFilterLock.Release(); }
    }

    [RelayCommand]
    private Task ReloadResourceFilesAsync() => LoadDownloadFilesAsync(SelectedResource);

    private bool _settingDetailFilters;
    [ObservableProperty] private string _downloadFilesEmptyHint = "未找到可下载的文件版本";

    private async Task LoadDownloadFilesAsync(ResourceSearchItem? item)
    {
        _downloadFilesCts?.Cancel();
        _downloadFilesCts = null;
        _detailCatalogue = null;
        var requested = _requestedDependencyFile;
        _requestedDependencyFile = null;
        _allDownloadFileVersions = [];
        DownloadFileVersions = Array.Empty<ResourceFileVersion>();
        DownloadFilesEmptyHint = "未找到可下载的文件版本";
        OnPropertyChanged(nameof(HasDownloadFileVersions));
        OnPropertyChanged(nameof(HasAnyRawDownloadFiles));
        OnPropertyChanged(nameof(IsNoDownloadFiles));
        IsLoadingDownloadFiles = false;
        OnPropertyChanged(nameof(CanInstallSelectedResource));
        SelectedDownloadFile = null;
        if (item is null || item.Loader.Equals("gamecore", StringComparison.OrdinalIgnoreCase)) return;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _downloadFilesCts = owner;
        var ct = owner.Token;
        IsLoadingDownloadFiles = true;
        try
        {
            if (_restoringResource is { } previous && ReferenceEquals(previous.Project, item))
            {
                ApplyCatalogue(previous.Catalogue, previous, null);
                return;
            }
            // Build all filters in one pass off the dispatcher for large catalogues.
            var catalogue = await _downloads.GetFilesAsync(item, ct: ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(item, SelectedResource)) return;
            var hideQuilt = GlobalSettings.Download.HideQuilt;
            var data = catalogue.Length < 100 ? BuildCatalogue(item, catalogue, hideQuilt)
                : await Task.Run(() => BuildCatalogue(item, catalogue, hideQuilt), ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(item, SelectedResource)) return;
            ApplyCatalogue(data, null, requested);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || !ReferenceEquals(item, SelectedResource)) return;
            _diag.Record("WARN", "Download", $"文件列表读取失败，{ex.GetType().Name}");
            DownloadFilesEmptyHint = "获取文件列表失败，请检查网络后重试。";
        }
        finally
        {
            if (ReferenceEquals(_downloadFilesCts, owner))
            {
                _downloadFilesCts = null;
                IsLoadingDownloadFiles = false;
                OnPropertyChanged(nameof(IsNoDownloadFiles));
                OnPropertyChanged(nameof(CanInstallSelectedResource));
                OnPropertyChanged(nameof(SelectedFileCompatibilityNotice));
                OnPropertyChanged(nameof(HasSelectedFileCompatibilityNotice));
            }
        }
    }

    private void SetInstanceDetailFilters()
    {
        var mcVersion = DownloadVersionFilter == "全部版本"
            ? (IsSelectedModpack ? null : SelectedInstance?.GameVersion) : DownloadVersionFilter;
        var loader = SelectedResource?.Loader != "mod" ? null : DownloadLoaderFilter != "全部加载器"
            ? DownloadLoaderFilter : SelectedInstance is { } target ? ResourceDownloadPolicy.CompatibleLoader(target) : null;
        DetailFileMcVersionFilter = DetailFileMcVersions.FirstOrDefault(x => x.Equals(mcVersion, StringComparison.OrdinalIgnoreCase)) ?? "全部版本";
        DetailFileLoaderFilter = DetailFileLoaders.FirstOrDefault(x => x.Equals(loader, StringComparison.OrdinalIgnoreCase)) ?? "全部加载器";
    }

    private void ApplyDetailFileFilters()
    {
        if (_settingDetailFilters) return;
        IEnumerable<ResourceFileVersion> q = _allDownloadFileVersions;
        if (!string.IsNullOrWhiteSpace(DetailFileMcVersionFilter) && DetailFileMcVersionFilter != "全部版本")
            q = q.Where(f => f.SupportsMinecraftVersion(DetailFileMcVersionFilter));
        if (!string.IsNullOrWhiteSpace(DetailFileLoaderFilter) && DetailFileLoaderFilter != "全部加载器")
            q = q.Where(f => f.SupportsLoader(DetailFileLoaderFilter));
        if (DetailFileChannelFilter is "正式版" or "测试版" or "开发版")
        {
            var expected = DetailFileChannelFilter switch
            {
                "正式版" => "release",
                "测试版" => "beta",
                _ => "alpha"
            };
            q = q.Where(f => string.Equals(f.Channel, expected, StringComparison.OrdinalIgnoreCase)
                || f.Channel.Contains(DetailFileChannelFilter, StringComparison.OrdinalIgnoreCase));
        }
        var previous = SelectedDownloadFile;
        DownloadFileVersions = ReferenceEquals(q, _allDownloadFileVersions) ? _allDownloadFileVersions : q.ToArray();
        DownloadFilesEmptyHint = _allDownloadFileVersions.Count == 0 ? "未找到可下载的文件版本" : "没有符合当前筛选条件的文件";
        OnPropertyChanged(nameof(HasDownloadFileVersions));
        OnPropertyChanged(nameof(IsNoDownloadFiles));
        SelectedDownloadFile = previous is not null && DownloadFileVersions.Contains(previous)
            ? previous : DownloadFileVersions.FirstOrDefault();
        OnPropertyChanged(nameof(CanInstallSelectedResource));
        OnPropertyChanged(nameof(SelectedFileCompatibilityNotice));
        OnPropertyChanged(nameof(SelectedResourceDependenciesLabel));
        OnPropertyChanged(nameof(HasSelectedResourceDependencies));
    }

    private bool IsSelectedDownloadFileCompatible() =>
        string.IsNullOrWhiteSpace(GetSelectedFileCompatibilityNotice());

    private string GetSelectedFileCompatibilityNotice()
    {
        if (SelectedResource is null
            || SelectedResource.Loader.Equals("gamecore", StringComparison.OrdinalIgnoreCase)
            || IsSelectedModpack
            || SelectedDownloadFile is null
            || IsLoadingDownloadFiles)
            return "";

        if (SelectedInstance is null)
            return ResourceNeedsGame && (VersionSearchActive || ShowingHiddenInstances)
                ? EmptyVersionTitle : UiText.Get("先下载游戏，完成后会自动创建版本。也可以将文件另存到本地。");

        if (SelectedResource.Loader is "mod" or "datapack" && !SelectedDownloadFile.SupportsMinecraftVersion(SelectedInstance.GameVersion))
            return $"所选文件不支持 Minecraft {SelectedInstance.GameVersion}，请更换文件或目标版本。";

        if (!ResourceDownloadPolicy.MatchesLoader(SelectedInstance, SelectedDownloadFile, SelectedResource))
        {
            var needed = SelectedDownloadFile.LoadersLabel;
            return string.IsNullOrWhiteSpace(needed) ? "当前版本未安装兼容的模组加载器。"
                : $"所选文件需要 {needed} 加载器，当前版本未安装兼容加载器。";
        }

        return "";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024d:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024):0.0} MB";
        return $"{bytes / (1024d * 1024 * 1024):0.0} GB";
    }

    [RelayCommand]
    private void OpenSelectedResourceWebPage()
    {
        var url = GetSelectedResourceWebUrl();
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { }
    }

    [RelayCommand]
    private async Task RefreshLauncherNewsAsync() => await LoadLauncherNewsAsync(force: true);

    private async Task LoadLauncherNewsAsync(bool force = false)
    {
        if (IsLoadingNews || IsLoadingMoreNews || (_newsLoaded && !force)) return;
        _newsLoadCts?.Cancel();
        _newsLoadCts?.Dispose();
        _newsLoadCts = new CancellationTokenSource();
        var ct = _newsLoadCts.Token;
        IsLoadingNews = true;
        NewsErrorMessage = "";
        try
        {
            using var feedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            feedCts.CancelAfter(TimeSpan.FromSeconds(12));
            var articles = await _launcherNews.GetLatestAsync(page: 1, feedCts.Token);
            ct.ThrowIfCancellationRequested();
            if (articles.IsEmpty) throw new InvalidDataException("暂无资讯");
            foreach (var existing in LauncherNews) existing.Dispose();
            LauncherNews.Clear();
            var cards = articles.Select(article => new LauncherNewsCard(article)).ToArray();
            foreach (var card in cards) LauncherNews.Add(card);
            _newsPage = 1;
            HasMoreNews = cards.Length > 0;
            _newsLoaded = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            _newsLoaded = false;
            if (LauncherNews.Count != 0) ShowToast("刷新失败，保留上次资讯。", true);
            else NewsErrorMessage = "资讯加载失败，请重试。";
            _diag.Record("WARN", "News", ex.GetType().Name);
        }
        finally { if (!ct.IsCancellationRequested) IsLoadingNews = false; }
    }

    [RelayCommand]
    private async Task LoadMoreLauncherNewsAsync()
    {
        if (IsLoadingNews || IsLoadingMoreNews || !HasMoreNews) return;
        IsLoadingMoreNews = true;
        var ct = (_newsLoadCts ??= CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token)).Token;
        try
        {
            var nextPage = _newsPage + 1;
            using var feedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            feedCts.CancelAfter(TimeSpan.FromSeconds(12));
            var articles = await _launcherNews.GetLatestAsync(page: nextPage, feedCts.Token);
            ct.ThrowIfCancellationRequested();
            var existingUrls = new HashSet<string>(
                LauncherNews.Select(x => string.IsNullOrWhiteSpace(x.Article.Url) ? x.Title : x.Article.Url),
                StringComparer.OrdinalIgnoreCase);
            var added = new List<LauncherNewsCard>();
            foreach (var article in articles)
            {
                var key = string.IsNullOrWhiteSpace(article.Url) ? article.Title : article.Url;
                if (!existingUrls.Add(key)) continue;
                var card = new LauncherNewsCard(article);
                LauncherNews.Add(card);
                added.Add(card);
            }
            if (added.Count > 0)
            {
                _newsPage = nextPage;
                HasMoreNews = true;
            }
            else
            {
                HasMoreNews = false;
                ShowToast("已加载全部可用资讯");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast($"加载更多资讯失败：{ex.Message}", isError: true); }
        finally { if (!ct.IsCancellationRequested) IsLoadingMoreNews = false; }
    }

    private readonly Controls.ThumbnailCache<Uri, BitmapSource> _covers = new(32);
    internal void ShowCover(LauncherNewsCard card, bool visible)
    {
        if (!visible || !IsNewsPage || _lifetime.IsCancellationRequested)
        {
            card.Dispose();
            return;
        }
        if (card.CoverImage != null || card.Request != null ||
            !Uri.TryCreate(card.Article.ImageUrl, UriKind.Absolute, out var uri)) return;
        if (_covers.TryGetValue(uri, out var saved)) { card.CoverImage = saved; return; }
        card.Request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = LoadNewsImageAsync(card, card.Request.Token);
    }

    private async Task LoadNewsImageAsync(LauncherNewsCard card, CancellationToken ct)
    {
        if (!Uri.TryCreate(card.Article.ImageUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo))
            return;

        var acquired = false;
        try
        {
            await Task.Delay(75, ct).ConfigureAwait(false);
            await _newsImageSemaphore.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            using var imgCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            imgCts.CancelAfter(TimeSpan.FromSeconds(8));
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, imgCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode
                || response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true
                || response.Content.Headers.ContentLength is > 6_000_000)
                return;
            await using var source = await response.Content.ReadAsStreamAsync(imgCts.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var block = new byte[16 * 1024];
            while (true)
            {
                var read = await source.ReadAsync(block, imgCts.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > 6_000_000) return;
                await buffer.WriteAsync(block.AsMemory(0, read), imgCts.Token).ConfigureAwait(false);
            }
            buffer.Position = 0;
            var bitmap = WpfUiHelper.LoadFrozenBitmap(buffer, decodePixelWidth: 296);
            WpfUiHelper.Post(() =>
            {
                if (!ct.IsCancellationRequested && IsNewsPage && LauncherNews.Contains(card))
                {
                    _covers.Remember(uri, bitmap);
                    card.CoverImage = bitmap;
                }
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch { }
        finally
        {
            if (acquired) _newsImageSemaphore.Release();
        }
    }

    [RelayCommand]
    private void OpenLauncherNewsArticle(LauncherNewsCard? card)
    {
        if (card is null) return;
        if (!_launcherNews.IsSafeArticleUrl(card.Url))
        {
            ShowToast("此新闻链接不在允许的 Minecraft 官方站点内。", isError: true);
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = card.Url,
                UseShellExecute = true
            });
        }
        catch (Exception ex) { ShowToast($"无法打开新闻链接：{ex.Message}", isError: true); }
    }

    private string? ResolveSelectedLoader(ResourceFileVersion file)
    {
        var preferred = DownloadLoaderFilter != "全部加载器"
            ? DownloadLoaderFilter
            : SelectedInstance is { } target ? ResourceDownloadPolicy.CompatibleLoader(target) : null;
        if (file.SupportedLoaders.IsDefaultOrEmpty) return string.IsNullOrEmpty(file.Loader) ? null : file.Loader;
        if (!string.IsNullOrWhiteSpace(preferred)
            && file.SupportedLoaders.Contains(preferred, StringComparer.OrdinalIgnoreCase))
            return preferred;
        return file.SupportedLoaders.FirstOrDefault();
    }

    private static bool IsMinecraftVersionAtLeast(string version, string minimum) =>
        Nexo.Core.Minecraft.MinecraftVersionHelper.IsAtLeast(version, minimum);

    [RelayCommand]
    private void SetDownloadCenterSection(string section)
    {
        if (section is not ("resources" or "queue" or "manual")) return;
        DownloadCenterSection = section;
        if (IsDownloadResourcesSection) EnsureDownloadResourcesLoaded();
    }

    // Appearance & Global Settings
    [RelayCommand]
    private Task SetThemeAsync(string mode) => UpdateAppearanceAsync(a => a with
    {
        Theme = mode switch
        {
            "dark" => ThemePreference.Dark,
            "system" => ThemePreference.System,
            _ => ThemePreference.Light
        }
    });
    [RelayCommand] private Task SetAccentAsync(string tint) => UpdateAppearanceAsync(a => a with { Accent = tint switch { "pine" => AccentTint.Pine, "ocean" => AccentTint.Ocean, _ => AccentTint.Graphite } });
    [RelayCommand] private Task SetAnimationSpeedAsync(string speed) => UpdateAppearanceAsync(a => a with
    {
        AnimationTick = null,
        Animation = speed switch
        {
            "fast" => AnimationSpeed.Fast,
            "reduced" => AnimationSpeed.Reduced,
            _ => AnimationSpeed.Normal
        }
    });

    public int AnimationTick
    {
        get => CurrentAppearance.EffectiveAnimationTick;
        set
        {
            if (_syncingSettings || value is < 0 or > 30 || value == AnimationTick) return;
            var mode = value switch { 30 => AnimationSpeed.Reduced, > 9 => AnimationSpeed.Fast, _ => AnimationSpeed.Normal };
            _ = UpdateAppearanceAsync(a => a with { AnimationTick = value, Animation = mode });
        }
    }

    public string AnimationRateLabel => AnimationTick == 30 ? UiText.Get("关闭") : $"{(AnimationTick + 1) / 10d:0.0}×";

    // Preserve existing numeric settings, including values outside the slider presets.
    public int DownloadSpeedStep
    {
        get => GlobalDownloadBandwidthLimitKbps <= 0 ? 42
            : Enumerable.Range(0, 42).MinBy(i => Math.Abs(SpeedAtStep(i) - GlobalDownloadBandwidthLimitKbps));
        set => GlobalDownloadBandwidthLimitKbps = SpeedAtStep(Math.Clamp(value, 0, 42));
    }

    internal static int SpeedAtStep(int step) => DownloadSettings.SpeedAtStep(step);

    partial void OnGlobalDownloadBandwidthLimitKbpsChanged(int value)
    {
        OnPropertyChanged(nameof(DownloadBandwidthLimitLabel));
        OnPropertyChanged(nameof(DownloadSpeedStep));
    }

    [RelayCommand]
    private Task AddMinecraftDirectoryAsync() => ChangeGameDirectoryAsync(NewMinecraftDirectory, DirectoryChange.Add);

    private static bool IsWithinDirectory(string root, string path)
    {
        try
        {
            var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
            return relative == "." || (!Path.IsPathRooted(relative)
                && relative != ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        }
        catch { return false; }
    }

    [RelayCommand]
    private async Task UseQuickMinecraftDirectoryAsync()
    {
        if (!string.IsNullOrWhiteSpace(QuickMinecraftDirectory))
            await UseMinecraftDirectoryAsync(QuickMinecraftDirectory);
    }

    [RelayCommand]
    private Task UseMinecraftDirectoryAsync(string? path) => ChangeGameDirectoryAsync(path, DirectoryChange.Activate);

    [RelayCommand]
    private Task RemoveMinecraftDirectoryAsync(string? path) => ChangeGameDirectoryAsync(path, DirectoryChange.Forget);

    [RelayCommand]
    private async Task SaveGlobalSettingsAsync()
    {
        var iso = GlobalIsolationIndex == 4 ? IsolationMode.Disabled : IsolationMode.Enabled;
        var isoPolicy = GlobalIsolationIndex switch
        {
            1 => "ModdedOnly",
            2 => "NonRelease",
            3 => "ModdedAndNonRelease",
            4 => "Disabled",
            _ => "All"
        };
        var ipStack = GlobalPreferredIpStackIndex switch
        {
            1 => "JavaDefault",
            2 => "IPv6",
            _ => "IPv4"
        };
        var post = GlobalPostLaunchIndex switch
        {
            1 => PostLaunchAction.MinimizeToTaskbar,
            2 => PostLaunchAction.KeepVisible,
            3 => PostLaunchAction.HideAndExit,
            4 => PostLaunchAction.ExitImmediately,
            _ => PostLaunchAction.MinimizeToTray
        };
        var memMode = GlobalMemModeIndex == 1 ? MemoryAllocationMode.Custom : MemoryAllocationMode.Auto;
        var winMode = GlobalDefaultWindowModeIndex switch
        {
            1 => WindowResolutionMode.Fullscreen,
            2 => WindowResolutionMode.Maximized,
            3 => WindowResolutionMode.Custom,
            4 => WindowResolutionMode.Launcher,
            _ => WindowResolutionMode.Default
        };

        var updated = GlobalSettings with
        {
            Launch = GlobalSettings.Launch with
            {
                DefaultIsolation = iso,
                IsolationPolicy = isoPolicy,
                PreferredIpStack = ipStack,
                DefaultWindowMode = winMode,
                DefaultWindowWidth = Math.Max(100, GlobalDefaultWindowWidth),
                DefaultWindowHeight = Math.Max(100, GlobalDefaultWindowHeight),
                PostLaunchAction = post,
                ProcessPriority = GlobalProcessPriorityIndex switch
                {
                    1 => "BelowNormal",
                    2 => "AboveNormal",
                    3 => "High",
                    4 => "RealTime",
                    _ => "Normal"
                },
                DefaultMemoryMode = memMode,
                DefaultMaxMemoryMb = ToHeapMb(GlobalMaxMemGb),
                DefaultWindowTitle = GlobalDefaultWindowTitle,
                DefaultCustomInfo = GlobalDefaultCustomInfo,
                DefaultJvmPrefixArgs = GlobalDefaultJvmPrefix,
                DefaultGameSuffixArgs = GlobalDefaultGameSuffix,
                DefaultInitialMemoryMb = Math.Clamp(GlobalInitialMemoryMb, 0, 262144),
                LockMemory = GlobalLockMemory,
                Renderer = GlobalRendererIndex switch { 1 => "llvmpipe", 2 => "d3d12", 3 => "zink", _ => null },
                PreLaunchCommand = GlobalPreLaunchCommand.Trim(),
                WaitPreLaunchCommand = GlobalWaitPreLaunch,
                UseJavaExe = GlobalUseJavaExe,
                DisableJavaWrapper = GlobalDisableJavaWrapper,
                DisableLegacyFix = GlobalDisableLegacyFix,
                DisableLwjglUnsafeAgent = GlobalDisableLwjglUnsafeAgent,
                SetGpuPreference = GlobalSetGpuPreference,
                DisableCrashAnalysis = GlobalDisableCrashAnalysis
            },
            Download = GlobalSettings.Download with
            {
                MaxConcurrentThreads = GlobalThreads,
                BandwidthLimitKbps = Math.Clamp(GlobalDownloadBandwidthLimitKbps, 0, 65_536),
                PreferChineseModNames = GlobalPreferZhMod,
                AutoSelectInstance = GlobalAutoSelectInstance,
                FileNameFormat = GlobalFileNameFormat,
                ModNameStyle = GlobalModNameStyle,
                QuickDownloadBehavior = GlobalQuickDownloadBehavior,
                HideQuilt = GlobalHideQuilt,
                AutoInstallDependencies = GlobalAutoInstallDependencies,
                ReadClipboard = GlobalReadClipboard,
                ReleaseNotice = GlobalReleaseNotice,
                SnapshotNotice = GlobalSnapshotNotice,
                FileConnectionLimit = GlobalFileConnectionLimit,
                HttpMode = GlobalHttpMode,
                AutoChangeLanguage = GlobalAutoChangeLanguage,
                FixAuthlib = GlobalFixAuthlib,
                SkipFileReuse = GlobalSkipFileReuse
            },
            Network = GlobalSettings.Network with
            {
                EnableDoH = GlobalDohEnabled,
                ProxyMode = GlobalProxyModeIndex switch { 1 => ProxyMode.Direct, 2 => ProxyMode.Custom, _ => ProxyMode.System },
                ProxyAddress = string.IsNullOrWhiteSpace(GlobalProxyAddress) ? null : GlobalProxyAddress.Trim(),
                ProxyUsername = string.IsNullOrWhiteSpace(GlobalProxyUsername) ? null : GlobalProxyUsername.Trim(),
                ProxyPassword = string.IsNullOrWhiteSpace(GlobalProxyPassword) ? null : GlobalProxyPassword,
                DisableHardwareAcceleration = GlobalDisableHwAccel,
                EnableDebugLogging = GlobalDebugLogging,
                AddRandomDelay = GlobalAddRandomDelay
            },
            Compatibility = GlobalSettings.Compatibility with
            {
                AutoMigrateLegacyOnFirstRun = GlobalAutoMigrate,
            },
            MaxGameLog = GameLogLimitTick
        };
        var previous = GlobalSettings.Download;
        try
        {
            // The source selector, directory switcher, language and appearance
            // controls save independently. Never replace those with a stale form snapshot.
            GlobalSettings = await _settings.UpdateAsync(current => current with
            {
                Launch = updated.Launch with { GameFixes = current.Launch.GameFixes },
                Download = updated.Download with
                {
                    DefaultMinecraftDirectory = current.Download.DefaultMinecraftDirectory,
                    AlternateMinecraftDirectories = current.Download.AlternateMinecraftDirectories,
                    ActiveFolderIndex = current.Download.ActiveFolderIndex,
                    FolderAliases = current.Download.FolderAliases,
                    SourceStrategy = current.Download.SourceStrategy,
                    PinnedSourceId = current.Download.PinnedSourceId,
                    FileSource = current.Download.FileSource,
                    VersionListSource = current.Download.VersionListSource,
                    CommunitySource = current.Download.CommunitySource
                },
                Network = updated.Network with
                {
                    UseDownloadNodes = current.Network.UseDownloadNodes, DownloadNodes = current.Network.DownloadNodes
                },
                MaxGameLog = updated.MaxGameLog
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
        {
            ShowToast($"未能保存设置，{ex.Message}", true);
            return;
        }
        GlobalProxyAddress = GlobalSettings.Network.ProxyAddress ?? "";
        GlobalProxyUsername = GlobalSettings.Network.ProxyUsername ?? "";
        GlobalProxyPassword = GlobalSettings.Network.ProxyPassword ?? "";
        if (previous != GlobalSettings.Download) ApplyDownloadPreferences();
        ShowToast("设置已保存");
    }

    [RelayCommand]
    private async Task ResetCurrentSettingsCategoryAsync()
    {
        var category = ActiveSetupTab;
        CancelSettingsImport();
        if (category == "g_lang") ++_languageRevision;
        if (category == "g_source")
        {
            CancelNodeTest();
            ClearNodeMeasurements();
        }
        await FlushWindowPreferencesAsync();
        var reset = await _settings.ResetCategoryAsync(category);
        GlobalSettings = reset;
        if (category == "g_lang")
        {
            SyncLanguageSettings(reset);
            ShowToast(UiText.Get("语言设置已重置"));
            return;
        }
        if (category == "g_source")
        {
            await RefreshSourceSettingsAsync();
            ShowToast("下载源已恢复为默认设置");
            return;
        }
        SyncFromGlobalSettings(reset);
        if (category == "g_manage")
        {
            ApplyDownloadPreferences();
            await ResetInstanceFiltersAsync();
        }
        await LoadCustomBackgroundAsync(reset.Appearance.CustomBackgroundPath);
        ShowToast("已将当前分类设置恢复为默认值");
    }

    [RelayCommand]
    private async Task ScanJavaAsync()
    {
        try
        {
            var list = await _java.ScanAsync(forceRescan: true, _lifetime.Token);
            SyncJavaList(list);
            ShowToast($"已扫描到 {list.Length} 个 Java 运行时");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    [RelayCommand]
    private async Task ImportManualJavaAsync()
    {
        try
        {
            var info = await _java.ImportAsync(ManualJavaPathInput.Trim());
            ManualJavaPathInput = "";
            await ScanJavaSilentAsync();
            ShowToast($"已导入 Java {info.Version} ({info.Vendor})");
        }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }

    [RelayCommand]
    private async Task InstallManagedJavaAsync(JavaInstallOption? opt)
    {
        if (opt is null) return;
        if (BeginCancellableOperation($"正在下载 {opt.DisplayName}...", 10) is not { } cts) return;
        try
        {
            using var prog = new GameOperationProgress(this, cts, opt.DisplayName, p =>
            {
                OperationStage = p.Message ?? p.Stage;
                if (p.Ratio is { } r) OperationPercent = Math.Max(OperationPercent, r * 100);
            });
            var installed = await _java.InstallManagedAsync(opt.MajorVersion, prog, cts.Token);
            await ScanJavaSilentAsync();
            ShowToast($"已托管安装 {installed.Vendor} {installed.Version}");
        }
        catch (OperationCanceledException) { ShowToast("已取消 Java 下载安装"); }
        catch (Exception ex) { ShowToast($"安装 Java 失败：{ex.Message}", isError: true); }
        finally { EndCancellableOperation(cts); }
    }

    [ObservableProperty] private string? _javaDetailsText;

    [RelayCommand]
    private void ShowJavaDetails(JavaRuntimeInfo? runtime)
    {
        if (runtime is null) { JavaDetailsText = null; return; }
        if (!JavaRuntimes.Contains(runtime) || !File.Exists(runtime.ExecutablePath))
        {
            ShowToast("所选 Java 已移除，请重新扫描。", true);
            return;
        }
        var product = runtime.IsJdk ? "JDK" : "JRE";
        var bitness = runtime.Architecture == "x86" ? "32 Bit" : "64 Bit";
        JavaDetailsText = $"{product} {runtime.Version}（{runtime.Vendor}，{runtime.Architecture} {bitness}）\n{runtime.ExecutablePath}";
    }

    [RelayCommand]
    private void OpenJavaDirectory(JavaRuntimeInfo? runtime)
    {
        if (runtime is null || !JavaRuntimes.Contains(runtime)) return;
        try
        {
            if (!File.Exists(runtime.ExecutablePath)) throw new FileNotFoundException("所选 Java 已移除，请重新扫描。");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Path.GetDirectoryName(runtime.ExecutablePath)!) { UseShellExecute = true });
        }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    [RelayCommand]
    private async Task ToggleJavaEnabledAsync(JavaRuntimeInfo? runtime)
    {
        if (runtime is null || !JavaRuntimes.Contains(runtime)) return;
        try
        {
            await _java.SetEnabledAsync(runtime.ExecutablePath, !runtime.IsEnabled, _lifetime.Token);
            await ScanJavaSilentAsync();
            ShowToast(UiText.Text(runtime.IsEnabled ? "已禁用 Java {0}" : "已启用 Java {0}", runtime.Version));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    [RelayCommand]
    private async Task SetPreferredJavaAsync(JavaRuntimeInfo? java)
    {
        if (java is null) return;
        try
        {
            await _java.SetPreferredAsync(java.IsPreferred ? "" : java.ExecutablePath);
            await ScanJavaSilentAsync();
            ShowToast(java.IsPreferred ? "已恢复自动选择 Java" : $"已设 Java {java.Version} 为优先运行时");
        }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }

    [RelayCommand]
    private async Task RemoveJavaAsync(JavaRuntimeInfo? java)
    {
        if (java is null) return;
        try
        {
            await _java.RemoveAsync(java.ExecutablePath);
            await ScanJavaSilentAsync();
            ShowToast($"已移除 Java 项：{java.Vendor} {java.Version}");
        }
        catch (Exception ex) { ShowToast($"移除 Java 失败：{ex.Message}", isError: true); }
    }

    private int _sourceListRevision;

    [RelayCommand]
    private Task SpeedTestSourcesAsync() => RefreshSourceListAsync(true);

    private async Task RefreshSourceListAsync(bool measure)
    {
        var revision = ++_sourceListRevision;
        try
        {
            var results = await _downloads.GetSourcesAsync(measure, _lifetime.Token);
            if (revision != _sourceListRevision || _lifetime.IsCancellationRequested) return;
            var previous = DownloadSources.ToDictionary(x => x.Id);
            DownloadSources.Clear();
            foreach (var item in results)
                DownloadSources.Add(!measure && previous.TryGetValue(item.Id, out var known)
                    ? item with { LatencyMs = known.LatencyMs, IsHealthy = known.IsHealthy } : item);
            if (measure) ShowToast($"下载源测速完成，{results.Count(s => s.IsHealthy)} / {results.Length} 个可用。");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast($"无法获取下载源：{ex.Message}", isError: true); }
    }

    [RelayCommand]
    private async Task RunLegacyMigrationAsync()
    {
        try
        {
            var res = await _migration.MigrateFromLegacyAsync(force: true);
            GlobalSettings = await _settings.GetAsync();
            SyncGameDirectories(GlobalSettings.Download);
            MigrationStatusLabel = res.Summary;
            await RescanInstancesAsync();
            ShowToast(res.Summary);
        }
        catch (Exception ex) { ShowToast($"关联游戏目录失败：{ex.Message}", isError: true); }
    }

    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        if (!CanCleanFiles()) return;
        try
        {
            await _settings.ClearCacheAsync(_lifetime.Token);
            var remaining = await _settings.GetCacheSizeBytesAsync(_lifetime.Token);
            CacheSizeLabel = $"{remaining / 1048576d:0.0} MB";
            ShowToast(remaining == 0 ? "已清理本地缓存" : "已清理可用缓存，正在使用的文件已跳过。");
        }
        catch (Exception ex) { ShowToast($"无法清理缓存。{ex.Message}", true); }
    }


    [RelayCommand]
    private async Task ExportGlobalSettingsAsync()
    {
        try
        {
            var dlg = new LauncherPicker(PickerMode.Save)
            {
                Title = "导出全局设置",
                Filter = "Nexo 设置文件 (*.json)|*.json",
                FileName = $"nexo-settings-{DateTime.Now:yyyyMMdd}.json"
            };
            if (await dlg.ShowAsync() != true) return;
            await FlushWindowPreferencesAsync();
            var current = await _settings.GetAsync();
            var json = Core.Configuration.GlobalSettingsService.ExportPortable(current);
            await File.WriteAllTextAsync(dlg.FileName, json, new UTF8Encoding(false));
            ShowToast($"已导出全局设置：{Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex) { ShowToast($"导出设置失败：{ex.Message}", isError: true); }
    }

    [RelayCommand]
    private async Task ImportGlobalSettingsAsync()
    {
        try
        {
            var dlg = new LauncherPicker(PickerMode.Open)
            {
                Title = "导入全局设置",
                Filter = "Nexo 设置文件 (*.json)|*.json"
            };
            if (await dlg.ShowAsync() != true) return;
            await PreviewSettingsImportAsync(dlg.FileName);
        }
        catch (Exception ex) { ShowToast($"导入设置失败：{ex.Message}", isError: true); }
    }

    private static bool ResolveIsDark(ThemePreference theme) => theme switch
    {
        ThemePreference.Dark => true,
        ThemePreference.System => WpfUiHelper.IsWindowsDarkMode(),
        _ => false
    };

    private void SyncFromGlobalSettings(GlobalSettings s)
    {
        _syncingSettings = true;
        _logLimitDirty = false;
        SyncLanguageSettings(s);
        GameLogLimitTick = s.MaxGameLog;
        CurrentAppearance = s.Appearance;
        IsDarkTheme = ResolveIsDark(s.Appearance.Theme);
        ++_wallpaperRevision;
        _wallpaperDirty = false;
        BackgroundBlur = s.Appearance.BackgroundBlur;
        CustomBackgroundOpacityPercent = (int)Math.Round(s.Appearance.CustomBackgroundOpacity * 100);
        WindowOpacityTick = s.Appearance.WindowOpacity;
        LauncherTitleText = s.Appearance.LauncherTitleText;
        GlobalIsolationIndex = s.Launch.DefaultIsolation == IsolationMode.Disabled
            ? 4
            : (s.Launch.IsolationPolicy ?? "All").ToLowerInvariant() switch
            {
                "moddedonly" => 1,
                "nonrelease" => 2,
                "moddedandnonrelease" => 3,
                "disabled" or "none" => 4,
                _ => 0
            };
        GlobalPreferredIpStackIndex = (s.Launch.PreferredIpStack ?? "IPv4").ToLowerInvariant() switch
        {
            "javadefault" => 1,
            "ipv6" => 2,
            _ => 0
        };
        GlobalPostLaunchIndex = s.Launch.PostLaunchAction switch
        {
            PostLaunchAction.MinimizeToTaskbar => 1,
            PostLaunchAction.KeepVisible => 2,
            PostLaunchAction.HideAndExit => 3,
            PostLaunchAction.ExitImmediately => 4,
            _ => 0
        };
        GlobalProcessPriorityIndex = s.Launch.ProcessPriority?.ToLowerInvariant() switch
        {
            "belownormal" => 1,
            "abovenormal" => 2,
            "high" => 3,
            "realtime" => 4,
            _ => 0
        };
        GlobalMemModeIndex = s.Launch.DefaultMemoryMode == MemoryAllocationMode.Custom ? 1 : 0;
        GlobalMaxMemGb = Math.Round(Math.Clamp(s.Launch.DefaultMaxMemoryMb / 1024d, 0.3, 256), 1);
        GlobalDefaultWindowModeIndex = s.Launch.DefaultWindowMode switch
        {
            WindowResolutionMode.Fullscreen => 1,
            WindowResolutionMode.Maximized => 2,
            WindowResolutionMode.Custom => 3,
            WindowResolutionMode.Launcher => 4,
            _ => 0
        };
        GlobalDefaultWindowWidth = s.Launch.DefaultWindowWidth > 0 ? s.Launch.DefaultWindowWidth : 854;
        GlobalDefaultWindowHeight = s.Launch.DefaultWindowHeight > 0 ? s.Launch.DefaultWindowHeight : 480;
        GlobalDefaultWindowTitle = s.Launch.DefaultWindowTitle;
        GlobalDefaultCustomInfo = s.Launch.DefaultCustomInfo;
        GlobalDefaultJvmPrefix = s.Launch.DefaultJvmPrefixArgs;
        GlobalDefaultGameSuffix = s.Launch.DefaultGameSuffixArgs;
        GlobalRendererIndex = s.Launch.Renderer?.ToLowerInvariant() switch
        {
            "llvmpipe" or "software" => 1, "d3d12" => 2, "zink" or "vulkan" => 3, _ => 0
        };
        GlobalInitialMemoryMb = s.Launch.DefaultInitialMemoryMb;
        GlobalLockMemory = s.Launch.LockMemory;
        GlobalPreLaunchCommand = s.Launch.PreLaunchCommand ?? "";
        GlobalWaitPreLaunch = s.Launch.WaitPreLaunchCommand;
        GlobalUseJavaExe = s.Launch.UseJavaExe;
        GlobalDisableJavaWrapper = s.Launch.DisableJavaWrapper;
        GlobalDisableLegacyFix = s.Launch.DisableLegacyFix;
        GlobalDisableLwjglUnsafeAgent = s.Launch.DisableLwjglUnsafeAgent;
        GlobalSetGpuPreference = s.Launch.SetGpuPreference;
        GlobalFixAuthlib = s.Download.FixAuthlib;
        GlobalDisableCrashAnalysis = s.Launch.DisableCrashAnalysis;
        GlobalAutoChangeLanguage = s.Download.AutoChangeLanguage;
        GlobalThreads = s.Download.MaxConcurrentThreads;
        GlobalDownloadBandwidthLimitKbps = Math.Clamp(s.Download.BandwidthLimitKbps, 0, 65_536);
        GlobalPreferZhMod = s.Download.PreferChineseModNames;
        GlobalAutoSelectInstance = s.Download.AutoSelectInstance;
        GlobalFileNameFormat = s.Download.FileNameFormat;
        GlobalModNameStyle = s.Download.ModNameStyle;
        GlobalQuickDownloadBehavior = s.Download.QuickDownloadBehavior;
        GlobalHideQuilt = s.Download.HideQuilt;
        GlobalAutoInstallDependencies = s.Download.AutoInstallDependencies;
        GlobalReadClipboard = s.Download.ReadClipboard;
        GlobalReleaseNotice = s.Download.ReleaseNotice;
        GlobalSnapshotNotice = s.Download.SnapshotNotice;
        GlobalFileConnectionLimit = s.Download.FileConnectionLimit;
        GlobalHttpMode = s.Download.HttpMode;
        SyncSourceSettings(s.Download);
        SyncGameDirectories(s.Download);
        GlobalProxyModeIndex = s.Network.ProxyMode switch { ProxyMode.Direct => 1, ProxyMode.Custom => 2, _ => 0 };
        GlobalProxyAddress = s.Network.ProxyAddress ?? "";
        GlobalProxyUsername = s.Network.ProxyUsername ?? "";
        GlobalProxyPassword = s.Network.ProxyPassword ?? "";
        GlobalDohEnabled = s.Network.EnableDoH;
        GlobalDisableHwAccel = s.Network.DisableHardwareAcceleration;
        GlobalDebugLogging = s.Network.EnableDebugLogging;
        GlobalAddRandomDelay = s.Network.AddRandomDelay;
        GlobalSkipFileReuse = s.Download.SkipFileReuse;
        GlobalAutoMigrate = s.Compatibility.AutoMigrateLegacyOnFirstRun;
        AppearanceChanged?.Invoke(s.Appearance);
        _syncingSettings = false;
    }

    private async Task ScanJavaSilentAsync()
    {
        var list = await Task.Run(() => _java.ScanAsync(forceRescan: false));
        SyncJavaList(list);
    }

    private void SyncJavaList(IReadOnlyList<JavaRuntimeInfo> list)
    {
        var selected = VerJavaPath;
        _syncingVersionSetup = true;
        try
        {
            JavaDetailsText = null;
            JavaRuntimes.Clear();
            JavaChoices.Clear();
            JavaChoices.Add(AutomaticJava);
            foreach (var j in list)
            {
                JavaRuntimes.Add(j);
                if (j.IsEnabled) JavaChoices.Add(j.ExecutablePath);
            }
            SelectVersionJava(selected);
        }
        finally { _syncingVersionSetup = false; }
        RecalculateMemory();
    }

    private async Task RefreshGameAccountsAsync()
    {
        var accs = await _gameAuth.GetAccountsAsync();
        var pendingNames = await _gameAuth.ImportedPlayerNamesAsync();
        ImportedPlayerHint = pendingNames.IsEmpty ? null : "待重新登录  " + string.Join("、", pendingNames);
        if (PendingAccountRemoval is { } pending && !accs.Contains(pending)) CancelAccountRemoval();
        GameAccounts.Clear();
        foreach (var a in accs) if (a.IsMicrosoftProfile) GameAccounts.Add(a);
        SelectedGameAccount = GameAccounts.FirstOrDefault(x => x.IsSelected) ?? GameAccounts.FirstOrDefault();
    }

    private async Task LoadSelectedInstanceDetailsAsync()
    {
        UpdateLocalWatch();
        _detailCts?.Cancel();
        if (_scanNames.Length > 0) ClearModPreview();
        var seq = Interlocked.Increment(ref _detailSeq);
        if (SelectedInstance is null || _lifetime.IsCancellationRequested || IsModsTab && !IsLaunchPage)
        {
            IsLoadingTabContent = false;
            return;
        }
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _detailCts = owner;
        var ct = owner.Token;
        var id = SelectedInstance.Id;
        var tab = ActiveInstanceTab;

        try
        {
            var editRevision = _editRevision;
            await FlushVersionEditsAsync(id);
            if (seq != _detailSeq || ct.IsCancellationRequested) return;
            if (tab is "overview" or "setup")
            {
                var patchRevision = _gamePatchRevision;
                var setup = await _setups.GetAsync(id, ct);
                if (seq != _detailSeq || ct.IsCancellationRequested || SelectedInstance is not { } target) return;
                if (editRevision == _editRevision && !(tab == "setup" && _reviewingArguments))
                    LoadVersionForm(id, setup, patchRevision);
                if (tab == "overview")
                {
                    RefreshHomePlay();
                    if (!OverviewLayout.Memory || !ShowLaunchMainPage) return;
                }
                var mem = await _setups.GetMemorySnapshotAsync(ct);
                if (seq != _detailSeq || ct.IsCancellationRequested) return;
                var count = target.HasModLoader
                    ? await Task.Run(() => Core.Minecraft.VersionSetupService.CountMemoryMods(target, target.GameDirectory), ct) : 0;
                if (seq != _detailSeq || ct.IsCancellationRequested) return;
                _memoryMods = (id, count);
                ApplyMemorySnapshot(mem);
                return;
            }

            IsLoadingTabContent = true;
            NotifyEmptyStates();

            if (tab == "mods")
            {
                var options = await _setups.GetAsync(id, ct);
                if (seq != _detailSeq || ct.IsCancellationRequested) return;
                SetLocalUpdatePolicy(options);
                var loaded = await ReadModListAsync(id, seq, ct);
                if (seq != _detailSeq || ct.IsCancellationRequested) return;
                (TrialMessage, CanReportTrial) = Core.Content.InstanceContentService.TrialState(id);
                if (SelectedInstance is { } planGame) LoadPlans(planGame);
                var original = loaded;
                if (_modsInstanceId == id)
                {
                    if (loaded == _lastModRead) return;
                    var before = _allMods.ToDictionary(x => x.FilePath, StringComparer.OrdinalIgnoreCase);
                    loaded = [.. loaded.Select(x => before.TryGetValue(x.FilePath, out var previous)
                        && previous.SizeBytes == x.SizeBytes && previous.ModifiedUtc == x.ModifiedUtc
                        && previous.Id == x.Id && previous.Version == x.Version && previous.Loader == x.Loader
                        ? PreserveLocalModInfo(x, previous) : x)];
                    if (loaded.SequenceEqual(_allMods)) { _lastModRead = original; return; }
                }
                var rows = loaded.ToList();
                if (rows.Count != 0)
                {
                    // Preparing the translation table can otherwise stall the first frame.
                    var index = new LocalModIndex();
                    var sort = ModSortMode;
                    var style = GlobalSettings.Download.ModNameStyle;
                    await Task.Run(() => index.Prepare(rows, sort, style), ct);
                    if (seq != _detailSeq || ct.IsCancellationRequested) return;
                    _modIndex = index;
                }
                if (_scanNames.Length > 0) ClearModPreview();
                _modsInstanceId = id;
                _lastModRead = original;
                _allMods = rows;
                ApplyModFilter();
                OnPropertyChanged(nameof(HasModConflicts));
            }
            else if (tab == "install")
            {
                Components.Clear();
                var comps = await _content.GetComponentsAsync(id, ct);
                var companions = comps.Any(c => c.Type is LoaderType.Fabric or LoaderType.LegacyFabric &&
                    !string.IsNullOrWhiteSpace(c.InstalledVersion))
                    ? await _content.GetInstalledCompanionsAsync(id, ct) : [];
                if (seq != _detailSeq || ct.IsCancellationRequested) return;
                foreach (var c in comps) Components.Add(c);
                if (SelectedInstance is { } currentInst)
                    PrepareInstanceInstallLoaders(currentInst, comps, companions);
            }
            else if (tab == "saves")
            {
                var savesTask = _content.GetSaveTargetsAsync(id, ct);
                var backupsTask = _content.GetSaveBackupsAsync(id, ct);
                await Task.WhenAll(savesTask, backupsTask);
                var saves = await savesTask;
                var backups = await backupsTask;
                if (seq != _detailSeq || ct.IsCancellationRequested) return;
                _policyInstance = id;
                var policy = Core.Content.InstanceContentService.ReadPolicy(id);
                (SaveFrequency, SaveCopies, SaveLimit) = (policy.Mode, policy.Keep, policy.GiB);
                _allSaves = [.. saves.Select(s => s with { SizeBytes = -1 })];
                ApplySaveFilter();
                IsLoadingTabContent = false;
                if (!SaveBackups.SequenceEqual(backups)) SaveBackups = backups;
                if (ActiveDatapackSave is { } world)
                {
                    var current = saves.FirstOrDefault(row => string.Equals(row.DirectoryPath, world.DirectoryPath, StringComparison.OrdinalIgnoreCase));
                    if (current is null) CloseSaveDatapacks();
                    else
                    {
                        ActiveDatapackSave = current;
                        await LoadResourcesAsync();
                    }
                }
                if (saves.Length > 0) await MeasureSavesAsync([.. saves], seq, ct);
            }
            else if (tab == "resources")
            {
                IsLoadingTabContent = false;
                await LoadResourcesAsync();
                return;
            }
            else if (tab == "export" && SelectedInstance is { } exportTarget)
            {
                await LoadExportChoicesAsync(exportTarget, ct);
            }
            else if (tab == "servers")
            {
                await ReloadServerListAsync(id, seq, ct);
            }

            if (seq == _detailSeq)
            {
                IsLoadingTabContent = false;
                NotifyEmptyStates();
                InstanceListLoaded?.Invoke();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (seq == _detailSeq) ShowToast($"读取版本内容失败，{ex.Message}", true); }
        finally
        {
            if (ReferenceEquals(_detailCts, owner)) _detailCts = null;
            if (seq == _detailSeq)
            {
                if (_scanNames.Length > 0) ClearModPreview();
                IsLoadingTabContent = false;
                NotifyEmptyStates();
            }
        }
    }

    private void ApplySaveFilter()
    {
        IEnumerable<WorldSaveEntry> q = _allSaves;
        if (!string.IsNullOrWhiteSpace(SaveSearchKeyword))
            q = q.Where(s => s.Name.Contains(SaveSearchKeyword, StringComparison.OrdinalIgnoreCase));
        q = SaveSortMode switch
        {
            "name" => q.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase),
            "size" => q.OrderByDescending(s => s.SizeBytes),
            _ => q.OrderByDescending(s => s.LastPlayed ?? s.LastModified)
        };
        var next = q.ToArray();
        if (!Saves.SequenceEqual(next)) Saves = next;
        OnPropertyChanged(nameof(HasNoSaves));
    }

    private LocalModIndex _modIndex = new();
    private void ApplyModFilter()
    {
        RefreshModInspector();
        var next = _modIndex.Filter(_allMods, ModSearchKeyword, ModFilterMode, ModSortMode, GlobalSettings.Download.ModNameStyle);
        if (!Mods.SequenceEqual(next)) Mods = next;

        OnPropertyChanged(nameof(HasNoMods));
        OnPropertyChanged(nameof(HasModUpdates));
        OnPropertyChanged(nameof(HasModConflicts));
        OnPropertyChanged(nameof(ShowVanillaNoModLoaderBanner));
    }

    private void NotifyEmptyStates()
    {
        OnPropertyChanged(nameof(HasNoMods));
        OnPropertyChanged(nameof(HasModUpdates));
        OnPropertyChanged(nameof(HasNoSaves));
        OnPropertyChanged(nameof(HasNoResources));
        OnPropertyChanged(nameof(HasNoServers));
    }

    private async Task RefreshSettingsAuxAsync()
    {
        await RefreshSourceListAsync(false);
        var bytes = await Task.Run(() => _settings.GetCacheSizeBytesAsync());
        CacheSizeLabel = $"{bytes / (1024d * 1024d):0.0} MB";
    }

    private void StartProcessWatcher()
    {
        _ = Task.Run(async () =>
        {
            await foreach (var evt in _instances.WatchProcessesAsync(_lifetime.Token))
            {
                if (evt.State is GameProcessState.Exited or GameProcessState.Crashed or GameProcessState.Cancelled)
                    WpfUiHelper.Post(() => HandleGameExit(evt));
            }
        });
    }

    // With the account drawer open, its button is the single sign-in action.
    // A running game can still be stopped if the player signed out.
    public bool CanUseLaunchButton => IsLaunching || SelectedGameSession.HasValue ||
        CanManageMicrosoftCosmetics || !IsAccountSwitcherOpen;

    private void UpdateLaunchButton()
    {
        OnPropertyChanged(nameof(CanUseLaunchButton));
        if (IsLaunching) return;
        LaunchButtonText = UiText.Get(SelectedGameSession is not { } session ?
            (SelectedInstance is not null && !CanManageMicrosoftCosmetics && !IsAccountSwitcherOpen ? "微软正版登录" : "启动游戏") :
            _stoppingSessions.Contains(session) ? "正在中止…" : "中止游戏");
    }

    internal PostLaunchAction ActiveWindowAction { get; private set; }

    internal void HandleGameStarted(GameProcessInfo proc, bool test = false)
    {
        _gameSessions[proc.InstanceId] = proc.SessionId;
        if (_earlyExit?.SessionId == proc.SessionId || proc.State != GameProcessState.Running)
        {
            HandleGameExit(_earlyExit?.SessionId == proc.SessionId ? _earlyExit : proc);
            _earlyExit = null;
            return;
        }
        if (!IsGameRunning)
            ActiveWindowAction = test ? PostLaunchAction.KeepVisible : GlobalSettings.Launch.PostLaunchAction;
        if (test) ReopenAfterGame = true;
        if (proc.LaunchCount is { } count)
        {
            _sessionLaunchCounts[proc.InstanceId] = count;
            OnPropertyChanged(nameof(InstanceOverviewSummary));
        }
        IsGameRunning = true;
        UpdateLaunchButton();
        ShowToast($"游戏已启动（PID {proc.ProcessId}）");
    }

    internal void HandleGameExit(GameProcessInfo evt)
    {
        if (!_gameSessions.TryGetValue(evt.InstanceId, out var session) || session != evt.SessionId)
        {
            // A process can fail before the launch continuation has run on the dispatcher.
            if (IsLaunching) _earlyExit = evt;
            return;
        }
        MarkGameLogFinished(evt.SessionId);
        _gameSessions.Remove(evt.InstanceId);
        _stoppingSessions.Remove(evt.SessionId);
        _lastEndedSessionId = evt.SessionId;
        _sessionLaunchCounts.Remove(evt.InstanceId);
        LastGameExitCrashed = evt.State == GameProcessState.Crashed;
        ReopenAfterGame |= LastGameExitCrashed || evt.State == GameProcessState.Cancelled || IsLaunching;
        if (evt.State == GameProcessState.Exited)
            WorldBackupWork = Task.WhenAll(WorldBackupWork.IsCompleted ? Task.CompletedTask : WorldBackupWork, OnCleanExitAsync(evt.InstanceId));
        IsGameRunning = _gameSessions.Count != 0;
        UpdateLaunchButton();
        _ = RescanInstancesAsync();
        if (LastGameExitCrashed && GlobalSettings.Launch.DisableCrashAnalysis)
        {
            ShowToast($"游戏异常退出（退出代码 {evt.ExitCode}）", isError: true);
        }
        else if (LastGameExitCrashed)
        {
            ShowToast($"游戏异常退出 (ExitCode={evt.ExitCode})，正在分析日志…", isError: true);
            _ = ShowCrashDetailsAsync(evt);
        }
        else ShowToast(evt.State == GameProcessState.Cancelled ? "游戏已中止" : "游戏已正常退出");
    }

    private async Task ShowCrashDetailsAsync(GameProcessInfo evt)
    {
        try
        {
            var revision = ++_reportRevision;
            var analysis = await Task.Run(() => _instances.AnalyzeCrashAsync(evt.SessionId));
            if (_lastEndedSessionId != evt.SessionId || _reportRevision != revision) return;
            ImportedReportName = "";
            _crashInstance = evt.InstanceId;
            LastCrashAnalysis = analysis;
            IsCrashBannerVisible = true;
            ShowToast($"游戏异常退出（退出码 {evt.ExitCode}）", isError: true);
        }
        catch (Exception ex)
        {
            if (_lastEndedSessionId == evt.SessionId)
                ShowToast($"无法分析游戏日志：{ex.Message}", isError: true);
        }
    }

}
