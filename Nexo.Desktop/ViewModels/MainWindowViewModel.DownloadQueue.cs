using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal bool NeedsDownloadPrompt => _downloads is Core.Download.DownloadCenterService { HasTransfers:true };
    internal async Task<bool> ConfirmDownloadExitAsync()
    {
        if (_downloads is not Core.Download.DownloadCenterService service || !service.HasTransfers) return true;
        if (await RequestLaunchDecisionAsync("仍有下载任务，退出后可在下载管理中继续。","退出",false,_lifetime.Token)==LaunchDecision.Cancel) return false;
        try { await service.StopForExitAsync(); }
        catch (System.IO.IOException ex) { ShowToast(ex.Message, true); return false; }
        return true;
    }
    internal async Task RecoverDownloadsAsync()
    {
        if (_downloads is not Core.Download.DownloadCenterService service) return;
        if (await Task.Run(service.RecoverTransfers)>0) ShowToast("有未完成的任务，可在下载管理中重试。");
    }
    private readonly Dictionary<Guid, DownloadTaskRow> _queueRows = [];
    private readonly Dictionary<Guid, DownloadTaskProgress> _downloadEvents = [];
    private DispatcherTimer? _downloadUiTimer;
    internal bool IsDownloadTimerRunning => _downloadUiTimer?.IsEnabled == true;
    private bool _downloadRefreshPending;
    private long _nextQueueSample;
    private Guid? _lastFinishedTask;
    private DownloadTaskProgress? _pendingGameSelection;
    private bool _refreshPendingContent, _refreshWorker;
    private readonly HashSet<Guid> _retrying = [];
    [ObservableProperty] private string _queueOverallLabel = UiText.Get("空闲");

    // One refresh per burst of completed files. Keep draining if another file
    // completes during an async scan, without racing multiple scans on the same root.
    private void ScheduleContentRefresh(DownloadTaskProgress? game, bool refresh)
    {
        if (game != null) _pendingGameSelection = game;
        _refreshPendingContent |= refresh;
        if (_refreshWorker) return;
        _refreshWorker = true;
        _ = RunPageTaskAsync(async () =>
        {
            try
            {
                while (!_lifetime.IsCancellationRequested && (_pendingGameSelection != null || _refreshPendingContent))
                {
                    if (_pendingGameSelection == null) await Task.Delay(350, _lifetime.Token);
                    var selection = _pendingGameSelection;
                    var details = _refreshPendingContent;
                    _pendingGameSelection = null;
                    _refreshPendingContent = false;
                    if (selection != null) await RefreshInstancesAndSelectGameVersionAsync(selection);
                    else await RescanInstancesAsync(_lifetime.Token);
                    if (details) await LoadSelectedInstanceDetailsAsync();
                }
            }
            finally { _refreshWorker = false; }
        });
    }
    [ObservableProperty] private string _downloadQueueSpeed = "0 B/s";
    [ObservableProperty] private int _remainingDownloadFiles;
    [ObservableProperty] private int _downloadConnections;

    // Keep progress updates out of the input queue. A range download may publish
    // thousands of events while a user is clicking a button in the same row.
    internal void StartDownloadQueueWatcher()
    {
        if (_downloadUiTimer is not null) return;
        var timer = _downloadUiTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(85)
        };
        timer.Tick += (_, _) => DrainDownloadEvents();
        var ct = _lifetime.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var item in _downloads.WatchQueueAsync(ct).ConfigureAwait(false))
                {
                    if (ct.IsCancellationRequested) return;
                    lock (_downloadEvents)
                    {
                        _downloadEvents[item.TaskId] = item;
                        if (_downloadRefreshPending) continue;
                        _downloadRefreshPending = true;
                    }
                    WpfUiHelper.Post(() =>
                    {
                        if (ct.IsCancellationRequested) return;
                        timer.Start();
                        DrainDownloadEvents();
                    }, DispatcherPriority.Background);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        });
    }

    private void DrainDownloadEvents()
    {
        if (_lifetime.IsCancellationRequested)
        {
            _downloadUiTimer?.Stop();
            return;
        }
        DownloadTaskProgress[] updates;
        lock (_downloadEvents)
        {
            updates = _downloadEvents.Count == 0 ? [] : _downloadEvents.Values.ToArray();
            _downloadEvents.Clear();
        }
        var changed = false;
        DownloadTaskProgress? completedGame = null;
        DownloadTaskProgress? completed = null;
        var refreshContent = false;
        foreach (var update in updates)
        {
            if (!update.IsActive)
            {
                if (IsGameInstallPageOpen && !string.IsNullOrEmpty(update.GameVersion))
                    ValidateGameInstallInstanceName();
                if (update.IsCompleted && !update.IsSaveOnly)
                {
                    if (update.InstalledInstanceId is not null && !update.IsInstanceEdit) completedGame = update;
                    else refreshContent = true;
                }
            }
            if (_removedDownloadTaskIds.Contains(update.TaskId))
            {
                if (!update.IsActive) _removedDownloadTaskIds.Remove(update.TaskId);
                continue;
            }

            if (_queueRows.TryGetValue(update.TaskId, out var row))
            {
                changed |= row.IsActive != update.IsActive || row.IsPaused != update.IsPaused || row.IsCancelling != update.IsCancelling;
                row.Apply(update);
            }
            else
            {
                _queueRows[update.TaskId] = row = new DownloadTaskRow(update);
                DownloadTasks.Insert(0, row);
                changed = true;
            }
            if (!update.IsActive) _lastFinishedTask = update.TaskId;
            if (update.IsCompleted) completed = update;
        }

        if (changed)
        {
            for (var i = DownloadTasks.Count - 1; i >= 0 && DownloadTasks.Count > 100; i--)
            {
                var old = DownloadTasks[i];
                if (old.IsActive || old.IsFailed) continue;
                _queueRows.Remove(old.TaskId);
                DownloadTasks.RemoveAt(i);
            }
        }
        if (updates.Length > 0) RefreshDownloadSummary(changed);
        else if (Environment.TickCount64 >= _nextQueueSample) SampleTransfers();

        if (completed is not null)
            ShowToast($"{UiText.Get(completed.IsSaveOnly ? "已保存" : "安装完成")}：{completed.Title}");
        if (completedGame is not null || refreshContent) ScheduleContentRefresh(completedGame, refreshContent);

        // A paused reader may still be releasing a transfer slot. Once settled,
        // resume/cancel/new jobs wake us through the channel, without idle polling.
        if (DownloadConnections != 0 || DownloadTasks.Any(t => t.IsActive && !t.IsPaused)) return;
        lock (_downloadEvents)
        {
            if (_downloadEvents.Count != 0) return;
            _downloadRefreshPending = false;
            _downloadUiTimer?.Stop();
        }
    }

    private void SampleTransfers()
    {
        _nextQueueSample = Environment.TickCount64 + 350;
        var sample = HasActiveDownloadTasks ? _downloads.GetQueueSnapshot() : default;
        RemainingDownloadFiles = sample.RemainingFiles;
        DownloadConnections = sample.Connections;
        DownloadQueueSpeed = DownloadTaskRow.FormatSpeed(sample.BytesPerSecond);
    }

    private void RefreshDownloadSummary(bool changed = true)
    {
        if (changed)
        {
            OnPropertyChanged(nameof(HasDownloadTasks));
            OnPropertyChanged(nameof(HasFinishedDownloadTasks));
            OnPropertyChanged(nameof(HasFailedDownloadTasks));
            OnPropertyChanged(nameof(ActiveDownloadTaskCount));
            OnPropertyChanged(nameof(HasActiveDownloadTasks));
        }
        var (count, paused, active, percent, label) = Overall(DownloadTasks);
        DownloadQueuePercent = percent;
        QueueOverallLabel = label;
        var finished = _lastFinishedTask is { } id && _queueRows.TryGetValue(id, out var last)
            ? last : DownloadTasks.FirstOrDefault();
        DownloadQueueSummary = count switch
        {
            > 1 => UiText.Text("{0} 项任务进行中，已暂停 {1} 项", count, paused),
            1 => $"{active!.StageLabel}：{active.Title}",
            _ when finished is not null => $"{finished.StatusLabel}：{finished.Title}",
            _ => UiText.Get("没有正在进行的下载")
        };
        if (changed || Environment.TickCount64 >= _nextQueueSample) SampleTransfers();
    }

    internal static (int Count, int Paused, DownloadTaskRow? Last, double Percent, string Label)
        Overall(IEnumerable<DownloadTaskRow> tasks)
    {
        int count = 0, paused = 0, completed = 0;
        bool incomplete = false, known = true;
        double bytes = 0, total = 0;
        DownloadTaskRow? last = null;
        foreach (var task in tasks)
        {
            if (!task.IsActive)
            {
                if (task.IsCompleted) completed++;
                else incomplete = true;
                continue;
            }
            count++;
            if (task.IsPaused) paused++;
            last = task;
            if (task.TransferLength is not > 0) known = false;
            else
            {
                total += task.TransferLength.Value;
                bytes += Math.Clamp(task.Transferred, 0, task.TransferLength.Value);
            }
        }
        if (count == 0)
        {
            if (incomplete) return (0, 0, null, 0, UiText.Get("未完成"));
            if (completed == 0) return (0, 0, null, 0, UiText.Get("空闲"));
            return (0, 0, null, 100, "100%");
        }
        // Never average arbitrary stage units with bytes or invent a size for an unknown-length response.
        var value = known ? bytes * 100 / total : count == 1 ? last!.ProgressPercent : 0;
        var label = known || count == 1 && last!.ProgressPercent > 0
            ? value.ToString("0.##", UiText.Format) + "%" : "—";
        return (count, paused, last, value, label);
    }

    [RelayCommand]
    private async Task ToggleDownloadTaskPauseAsync(Guid taskId)
    {
        var task = _queueRows.GetValueOrDefault(taskId);
        if (task is null) return;
        if (!task.CanTogglePause)
        {
            ShowToast("该任务当前不支持暂停或继续");
            return;
        }

        try
        {
            var paused = !task.IsPaused;
            if (await _downloads.SetTaskPausedAsync(taskId, paused))
                ShowToast(paused ? "下载任务已暂停" : "下载任务已继续");
            else
                ShowToast("该任务当前无法暂停或继续", isError: true);
        }
        catch (Exception ex)
        {
            ShowToast($"更新任务状态失败：{ex.Message}", isError: true);
        }
    }

    [RelayCommand]
    private async Task CancelDownloadTaskAsync(Guid taskId)
    {
        if (!_queueRows.TryGetValue(taskId, out var row) || !row.CanCancel) return;
        try
        {
            if (await _downloads.CancelTaskAsync(taskId))
                ShowToast("已请求取消下载任务");
            else
                ShowToast("该任务已结束或无法取消", isError: true);
        }
        catch (Exception ex)
        {
            ShowToast($"取消任务失败：{ex.Message}", isError: true);
        }
    }

    [RelayCommand]
    private async Task RetryDownloadTaskAsync(Guid taskId)
    {
        if (_queueRows.TryGetValue(taskId, out var task))
            await RetryDownloadsAsync([task]);
    }

    [RelayCommand]
    private Task RetryFailedDownloadsAsync() =>
        RetryDownloadsAsync(DownloadTasks.Where(t => t.IsFailed).Reverse().ToArray());

    private async Task RetryDownloadsAsync(DownloadTaskRow[] rows)
    {
        var queued = 0;
        string? failure = null;
        foreach (var task in rows)
        {
            var id = task.TaskId;
            if (_lifetime.IsCancellationRequested) return;
            if (!task.CanRetry || !_queueRows.ContainsKey(id) || !_retrying.Add(id)) continue;
            try
            {
                if (await _downloads.RetryTaskAsync(id, _lifetime.Token) is null)
                {
                    failure ??= "请重新选择资源。";
                    continue;
                }
                queued++;
                await RemoveDownloadAsync(task);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
            catch (Exception ex) { failure ??= ex.Message; }
            finally { _retrying.Remove(id); }
        }
        RefreshDownloadSummary();
        if (failure != null) ShowToast(queued == 0 ? failure : $"已重试 {queued} 项，{failure}", true);
        else if (queued > 0) ShowToast($"已重试 {queued} 项");
    }

    private async Task<bool> RemoveDownloadAsync(DownloadTaskRow row)
    {
        if (row.IsCommitting) return false;
        if (row.IsActive) _removedDownloadTaskIds.Add(row.TaskId);
        try
        {
            if (!await _downloads.DeleteTaskAsync(row.TaskId) && row.IsActive)
            {
                _removedDownloadTaskIds.Remove(row.TaskId);
                return false;
            }
            _queueRows.Remove(row.TaskId);
            DownloadTasks.Remove(row);
            return true;
        }
        catch (Exception ex)
        {
            _removedDownloadTaskIds.Remove(row.TaskId);
            ShowToast($"删除任务失败：{ex.Message}", isError: true);
            return false;
        }
    }

    [RelayCommand]
    private async Task DeleteDownloadTaskAsync(Guid taskId)
    {
        if (_queueRows.TryGetValue(taskId, out var row) && await RemoveDownloadAsync(row))
            RefreshDownloadSummary();
    }

    [RelayCommand]
    private async Task ClearFinishedDownloadTasksAsync()
    {
        foreach (var row in DownloadTasks.Where(t => t.IsCompleted).ToArray())
            await RemoveDownloadAsync(row);
        RefreshDownloadSummary();
    }

    private async Task RefreshInstancesAndSelectGameVersionAsync(DownloadTaskProgress task)
    {
        if (!GlobalSettings.Download.AutoSelectInstance || task.InstalledInstanceId is not { } id)
        {
            await RescanInstancesAsync();
            return;
        }
        var instance = await _instances.GetAsync(id);
        if (instance is null) return;
        if (!string.IsNullOrWhiteSpace(GlobalMinecraftDir) && !IsWithinDirectory(GlobalMinecraftDir, instance.Directory))
        {
            ShowToast($"「{instance.Name}」已安装到 {instance.MinecraftRoot(GlobalMinecraftDir)}");
            return;
        }
        await ResetInstanceFiltersAsync();
        if (Instances.FirstOrDefault(x => x.Id == id) is { } installed)
        {
            SelectedInstance = installed;
            ShowToast($"版本「{installed.Name}」已加入版本列表");
        }
    }
}
