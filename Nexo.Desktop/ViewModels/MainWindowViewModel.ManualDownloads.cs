using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _manualRequest;
    private bool _updatingManualGames;
    private IReadOnlyList<ManualDownloadItem> _manualCatalogue = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowManualGamePicker), nameof(ManualIsMinecraft))]
    private string _manualComponent = "Vanilla";
    [ObservableProperty] private string? _manualGameVersion;
    [ObservableProperty] private string _manualKeyword = "";
    [ObservableProperty] private IReadOnlyList<string> _manualGameVersions = [];
    [ObservableProperty] private IReadOnlyList<ManualDownloadItem> _manualItems = [];
    [ObservableProperty] private string _manualStatus = "";
    public bool IsManualDownloadSection => DownloadCenterSection == "manual";
    public bool ManualIsMinecraft => ManualComponent == "Vanilla";
    public bool ShowManualGamePicker => ManualComponent is not ("Vanilla" or "Fabric" or "LegacyFabric");
    public bool HasManualStatus => ManualStatus.Length > 0;
    partial void OnManualStatusChanged(string value) => OnPropertyChanged(nameof(HasManualStatus));

    partial void OnManualComponentChanged(string value)
    {
        ManualKeyword = "";
        if (IsManualDownloadSection) _ = LoadManualCatalogueAsync();
    }

    partial void OnManualGameVersionChanged(string? value)
    {
        if (!_updatingManualGames && value is not null && IsManualDownloadSection && ShowManualGamePicker)
            _ = LoadManualCatalogueAsync();
    }

    partial void OnManualKeywordChanged(string value)
    {
        if (_manualRequest is null) FilterManualItems();
    }

    private void FilterManualItems()
    {
        var term = ManualKeyword.Trim();
        ManualItems = term.Length == 0 ? _manualCatalogue : _manualCatalogue.Where(item =>
            item.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
            || item.FileName.Contains(term, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => VersionMatchRank(item.Version, term)).ToArray();
        ManualStatus = ManualItems.Count > 0 ? "" : term.Length > 0 ? "没有找到匹配的版本。" : "暂无适用的安装器，请更换游戏版本或刷新列表。";
    }

    [RelayCommand]
    private Task RefreshManualDownloadsAsync() => LoadManualCatalogueAsync(true);

    private async Task LoadManualCatalogueAsync(bool refresh = false)
    {
        _manualRequest?.Cancel();
        using var owner = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        _manualRequest = owner;
        var ct = owner.Token;
        var type = Enum.Parse<LoaderType>(ManualComponent);
        _manualCatalogue = [];
        ManualItems = [];
        ManualStatus = "正在获取版本列表…";
        try
        {
            var manifest = refresh ? await _downloads.RefreshGameVersionsAsync(ct)
                : await _downloads.GetGameVersionsAsync(includeSnapshots: true, ct);
            ct.ThrowIfCancellationRequested();
            if (type == LoaderType.Vanilla)
            {
                _manualCatalogue = manifest.Select(v => new ManualDownloadItem(type, v.Id, v.Id, $"Minecraft {v.Id}",
                    GameVersionClassifier.IsAprilFools(v) ? "愚人节版" : GameVersionClassifier.IsOldVersion(v) ? "远古版"
                        : v.Type == "release" ? "正式版" : "快照版", v.Id + ".jar", v.ManifestUrl, v.Sha1)).ToArray();
            }
            else
            {
                var games = manifest.Where(v => v.Type == "release" && (type switch
                {
                    LoaderType.NeoForge => MinecraftVersionHelper.IsAtLeast(v.Id, "1.20.1", false),
                    LoaderType.Cleanroom => v.Id == "1.12.2",
                    LoaderType.LiteLoader => MinecraftVersionHelper.IsLiteLoaderSupportedRange(v.Id),
                    LoaderType.Forge => MinecraftVersionHelper.IsAtLeast(v.Id, "1.5.2", false),
                    _ => true
                })).Select(v => v.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var previous = ManualGameVersion;
                _updatingManualGames = true;
                try
                {
                    ManualGameVersions = games;
                    ManualGameVersion = games.FirstOrDefault(x => x == previous)
                        ?? games.FirstOrDefault(x => x == SelectedInstance?.GameVersion) ?? games.FirstOrDefault();
                }
                finally { _updatingManualGames = false; }
                if (ManualGameVersion is not null || !ShowManualGamePicker)
                {
                    var items = await _content.GetManualInstallersAsync(type, ManualGameVersion ?? "all", refresh, ct);
                    ct.ThrowIfCancellationRequested();
                    _manualCatalogue = items;
                }
            }
            FilterManualItems();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (_manualRequest == owner) ManualStatus = "加载超时，请刷新重试。";
        }
        catch (Exception ex)
        {
            if (_manualRequest == owner) ManualStatus = $"获取版本列表失败，{ex.Message}";
        }
        finally { if (_manualRequest == owner) _manualRequest = null; }
    }

    internal async Task SaveManualDownloadAsync(ManualDownloadItem item, string destination)
    {
        try
        {
            await _downloads.EnqueueManualDownloadAsync(item, destination, _lifetime.Token);
            DownloadCenterSection = "queue";
        }
        catch (Exception ex) { ShowToast($"无法添加下载任务，{ex.Message}", isError: true); }
    }
}
