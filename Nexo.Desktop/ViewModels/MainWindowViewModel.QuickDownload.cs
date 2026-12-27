using System.Collections.Immutable;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;

namespace Nexo.Desktop.ViewModels;

public sealed partial class QuickDownloadTarget(GameInstance instance, ResourceFileVersion file, bool current) : ObservableObject
{
    public GameInstance Instance { get; } = instance;
    public ResourceFileVersion File { get; } = file;
    public string Label { get; } = current ? $"{instance.Name}（当前）" : instance.Name;
    public string Description => $"{File.DisplayName}（Minecraft {Instance.GameVersion}，{File.SizeLabel}）";
    [ObservableProperty] private bool _selected = current;
}

public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _quickRequest;
    private ResourceSearchItem? _quickItem;
    private GameInstance? _quickCurrent;
    private ImmutableArray<ResourceFileVersion> _quickFiles = [];
    [ObservableProperty] private bool _showQuickDownload;
    [ObservableProperty] private string? _quickError;
    [ObservableProperty] private bool _isPreparingQuickDownload;
    [ObservableProperty] private bool _showQuickMethod;
    [ObservableProperty] private bool _showQuickTargets;
    [ObservableProperty] private string _quickTitle = "";
    [ObservableProperty] private IReadOnlyList<QuickDownloadTarget> _quickTargets = [];

    public bool CanSaveResourceFile => !IsLoadingDownloadFiles && !IsEnqueueingResource
        && SelectedResource is not null && SelectedDownloadFile is { DownloadUrl.Length: > 0 };

    [RelayCommand]
    private async Task SaveResourceFileAsync()
    {
        if (!CanSaveResourceFile || SelectedResource is not { } item || SelectedDownloadFile is not { } file) return;
        try
        {
            var name = ResourceDownloadPolicy.FormatName(item, file.FileName, GlobalSettings.Download.FileNameFormat);
            var extension = Path.GetExtension(name);
            var picker = new LauncherPicker(PickerMode.Save)
            {
                Title = $"保存 {item.DisplayTitle}", FileName = name, AddExtension = true, DefaultExt = extension,
                Filter = extension is ".mrpack" or ".jar" or ".zip" ? $"资源文件 (*{extension})|*{extension}" : "所有文件|*.*",
                OverwritePrompt = false
            };
            if (await picker.ShowAsync() != true) return;
            await SaveResourceToPathAsync(item, file, picker.FileName);
        }
        catch (Exception ex) { ShowToast($"保存失败：{ex.Message}", isError: true); }
    }

    internal async Task SaveResourceToPathAsync(ResourceSearchItem item, ResourceFileVersion file, string destination)
    {
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("目标已存在，请选择其他名称。");
        await _downloads.EnqueueResourceSaveAsync(ResourceDownloadPolicy.SelectFile(item, file), destination, _lifetime.Token);
        ShowToast($"已加入下载队列：{Path.GetFileName(destination)}");
    }

    [RelayCommand]
    private async Task QuickDownloadAsync(ResourceSearchItem? item)
    {
        if (item is not { CanQuickDownload: true } || ShowQuickDownload) return;
        _quickItem = item;
        _quickCurrent = SelectedInstance;
        QuickTitle = item.DisplayTitle;
        ShowQuickDownload = true;
        await PrepareQuickDownloadAsync(GlobalSettings.Download.QuickDownloadBehavior);
    }

    [RelayCommand]
    private async Task ChooseQuickMethodAsync(string? method)
    {
        if (IsPreparingQuickDownload || !ShowQuickMethod || !int.TryParse(method, out var kind) || kind is < 1 or > 3) return;
        await PrepareQuickDownloadAsync(kind);
    }

    private async Task PrepareQuickDownloadAsync(int method)
    {
        if (_quickItem is not { } item) return;
        ShowQuickMethod = false;
        IsPreparingQuickDownload = true;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _quickRequest = owner;
        var ct = owner.Token;
        try
        {
            if (_quickFiles.IsDefaultOrEmpty)
            {
                var files = await _downloads.GetFilesAsync(item, ct: ct);
                ct.ThrowIfCancellationRequested();
                _quickFiles = [.. files.Where(f => !string.IsNullOrWhiteSpace(f.DownloadUrl)
                    && ResourceDownloadPolicy.MatchesType(item.Loader, f))];
                if (_quickFiles.IsEmpty) throw new InvalidOperationException("没有可下载的文件。");
            }
            switch (method)
            {
                case 1:
                    if (_quickCurrent is not { } current) throw new InvalidOperationException("请先选择游戏实例。");
                    var compatible = ResourceDownloadPolicy.Latest(item, _quickFiles, current)
                        ?? throw new InvalidOperationException("没有适用于当前实例的文件。");
                    await StartQuickTargetsAsync(item, [new(current, compatible, true)]);
                    break;
                case 2:
                    var instances = await _instances.QueryAsync(new InstanceQuery(MinecraftDirectory: GlobalMinecraftDir), ct);
                    var snapshot = _quickFiles;
                    var currentId = _quickCurrent?.Id;
                    var targets = await Task.Run(() => BuildQuickTargets(item, snapshot, instances, currentId, ct), ct);
                    ct.ThrowIfCancellationRequested();
                    if (targets.Count == 0) throw new InvalidOperationException("没有兼容的游戏实例。");
                    QuickTargets = targets;
                    ShowQuickTargets = true;
                    break;
                case 3:
                    var latest = ResourceDownloadPolicy.Latest(item, _quickFiles)
                        ?? throw new InvalidOperationException("没有可下载的文件。");
                    var dialog = new LauncherPicker(PickerMode.Folder) { Title = "选择下载文件夹" };
                    if (await dialog.ShowAsync() == true)
                    {
                        ct.ThrowIfCancellationRequested();
                        await QuickDownloadToFolderAsync(item, latest, dialog.FolderName);
                    }
                    CancelQuickDownload();
                    break;
                default:
                    ShowQuickMethod = true;
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            CancelQuickDownload();
            ShowToast($"快速下载失败：{ex.Message}", isError: true);
        }
        finally
        {
            if (ReferenceEquals(_quickRequest, owner))
            {
                _quickRequest = null;
                IsPreparingQuickDownload = false;
            }
        }
    }

    internal async Task QuickDownloadToFolderAsync(ResourceSearchItem item, ResourceFileVersion file, string folder)
    {
        if (item.Loader == "world")
        {
            await _downloads.EnqueueWorldDownloadAsync(ResourceDownloadPolicy.SelectFile(item, file), folder, _lifetime.Token);
            ShowToast($"已加入下载队列：{item.DisplayTitle}");
            return;
        }
        var name = ResourceDownloadPolicy.FormatName(item, file.FileName, GlobalSettings.Download.FileNameFormat);
        await SaveResourceToPathAsync(item, file, Path.Combine(folder, name));
    }

    internal static List<QuickDownloadTarget> BuildQuickTargets(ResourceSearchItem item,
        ImmutableArray<ResourceFileVersion> files, IEnumerable<GameInstance> instances, Guid? currentId, CancellationToken ct)
    {
        var results = new List<QuickDownloadTarget>();
        foreach (var target in instances.DistinctBy(i => i.Id).OrderByDescending(i => i.Id == currentId)
            .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (ResourceDownloadPolicy.Latest(item, files, target) is { } file)
                results.Add(new QuickDownloadTarget(target, file, target.Id == currentId));
        }
        return results;
    }

    [RelayCommand]
    private async Task ConfirmQuickDownloadAsync()
    {
        if (_quickItem is not { } item || !ShowQuickTargets || IsPreparingQuickDownload) return;
        try { await StartQuickTargetsAsync(item, QuickTargets.Where(x => x.Selected)); }
        catch (Exception ex) { ShowToast($"快速下载失败：{ex.Message}", isError: true); }
    }

    internal static IEnumerable<QuickDownloadTarget> DistinctQuickTargets(ResourceSearchItem item,
        IEnumerable<QuickDownloadTarget> targets, int fileNameFormat) =>
        targets.DistinctBy(t => Path.GetFullPath(Path.Combine(t.Instance.GameDirectory,
            item.Loader == "world" ? "saves" : ResourceDownloadPolicy.FormatName(item, t.File.FileName, fileNameFormat))),
            StringComparer.OrdinalIgnoreCase);

    private async Task StartQuickTargetsAsync(ResourceSearchItem item, IEnumerable<QuickDownloadTarget> targets)
    {
        var selected = DistinctQuickTargets(item, targets, GlobalSettings.Download.FileNameFormat).ToArray();
        if (selected.Length == 0) { QuickError = UiText.Get("请至少选择一个实例。"); return; }
        _quickRequest = null;
        CancelQuickDownload();
        var entries = selected.Select(target => (ResourceDownloadPolicy.SelectFile(item, target.File,
            ResourceDownloadPolicy.CompatibleLoader(target.Instance)), target.Instance)).ToImmutableArray();
        await _downloads.EnqueueResourcesAsync(entries, _lifetime.Token);
        ShowToast($"已加入下载队列：{item.DisplayTitle}（{selected.Length} 项）");
    }

    [RelayCommand]
    private void CancelQuickDownload()
    {
        var request = _quickRequest;
        _quickRequest = null;
        request?.Cancel();
        ShowQuickDownload = ShowQuickTargets = ShowQuickMethod = IsPreparingQuickDownload = false;
        _quickFiles = [];
        QuickTargets = [];
        _quickItem = null;
        _quickCurrent = null;
        QuickTitle = "";
        QuickError = null;
    }
}
