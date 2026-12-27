using Nexo.Core.Minecraft;

namespace Nexo.Core.Download;

/// <summary>
/// A queue item can fan out into parallel library and pack-file downloads.
/// Flow its controls with the async call chain, never store them on the singleton client.
/// </summary>
internal sealed class InstallTransferScope : IDisposable
{
    private static readonly AsyncLocal<InstallTransferScope?> Slot = new();
    private readonly InstallTransferScope? _previous;
    internal static InstallTransferScope? Current => Slot.Value;
    internal Func<CancellationToken, Task> WaitIfPaused { get; }
    internal GlobalBandwidthLimiter Limiter { get; }
    internal int LimitKbps { get; }
    internal Action<long>? BytesReceived { get; set; }
    internal TransferMetrics? Metrics { get; init; }
    internal Func<CancellationToken, Task>? BeforeCommit { get; init; }
    internal static TransferMetrics.FileBatch? TrackFiles(int count) => Current?.Metrics?.BeginFiles(count);

    internal InstallTransferScope(Func<CancellationToken, Task> waitIfPaused, GlobalBandwidthLimiter limiter, int limitKbps)
    {
        WaitIfPaused = waitIfPaused;
        Limiter = limiter;
        LimitKbps = limitKbps;
        _previous = Current;
        Slot.Value = this;
    }

    internal static Task WaitAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Current?.WaitIfPaused(ct) ?? Task.CompletedTask;
    }

    // Only the final publish step of a queued install crosses this boundary.
    // Individual libraries and the temporary archive remain cancellable.
    internal static Task BeginCommitAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Current?.BeforeCommit?.Invoke(ct) ?? WaitAsync(ct);
    }

    internal static async Task CopyResponseAsync(Stream source, Stream destination, CancellationToken ct, Action<long>? onBytes = null)
    {
        var scope = Current;
        await using var controlled = new TaskControlledHttpHandler.TaskControlledReadStream(source, ct,
            scope?.WaitIfPaused, onBytes is null ? scope?.BytesReceived : bytes =>
            {
                scope?.BytesReceived?.Invoke(bytes);
                onBytes(bytes);
            }, scope?.Limiter, scope?.LimitKbps ?? 0);
        await controlled.CopyToAsync(destination, ct).ConfigureAwait(false);
    }

    public void Dispose() => Slot.Value = _previous;
}
