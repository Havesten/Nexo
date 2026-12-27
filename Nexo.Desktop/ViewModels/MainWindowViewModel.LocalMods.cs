using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Download;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Guid? _modsInstanceId;
    private sealed record ModChange(Guid Instance, ModEntry[] Files, ModEntry[] Affected, bool Delete);
    private ModChange? _pendingModDeletion;
    [ObservableProperty] private bool _canDisableAffected;
    [ObservableProperty] private bool _canDeleteAffected;
    [ObservableProperty] private string _modChangeLabel = "";
    [ObservableProperty] private bool _showModDeleteConfirm;
    [ObservableProperty] private string _deleteModPrompt = "";

    private static ModEntry PreserveLocalModInfo(ModEntry entry, ModEntry old) => entry with
    {
        CurrentSha1 = old.CurrentSha1, ProjectId = old.ProjectId, ProjectSource = old.ProjectSource,
        ProjectVersion = old.ProjectVersion, ProjectPublishedAt = old.ProjectPublishedAt,
        AvailableUpdateVersion = old.AvailableUpdateVersion, UpdateSha1 = old.UpdateSha1,
        UpdateSize = old.UpdateSize, UpdateFingerprint = old.UpdateFingerprint, UpdateFileName = old.UpdateFileName,
        UpdateDownloadUrl = old.UpdateDownloadUrl
    };

    [RelayCommand]
    private Task EnableSelectedModsBatchAsync() => ChangeModsAsync(_selectedModsBatch, true);
    [RelayCommand]
    private Task DisableSelectedModsBatchAsync() => ChangeModsAsync(_selectedModsBatch, false);
    [RelayCommand]
    private Task ToggleModEnabledAsync(ModEntry? mod) => mod is null ? Task.CompletedTask : ChangeModsAsync([mod], !mod.IsEnabled);
    [RelayCommand]
    private Task EnableAllModsAsync() => ChangeModsAsync(_allMods, true);
    [RelayCommand]
    private Task DisableAllModsAsync() => ChangeModsAsync(_allMods, false);

    private async Task ChangeModsAsync(IEnumerable<ModEntry> items, bool enabled)
    {
        if (SelectedInstance is not { } instance) return;
        var targets = items.Where(m => m.IsEnabled != enabled).ToArray();
        if (targets.Length == 0) return;
        CancelModDelete();
        if (!enabled && AskModChange(instance.Id, targets, false)) return;
        await ApplyModChangesAsync(instance.Id, targets.Select(m => (m, enabled ? "enable" : "disable")));
    }

    private async Task ApplyModChangesAsync(Guid id, IEnumerable<(ModEntry Mod, string Action)> changes)
    {
        if (_changingMods) return;
        if (HasTrial) { ShowToast("请先结束模组排查。", true); return; }
        _changingMods = true;
        var completed = 0;
        var ct = _lifetime.Token;
        try
        {
            var tasks = changes.ToArray();
            await Task.Run(async () =>
            {
                foreach (var (mod, action) in tasks)
                {
                    ct.ThrowIfCancellationRequested();
                    var file = new System.IO.FileInfo(mod.FilePath);
                    if (!file.Exists || file.Length != mod.SizeBytes || file.LastWriteTimeUtc != mod.ModifiedUtc)
                        throw new System.IO.IOException($"「{mod.FileName}」已改变，请刷新后重试。");
                }
                foreach (var (mod, action) in tasks)
                {
                    ct.ThrowIfCancellationRequested();
                    if (action == "delete") await _content.DeleteModAsync(id, mod.FilePath, ct);
                    else await _content.SetModEnabledAsync(id, mod.FilePath, action == "enable", ct);
                    completed++;
                }
            }, ct);
            var verb = tasks.Select(t => t.Action).Distinct().Count() > 1 ? "处理" :
                tasks[0].Action switch { "enable" => "启用", "delete" => "移入回收站", _ => "禁用" };
            ShowToast($"已{verb} {completed} 个模组");
        }
        catch (OperationCanceledException) { ShowToast($"已取消，完成 {completed} 项"); }
        catch (Exception ex) { ShowToast($"已处理 {completed} 项，{ex.Message}", true); }
        finally
        {
            _changingMods = false;
            await RefreshAfterModActionAsync(id);
        }
    }

    private bool _changingMods;
    private async Task RefreshAfterModActionAsync(Guid id)
    {
        if (SelectedInstance?.Id != id || ActiveInstanceTab != "mods" || _lifetime.IsCancellationRequested) return;
        await LoadSelectedInstanceDetailsAsync();
    }

    [RelayCommand]
    private void DeleteSelectedModsBatch() => AskDeleteMods(_selectedModsBatch);
    [RelayCommand]
    private void DeleteMod(ModEntry? mod)
    {
        if (mod is not null) AskDeleteMods([mod]);
    }

    private void AskDeleteMods(IEnumerable<ModEntry> items)
    {
        if (SelectedInstance is not { } instance) return;
        var targets = items.ToArray();
        if (targets.Length == 0) return;
        AskModChange(instance.Id, targets, true);
    }

    private bool AskModChange(Guid instance, ModEntry[] targets, bool delete)
    {
        var affected = ModDependencyIndex.Affected(_allMods, targets);
        if (!delete && affected.Length == 0) return false;
        _pendingModDeletion = new(instance, targets, affected, delete);
        var selected = targets.Length == 1 ? $"「{targets[0].FileName}」" : $"所选的 {targets.Length} 个模组";
        CanDisableAffected = affected.Length > 0;
        CanDeleteAffected = delete && CanDisableAffected;
        ModChangeLabel = !CanDisableAffected ? "确认删除" : delete ? "仅删除所选" : "仅禁用所选";
        DeleteModPrompt = delete ? $"将{selected}移入回收站？" : $"禁用{selected}？";
        if (CanDisableAffected)
            DeleteModPrompt += $" 以下 {affected.Length} 个模组会失去前置：{string.Join("、", affected.Take(6).Select(m => m.DisplayName))}{(affected.Length > 6 ? " 等" : "")}。";
        ShowModDeleteConfirm = true;
        return true;
    }

    [RelayCommand]
    private void CancelModDelete()
    {
        _pendingModDeletion = null;
        ShowModDeleteConfirm = CanDisableAffected = CanDeleteAffected = false;
    }

    [RelayCommand] private Task ConfirmModDeleteAsync() => ConfirmModChangeAsync(null);
    [RelayCommand] private Task DisableAffectedModsAsync() => ConfirmModChangeAsync("disable");
    [RelayCommand] private Task DeleteAffectedModsAsync() => ConfirmModChangeAsync("delete");

    private async Task ConfirmModChangeAsync(string? cascade)
    {
        if (_pendingModDeletion is not { } request || request.Instance != SelectedInstance?.Id ||
            (cascade == "delete" && !request.Delete)) return;
        CancelModDelete();
        var changes = request.Files.Select(m => (m, request.Delete ? "delete" : "disable"));
        if (cascade is not null) changes = changes.Concat(request.Affected.Select(m => (m, cascade)));
        await ApplyModChangesAsync(request.Instance, changes);
    }
    [RelayCommand]
    private async Task UpdateSelectedModsBatchAsync()
    {
        if (SelectedInstance is not { } instance) return;
        var targets = _selectedModsBatch.Where(x => x.HasUpdate).ToArray();
        if (targets.Length == 0) return;
        if (BeginCancellableOperation("正在更新所选模组…", 0) is not { } cts) return;
        try
        {
            var progress = new Progress<Core.Contracts.Common.OperationProgress>(p =>
            {
                if (cts != _operationCts || cts.IsCancellationRequested) return;
                OperationStage = p.Message ?? p.Stage;
                OperationPercent = (p.Ratio ?? 0) * 100;
            });
            var count = await _content.UpdateBatchAsync(instance.Id, targets, progress, cts.Token);
            ShowToast($"已更新 {count} 个模组");
        }
        catch (OperationCanceledException) { ShowToast("已取消更新"); }
        catch (Exception ex) { ShowToast(ex.Message, true); }
        finally
        {
            EndCancellableOperation(cts);
            await RefreshAfterModActionAsync(instance.Id);
        }
    }

    [RelayCommand]
    private async Task FavoriteSelectedModsAsync() => await ProcessSelectedModsAsync(share: false);

    [RelayCommand]
    private async Task ShareSelectedModsAsync() => await ProcessSelectedModsAsync(share: true);

    private async Task ProcessSelectedModsAsync(bool share)
    {
        if (SelectedInstance is not { } instance || _selectedModsBatch.Count == 0) return;
        var mods = _selectedModsBatch.ToArray();
        if (BeginCancellableOperation("正在识别所选项目…", 10) is not { } cts) return;
        try
        {
            if (mods.Any(m => string.IsNullOrEmpty(m.ProjectId)))
            {
                var paths = mods.Select(m => m.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var inspected = await _content.CheckModUpdatesAsync(instance.Id, cts.Token);
                if (instance.Id != SelectedInstance?.Id || ActiveInstanceTab != "mods") return;
                mods = [.. inspected.Where(m => paths.Contains(m.FilePath))];
                _lastModRead = default;
                _allMods = [.. inspected];
                ApplyModFilter();
            }
            var ids = mods.Where(m => !string.IsNullOrWhiteSpace(m.ProjectId) && m.ProjectSource is not null)
                .Select(m => new ResourceProjectLink(m.ProjectSource!, "mod", m.ProjectId!)).Distinct().ToArray();
            await ShareOrFavoriteLocalProjectsAsync(ids, mods.Length, share, cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowToast(ex.Message, true); }
        finally { EndCancellableOperation(cts); }
    }

    private async Task ShareOrFavoriteLocalProjectsAsync(ResourceProjectLink[] projects, int total, bool share, CancellationToken ct)
    {
        if (projects.Length == 0) { ShowToast("未识别到可用的社区项目，请检查网络和文件来源。", true); return; }
        if (share)
        {
            System.Windows.Clipboard.SetText(System.Text.Json.JsonSerializer.Serialize(projects.Select(x => x.IdOrSlug).Distinct()));
            var skipped = total > projects.Length ? $"，跳过 {total - projects.Length} 项" : "";
            ShowToast($"已复制 {projects.Length} 个项目的分享码{skipped}");
            return;
        }
        if (CurrentFavoriteFolder is null) await RefreshFavoriteFoldersAsync(ct);
        if (CurrentFavoriteFolder is not { } folder) return;
        var items = await _downloads.ResolveProjectsAsync(projects, ct);
        if (items.IsEmpty) { ShowToast("未能获取项目详情，请稍后重试。", true); return; }
        var added = await _downloads.ChangeFavoritesAsync(folder.Id, items, true, ct);
        await RefreshFavoriteFoldersAsync(ct);
        var rest = total > items.Length ? $"，跳过 {total - items.Length} 项" : "";
        ShowToast($"已向「{folder.Name}」添加 {added} 项收藏{rest}");
    }
}
