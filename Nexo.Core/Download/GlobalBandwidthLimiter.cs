using System.Diagnostics;

namespace Nexo.Core.Download;

/// <summary>
/// Shares one byte-rate budget across all resource downloads owned by a download center.
/// Reservations use a monotonic clock, so simultaneous tasks cannot each consume the
/// configured full rate independently.
/// </summary>
public sealed class GlobalBandwidthLimiter
{
    private readonly object _sync = new();
    private long _nextAvailableTimestamp;

    public async ValueTask WaitAsync(int bytes, int limitKbps, CancellationToken cancellationToken)
    {
        if (bytes <= 0 || limitKbps <= 0) return;

        var delay = ReserveDelay(bytes, limitKbps, Stopwatch.GetTimestamp());
        if (delay <= TimeSpan.Zero) return;
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }

    internal TimeSpan ReserveDelay(int bytes, int limitKbps, long now)
    {
        if (bytes <= 0 || limitKbps <= 0) return TimeSpan.Zero;

        long delayTicks;
        lock (_sync)
        {
            var start = Math.Max(now, _nextAvailableTimestamp);
            var bytesPerSecond = limitKbps * 1024d;
            var durationTicks = Math.Max(1L, (long)Math.Ceiling(bytes / bytesPerSecond * Stopwatch.Frequency));
            _nextAvailableTimestamp = start + durationTicks;
            delayTicks = start - now;
        }

        return TimeSpan.FromSeconds(delayTicks / (double)Stopwatch.Frequency);
    }
}
