using CommunityToolkit.Mvvm.ComponentModel;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Desktop.ViewModels;

/// <summary>
/// Stable mutable row for the download queue ListBox so progress ticks update
/// properties in-place via INotifyPropertyChanged without replacing the visual
/// container (which would otherwise drop button clicks on Pause / Cancel).
/// </summary>
public sealed partial class DownloadTaskRow : ObservableObject
{
    public Guid TaskId { get; }
    internal long? TransferLength { get; private set; }
    internal long Transferred { get; private set; }

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _stage = "";
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private double _speedBytesPerSecond;
    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private bool _isFailed;
    [ObservableProperty] private bool _isCancelled;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _isCancelling;
    [ObservableProperty] private bool _isCommitting;
    [ObservableProperty] private string? _instanceName;
    [ObservableProperty] private bool _supportsPause = true;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _gameVersion;
    [ObservableProperty] private string? _loader;

    [ObservableProperty] private string _transferDetail = "";

    private string DescribeTransfer(DownloadTaskProgress progress)
    {
        static string Bytes(long count) => count switch
        {
            >= 1048576 => $"{count / 1048576d:0.##} MB",
            >= 1024 => $"{count / 1024d:0.##} KB",
            _ => $"{count} B"
        };
        var detail = new List<string>();
        if (IsActive && !IsPaused && TransferLength is > 0 && SpeedBytesPerSecond > 0 && TransferLength > Transferred)
        {
            var seconds = (TransferLength.Value - Transferred) / SpeedBytesPerSecond;
            if (seconds < 8640000) detail.Add($"预计剩余 {TimeSpan.FromSeconds(Math.Ceiling(seconds)):g}");
        }
        if (progress.NetworkBytes > 0) detail.Add("网络 " + Bytes(progress.NetworkBytes));
        if (progress.ReusedBytes > 0) detail.Add("复用 " + Bytes(progress.ReusedBytes));
        return string.Join("  ·  ", detail);
    }

    public bool IsActive => !IsCompleted && !IsFailed && !IsCancelled;
    public bool CanRetry => IsFailed || IsCancelled;
    public bool CanCancel => IsActive && !IsCancelling && !IsCommitting;
    public bool CanTogglePause => CanCancel && SupportsPause;
    public string StageLabel
    {
        get
        {
            var stage = IsPaused ? $"{UiText.Get("已暂停")}（{UiText.Get(Stage)}）" : UiText.Get(Stage);
            return string.IsNullOrEmpty(InstanceName) || Stage.Contains(InstanceName, StringComparison.OrdinalIgnoreCase)
                ? stage : $"{stage}（{InstanceName}）";
        }
    }
    public string PauseButtonLabel => UiText.Get(IsPaused ? "继续" : "暂停");
    public string StatusLabel => UiText.Get(IsPaused ? "已暂停"
        : IsCancelled ? "已取消"
        : IsFailed ? (Stage == "上次未完成" ? "未完成" : "失败")
        : IsCompleted ? "已完成"
        : Stage);
    public string SpeedLabel => IsPaused ? UiText.Get("已暂停") : FormatSpeed(SpeedBytesPerSecond);
    internal static string FormatSpeed(double speed) => speed switch
    {
        >= 1_048_576 => (speed / 1_048_576d).ToString("0.0", UiText.Format) + " MB/s",
        >= 1_024 => (speed / 1_024d).ToString("0.0", UiText.Format) + " KB/s",
        _ => Math.Max(0, speed).ToString("0", UiText.Format) + " B/s"
    };
    public bool HasSpeed => IsActive && (IsPaused || SpeedBytesPerSecond > 0);

    public DownloadTaskRow(DownloadTaskProgress progress)
    {
        TaskId = progress.TaskId;
        Apply(progress);
    }

    public void Apply(DownloadTaskProgress progress)
    {
        var active = IsActive;
        var canCancel = CanCancel;
        var retry = CanRetry;
        var toggle = CanTogglePause;
        var paused = IsPaused;
        var hasSpeed = HasSpeed;
        var speed = SpeedBytesPerSecond;
        var stage = Stage;
        var instance = InstanceName;
        TransferLength = progress.IsStageProgress ? null : progress.TotalBytes;
        Transferred = progress.CompletedBytes;
        Title = progress.Title;
        Stage = progress.Stage;
        InstanceName = progress.InstanceName;
        IsCancelling = progress.IsCancelling;
        IsCommitting = progress.IsCommitting;
        ProgressPercent = progress.ProgressPercent;
        SpeedBytesPerSecond = progress.SpeedBytesPerSecond;
        IsCompleted = progress.IsCompleted;
        IsFailed = progress.IsFailed;
        IsCancelled = progress.IsCancelled;
        IsPaused = progress.IsPaused;
        SupportsPause = progress.SupportsPause;
        ErrorMessage = progress.ErrorMessage;
        GameVersion = progress.GameVersion;
        Loader = progress.Loader;
        TransferDetail = DescribeTransfer(progress);

        if (active != IsActive) OnPropertyChanged(nameof(IsActive));
        if (hasSpeed != HasSpeed) OnPropertyChanged(nameof(HasSpeed));
        if (canCancel != CanCancel) OnPropertyChanged(nameof(CanCancel));
        if (retry != CanRetry) OnPropertyChanged(nameof(CanRetry));
        if (toggle != CanTogglePause) OnPropertyChanged(nameof(CanTogglePause));
        if (paused != IsPaused) OnPropertyChanged(nameof(PauseButtonLabel));
        if (paused != IsPaused || speed != SpeedBytesPerSecond) OnPropertyChanged(nameof(SpeedLabel));
        if (paused != IsPaused || stage != Stage || active != IsActive || instance != InstanceName)
        {
            OnPropertyChanged(nameof(StageLabel));
            OnPropertyChanged(nameof(StatusLabel));
        }
    }

    internal void RefreshLabels()
    {
        OnPropertyChanged(nameof(StageLabel));
        OnPropertyChanged(nameof(PauseButtonLabel));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(SpeedLabel));
    }
}
