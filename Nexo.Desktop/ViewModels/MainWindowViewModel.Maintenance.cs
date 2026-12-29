using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasTrial))] private string _trialMessage = "";
    [ObservableProperty] private bool _canReportTrial;
    public bool HasTrial => TrialMessage.Length > 0;
    [ObservableProperty] private int _saveFrequency;
    [ObservableProperty] private int _saveCopies = 5;
    [ObservableProperty] private int _saveLimit = 10;
    [ObservableProperty] private string _backupStatus = "";
    public string BackupUsage => UiText.Text("{0} 份备份 · {1:0.##} MB", SaveBackups.Count, SaveBackups.Sum(b => b.SizeBytes) / 1048576d);

    [RelayCommand]
    private async Task VerifyBackupAsync(SaveBackupEntry backup)
    {
        if (SelectedInstance is not { } game || _content is not InstanceContentService service ||
            BeginCancellableOperation("正在校验备份…", 0) is not { } cts) return;
        try
        {
            await Task.Run(() => service.VerifyBackupAsync(game.Id, backup.FilePath, cts.Token), cts.Token);
            if (SelectedInstance?.Id == game.Id) BackupStatus = $"校验通过 · {backup.Name}";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (SelectedInstance?.Id == game.Id) BackupStatus = $"校验失败 · {backup.Name} · {ex.Message}";
        }
        finally { EndCancellableOperation(cts); }
    }

    [ObservableProperty] private int _snapshotSlot;
    [ObservableProperty] private string _planName = "";
    [ObservableProperty] private string[] _planNames = [];
    [ObservableProperty] private string _lockedList = "";

    private void LoadPlans(GameInstance game)
    {
        var plans = InstanceContentService.ReadPlans(game);
        PlanNames = plans.Groups.Keys.Order().ToArray();
        LockedList = plans.Locked.Count == 0 ? "" : "版本锁定 · " + string.Join("、", plans.Locked.Order());
    }

    [RelayCommand]
    private async Task ModPlanAsync(string action)
    {
        if (SelectedInstance is not { } game || _modsInstanceId != game.Id || _content is not InstanceContentService service) return;
        var name = PlanName?.Trim() ?? "";
        var selected = _selectedModsBatch.ToArray();
        try
        {
            var plans = InstanceContentService.ReadPlans(game);
            if (action is "lock" or "unlock")
            {
                if (selected.Length == 0) { ShowToast("请先选择模组"); return; }
                foreach (var mod in selected)
                    if (action == "lock") plans.Locked.Add(mod.Id); else plans.Locked.Remove(mod.Id);
            }
            else if (name.Length is 0 or > 48) { ShowToast("请输入 1 至 48 个字的分组名称"); return; }
            else if (action == "remove") plans.Groups.Remove(name);
            else if (action is "group" or "save")
            {
                var members = action == "group" ? selected : _allMods.ToArray();
                if (members.Length == 0) { ShowToast("请先选择模组"); return; }
                if (members.GroupBy(m => m.Id).Any(g => g.Count() > 1)) throw new InvalidOperationException("请先处理重复的模组 ID。");
                plans.Groups[name] = members.ToDictionary(m => m.Id, m => m.IsEnabled);
            }
            else
            {
                if (!plans.Groups.TryGetValue(name, out var group)) { ShowToast("请选择已保存的分组或方案"); return; }
                if (IsLaunching || IsGameRunning || HasTrial) { ShowToast("请先退出游戏并结束排查"); return; }
                var states = group.ToDictionary(m => m.Key, m => action == "apply" ? m.Value : action == "enable");
                var changes = _allMods.Where(m => states.TryGetValue(m.Id, out var enabled) && enabled != m.IsEnabled).ToArray();
                if (changes.Length == 0) { ShowToast("没有需要切换的模组"); return; }
                var disable = changes.Where(m => m.IsEnabled).ToArray();
                var affected = ModDependencyIndex.Affected(_allMods, disable).Where(m => !states.TryGetValue(m.Id, out var on) || on).ToArray();
                var note = $"{name} · 启用 {changes.Length - disable.Length} 个，停用 {disable.Length} 个";
                if (affected.Length > 0) note += "\n可能失去前置：" + string.Join("、", affected.Take(6).Select(m => m.DisplayName));
                if (await RequestLaunchDecisionAsync(note, "应用方案", false, _lifetime.Token) == LaunchDecision.Cancel || SelectedInstance?.Id != game.Id) return;
                var count = await Task.Run(() => service.ApplyPlanAsync(game.Id, states, _lifetime.Token));
                await RefreshAfterModActionAsync(game.Id);
                ShowToast($"已切换 {count} 个模组");
                return;
            }
            InstanceContentService.WritePlans(game, plans);
            LoadPlans(game);
            PlanName = action == "remove" ? "" : name;
            ShowToast("已保存");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    private Guid _policyInstance;
    internal Task WorldBackupWork { get; private set; } = Task.CompletedTask;
    private Guid _crashInstance;

    [RelayCommand]
    private void SaveBackupPolicy()
    {
        if (SelectedInstance?.Id != _policyInstance) return;
        try
        {
            var policy = new InstanceContentService.SavePolicy(SaveFrequency, SaveCopies, SaveLimit).Normalize();
            InstanceContentService.WritePolicy(_policyInstance, policy);
            SaveCopies = policy.Keep;
            SaveLimit = policy.GiB;
            ShowToast("已保存");
        }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    [ObservableProperty] private string[] _failedWorlds = [];

    [RelayCommand]
    private async Task RetryBackupAsync(string world)
    {
        if (SelectedInstance is not { } game || !FailedWorlds.Contains(world) || !WorldBackupWork.IsCompleted) return;
        WorldBackupWork = OnCleanExitAsync(game.Id, world);
        await WorldBackupWork;
    }

    private async Task OnCleanExitAsync(Guid id, string? retryWorld = null)
    {
        if (_content is not InstanceContentService content) return;
        try
        {
            var ct = _lifetime.Token;
            var errors = new List<string>();
            var failed = new List<string>();
            var progress = new Progress<string>(s => { if (SelectedInstance?.Id == id) BackupStatus = s; });
            var count = await Task.Run(() => content.BackupChangedWorldsAsync(id, ct, progress, errors, retryWorld, failed), ct);
            if (SelectedInstance?.Id == id)
                FailedWorlds = retryWorld == null ? failed.ToArray() : FailedWorlds.Except([retryWorld]).Concat(failed).ToArray();
            if (ct.IsCancellationRequested || count == 0 && errors.Count == 0) return;
            var status = $"已备份 {count} 个存档";
            if (failed.Count > 0) status += $"，{failed.Count} 个存档失败";
            if (errors.Count > 0) status += " · " + string.Join("、", errors);
            if (SelectedInstance?.Id == id) BackupStatus = status;
            ShowToast(status, errors.Count > 0);
            if (SelectedInstance?.Id == id && IsSavesTab) await LoadSelectedInstanceDetailsAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowToast($"存档备份失败：{ex.Message}", true); }
    }

    private async Task MeasureSavesAsync(WorldSaveEntry[] worlds, int seq, CancellationToken ct)
    {
        var measured = await Task.Run(() => worlds.Select(world => world with
        {
            SizeBytes = InstanceContentService.MeasureWorld(world.DirectoryPath, ct)
        }).ToList(), ct);
        if (seq != _detailSeq || ct.IsCancellationRequested) return;
        _allSaves = measured;
        ApplySaveFilter();
    }

    [RelayCommand]
    private async Task MaintainModsAsync(string action)
    {
        if (SelectedInstance is not { } game || _content is not InstanceContentService content) return;
        if (IsGameRunning || IsLaunching) { ShowToast("请先退出游戏。", true); return; }
        var slot = SnapshotSlot;
        var snapshot = action is "pack" or "save" or "restore" or "undo";
        if (HasTrial && snapshot) { ShowToast("请先结束排查。", true); return; }
        var prompt = action switch
        {
            "pack" => ("回退上次整合包更新涉及的文件、游戏版本和加载器。", "回退整合包"),
            "save" => ("保存模组、常用配置和游戏选项，替换所选位置的快照。", "保存快照"),
            "restore" => ("恢复快照中的模组、配置和游戏选项。额外模组将移至安装备份。", "恢复快照"),
            "undo" => ("回退上次批量更新涉及的模组。", "回退更新"),
            "start" => ("按依赖分组，逐轮停用部分模组。请用测试世界复现问题。", "开始排查"),
            _ => ("", "")
        };
        if (prompt.Item1.Length > 0 &&
            await RequestLaunchDecisionAsync($"{game.Name}\n{prompt.Item1}", prompt.Item2, false, _lifetime.Token) == LaunchDecision.Cancel) return;
        if (SelectedInstance?.Id != game.Id || BeginCancellableOperation("正在处理模组…", 0) is not { } cts) return;
        try
        {
            var ct = cts.Token;
            if (action == "refresh")
            {
                await content.RefreshModIndexAsync(game.Id, ct);
                return;
            }
            var confirmed = new Dictionary<string, InstanceContentService.RollbackConflict>();
            string result;
            while (true)
            {
                try
                {
                    result = await Task.Run(() => snapshot ? content.SnapshotAsync(game.Id, action, ct, slot, confirmed) :
                        content.BisectAsync(game.Id, action, ct), ct);
                    break;
                }
                catch (InstanceContentService.RollbackConflict conflict)
                {
                    if (await RequestLaunchDecisionAsync($"{conflict.Message}\n将当前文件移入安装备份并恢复更新前版本？",
                        "备份并回退", false, ct) == LaunchDecision.Cancel || SelectedInstance?.Id != game.Id) return;
                    confirmed[conflict.Relative] = conflict;
                }
            }
            if (action == "pack") await RefreshInstancesAsync(_lifetime.Token);
            ShowToast(result);
        }
        catch (OperationCanceledException) { ShowToast("已取消"); }
        catch (Exception ex) { ShowToast(ex.Message, true); }
        finally
        {
            EndCancellableOperation(cts);
            await RefreshAfterModActionAsync(game.Id);
        }
    }

    internal static string CrashAction(CrashAnalysis analysis)
    {
        var text = string.Join(" ", analysis.Causes);
        if (text.Contains("内存") || text.Contains("堆空间")) return "调整内存";
        if (text.Contains("Java") || text.Contains("OpenJ9") || text.Contains("JVM")) return "检查 Java";
        if (text.Contains("不完整") || text.Contains("核心文件") || text.Contains("依赖库")) return "补全文件";
        if (!analysis.RelatedMods.IsDefaultOrEmpty || text.Contains("模组") || text.Contains("Mixin")) return "排查模组";
        return "查看日志";
    }

    [RelayCommand]
    private async Task DiagnoseGameAsync()
    {
        if (LastCrashAnalysis is not { } analysis || HasImportedReport) return;
        var id = _crashInstance;
        var action = CrashAction(analysis);
        var note = string.Join("\n", analysis.Suggestions.Take(2));
        if (analysis.RelatedMods.Length > 0) note += "\n相关模组：" + string.Join("、", analysis.RelatedMods.Take(5));
        if (await RequestLaunchDecisionAsync($"{analysis.Summary}\n{note}", action, false, _lifetime.Token) == LaunchDecision.Cancel ||
            id != _crashInstance || LastCrashAnalysis != analysis) return;
        if (action == "查看日志") { ToggleGameLogPanelCommand.Execute(null); return; }
        var game = Instances.FirstOrDefault(g => g.Id == id);
        if (game == null) { ShowToast("请切回发生异常的游戏目录。", true); return; }
        if (_gameSessions.ContainsKey(id) || IsLaunching) { ShowToast("请先退出游戏。", true); return; }
        OpenInstanceManagePage(game);
        if (action == "补全文件") await RepairSelectedInstanceAsync();
        else SelectInstanceTab(action == "排查模组" ? "mods" : "setup");
    }

    internal static double PresetHeap(string key, double ram, double available, int mods, bool x86)
    {
        if (x86) return 1;
        double target = key switch
        {
            "light" => 1.5 + Math.Min(1.5, mods / 100d),
            "fast" => 4 + Math.Min(6, mods / 60d),
            "pack" => 6 + Math.Min(10, mods / 50d),
            _ => 3 + Math.Min(4, mods / 80d)
        };
        return Math.Max(1, Math.Floor(Math.Min(target, Math.Min(ram * .65, available * .8)) * 2) / 2);
    }

    [RelayCommand]
    private async Task ApplyPerformanceAsync(string key)
    {
        if (SelectedInstance is not { } game || !IsVersionSetupTab) return;
        await RefreshMemoryPreviewAsync();
        if (SelectedInstance?.Id != game.Id || !IsVersionSetupTab) return;
        if (key == "custom") { VerMemoryModeIndex = 2; return; }
        var count = _memoryMods is { } cached && cached.Id == game.Id ? cached.Count : game.ModCount;
        var cap = PresetHeap(key, RamTotalGb, _availableMemory / 1073741824d, count, SelectedJavaIs32Bit());
        VerMemoryModeIndex = 2;
        VerMaxMemoryGb = cap;
        VerInitialMemoryGb = 0;
        ShowToast($"最大内存已设为 {cap:0.#} GB");
    }
}
