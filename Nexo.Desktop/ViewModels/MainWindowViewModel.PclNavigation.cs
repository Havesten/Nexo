using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Desktop.ViewModels;

/// <summary>
/// 1:1 PCLCE page navigation &amp; subpage stack (FormMain + PageLaunchLeft + PageSelectLeft/Right + PageInstanceLeft + PageDownloadLeft).
/// </summary>
public sealed partial class MainWindowViewModel
{
    private readonly Stack<string> _subpageStack = new();

    /// <summary>
    /// Current subpage on top of the active main tab:
    /// "" (none), "version_select", "instance_manage", "game_install", "resource_detail".
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsInSubpage),
        nameof(IsNormalTitleBar),
        nameof(SubpageTitle),
        nameof(IsVersionSelectSubpage),
        nameof(IsInstanceManageSubpage),
        nameof(IsGameInstallSubpage),
        nameof(IsResourceDetailSubpage),
        nameof(ShowLaunchMainPage),
        nameof(ShowDownloadMainPage),
        nameof(ShowSettingsMainPage),
        nameof(ShowToolsMainPage),
        nameof(ShowNewsMainPage))]
    private string _activeSubpage = "";

    public bool IsInSubpage => !string.IsNullOrEmpty(ActiveSubpage);
    public bool IsNormalTitleBar => string.IsNullOrEmpty(ActiveSubpage);

    public bool IsVersionSelectSubpage => ActiveSubpage == "version_select";
    public bool IsInstanceManageSubpage => ActiveSubpage == "instance_manage";
    public bool IsGameInstallSubpage => ActiveSubpage == "game_install";
    public bool IsResourceDetailSubpage => ActiveSubpage == "resource_detail";

    public bool ShowLaunchMainPage => ActivePage == "launch" && (!IsInSubpage || IsVersionSelectSubpage || IsInstanceManageSubpage);
    public bool ShowDownloadMainPage => !IsInSubpage && ActivePage == "download";
    public bool ShowSettingsMainPage => !IsInSubpage && ActivePage == "settings";
    public bool ShowNewsMainPage => !IsInSubpage && ActivePage == "news";

    public string SubpageTitle => ActiveSubpage switch
    {
        "version_select" => UiText.Get("版本选择"),
        "instance_manage" => SelectedInstance is not null ? UiText.Get("版本设置") + " - " + SelectedInstance.Name : UiText.Get("版本设置"),
        "game_install" => !string.IsNullOrWhiteSpace(GameInstallTargetVersion) ? UiText.Get("版本安装") + " - " + GameInstallTargetVersion : UiText.Get("版本安装"),
        "resource_detail" => SelectedResource?.DisplayTitle ?? UiText.Get("资源详情"),
        _ => ""
    };

    // Exact PCLCE PageInstanceLeft 11-item individual selection helpers
    public bool IsInstanceResScreenshot => IsResourcesTab && ActiveResourceKind == "Screenshot";
    public bool IsInstanceResPack => IsResourcesTab && ActiveResourceKind == "ResourcePack";
    public bool IsInstanceResShader => IsResourcesTab && ActiveResourceKind == "ShaderPack";
    public bool IsInstanceResSchematic => IsResourcesTab && ActiveResourceKind == "Schematic";

    // Exact PCLCE PageDownloadLeft active item helpers (resources vs queue)
    public bool IsDlNavGameCore => IsDownloadResourcesSection && IsDlGameCore;
    public bool IsDlNavMod => IsDownloadResourcesSection && IsDlMod;
    public bool IsDlNavModpack => IsDownloadResourcesSection && IsDlModpack;
    public bool IsDlNavDataPack => IsDownloadResourcesSection && IsDlDataPack;
    public bool IsDlNavResourcePack => IsDownloadResourcesSection && IsDlResourcePack;
    public bool IsDlNavShader => IsDownloadResourcesSection && IsDlShader;
    public bool IsDlNavWorld => IsDownloadResourcesSection && IsDlWorld;
    public bool IsDlNavFavorites => IsDownloadResourcesSection && IsDlFavorites;
    public bool IsDlNavQueue => IsDownloadQueueSection;
    public bool ShowCommunityResourceBrowser => IsDownloadResourcesSection && !IsDlGameCore;



    public string SelectedInstanceSubtitle => SelectedInstance is null
        ? UiText.Get("请选择或下载版本")
        : SelectedInstance.Name;

    public string SelectedAccountSubtitle => UiText.Get(CanManageMicrosoftCosmetics ? "微软正版" : "未登录");

    public void NotifyPclNavigationState()
    {
        OnPropertyChanged(nameof(SubpageTitle));
        OnPropertyChanged(nameof(ShowLaunchMainPage));
        OnPropertyChanged(nameof(ShowDownloadMainPage));
        OnPropertyChanged(nameof(ShowSettingsMainPage));
        OnPropertyChanged(nameof(ShowNewsMainPage));
        OnPropertyChanged(nameof(ShowToolsMainPage));
        OnPropertyChanged(nameof(SelectedInstanceSubtitle));
        OnPropertyChanged(nameof(SelectedAccountSubtitle));
        OnPropertyChanged(nameof(IsInstanceResScreenshot));
        OnPropertyChanged(nameof(IsInstanceResPack));
        OnPropertyChanged(nameof(IsInstanceResShader));
        OnPropertyChanged(nameof(IsInstanceResSchematic));
        OnPropertyChanged(nameof(SelectedResourceFavoriteLabel));
    }

    private void PushSubpage(string subpage)
    {
        if (ActiveSubpage == subpage) return;
        if (!string.IsNullOrEmpty(ActiveSubpage))
            _subpageStack.Push(ActiveSubpage);
        ActiveSubpage = subpage;
    }

    internal event Action? SubpageReturned;

    [RelayCommand]
    private void GoBackSubpage()
    {
        if (!IsInSubpage) return;
        RestoreParentPage();
        // Nested help and resource entries can share the same page and host.
        SubpageReturned?.Invoke();
    }

    private void RestoreParentPage()
    {
        if (ActiveSubpage == "game_install")
            ExitGameInstallPage();
        if (ActiveSubpage == "resource_detail")
        {
            if (RestoreResourceDetail()) return;
            SelectedResource = null;
            if (IsDlFavorites) ShowFolderItems();
        }

        if (_subpageStack.Count > 0)
            ActiveSubpage = _subpageStack.Pop();
        else
            ActiveSubpage = "";
    }

    private void ClearSubpages()
    {
        if (IsResourceDetailSubpage) SelectedResource = null;
        if (IsGameInstallPageOpen)
            ExitGameInstallPage();
        _subpageStack.Clear();
        ActiveSubpage = "";
    }

    /// <summary>
    /// Top bar tab switch (PCL FormMain BtnTitleSelect_Click 1:1).
    /// Clears subpage stack and switches main tab cleanly.
    /// </summary>
    [RelayCommand]
    private void SelectMainTab(string tab)
    {
        ClearSubpages();
        ActivePage = tab;
        NotifyPclNavigationState();
    }

    /// <summary>
    /// PCL PageLaunchLeft "版本选择" button -> enters PageSelect subpage.
    /// </summary>
    [RelayCommand]
    private void OpenVersionSelectPage()
    {
        ActivePage = "launch";
        IsInstancePaneOpen = true;
        ActiveInstanceTab = "overview";
        PushSubpage("version_select");
        _ = RunPageTaskAsync(() => RescanInstancesAsync(_lifetime.Token));
    }

    /// <summary>
    /// PCL PageLaunchLeft "版本设置" button -> enters PageInstance subpage for current SelectedInstance.
    /// </summary>
    [RelayCommand]
    private void OpenInstanceManagePage(GameInstance? instance = null)
    {
        if (instance is not null && !ReferenceEquals(SelectedInstance, instance))
            SelectedInstance = instance;
        if (SelectedInstance is null)
        {
            ShowToast("请先选择或下载一个游戏版本");
            return;
        }
        ActivePage = "launch";
        ActiveInstanceTab = "overview";
        PushSubpage("instance_manage");
        NotifyPclNavigationState();
    }

    /// <summary>
    /// PCL PageSelectRight: clicking a version item selects it and returns straight to Launch home!
    /// </summary>
    [RelayCommand]
    private void ChooseVersionAndReturn(GameInstance? instance)
    {
        if (instance == null || !Instances.Any(x => x.Id == instance.Id)) return;
        if (!string.IsNullOrEmpty(instance.ProfileError))
        {
            ShowToast(instance.ProfileError, true);
            _ = RunPageTaskAsync(() => OpenSpecificInstanceFolderAsync(instance));
            return;
        }
        var returning = IsVersionSelectSubpage;
        SelectedInstance = instance;
        RememberVersion(instance);
        ActiveInstanceTab = "overview";
        ClearSubpages();
        ActivePage = "launch";
        NotifyPclNavigationState();
        if (returning) SubpageReturned?.Invoke();
    }

    internal void SelectFirstMatchingVersion()
    {
        if (!IsVersionSelectSubpage) return;
        _instanceSearchRefreshCts?.Cancel();
        FilterCachedInstances();
        ChooseVersionAndReturn(Instances.FirstOrDefault(x => x.ProfileError == null));
    }

    /// <summary>
    /// PCL PageInstanceLeft: select any of the 11 left items (overview/setup/install/export/saves/mods/servers or specific resource kind).
    /// </summary>
    [RelayCommand]
    private void SelectInstanceSection(string key)
    {
        switch (key)
        {
            case "Screenshot":
            case "ResourcePack":
            case "ShaderPack":
            case "Schematic":
                ActiveResourceKind = key;
                ActiveInstanceTab = "resources";
                break;
            default:
                ActiveInstanceTab = key;
                break;
        }
        NotifyPclNavigationState();
    }

    /// <summary>
    /// PCL PageDownloadLeft: switch between 自动安装 / Mod / 整合包 / 数据包 / 资源包 / 光影 / 世界 / 收藏 / 下载管理.
    /// </summary>
    [RelayCommand]
    private void SelectDownloadLeftNav(string key)
    {
        if (key == "Queue")
        {
            DownloadCenterSection = "queue";
        }
        else
        {
            DownloadCenterSection = "resources";
            if (DownloadCategory == key) EnsureDownloadResourcesLoaded();
            else DownloadCategory = key;
        }
        NotifyPclNavigationState();
    }

    /// <summary>
    /// PCL PageDownloadComp: clicking a resource item opens the Resource Detail subpage (← 资源详情).
    /// </summary>
    [RelayCommand]
    private void OpenResourceDetailSubpage(ResourceSearchItem? item)
    {
        if (item is null) return;
        SelectedResource = item;
        SyncFavoriteItem();
        PushSubpage("resource_detail");
        NotifyPclNavigationState();
        _ = SyncSelectedResourceFavoriteStateAsync(item);
    }

    /// <summary>
    /// PCL PageDownloadInstall: called from version list click -> enters Game Install subpage (← 版本安装).
    /// </summary>
    [RelayCommand]
    private void OpenGameInstallSubpage(ResourceSearchItem? item)
    {
        if (item is null) return;
        EnterGameInstallPageCommand.Execute(item);
        if (IsGameInstallPageOpen)
        {
            PushSubpage("game_install");
            NotifyPclNavigationState();
        }
    }

    /// <summary>
    /// PCL PageSelectLeft: click a .minecraft directory in the left list to switch active folder immediately.
    /// </summary>
    [RelayCommand]
    private async Task SwitchMinecraftDirectoryFromSelectAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        await UseMinecraftDirectoryAsync(path);
    }

    /// <summary>
    /// PCL Launch / Select "+ 安装新版本": jumps cleanly to Download → 自动安装.
    /// </summary>
    [RelayCommand]
    private void JumpToAutoInstallDownload()
    {
        ClearSubpages();
        GameVersionSearchKeyword = "";
        DownloadCenterSection = "resources";
        DownloadCategory = "GameCore";
        ActivePage = "download";
        NotifyPclNavigationState();
    }
}
