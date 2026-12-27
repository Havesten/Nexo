using System.Collections.Immutable;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _instanceInstallCts;
    private Guid? _installInstanceId;
    private string? _installInstanceVersion;
    private IReadOnlyList<LoaderComponentState> _installedComponents = [];
    private ImmutableArray<InstalledCompanion> _installedCompanions = [];
    private InstanceModification? _pendingModification;
    private ResourceSearchItem[] _instanceMinecraftIndex = [];
    public ObservableCollection<GameInstallLoaderSlot> InstanceInstallLoaders { get; } = [];

    [ObservableProperty] private string _instanceInstallHintText = "";
    [ObservableProperty] private string _instanceInstallGameVersion = "";
    [ObservableProperty] private bool _isInstanceMinecraftExpanded;
    [ObservableProperty] private bool _isLoadingInstanceMinecraft;
    [ObservableProperty] private string _instanceMinecraftSearch = "";
    [ObservableProperty] private int _instanceMinecraftKind;
    [ObservableProperty] private IReadOnlyList<ResourceSearchItem> _instanceMinecraftVersions = [];
    [ObservableProperty] private string _instanceMinecraftNotice = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowInstanceInstallConfirm))]
    private string _instanceInstallConfirmation = "";
    public bool ShowInstanceInstallConfirm => InstanceInstallConfirmation.Length > 0;

    public bool HasInstanceInstallSelection => IsInstallTab && !IsEnqueueingResource && !IsOperationBusy
        && _installInstanceId is not null && _installInstanceId == SelectedInstance?.Id
        && !string.IsNullOrWhiteSpace(InstanceInstallGameVersion) && _pendingModification is null
        && !WaitingForCompanions(InstanceInstallLoaders)
        && !InstanceInstallLoaders.Any(s => s.IsVisible && s.HasSelection && s.IsBlocked && s.SelectedOption is { } opt && !s.IsInstalled(opt));

    public bool CanResetSelectedInstanceToVanilla => SelectedInstance is { Loaders.IsDefaultOrEmpty: false } inst
        && inst.Loaders.Any(x => x.Type != LoaderType.Vanilla) && !IsOperationBusy && !IsEnqueueingResource;

    private InstanceModification? BuildInstanceModification(bool vanilla = false)
    {
        if (SelectedInstance is not { } game || game.Id != _installInstanceId || game.GameVersion != _installInstanceVersion)
            return null;
        if (vanilla) return new(game, game.GameVersion, [], []);
        var loaders = InstanceInstallLoaders.Where(s => s.IsVisible && s.HasSelection && !s.IsCompanionMod)
            .OrderByDescending(s => s.IsPrimaryModLoader)
            .Select(s => new LoaderInfo(s.Type, s.SelectedVersion!)).ToImmutableArray();
        var mods = InstanceInstallLoaders.Where(s => s.IsCompanionMod && s.IsVisible && s.HasSelection
                && s.SelectedOption is { DownloadUrl.Length: > 0, FileName.Length: > 0 } opt && !s.IsInstalled(opt))
            .Select(s => new CompanionModDownload(s.DisplayName, s.SelectedOption!.DownloadUrl!, s.SelectedOption.FileName!,
                s.SelectedOption.DownloadSha1, s.SelectedOption.DownloadSize) { Kind = s.CompanionKind }).ToImmutableArray();
        return new(game, InstanceInstallGameVersion, loaders, mods);
    }

    private static string ComponentLabel(string version, IEnumerable<LoaderInfo> loaders) =>
        string.Join(" + ", loaders.Where(x => x.Type != LoaderType.Vanilla)
            .Select(x => $"{(x.Type == LoaderType.LegacyFabric ? "Legacy Fabric" : x.Type.ToString())} {x.Version}").Prepend(version));

    public string InstanceInstallSummaryLabel
    {
        get
        {
            if (BuildInstanceModification() is not { } change) return SelectedInstance?.VersionAndLoadersSummary ?? "";
            var original = ComponentLabel(change.Original.GameVersion, change.Original.Loaders);
            var target = ComponentLabel(change.GameVersion, change.Loaders);
            var mods = InstanceInstallLoaders.Where(s => s.IsVisible && s.IsCompanionMod && s.HasSelection &&
                    s.SelectedOption is { } opt && !s.IsInstalled(opt))
                .Select(s => $"{s.DisplayName} {s.SelectedDisplayVersion}");
            return change.Reinstall ? original : $"{original} → {string.Join(" + ", mods.Prepend(target))}";
        }
    }

    public string InstanceInstallActionLabel => UiText.Get(BuildInstanceModification()?.Reinstall == true ? "开始重装" : "开始修改");

    private void NotifyInstanceInstallSelection(string version)
    {
        if (version != InstanceInstallGameVersion) return;
        UpdateInstanceInstallCompatibilityAndHints(version);
        OnPropertyChanged(nameof(HasInstanceInstallSelection));
        OnPropertyChanged(nameof(InstanceInstallSummaryLabel));
        OnPropertyChanged(nameof(InstanceInstallEstimate));
        OnPropertyChanged(nameof(InstanceInstallActionLabel));
        OnPropertyChanged(nameof(CanResetSelectedInstanceToVanilla));
    }

    private void ResetInstanceInstallLoaders()
    {
        _instanceInstallCts?.Cancel();
        _instanceInstallCts?.Dispose();
        _instanceInstallCts = null;
        _installInstanceId = null;
        _installInstanceVersion = null;
        _installedComponents = [];
        _installedCompanions = [];
        InstanceInstallLoaders.Clear();
        CancelInstanceInstall();
        IsInstanceMinecraftExpanded = IsLoadingInstanceMinecraft = false;
        InstanceInstallGameVersion = "";
        InstanceInstallHintText = "";
        _instanceMinecraftIndex = [];
        InstanceMinecraftVersions = [];
        InstanceMinecraftSearch = "";
        InstanceMinecraftKind = 0;
        InstanceMinecraftNotice = "";
        NotifyInstanceInstallSelection("");
    }

    private void PrepareInstanceInstallLoaders(GameInstance instance, IReadOnlyList<LoaderComponentState> installedComponents,
        ImmutableArray<InstalledCompanion> companions)
    {
        if (_installInstanceId == instance.Id && _installInstanceVersion == instance.GameVersion
            && _installedComponents.SequenceEqual(installedComponents) && _installedCompanions.SequenceEqual(companions))
        {
            NotifyInstanceInstallSelection(InstanceInstallGameVersion);
            return;
        }
        ResetInstanceInstallLoaders();
        _installInstanceId = instance.Id;
        _installInstanceVersion = instance.GameVersion;
        _installedComponents = installedComponents;
        _installedCompanions = companions;
        SetInstanceInstallVersion(instance.GameVersion);
    }

    private CancellationToken RestartInstanceInstallRequests()
    {
        _instanceInstallCts?.Cancel();
        _instanceInstallCts?.Dispose();
        _instanceInstallCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        IsLoadingInstanceMinecraft = false;
        return _instanceInstallCts.Token;
    }

    private void SetInstanceInstallVersion(string version)
    {
        var ct = RestartInstanceInstallRequests();
        CancelInstanceInstall();
        IsInstanceMinecraftExpanded = false;
        InstanceInstallGameVersion = version;
        InstanceInstallLoaders.Clear();
        var current = version == _installInstanceVersion;
        var installed = current ? _installedComponents.Where(c => c.Type != LoaderType.Vanilla &&
                !string.IsNullOrWhiteSpace(c.InstalledVersion)).ToDictionary(c => c.Type, c => c.InstalledVersion!) : null;
        var slots = CreatePclLoaderSlotsForMcVersion(version, installed);
        if (installed is not null)
        {
            // Keep externally installed or historical builds visible even when the
            // normal catalogue no longer lists this loader for the game.
            foreach (var (type, build) in installed)
                if (!slots.Any(s => !s.IsCompanionMod && s.Type == type))
                    slots.Add(new(type, type.ToString(), UiText.Get("已安装"), type is not (LoaderType.OptiFine or LoaderType.LiteLoader))
                        { InstalledVersion = build });
            foreach (var slot in slots)
            {
                if (slot.InstalledVersion is { } build) slot.SelectOption(new(build, build));
                if (!slot.IsCompanionMod || !installed.ContainsKey(slot.Type) || slot.IsOptiFabric && !installed.ContainsKey(LoaderType.OptiFine))
                    continue;
                slot.AutoSelectedOnce = true;
                var mod = _installedCompanions.FirstOrDefault(m => m.Kind == slot.CompanionKind);
                if (mod is null) continue;
                slot.InstalledVersion = mod.Version;
                slot.InstalledSha1 = mod.Sha1;
                slot.SelectOption(new(mod.Version, mod.Version, FileName: mod.FileName)
                    { DownloadSha1 = mod.Sha1, DownloadSize = mod.Size });
            }
        }
        foreach (var slot in slots) InstanceInstallLoaders.Add(slot);
        NotifyInstanceInstallSelection(version);
        _ = LoadInstallEstimateAsync(version, true, ct);
        _ = PrefetchLoaderCollectionAsync(InstanceInstallLoaders, version, forceRefresh: false, isExistingInstance: true, ct);
    }

    [RelayCommand]
    private async Task RefreshInstanceInstallLoadersAsync()
    {
        if (SelectedInstance is null || _installInstanceId != SelectedInstance.Id) return;
        CancelInstanceInstall();
        var ct = RestartInstanceInstallRequests();
        _instanceMinecraftIndex = [];
        _ = LoadInstallEstimateAsync(InstanceInstallGameVersion, true, ct);
        await Task.WhenAll(
            PrefetchLoaderCollectionAsync(InstanceInstallLoaders, InstanceInstallGameVersion, true, true, ct),
            IsInstanceMinecraftExpanded ? LoadInstanceMinecraftAsync(true, ct) : Task.CompletedTask);
    }

    [RelayCommand]
    private async Task ToggleInstanceMinecraftAsync()
    {
        if (!IsInstallTab || _installInstanceId is null || _instanceInstallCts is null) return;
        IsInstanceMinecraftExpanded = !IsInstanceMinecraftExpanded;
        if (!IsInstanceMinecraftExpanded) return;
        foreach (var slot in InstanceInstallLoaders) slot.IsExpanded = false;
        if (_instanceMinecraftIndex.Length == 0)
            await LoadInstanceMinecraftAsync(false, _instanceInstallCts.Token);
    }

    private async Task LoadInstanceMinecraftAsync(bool refresh, CancellationToken ct)
    {
        IsLoadingInstanceMinecraft = true;
        InstanceMinecraftVersions = [];
        InstanceMinecraftNotice = "";
        try
        {
            var list = refresh ? await _downloads.RefreshGameVersionsAsync(ct) : await _downloads.GetGameVersionsAsync(true, ct);
            if (ct.IsCancellationRequested) return;
            _instanceMinecraftIndex = list.DistinctBy(v => v.Id, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(v => v.ReleaseTime).Select(v => ToGameCoreItem(v)).ToArray();
            FilterInstanceMinecraft();
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { InstanceMinecraftNotice = ex.Message; }
        finally { if (!ct.IsCancellationRequested) IsLoadingInstanceMinecraft = false; }
    }

    partial void OnInstanceMinecraftSearchChanged(string value) => FilterInstanceMinecraft();
    partial void OnInstanceMinecraftKindChanged(int value) => FilterInstanceMinecraft();

    private void FilterInstanceMinecraft()
    {
        if (IsLoadingInstanceMinecraft && _instanceMinecraftIndex.Length == 0) return;
        var kind = InstanceMinecraftKind switch { 1 => "正式版", 2 => "快照版", 3 => "远古版", 4 => "愚人节版", _ => "" };
        var query = InstanceMinecraftSearch.Trim();
        InstanceMinecraftVersions = _instanceMinecraftIndex.Where(v => (kind.Length == 0 || v.Source == kind)
            && v.MinecraftVersion.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        InstanceMinecraftNotice = InstanceMinecraftVersions.Count == 0 ? UiText.Get("没有匹配当前筛选条件的版本") : "";
    }

    [RelayCommand]
    private void SelectInstanceMinecraft(ResourceSearchItem? item)
    {
        if (item is null || !IsInstanceMinecraftExpanded || IsLoadingInstanceMinecraft || !IsInstallTab ||
            _installInstanceId != SelectedInstance?.Id || !InstanceMinecraftVersions.Any(x => ReferenceEquals(item, x))) return;
        IsInstanceMinecraftExpanded = false;
        if (item.MinecraftVersion != InstanceInstallGameVersion) SetInstanceInstallVersion(item.MinecraftVersion);
    }

    [RelayCommand]
    private async Task ToggleInstanceInstallLoaderAsync(GameInstallLoaderSlot? slot)
    {
        if (slot is not { IsVisible: true, CanInteract: true } || SelectedInstance is null
            || _installInstanceId != SelectedInstance.Id || !InstanceInstallLoaders.Contains(slot)) return;

        IsInstanceMinecraftExpanded = false;
        if (slot.HasFailed)
        {
            foreach (var other in InstanceInstallLoaders)
                if (!ReferenceEquals(other, slot)) other.IsExpanded = false;
            slot.IsExpanded = true;
            _instanceInstallCts ??= new CancellationTokenSource();
            await LoadSingleInstallSlotAsync(InstanceInstallLoaders, slot, InstanceInstallGameVersion, forceRefresh: true, isExistingInstance: true, _instanceInstallCts.Token);
            return;
        }

        if (slot.IsLoaded && !slot.IsLoading && slot.TotalRawCount == 0) return;

        var nextExpanded = !slot.IsExpanded;
        foreach (var other in InstanceInstallLoaders)
            if (!ReferenceEquals(other, slot)) other.IsExpanded = false;
        slot.IsExpanded = nextExpanded;

        if (nextExpanded && !slot.IsLoaded && !slot.IsLoading)
        {
            _instanceInstallCts ??= new CancellationTokenSource();
            await LoadSingleInstallSlotAsync(InstanceInstallLoaders, slot, InstanceInstallGameVersion, forceRefresh: false, isExistingInstance: true, _instanceInstallCts.Token);
        }
    }

    [RelayCommand]
    private void QuickSelectInstanceInstallRecommended(GameInstallLoaderSlot? slot)
    {
        if (slot?.RecommendedChoice is { } rec)
            SelectInstanceInstallLoaderVersion(rec);
    }

    [RelayCommand]
    private void SelectInstanceInstallLoaderVersion(GameInstallLoaderVersionChoice? choice)
    {
        if (choice is null || SelectedInstance is null || _installInstanceId != SelectedInstance.Id
            || !InstanceInstallLoaders.Contains(choice.Slot) || !choice.Slot.CanChoose(choice)) return;
        ApplySlotSelection(InstanceInstallLoaders, choice.Slot, choice.Option, InstanceInstallGameVersion);
        CancelInstanceInstall();
        NotifyInstanceInstallSelection(InstanceInstallGameVersion);
    }

    [RelayCommand]
    private void ClearInstanceInstallLoader(GameInstallLoaderSlot? slot)
    {
        if (slot is null || SelectedInstance is null || _installInstanceId != SelectedInstance.Id
            || !InstanceInstallLoaders.Contains(slot)) return;
        ClearSlotSelection(InstanceInstallLoaders, slot, InstanceInstallGameVersion);
        CancelInstanceInstall();
        NotifyInstanceInstallSelection(InstanceInstallGameVersion);
    }

    private void UpdateInstanceInstallCompatibilityAndHints(string mcVer)
    {
        UpdateLoaderCollectionCompatibility(InstanceInstallLoaders, mcVer);
        var selectedPrimary = InstanceInstallLoaders.FirstOrDefault(s => s.IsPrimaryModLoader && s.HasSelection);
        var selectedApi = InstanceInstallLoaders.FirstOrDefault(s => s.IsFabricApi && s.HasSelection);
        var selectedOpti = InstanceInstallLoaders.FirstOrDefault(s => !s.IsCompanionMod && s.Type == LoaderType.OptiFine && s.HasSelection);
        var selectedOptiFabric = InstanceInstallLoaders.FirstOrDefault(s => s.IsOptiFabric && s.HasSelection);

        if (WaitingForCompanions(InstanceInstallLoaders))
            InstanceInstallHintText = "正在获取配套模组版本，完成后将自动选择推荐版本。";
        else if (selectedPrimary?.Type == LoaderType.LegacyFabric && selectedOpti is not null)
            InstanceInstallHintText = "安装后请在模组下载中搜索并安装 LegacyOptiFabric，否则 OptiFine 无法加载。";
        else if (selectedPrimary?.Type == LoaderType.Fabric && selectedOpti is not null && NeedsOptiFabricOrigins(mcVer))
            InstanceInstallHintText = "安装后请在模组下载中搜索并安装 OptiFabric Origins，否则 OptiFine 无法加载。";
        else if (selectedPrimary?.Type == LoaderType.Fabric && selectedOpti is not null && selectedOptiFabric is null)
            InstanceInstallHintText = "警告：在 Fabric 实例中使用 OptiFine 需一并安装下方「OptiFabric」桥接模组。";
        else if (selectedPrimary?.Type == LoaderType.Fabric && selectedPrimary.HasSelection && selectedApi is null)
            InstanceInstallHintText = "提示：Fabric 模组通常需要 Fabric API，可在下方「Fabric API」卡片一并安装到 mods/。";
        else if (selectedPrimary?.Type == LoaderType.Cleanroom)
            InstanceInstallHintText = "Cleanroom 0.5 及以上需要 Java 25，早期版本需要 Java 21。";
        else if (selectedPrimary?.Type == LoaderType.LabyMod)
            InstanceInstallHintText = "启动 LabyMod 需要 Microsoft 游戏账户和 Java 21 或更高版本。";
        else
            InstanceInstallHintText = "";
    }

    [RelayCommand]
    private Task ResetInstanceToVanillaAsync() => PreviewInstanceInstallAsync(true);

    [RelayCommand]
    private Task ApplyInstanceInstallAsync() => PreviewInstanceInstallAsync(false);

    [RelayCommand]
    private Task ReinstallSelectedInstanceAsync()
    {
        if (!IsLaunchPage || !IsOverviewTab ||
            IsOperationBusy || IsEnqueueingResource || SelectedInstance is not { } current) return Task.CompletedTask;
        CancelGamePatch();
        IsConfirmDeleteOpen = false;
        return PreviewModificationAsync(new(current, current.GameVersion, current.Loaders, []), UiText.Get("开始重装"));
    }

    private async Task PreviewInstanceInstallAsync(bool vanilla)
    {
        if (!IsLaunchPage || !IsInstallTab || IsOperationBusy || IsEnqueueingResource ||
            (vanilla ? !CanResetSelectedInstanceToVanilla : !HasInstanceInstallSelection) ||
            BuildInstanceModification(vanilla) is not { } change) return;
        await PreviewModificationAsync(change, vanilla ? UiText.Get("恢复原版") : InstanceInstallActionLabel);
    }

    private async Task PreviewModificationAsync(InstanceModification change, string label)
    {
        _pendingModification = change;
        OnPropertyChanged(nameof(HasInstanceInstallSelection));
        try
        {
            var setup = await _setups.GetAsync(change.Original.Id, _lifetime.Token);
            if (!ReferenceEquals(_pendingModification, change)) return;
            var future = change.Original with
            {
                GameVersion = change.GameVersion, Loaders = change.Loaders,
                VersionKind = change.GameVersion == change.Original.GameVersion ? change.Original.VersionKind : null
            };
            var isolated = InstanceService.ResolveEffectiveIsolation(future, setup, GlobalSettings);
            var notes = new List<string>
            {
                $"{label}「{change.Original.Name}」\n{ComponentLabel(change.GameVersion, change.Loaders)}",
                UiText.Get("原核心将备份到 NexoInstallBackups。存档、模组和设置会保留。")
            };
            if (!change.Companions.IsDefaultOrEmpty)
                notes.Add(string.Join(" + ", change.Companions.Select(m => m.FileName)));
            if (change.GameVersion != change.Original.GameVersion)
                notes.Add(UiText.Get("跨版本打开存档可能造成数据丢失。请先备份存档，并检查模组兼容性。"));
            if (future.HasModLoader && !isolated)
                notes.Add(UiText.Get("当前未启用版本隔离，修改模组会影响共用此目录的其他版本。"));
            if (isolated != (change.Original.SharedDirectory is null))
                notes.Add(UiText.Get("修改后游戏目录将按隔离设置切换，原目录中的存档和模组不会自动迁移。"));
            InstanceInstallConfirmation = string.Join(Environment.NewLine, notes);
        }
        catch (Exception ex)
        {
            CancelInstanceInstall();
            if (!_lifetime.IsCancellationRequested) ShowToast(ex.Message, isError: true);
        }
    }

    [RelayCommand]
    private void CancelInstanceInstall()
    {
        _pendingModification = null;
        InstanceInstallConfirmation = "";
        OnPropertyChanged(nameof(HasInstanceInstallSelection));
    }

    [RelayCommand]
    private async Task ConfirmInstanceInstallAsync()
    {
        if (!IsLaunchPage || !(IsInstallTab || IsOverviewTab) || _pendingModification is not { } change ||
            change.Original.Id != SelectedInstance?.Id || IsEnqueueingResource || IsOperationBusy ||
            string.IsNullOrWhiteSpace(InstanceInstallConfirmation)) return;
        IsEnqueueingResource = true;
        CancelInstanceInstall();
        try
        {
            await _downloads.EnqueueModificationAsync(change, _lifetime.Token);
            if (SelectedInstance?.Id == change.Original.Id && IsLaunchPage && IsInstallTab)
            {
                ActiveInstanceTab = "overview";
                ResetInstanceInstallLoaders();
            }
            ShowToast(UiText.Text("已加入下载任务：{0}", change.Original.Name));
        }
        catch (Exception ex) when (!_lifetime.IsCancellationRequested) { ShowToast(ex.Message, isError: true); }
        catch (Exception) when (_lifetime.IsCancellationRequested) { }
        finally { IsEnqueueingResource = false; }
    }
}
