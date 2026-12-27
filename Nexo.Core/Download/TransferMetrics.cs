namespace Nexo.Core.Download;

/// <summary>One set of counters per queue item, shared by its file workers and range readers.</summary>
internal sealed class TransferMetrics
{
    private int _connections;
    private int _remaining;
    private long _bytes, _reused;
    internal long NetworkBytes => Interlocked.Read(ref _bytes);
    internal long ReusedBytes => Interlocked.Read(ref _reused);
    internal void Reuse(long length) => Interlocked.Add(ref _reused, length);

    private long _lastSampleMs = Environment.TickCount64;
    private long _lastSampleBytes;
    private double _speed;

    internal int Connections => Volatile.Read(ref _connections);
    internal int Remaining => Volatile.Read(ref _remaining);
    internal void Connected() => Interlocked.Increment(ref _connections);
    internal void Disconnected() => Interlocked.Decrement(ref _connections);
    internal void Received(int length) => Interlocked.Add(ref _bytes, length);
    internal FileBatch BeginFiles(int count) => new(this, count);

    // Called under the download control lock. Sampling on a timer also clears stale
    // rates when a server stalls or an installer is busy processing local files.
    internal double Sample(long now, bool paused)
    {
        var elapsed = now - _lastSampleMs;
        if (paused || elapsed >= 350)
        {
            var bytes = Volatile.Read(ref _bytes);
            _speed = paused ? 0 : (bytes - _lastSampleBytes) * 1000d / elapsed;
            _lastSampleBytes = bytes;
            _lastSampleMs = now;
        }
        return _speed;
    }

    internal sealed class FileBatch : IDisposable
    {
        private readonly TransferMetrics _metrics;
        private int _outstanding;

        internal FileBatch(TransferMetrics metrics, int count)
        {
            _metrics = metrics;
            _outstanding = count;
            Interlocked.Add(ref metrics._remaining, count);
        }

        // The owner disposes a batch after all its workers have returned.
        internal void Completed()
        {
            Interlocked.Decrement(ref _outstanding);
            Interlocked.Decrement(ref _metrics._remaining);
        }

        public void Dispose() => Interlocked.Add(ref _metrics._remaining, -Interlocked.Exchange(ref _outstanding, 0));
    }
}
