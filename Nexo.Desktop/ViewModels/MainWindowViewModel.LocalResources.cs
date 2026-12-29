using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Download;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal Task RefreshShadersAsync() => IsResourcesTab && IsResShader ? LoadResourcesAsync() : Task.CompletedTask;

    private readonly record struct ResourceLocation(Guid Instance, InstanceResourceKind Kind, string? World, string? Schematic = null);
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSchematicParent))]
    private string _schematicFolder = "";
    public bool HasSchematicParent => SchematicFolder.Length != 0;

    [RelayCommand]
    private async Task EnterSchematicFolderAsync(InstanceResourceEntry? row)
    {
        if (row is not { CanEnterFolder: true } || !IsResourcesTab || !IsResSchematic ||
            !Resources.Contains(row) || _resourceLocation != CurrentResourceLocation()) return;
        SchematicFolder = Path.Combine(SchematicFolder, row.Name);
        await LoadResourcesAsync();
    }

    [RelayCommand]
    private async Task LeaveSchematicFolderAsync()
    {
        if (!HasSchematicParent || !IsResourcesTab || !IsResSchematic) return;
        SchematicFolder = Path.GetDirectoryName(SchematicFolder) ?? "";
        await LoadResourcesAsync();
    }
    private ResourceLocation? _resourceLocation;
    private string? _requestedWorld;
    private InstanceResourceEntry[] _selectedLocalFiles = [];
    private (ResourceLocation Location, InstanceResourceEntry[] Files)? _pendingResourceDeletion;

    [ObservableProperty] private int _localResourceFilter;
    [ObservableProperty] private int _localResourceSort;
    [ObservableProperty] private bool _showResourceDeleteConfirm;
    [ObservableProperty] private string _resourceDeletePrompt = "";
    [ObservableProperty] private bool _checkingLocalFiles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowResourceUpdateCheck))]
    private bool _localUpdatesAllowed = true;
    public bool ShowResourceUpdateCheck => LocalUpdatesAllowed && ShowManagedFileActions;

    private void SetLocalUpdatePolicy(Nexo.Core.Contracts.Instances.VersionSetup setup)
    {
        var enabled = !setup.DisableModUpdateCheck;
        if (LocalUpdatesAllowed == enabled) return;
        LocalUpdatesAllowed = enabled;
        // Discard offers from an earlier check. Never show a stale update after the user disables it.
        _modsInstanceId = null;
        _lastModRead = default;
        _allMods = [];
        _modIndex.Clear();
        Mods = [];
        SetSelectedModsBatch([]);
        _allResources = [];
        SetSelectedLocalFiles([]);
        OnPropertyChanged(nameof(HasModUpdates));
        if (!LocalUpdatesAllowed && IsModFilterUpdates) ModFilterMode = "all";
        if (!LocalUpdatesAllowed && LocalResourceFilter == 3) LocalResourceFilter = 0;
    }

    public bool ShowManagedFileActions => IsSaveDatapacksOpen || !IsScreenshotKind;
    public bool LocalFilesHaveState => IsSaveDatapacksOpen || CanToggleResourceActive;
    public bool HasSelectedLocalFiles => _selectedLocalFiles.Length > 0;
    public bool HasSelectedLocalUpdates => _selectedLocalFiles.Any(f => f.HasUpdate);
    public bool HasInactiveDataPacks => IsSaveDatapacksOpen && _selectedLocalFiles.Any(f => !f.IsActive);
    public bool HasActiveDataPacks => IsSaveDatapacksOpen && _selectedLocalFiles.Any(f => f.IsActive);
    public string LocalFileSelectionLabel => UiText.Text("已选 {0} 项", _selectedLocalFiles.Length);
    public string LocalFileCountLabel => UiText.Text("共 {0} 项", _allResources.Count) +
        (_allResources.Any(x => x.HasUpdate) ? UiText.Text("，{0} 项可更新", _allResources.Count(x => x.HasUpdate)) : "");
    public string ResourceEmptyLabel => UiText.Get(_allResources.Count > 0 ? "没有符合筛选条件的文件" :
        CurrentResourceLocation()?.Kind switch
        {
            InstanceResourceKind.DataPack => "该存档还没有数据包",
            InstanceResourceKind.ShaderPack => "暂无光影，可导入本地文件或前往下载",
            InstanceResourceKind.ResourcePack => "暂无资源包，可导入本地文件或前往下载",
            InstanceResourceKind.Schematic => "暂无投影，可导入 .litematic、.schem、.schematic 或 .nbt 文件",
            _ => "暂无游戏截图"
        });

    private ResourceLocation? CurrentResourceLocation()
    {
        if (SelectedInstance is not { } instance) return null;
        if (IsSavesTab && ActiveDatapackSave is { } world)
            return new(instance.Id, InstanceResourceKind.DataPack, world.DirectoryPath);
        if (IsResourcesTab && Enum.TryParse<InstanceResourceKind>(ActiveResourceKind, out var kind))
            return new(instance.Id, kind, null, kind == InstanceResourceKind.Schematic ? SchematicFolder : null);
        return null;
    }

    public void SetSelectedLocalFiles(IEnumerable<InstanceResourceEntry> files)
    {
        _selectedLocalFiles = [.. files];
        CancelResourceDelete();
        OnPropertyChanged(nameof(HasSelectedLocalFiles));
        OnPropertyChanged(nameof(HasSelectedLocalUpdates));
        OnPropertyChanged(nameof(HasInactiveDataPacks));
        OnPropertyChanged(nameof(HasActiveDataPacks));
        OnPropertyChanged(nameof(LocalFileSelectionLabel));
    }

    internal async Task<InstanceResourceEntry[]> RefreshScreenshotsAsync(Guid version, InstanceResourceEntry? remove, CancellationToken ct)
    {
        if (CurrentResourceLocation() is not { Kind: InstanceResourceKind.Screenshot } location ||
            location.Instance != version || location != _resourceLocation) return [];
        if (remove != null)
        {
            if (remove.Kind != InstanceResourceKind.Screenshot || !_allResources.Contains(remove))
                throw new IOException(UiText.Get("截图已变化，请刷新后重试。"));
            await _content.DeleteResourceAsync(version, remove, ct);
        }
        await LoadResourcesAsync(cancellationToken: ct);
        if (CurrentResourceLocation() != location) return [];
        return [.. Resources.Where(f => f.Kind == InstanceResourceKind.Screenshot && f.FilePath != remove?.FilePath)];
    }

    private void CancelResourceView()
    {
        _resourceCts?.Cancel();
        _resourceSeq++;
        _resourceLocation = null;
        IsLoadingResources = CheckingLocalFiles = false;
        _allResources = [];
        Resources = [];
        SetSelectedLocalFiles([]);
        OnPropertyChanged(nameof(SelectedSaveDatapacks));
    }

    private async Task<bool> LoadResourcesAsync(bool checkUpdates = false, CancellationToken cancellationToken = default)
    {
        UpdateLocalWatch();
        if (CurrentResourceLocation() is not { } location) return false;
        if (_resourceLocation != location)
        {
            CancelResourceView();
            _resourceLocation = location;
            ResourceSearchKeyword = "";
            LocalResourceFilter = LocalResourceSort = 0;
            OnPropertyChanged(nameof(LocalFilesHaveState));
            OnPropertyChanged(nameof(ShowManagedFileActions));
            OnPropertyChanged(nameof(ShowResourceUpdateCheck));
        }
        else if (CheckingLocalFiles && !checkUpdates) return false;

        _resourceCts?.Cancel();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        _resourceCts = source;
        var ct = source.Token;
        var seq = ++_resourceSeq;
        IsLoadingResources = true;
        CheckingLocalFiles = checkUpdates;
        NotifyLocalFileState();
        try
        {
            var options = await _setups.GetAsync(location.Instance, ct);
            if (seq != _resourceSeq || ct.IsCancellationRequested || location != CurrentResourceLocation()) return false;
            SetLocalUpdatePolicy(options);
            var rows = checkUpdates
                ? await _content.CheckResourceUpdatesAsync(location.Instance, location.Kind, location.World, ct, location.Schematic)
                : location.World is { } save
                    ? await _content.GetDatapackResourcesAsync(location.Instance, save, ct)
                    : await _content.GetResourcesAsync(location.Instance, location.Kind, ct, location.Schematic);
            if (seq != _resourceSeq || ct.IsCancellationRequested || location != CurrentResourceLocation()) return false;
            if (!checkUpdates && _allResources.Count > 0)
            {
                var previous = _allResources.Where(x => x.Update is not null)
                    .ToDictionary(x => x.FilePath, StringComparer.OrdinalIgnoreCase);
                if (previous.Count > 0)
                    rows = [.. rows.Select(x => previous.TryGetValue(x.FilePath, out var old)
                        && old.ModifiedAt == x.ModifiedAt && old.SizeBytes == x.SizeBytes
                        ? x with { Update = old.Update } : x)];
                if (rows.SequenceEqual(_allResources)) return true;
            }
            _allResources = [.. rows];
            ApplyResourceFilter();
            ResourceListLoaded?.Invoke();
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) { if (seq == _resourceSeq) ShowToast($"读取资源失败，{ex.Message}", true); return false; }
        finally
        {
            if (ReferenceEquals(_resourceCts, source)) _resourceCts = null;
            if (seq == _resourceSeq)
            {
                CheckingLocalFiles = IsLoadingResources = false;
                NotifyLocalFileState();
            }
        }
    }

    private void NotifyLocalFileState()
    {
        OnPropertyChanged(nameof(HasNoResources));
        OnPropertyChanged(nameof(HasNoSelectedSaveDatapacks));
        OnPropertyChanged(nameof(LocalFileCountLabel));
        OnPropertyChanged(nameof(ResourceEmptyLabel));
    }

    partial void OnLocalResourceFilterChanged(int value) => ApplyResourceFilter();
    partial void OnLocalResourceSortChanged(int value) => ApplyResourceFilter();

    private void ApplyResourceFilter()
    {
        IEnumerable<InstanceResourceEntry> rows = LocalResourceFilter switch
        {
            1 => _allResources.Where(f => f.IsActive),
            2 => _allResources.Where(f => !f.IsActive),
            3 => _allResources.Where(f => f.HasUpdate),
            4 => _allResources.Where(f => f.HasIssue),
            _ => _allResources
        };
        var query = ResourceSearchKeyword.Trim();
        if (query.Length > 0)
            rows = rows.Where(r => r.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
        rows = LocalResourceSort switch
        {
            1 => rows.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            2 => rows.OrderByDescending(x => x.ModifiedAt),
            3 => rows.OrderByDescending(x => x.SizeBytes),
            _ => rows
        };
        if (IsResSchematic && IsResourcesTab) rows = rows.OrderByDescending(f => f.CanEnterFolder);
        var next = rows.ToArray();
        if (!Resources.SequenceEqual(next))
        {
            SetSelectedLocalFiles([]);
            Resources = next;
            OnPropertyChanged(nameof(SelectedSaveDatapacks));
        }
        NotifyLocalFileState();
    }

    [RelayCommand]
    private void DownloadActiveDatapack()
    {
        if (ActiveDatapackSave is not { } world) return;
        _requestedWorld = world.DirectoryPath;
        SelectedDatapackWorld = world;
        var same = IsDlDataPack;
        OpenDownloadCategory("DataPack");
        if (same) _ = RefreshDownloadDatapackWorldsAsync();
    }

    public async Task ImportActiveDatapacksAsync(IEnumerable<string> paths)
    {
        if (CurrentResourceLocation() is not { World: { } world } location) return;
        try
        {
            var count = await _content.ImportDatapacksAsync(location.Instance, world, paths, _lifetime.Token);
            if (location == CurrentResourceLocation()) await LoadSelectedInstanceDetailsAsync();
            ShowToast($"已为「{Path.GetFileName(world)}」导入 {count} 个数据包");
        }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    [RelayCommand]
    private async Task CheckLocalResourceUpdatesAsync()
    {
        if (!ShowResourceUpdateCheck || CheckingLocalFiles || CurrentResourceLocation() is not { } location) return;
        if (BeginCancellableOperation("正在检查资源更新…", 10) is not { } cts) return;
        try
        {
            if (!await LoadResourcesAsync(true, cts.Token)) return;
            if (!cts.IsCancellationRequested && location == CurrentResourceLocation())
            {
                var recognized = _allResources.Count(x => x.Update?.ProjectId is not null);
                ShowToast($"已识别 {recognized} 个项目，{_allResources.Count(x => x.HasUpdate)} 项可更新");
            }
        }
        finally { EndCancellableOperation(cts); }
    }

    [RelayCommand]
    private async Task CollectLocalResourcesAsync(string action)
    {
        if (CurrentResourceLocation() is not { } location || !HasSelectedLocalFiles || CheckingLocalFiles) return;
        var paths = _selectedLocalFiles.Select(x => x.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (BeginCancellableOperation("正在识别所选资源…", 10) is not { } cts) return;
        try
        {
            if (_selectedLocalFiles.Any(f => f.Update?.ProjectId is null) && !await LoadResourcesAsync(true, cts.Token)) return;
            if (location != CurrentResourceLocation() || cts.IsCancellationRequested) return;
            var category = location.Kind switch
            {
                InstanceResourceKind.ResourcePack => "resourcepack", InstanceResourceKind.ShaderPack => "shader",
                InstanceResourceKind.DataPack => "datapack", _ => "schematic"
            };
            var ids = _allResources.Where(f => paths.Contains(f.FilePath)).Select(f => f.Update)
                .Where(m => m?.ProjectSource is not null && !string.IsNullOrWhiteSpace(m.ProjectId))
                .Select(m => new ResourceProjectLink(m!.ProjectSource!, category, m.ProjectId!)).Distinct().ToArray();
            await ShareOrFavoriteLocalProjectsAsync(ids, paths.Count, action == "share", cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowToast(ex.Message, true); }
        finally { EndCancellableOperation(cts); }
    }

    [RelayCommand]
    private Task ToggleResourceActiveAsync(InstanceResourceEntry? res) =>
        res is null ? Task.CompletedTask : ChangeResourcesAsync([res], res.IsActive ? "disable" : "enable");

    [RelayCommand]
    private Task ChangeSelectedLocalFilesAsync(string action) => ChangeResourcesAsync(_selectedLocalFiles, action);

    [RelayCommand]
    private void DeleteResource(InstanceResourceEntry? res)
    {
        var files = res is null ? _selectedLocalFiles : [res];
        if (CurrentResourceLocation() is not { } location || files.Length == 0) return;
        _pendingResourceDeletion = (location, files);
        ResourceDeletePrompt = files.Length == 1 ? $"将「{files[0].Name}」移入回收站？" : $"将所选的 {files.Length} 个文件或目录移入回收站？";
        ShowResourceDeleteConfirm = true;
    }

    [RelayCommand]
    private void CancelResourceDelete()
    {
        _pendingResourceDeletion = null;
        ShowResourceDeleteConfirm = false;
    }

    [RelayCommand]
    private async Task ConfirmResourceDeleteAsync()
    {
        var request = _pendingResourceDeletion;
        CancelResourceDelete();
        if (request is { } pending && pending.Location == CurrentResourceLocation())
            await ChangeResourcesAsync(pending.Files, "delete");
    }

    private async Task ChangeResourcesAsync(InstanceResourceEntry[] files, string action)
    {
        if (CurrentResourceLocation() is not { } location || location != _resourceLocation) return;
        var items = files.Where(f => f.Kind == location.Kind && action switch
        {
            "update" => f.HasUpdate, "enable" => !f.IsActive, "disable" => f.IsActive, "delete" => true, _ => false
        }).ToArray();
        if (items.Length == 0) return;
        var cts = action == "update" ? BeginCancellableOperation("正在更新资源…", 0) : null;
        if (action == "update" && cts is null) return;
        var ct = cts?.Token ?? _lifetime.Token;
        var count = 0;
        try
        {
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                if (location != CurrentResourceLocation()) break;
                if (action == "update")
                {
                    OperationStage = $"正在更新 {item.Name}（{count + 1}/{items.Length}）";
                    await _content.UpdateResourceAsync(location.Instance, item, ct);
                    OperationPercent = (count + 1) * 100d / items.Length;
                }
                else if (location.Kind == InstanceResourceKind.DataPack)
                {
                    if (action == "delete") await _content.DeleteDatapackAsync(location.Instance, item.FilePath, ct);
                    else await _content.SetDatapackEnabledAsync(location.Instance, item.FilePath, action == "enable", ct);
                }
                else if (action == "delete") await _content.DeleteResourceAsync(location.Instance, item, ct);
                else await _content.SetResourceActiveAsync(location.Instance, item, action == "enable", ct);
                count++;
            }
            var verb = action switch { "update" => "更新", "enable" => "启用", "disable" => "禁用", _ => "删除" };
            ShowToast($"已{verb} {count} 项");
        }
        catch (OperationCanceledException) { ShowToast($"已取消，完成 {count} 项"); }
        catch (Exception ex) { ShowToast($"已完成 {count} 项，{ex.Message}", true); }
        finally
        {
            if (cts is not null) EndCancellableOperation(cts);
            if (location == CurrentResourceLocation() && !_lifetime.IsCancellationRequested)
            {
                if (location.World is not null && action == "delete") await LoadSelectedInstanceDetailsAsync();
                else await LoadResourcesAsync();
            }
        }
    }

    public async Task ExportLocalResourceListAsync(string file, bool mods = false)
    {
        if (SelectedInstance is null || string.IsNullOrWhiteSpace(file)) return;
        var ext = Path.GetExtension(file);
        var csv = ext.Equals(".csv", StringComparison.OrdinalIgnoreCase);
        if (!csv && !ext.Equals(".txt", StringComparison.OrdinalIgnoreCase))
        {
            ShowToast("请选择 .txt 或 .csv 文件。", true);
            return;
        }
        var rows = mods ? _allMods.ToArray() : [];
        var resources = mods ? [] : _allResources.ToArray();
        var data = !mods && IsSaveDatapacksOpen;
        var ct = _lifetime.Token;
        var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await Task.Run(async () =>
            {
                await using var writer = new StreamWriter(tmp, false, new System.Text.UTF8Encoding(true));
                if (csv) await writer.WriteLineAsync(data
                    ? "文件名,数据包名称,数据包版本,此版本更新时间,工程 ID,文件大小（字节）,文件路径"
                    : "文件名,资源名称,资源版本,此版本更新时间,Mod ID,对应平台工程 ID,文件大小（字节）,文件路径,内嵌模组");
                foreach (var mod in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    var nested = mod.EmbeddedMods;
                    if (csv)
                    {
                        await writer.WriteLineAsync(ResourceCsv(mod.FileName, mod.DisplayName, mod.Version,
                            mod.ProjectPublishedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), mod.Id,
                            mod.ProjectId, mod.SizeBytes.ToString(), mod.FilePath, string.Join(";", nested.Select(m => m.Name))));
                    }
                    else
                    {
                        await writer.WriteLineAsync(mod.FileName);
                        foreach (var child in nested)
                            await writer.WriteLineAsync($"{new string('\t', child.Depth)}└ {child.Name} ({child.Version})");
                    }
                }
                foreach (var row in resources)
                {
                    ct.ThrowIfCancellationRequested();
                    var date = row.Update?.ProjectPublishedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                    var name = Path.GetFileName(row.FilePath);
                    var display = Path.GetFileNameWithoutExtension(row.Name);
                    var line = !csv ? name : data
                        ? ResourceCsv(name, display, row.Update?.ProjectVersion, date, row.Update?.ProjectId, row.SizeBytes.ToString(), row.FilePath)
                        : ResourceCsv(name, display, row.Update?.ProjectVersion, date, "", row.Update?.ProjectId, row.SizeBytes.ToString(), row.FilePath, "");
                    await writer.WriteLineAsync(line);
                }
            }, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(tmp, file, true);
            ShowToast($"已导出 {rows.Length + resources.Length} 项至「{Path.GetFileName(file)}」");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowToast($"导出清单失败，{ex.Message}", true); }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
    }

    internal static string ResourceCsv(params string?[] values) => string.Join(",", values.Select(value =>
    {
        var text = value ?? "";
        if (text.AsSpan().TrimStart() is ['=' or '+' or '-' or '@', ..]) text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }));
}
