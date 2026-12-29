using System.Diagnostics;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Launcher;
using Nexo.Core.Minecraft;
using Nexo.Core.Diagnostics;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    [ObservableProperty] private IReadOnlyList<LogEntry> _recentLogs = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHistoricalLogs))]
    private IReadOnlyList<LauncherLogFile> _launcherLogs = [];
    [ObservableProperty] private bool _confirmingLogCleanup;
    private LauncherLogFile[] _logsToClear = [];
    [ObservableProperty] private string _performanceSummary = "";
    [ObservableProperty] private string _launchComparison = "";
    [ObservableProperty] private string[] _historyLabels = [];
    [ObservableProperty] private int _historyIndex = -1;
    private InstanceService.LaunchSample[] _history = [];

    partial void OnHistoryIndexChanged(int value) => CompareLaunches(value);

    private void CompareLaunches(int index)
    {
        if (_history.Length == 0) { LaunchComparison = "当前实例暂无启动记录"; return; }
        var latest = _history[0];
        var previous = index >= 0 && index + 1 < _history.Length ? _history[index + 1] : null;
        var rows = new List<string> { $"最近启动 {latest.At:MM-dd HH:mm:ss} · {(latest.Success ? "成功" : "未完成")} · {latest.Total} ms" };
        foreach (var (stage, ms) in latest.Stages.OrderByDescending(p => p.Value))
        {
            var comparison = "";
            if (previous != null && previous.Stages.TryGetValue(stage, out var before))
                comparison = $"   {ms - before:+0;-0;0} ms" + (ms > before * 1.5 && ms - before >= 1000 ? "   明显变慢" : "");
            rows.Add($"{stage}   {ms} ms{comparison}");
        }
        LaunchComparison = string.Join("\n", rows);
    }

    [RelayCommand]
    private async Task InspectPerformanceAsync()
    {
        var game = SelectedInstance;
        var ct = _lifetime.Token;
        try
        {
            var (bytes, history) = await Task.Run(() =>
            {
                var root = Core.Storage.NexoPaths.CacheDirectory;
                long size = 0;
                if (Directory.Exists(root))
                    foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions
                        { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                    {
                        ct.ThrowIfCancellationRequested();
                        size += file.Length;
                    }
                return (size, game == null ? Array.Empty<InstanceService.LaunchSample>() : InstanceService.LaunchHistory(game.Id));
            }, ct);
            if (game?.Id != SelectedInstance?.Id) return;
            using var process = Process.GetCurrentProcess();
            PerformanceSummary = $"启动器首帧 {App.FirstFrameMs} ms · 工作集 {process.WorkingSet64 >> 20} MB · 托管内存 {GC.GetTotalMemory(false) >> 20} MB · 缓存 {bytes >> 20} MB" +
                $"\n下载任务 {DownloadTasks.Count(t => t.IsActive)} · 连接 {DownloadConnections} · 自动备份 {(WorldBackupWork.IsCompleted ? "空闲" : "进行中")} · 线程池待处理 {ThreadPool.PendingWorkItemCount}" +
                $"\n{game?.Name} · 启动记录 {history.Length} 次";
            _history = history;
            HistoryLabels = history.Skip(1).Select(s => $"对比 {s.At:MM-dd HH:mm:ss} · {s.Total} ms{(s.Success ? "" : " · 未完成")}").ToArray();
            HistoryIndex = history.Length > 1 ? 0 : -1;
            CompareLaunches(HistoryIndex);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }

    private int _logRevision;
    private int _reportRevision;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasImportedReport))]
    private string _importedReportName = "";
    public bool HasImportedReport => ImportedReportName.Length > 0;

    private async Task<bool> TryAnalyzeDroppedReportAsync(string file, CancellationToken ct)
    {
        if (Path.GetExtension(file).ToLowerInvariant() is not (".txt" or ".log" or ".zip" or ".rar")) return false;
        var revision = _reportRevision;
        var result = await Task.Run(() => InstanceService.AnalyzeDroppedReportAsync(file, ct), ct);
        if (result is null) return false;
        if (_reportRevision != revision || ct.IsCancellationRequested) return true;
        _reportRevision++;
        ImportedReportName = Path.GetFileName(file);
        LastCrashAnalysis = result;
        ActiveInstanceTab = "overview";
        SelectMainTab("launch");
        IsCrashBannerVisible = true;
        return true;
    }

    [RelayCommand]
    private async Task SaveImportedReportAsync()
    {
        if (!HasImportedReport || LastCrashAnalysis is not { } analysis) return;
        var name = ImportedReportName;
        var picker = new LauncherPicker(PickerMode.Save) { Filter = "Text (*.txt)|*.txt", FileName = "nexo-report.txt" };
        if (await picker.ShowAsync() != true) return;
        try
        {
            var text = string.Join(Environment.NewLine, new[] { name, analysis.Summary, "" }
                .Concat(analysis.Causes).Append("").Concat(analysis.Suggestions).Append("").Concat(analysis.RelatedMods));
            await File.WriteAllTextAsync(picker.FileName, LogText.Sanitize(text), _lifetime.Token);
            ShowToast(UiText.Get("已保存分析结果。"));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }
    public bool HasHistoricalLogs => LauncherLogs.Any(file => !file.IsCurrent);
    public string LogCleanupMessage => UiText.Text("确认清理 {0} 份历史日志？本次启动的日志会保留。", _logsToClear.Length);

    [RelayCommand]
    private async Task RefreshLogsAsync()
    {
        var revision = ++_logRevision;
        try
        {
            var files = await _diag.GetLauncherLogsAsync(_lifetime.Token);
            var recent = await _diag.GetRecentLogsAsync(80, _lifetime.Token);
            if (revision != _logRevision || _lifetime.IsCancellationRequested) return;
            LauncherLogs = files;
            RecentLogs = recent;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (revision == _logRevision && IsSetupLog) ShowToast($"无法读取日志：{ex.Message}", isError: true);
        }
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        try
        {
            var directory = Directory.CreateDirectory(_diag.GetLogsDirectory());
            Process.Start(new ProcessStartInfo { FileName = directory.FullName, UseShellExecute = true });
        }
        catch (Exception ex) { ShowToast($"无法打开日志目录：{ex.Message}", isError: true); }
    }

    [RelayCommand]
    private void OpenLauncherLog(LauncherLogFile? entry)
    {
        if (entry is null || !LauncherLogs.Contains(entry)) return;
        try
        {
            var file = new FileInfo(entry.Path);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                !file.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(file.DirectoryName, _diag.GetLogsDirectory(), StringComparison.OrdinalIgnoreCase))
                throw new IOException("该日志文件已被移动或删除，请刷新列表。");
            Process.Start(new ProcessStartInfo { FileName = file.FullName, UseShellExecute = true });
        }
        catch (Exception ex) { ShowToast($"无法打开日志：{ex.Message}", isError: true); }
    }

    [RelayCommand]
    private void RequestLogCleanup()
    {
        _logsToClear = LauncherLogs.Where(file => !file.IsCurrent).ToArray();
        OnPropertyChanged(nameof(LogCleanupMessage));
        ConfirmingLogCleanup = _logsToClear.Length != 0;
    }

    [RelayCommand]
    private void CancelLogCleanup()
    {
        _logsToClear = [];
        ConfirmingLogCleanup = false;
    }

    [RelayCommand]
    private async Task ConfirmLogCleanupAsync()
    {
        if (!ConfirmingLogCleanup) return;
        var files = _logsToClear;
        CancelLogCleanup();
        try
        {
            var count = await _diag.ClearLauncherLogsAsync(files, _lifetime.Token);
            await RefreshLogsAsync();
            ShowToast(count == files.Length ? $"已清理 {count} 份历史日志。" : $"已清理 {count} 份，跳过已改变或正在使用的日志。");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast($"无法清理历史日志：{ex.Message}", isError: true); }
    }

    private static async Task<string?> ChooseLogArchiveAsync(string title, string name)
    {
        var dialog = new LauncherPicker(PickerMode.Save)
        {
            Title = title, Filter = "ZIP 文件 (*.zip)|*.zip", DefaultExt = ".zip", AddExtension = true,
            FileName = $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}.zip", OverwritePrompt = true,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        return await dialog.ShowAsync() == true ? dialog.FileName : null;
    }

    [RelayCommand]
    private async Task ExportLauncherLogsAsync(string? scope)
    {
        try
        {
            var all = scope == "all";
            var target = await ChooseLogArchiveAsync(all ? "导出全部日志" : "导出本次日志", all ? "nexo-all" : "nexo-current");
            if (target is null) return;
            await _diag.ExportLauncherLogsAsync(target, all, _lifetime.Token);
            ShowToast($"已导出日志 {Path.GetFileName(target)}");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast($"导出日志失败：{ex.Message}", isError: true); }
    }

    [RelayCommand]
    private async Task ExportDiagnosticsAsync()
    {
        try
        {
            var outPath = await ChooseLogArchiveAsync("导出诊断包", "nexo-diagnostics");
            if (outPath is null) return;
            var inst = SelectedInstance;
            string? crashText = null;
            if (!HasImportedReport && LastCrashAnalysis is { } ca)
            {
                var sb = new StringBuilder();
                sb.AppendLine($"Summary: {ca.Summary}");
                if (!ca.Causes.IsDefaultOrEmpty)
                {
                    sb.AppendLine("Causes:");
                    foreach (var c in ca.Causes) sb.AppendLine("  - " + c);
                }
                if (!ca.Suggestions.IsDefaultOrEmpty)
                {
                    sb.AppendLine("Suggestions:");
                    foreach (var s in ca.Suggestions) sb.AppendLine("  - " + s);
                }
                if (!ca.RelatedMods.IsDefaultOrEmpty)
                    sb.AppendLine("RelatedMods: " + string.Join(", ", ca.RelatedMods));
                crashText = sb.ToString();
            }
            var summary = inst is null ? null : $"{inst.Name} ({inst.VersionAndLoadersSummary})";
            await _diag.ExportDiagnosticBundleAsync(outPath, inst?.GameDirectory, summary, crashText, _lifetime.Token);
            ShowToast($"已导出诊断包 {Path.GetFileName(outPath)}");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast($"导出诊断包失败：{ex.Message}", isError: true); }
    }
}
