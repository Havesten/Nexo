using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Core.Download;

// Core files, installer output and transfer readers may all report on different
// workers. Publish one monotonic value and a recent rate, including during long
// transfers where no file has completed yet.
internal sealed class InstallationProgress(DownloadTaskProgress initial, Action<DownloadTaskProgress> publish, int start = 0)
    : IProgress<OperationProgress>
{
    private readonly object _gate = new();
    private long _totalBytes, _windowBytes;
    private long _lastSample = Environment.TickCount64;
    private long _lastEmit = Environment.TickCount64;
    private double _speed;
    private long _completed = start * 1000L;
    private string _stage = initial.Stage;

    public void Report(OperationProgress progress) =>
        Update(progress.Message ?? progress.Stage, start + (100 - start) * (progress.Ratio ?? 0));

    internal static double LoaderPercent(OperationProgress value) => value.Stage switch
    {
        "准备组件" => 85, "安装加载器" => 87,
        _ => Math.Min(96, (value.Ratio ?? 0) * 100)
    };

    internal void Received(long count)
    {
        if (count <= 0) return;
        Interlocked.Add(ref _totalBytes, count);
        Interlocked.Add(ref _windowBytes, count);
        if (Environment.TickCount64 - Volatile.Read(ref _lastEmit) >= 250)
            Update(null, 0);
    }

    internal void Update(string? stage, double percentage)
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            if (stage is null && now - _lastEmit < 250) return;
            var elapsed = now - _lastSample;
            if (elapsed >= 400)
            {
                _speed = Interlocked.Exchange(ref _windowBytes, 0) * 1000d / elapsed;
                _lastSample = now;
            }
            Volatile.Write(ref _lastEmit, now);
            if (stage is not null) _stage = stage;
            _completed = Math.Max(_completed, (long)Math.Round(Math.Clamp(percentage, 0, 99) * 1000));
            var bytes = Volatile.Read(ref _totalBytes);
            var display = bytes < 1048576 || _completed >= 98000 ? _stage : $"{_stage}（已接收 {bytes / 1048576d:0.0} MB）";
            publish(initial with { IsStageProgress = true, Stage = display, CompletedBytes = _completed, TotalBytes = 100000, SpeedBytesPerSecond = _speed });
        }
    }
}
