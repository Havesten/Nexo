using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Storage;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly Dictionary<Guid, GameLogBuffer> _sessionLogs = [];
    private readonly Queue<GameLogEntry> _pendingLogLines = new(512);
    private int _limitRevision;
    public ObservableCollection<GameLogSession> LogSessions { get; } = [];
    [ObservableProperty] private GameLogSession? _selectedLogSession;
    [ObservableProperty] private bool _autoScrollGameLog = true;
    [ObservableProperty] private int _gameLogLimitTick = 13;
    public string GameLogLimitLabel => GameLogBuffer.Limit(GameLogLimitTick) == int.MaxValue
        ? UiText.Get("不限") : GameLogBuffer.Limit(GameLogLimitTick).ToString();
    public string GameLogCounters => CurrentLog?.Counters ?? "";
    private GameLogBuffer? CurrentLog => SelectedLogSession is { } session
        ? _sessionLogs.GetValueOrDefault(session.SessionId) : null;
    public bool CanStopLogGame => CurrentLog is { Finished: false } log && log.Session.ProcessId > 0
        && !_stoppingSessions.Contains(log.Session.SessionId);
    public bool CanExportGameThreads => CanStopLogGame && SelectedLogSession?.CanCaptureThreads == true;
    public bool CanRemoveLog => CurrentLog is { Finished: true };

    private void StartGameLogWatcher()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var line in _instances.WatchGameLogEntriesAsync(_lifetime.Token).ConfigureAwait(false))
                    QueueGameLog(line);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        });
    }

    internal void QueueGameLog(GameLogEntry line)
    {
        lock (_pendingLogLines)
        {
            var schedule = _pendingLogLines.Count == 0;
            if (_pendingLogLines.Count >= 4096) _pendingLogLines.Dequeue();
            _pendingLogLines.Enqueue(line);
            if (schedule) _ = FlushGameLogsAsync();
        }
    }

    private async Task FlushGameLogsAsync()
    {
        await Task.Delay(85).ConfigureAwait(false);
        WpfUiHelper.Post(FlushGameLogs, DispatcherPriority.Background);
    }

    private void FlushGameLogs()
    {
        GameLogEntry[] batch;
        lock (_pendingLogLines)
        {
            if (_pendingLogLines.Count == 0) return;
            batch = _pendingLogLines.ToArray();
            _pendingLogLines.Clear();
        }
        var modified = new HashSet<GameLogBuffer>();
        GameLogSession? select = null;
        foreach (var line in batch)
        {
            var session = line.Session;
            if (!_sessionLogs.TryGetValue(session.SessionId, out var buffer))
            {
                _sessionLogs.Add(session.SessionId, buffer = new GameLogBuffer(session));
                LogSessions.Insert(0, session);
                if (SelectedInstance?.Id == session.InstanceId || select is null && SelectedLogSession is null && SelectedInstance is null)
                    select = session;
            }
            buffer.Append(line.Text);
            buffer.Finished |= line.Finished;
            modified.Add(buffer);
        }
        foreach (var log in modified) log.Trim(GameLogBuffer.Limit(GameLogLimitTick));
        if (select is not null) SelectedLogSession = select;
        // Retain a small history, never evict a running or selected session.
        while (LogSessions.Count > 12 && LogSessions.LastOrDefault(x => x != SelectedLogSession
                   && _sessionLogs[x.SessionId].Finished) is { } expired)
        {
            LogSessions.Remove(expired);
            _sessionLogs.Remove(expired.SessionId);
        }
        if (CurrentLog is { } current && modified.Contains(current))
        {
            if (select is null && IsGameLogPanelOpen && IsLaunchPage && IsOverviewTab) RebuildFilteredGameLogs();
            if (current.Finished) NotifyLogOperations();
        }
    }

    private void MarkGameLogFinished(Guid id)
    {
        if (!_sessionLogs.TryGetValue(id, out var log)) return;
        log.Finished = true;
        if (log == CurrentLog) NotifyLogOperations();
    }

    private void SelectInstanceLog(Guid? instanceId) =>
        SelectedLogSession = LogSessions.FirstOrDefault(x => x.InstanceId == instanceId);

    partial void OnIsGameLogPanelOpenChanged(bool value)
    {
        if (value)
        {
            if (SelectedLogSession is null) SelectInstanceLog(SelectedInstance?.Id);
            RebuildFilteredGameLogs();
        }
        else LiveGameLogs = Array.Empty<string>();
    }

    partial void OnSelectedLogSessionChanged(GameLogSession? value)
    {
        NotifyLogOperations();
        if (IsGameLogPanelOpen) RebuildFilteredGameLogs();
    }

    private void NotifyLogOperations()
    {
        OnPropertyChanged(nameof(CanStopLogGame));
        OnPropertyChanged(nameof(CanExportGameThreads));
        OnPropertyChanged(nameof(CanRemoveLog));
    }

    private void RebuildFilteredGameLogs()
    {
        LiveGameLogs = CurrentLog?.View(GameLogFilter) ?? Array.Empty<string>();
        OnPropertyChanged(nameof(GameLogCounters));
    }

    partial void OnGameLogLimitTickChanged(int value)
    {
        var limit = GameLogBuffer.Limit(value);
        foreach (var log in _sessionLogs.Values) log.Trim(limit);
        OnPropertyChanged(nameof(GameLogLimitLabel));
        if (IsGameLogPanelOpen) RebuildFilteredGameLogs();
        var revision = ++_limitRevision;
        if (!_syncingSettings)
        {
            _logLimitDirty = true;
            _ = SaveGameLogLimitAsync(revision);
        }
    }

    private bool _logLimitDirty;
    private async Task SaveGameLogLimitAsync(int revision)
    {
        try
        {
            await Task.Delay(250, _lifetime.Token);
            if (revision != _limitRevision) return;
            var limit = GameLogLimitTick;
            GlobalSettings = await _settings.UpdateAsync(s => s with { MaxGameLog = limit }, _lifetime.Token);
            if (revision == _limitRevision) _logLimitDirty = false;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast($"保存日志行数失败：{ex.Message}", true); }
    }

    [RelayCommand]
    private void CopyGameLogs()
    {
        FlushGameLogs();
        if (CurrentLog?.View("all") is not { Count: > 0 } lines)
        {
            ShowToast("暂无可复制的游戏日志。");
            return;
        }
        try
        {
            System.Windows.Clipboard.SetText(string.Join(Environment.NewLine, lines));
            ShowToast($"已复制 {lines.Count} 行游戏日志到剪贴板");
        }
        catch (Exception ex) { ShowToast($"复制日志失败：{ex.Message}", true); }
    }

    [RelayCommand]
    private void ClearGameLogs()
    {
        FlushGameLogs();
        CurrentLog?.Trim(0);
        RebuildFilteredGameLogs();
    }

    [RelayCommand]
    private void RemoveGameLog()
    {
        if (CurrentLog is not { Finished: true } log) return;
        _sessionLogs.Remove(log.Session.SessionId);
        LogSessions.Remove(log.Session);
        SelectedLogSession = LogSessions.FirstOrDefault(x => x.InstanceId == SelectedInstance?.Id)
            ?? LogSessions.FirstOrDefault();
    }

    [RelayCommand]
    private async Task StopLogGameAsync()
    {
        if (!CanStopLogGame || SelectedLogSession is not { } session) return;
        if (_launchCts is { } launch && !_gameSessions.ContainsValue(session.SessionId))
        {
            await launch.CancelAsync();
            return;
        }
        await StopSessionAsync(session.SessionId);
    }

    private async Task StopSessionAsync(Guid sid)
    {
        if (!_stoppingSessions.Add(sid)) return;
        UpdateLaunchButton();
        NotifyLogOperations();
        try { await _instances.StopAsync(sid); }
        catch (Exception ex) { ShowToast($"无法中止游戏：{ex.Message}", true); }
        finally
        {
            _stoppingSessions.Remove(sid);
            UpdateLaunchButton();
            NotifyLogOperations();
        }
    }

    [RelayCommand]
    private Task ExportGameLogsAsync() => ExportLogSessionAsync(false);

    [RelayCommand]
    private Task ExportGameThreadsAsync() => ExportLogSessionAsync(true);

    private async Task ExportLogSessionAsync(bool threads)
    {
        FlushGameLogs();
        if (CurrentLog is not { } log || log.View("all").Count == 0)
        {
            ShowToast("暂无可导出的游戏日志。");
            return;
        }
        if (threads && !CanExportGameThreads) return;
        try
        {
            var session = log.Session;
            var root = NexoPaths.LogsDirectory;
            Directory.CreateDirectory(root);
            var name = string.Concat(session.Name.Split(Path.GetInvalidFileNameChars()));
            if (name.Length > 80) name = name[..80];
            var suffix = threads ? "threads.txt" : "game.log";
            var path = Path.Combine(root, $"{name}-{session.ProcessId}-{DateTime.Now:yyyyMMdd-HHmmssfff}-{suffix}");
            if (threads)
            {
                var report = await _instances.CaptureGameThreadsAsync(session.SessionId, _lifetime.Token);
                await File.WriteAllTextAsync(path, report, _lifetime.Token);
            }
            else await File.WriteAllLinesAsync(path, log.View("all").ToArray(), _lifetime.Token);
            await _content.OpenPathAsync(root);
            ShowToast($"已导出日志：{Path.GetFileName(path)}");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast($"导出日志失败：{ex.Message}", true); }
    }
}
