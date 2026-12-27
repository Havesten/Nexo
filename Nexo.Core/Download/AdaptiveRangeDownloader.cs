using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Download;

/// <summary>
/// Clean-room adaptive segmented HTTP Range downloader matching PCL's strategy:
/// >= 4 MiB files probe Range support, split into 8 MiB segments across up to 8
/// concurrent HTTP/1.1 workers with 15s per-read stall detection, midpoint splitting
/// on slow/failed segments, cooperative pause/resume, and global bandwidth throttling.
/// Transparently falls back to false when Range is unsupported so caller streams sequentially.
/// </summary>
internal static class AdaptiveRangeDownloader
{
    public const long MinSegmentedBytes = 4L * 1024 * 1024;
    private const long SegmentBytes = 8L * 1024 * 1024;
    private const int MaxWorkers = 8;
    private const int MaxTotalSegments = 2048;
    private static readonly TimeSpan SegmentReadTimeout = TimeSpan.FromSeconds(15);

    private sealed class Segment(long start, long end)
    {
        public long Start { get; set; } = start;
        public long End { get; } = end;
        public int Retries { get; set; }
        public long Remaining => End - Start + 1;
    }

    public static async Task<bool> TryDownloadAsync(
        HttpClient client,
        Uri uri,
        string tempFilePath,
        long knownTotalBytes,
        Func<CancellationToken, Task> waitIfPaused,
        GlobalBandwidthLimiter bandwidthLimiter,
        int bandwidthLimitKbps,
        Action<long, long, double> onProgress,
        CancellationToken ct, int maxConnections = MaxWorkers, int httpMode = 0, bool customAddress = false,
        SemaphoreSlim? connections = null, long maxProbedBytes = 0, VerifiedSegments? resume = null)
    {
        // Callers without a manifest size may opt into a bounded Content-Range probe.
        // Never allocate space based on server metadata alone.
        var probeLength = knownTotalBytes == 0 && maxProbedBytes >= MinSegmentedBytes;
        if ((!probeLength && knownTotalBytes < MinSegmentedBytes) || maxConnections < 2)
            return false;

        // Probe Range support with bytes=0-0
        long totalSize = knownTotalBytes;
        try
        {
            using var probeSlot = await TransferSlot.AcquireAsync(connections, waitIfPaused, ct).ConfigureAwait(false);
            using var probeReq = new HttpRequestMessage(HttpMethod.Get, uri);
            probeReq.Options.Set(TransferSlot.RequestKey, probeSlot);
            DownloadNetworkPolicy.ApplyHttpVersion(probeReq, httpMode, smallOrBatch: false);
            if (customAddress) probeReq.Options.Set(DownloadNetworkPolicy.DirectAddress, true);
            probeReq.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
            probeReq.Headers.Range = new RangeHeaderValue(0, 0);
            probeReq.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(10));
            using var probeResp = await client.SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
            if (probeResp.StatusCode != HttpStatusCode.PartialContent)
                return false;
            var cr = probeResp.Content.Headers.ContentRange;
            if (cr is null || cr.Length is not > 0 || cr.From != 0 || cr.To != 0
                || !cr.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase))
                return false;
            totalSize = cr.Length.Value;
            if ((probeLength ? totalSize > maxProbedBytes : totalSize != knownTotalBytes) ||
                totalSize < MinSegmentedBytes || totalSize > MaxTotalSegments * SegmentBytes)
                return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }

        // Fill the connection budget for size-probed runtime archives, including
        // releases smaller than a full set of eight 8 MiB game segments.
        var initialSize = probeLength
            ? Math.Clamp((totalSize + Math.Min(maxConnections, MaxWorkers) - 1) / Math.Min(maxConnections, MaxWorkers),
                1024 * 1024L, SegmentBytes) : SegmentBytes;
        await using var fileStream = new FileStream(
            tempFilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite, 4096, FileOptions.Asynchronous);
        fileStream.SetLength(totalSize);
        var fileHandle = fileStream.SafeFileHandle;
        var queue = new ConcurrentQueue<Segment>();
        long restored=0;
        var segCount = 0;
        for (long pos = 0; pos < totalSize; pos += initialSize)
        {
            var end = Math.Min(totalSize - 1, pos + initialSize - 1);
            if (resume != null && await resume.RestoreAsync(fileStream,pos,(int)(end-pos+1),ct).ConfigureAwait(false))
            {
                restored+=end-pos+1;
                continue;
            }
            queue.Enqueue(new Segment(pos, end));
            segCount++;
        }

        var metrics = InstallTransferScope.Current?.Metrics;
        var workerCount = Math.Min(Math.Clamp(maxConnections, 1, MaxWorkers), Math.Max(1, segCount));
        if (restored > 0)
        {
            metrics?.Reuse(restored);
            onProgress(restored, totalSize, 0);
        }
        if (restored==totalSize) return true;
        await fileStream.FlushAsync(ct).ConfigureAwait(false);
        long downloaded = restored;
        long lastReported = 0;
        long lastReportMs = 0;
        var sw = Stopwatch.StartNew();
        var activeSegments = segCount;
        using var available = new SemaphoreSlim(segCount);
        using var abortCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? fatalError = null;
        var rangeBroken = false;

        async Task WorkerAsync()
        {
            var buf = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                while (!abortCts.IsCancellationRequested)
                {
                    await available.WaitAsync(abortCts.Token).ConfigureAwait(false);
                    if (!queue.TryDequeue(out var seg)) break;

                    try
                    {
                        using var slot = await TransferSlot.AcquireAsync(connections, waitIfPaused, abortCts.Token).ConfigureAwait(false);
                        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                        req.Options.Set(TransferSlot.RequestKey, slot);
                        DownloadNetworkPolicy.ApplyHttpVersion(req, httpMode, smallOrBatch: false);
                        if (customAddress) req.Options.Set(DownloadNetworkPolicy.DirectAddress, true);
                        req.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
                        req.Headers.Range = new RangeHeaderValue(seg.Start, seg.End);
                        req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");

                        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(abortCts.Token);
                        headerCts.CancelAfter(TimeSpan.FromSeconds(15));
                        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
                        var range = resp.Content.Headers.ContentRange;
                        if (resp.StatusCode != HttpStatusCode.PartialContent || range is null
                            || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
                            || range.From != seg.Start || range.To != seg.End || range.Length != totalSize
                            || resp.Content.Headers.ContentLength is { } bytes && bytes != seg.Remaining)
                        {
                            rangeBroken = true;
                            abortCts.Cancel();
                            return;
                        }

                        await using var src = await resp.Content.ReadAsStreamAsync(abortCts.Token).ConfigureAwait(false);
                        using var sidecar = resume != null && seg.Retries == 0 && seg.Start % initialSize == 0 &&
                            (seg.End == totalSize - 1 || (seg.End + 1) % initialSize == 0)
                            ? resume.Begin(seg.Start, seg.Remaining) : null;
                        while (seg.Start <= seg.End)
                        {
                            var toRead = (int)Math.Min(buf.Length, seg.Remaining);
                            int n;
                            if (src is TaskControlledHttpHandler.TaskControlledReadStream controlled)
                            {
                                // Only an actual network read may stall. Pausing and rate limiting happen outside this timeout.
                                n = await controlled.ReadWithTimeoutAsync(buf.AsMemory(0, toRead), SegmentReadTimeout, abortCts.Token)
                                    .ConfigureAwait(false);
                            }
                            else
                            {
                                await slot.WaitAsync(abortCts.Token).ConfigureAwait(false);
                                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(abortCts.Token);
                                readCts.CancelAfter(SegmentReadTimeout);
                                n = await src.ReadAsync(buf.AsMemory(0, toRead), readCts.Token).ConfigureAwait(false);
                                metrics?.Received(n);
                            }
                            if (n == 0)
                                throw new IOException("Segment stream ended prematurely.");

                            await RandomAccess.WriteAsync(fileHandle, buf.AsMemory(0, n), seg.Start, abortCts.Token).ConfigureAwait(false);
                            if (sidecar != null) await sidecar.WriteAsync(buf.AsMemory(0, n), abortCts.Token).ConfigureAwait(false);
                            seg.Start += n;
                            var nowDone = Interlocked.Add(ref downloaded, n);
                            await bandwidthLimiter.WaitAsync(n, bandwidthLimitKbps, abortCts.Token).ConfigureAwait(false);

                            var elapsedMs = sw.ElapsedMilliseconds;
                            if (nowDone - Interlocked.Read(ref lastReported) >= 256 * 1024
                                || elapsedMs - Interlocked.Read(ref lastReportMs) >= 200
                                || nowDone >= totalSize)
                            {
                                Interlocked.Exchange(ref lastReported, nowDone);
                                Interlocked.Exchange(ref lastReportMs, elapsedMs);
                                var speed = sw.Elapsed.TotalSeconds > 0.05 ? (nowDone-restored) / sw.Elapsed.TotalSeconds : 0;
                                onProgress(nowDone, totalSize, speed);
                            }
                        }

                        if (sidecar != null) await sidecar.CompleteAsync(abortCts.Token).ConfigureAwait(false);
                        if (Interlocked.Decrement(ref activeSegments) == 0) available.Release(workerCount);
                    }
                    catch (OperationCanceledException) when (abortCts.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (seg.Retries < 2)
                        {
                            seg.Retries++;
                            // Bisect remaining >= 2 MiB to speed up recovery on flaky mirror nodes
                            if (seg.Remaining >= 2L * 1024 * 1024 && Volatile.Read(ref segCount) < MaxTotalSegments)
                            {
                                var mid = seg.Start + (seg.Remaining / 2) - 1;
                                var second = new Segment(mid + 1, seg.End) { Retries = seg.Retries };
                                var first = new Segment(seg.Start, mid) { Retries = seg.Retries };
                                Interlocked.Increment(ref segCount);
                                Interlocked.Increment(ref activeSegments);
                                queue.Enqueue(first);
                                queue.Enqueue(second);
                                available.Release(2);
                            }
                            else
                            {
                                queue.Enqueue(seg);
                                available.Release();
                            }
                            await Task.Delay(Random.Shared.Next(250, 800), abortCts.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            fatalError = ex;
                            abortCts.Cancel();
                            return;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (abortCts.IsCancellationRequested) { }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        var workers = Enumerable.Range(0, workerCount).Select(_ => WorkerAsync()).ToArray();
        await Task.WhenAll(workers).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        if (rangeBroken)
            return false;
        if (fatalError is not null || Volatile.Read(ref downloaded) != totalSize)
            throw new IOException($"分段下载未完整完成 ({Volatile.Read(ref downloaded)}/{totalSize})。", fatalError);

        return true;
    }
}
