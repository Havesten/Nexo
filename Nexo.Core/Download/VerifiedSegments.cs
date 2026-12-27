using System.Text.RegularExpressions;
using Nexo.Core.Storage;

namespace Nexo.Core.Download;

// Only range downloads with a pinned final digest can resume. Each complete block is
// independent, so interruption leaves neither a sparse destination nor a trusted bitmap.
internal sealed partial class VerifiedSegments
{
    private readonly string _root;
    private readonly string _prefix;

    internal VerifiedSegments(string sha1, long length)
    {
        if (sha1.Length != 40 || !sha1.All(char.IsAsciiHexDigit)) throw new ArgumentException(nameof(sha1));
        _root = Path.Combine(NexoPaths.CacheDirectory, "ranges");
        _prefix = sha1.ToUpperInvariant() + "-" + length + "-";
        Directory.CreateDirectory(_root);
        if (!LauncherCleanup.SafePath(new DirectoryInfo(_root), NexoPaths.DataRoot))
            throw new IOException("分段缓存目录无效。");
    }
    private string Part(long pos) => Path.Combine(_root, _prefix + pos + ".seg");

    internal async Task<bool> RestoreAsync(FileStream file, long start, int size, CancellationToken ct)
    {
        var path = Part(start);
        if (new FileInfo(path) is not { Exists: true, LinkTarget: null } info || info.Length != size) return false;
        try
        {
            await using var segment = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, true);
            if (segment.Length != size) return false;
            file.Position = start;
            await segment.CopyToAsync(file, ct).ConfigureAwait(false);
            return file.Position == start + size;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static long _newBytes;
    private static int _trimming;

    internal Writer? Begin(long start, long bytes)
    {
        if (start < 0 || bytes is <= 0 or > 8L * 1024 * 1024) return null;
        try { return new Writer(Part(start), bytes); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // Stream each network buffer to the sidecar once, rather than re-reading the
    // entire completed segment from the destination. Cache failures are non-fatal.
    internal sealed class Writer : IDisposable
    {
        private readonly string _path, _temp;
        private readonly long _bytes;
        private FileStream? _file;
        private bool _published;

        internal Writer(string path, long bytes)
        {
            _path = path;
            _bytes = bytes;
            _temp = path + "-" + Guid.NewGuid().ToString("N");
            _file = new FileStream(_temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
        }

        internal async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (_file == null) return;
            try
            {
                if (_file.Position + data.Length > _bytes) { Dispose(); return; }
                await _file.WriteAsync(data, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Dispose(); }
        }

        internal async ValueTask CompleteAsync(CancellationToken ct)
        {
            if (_file == null || _file.Position != _bytes) return;
            try
            {
                await _file.DisposeAsync().ConfigureAwait(false);
                _file = null;
                ct.ThrowIfCancellationRequested();
                File.Move(_temp, _path, true);
                _published = true;
                if (Interlocked.Add(ref _newBytes, _bytes) >= 64L * 1024 * 1024 &&
                    Interlocked.CompareExchange(ref _trimming, 1, 0) == 0)
                {
                    try { Interlocked.Exchange(ref _newBytes, 0); Trim(); }
                    finally { Volatile.Write(ref _trimming, 0); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            try { Interlocked.Exchange(ref _file, null)?.Dispose(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (!_published)
                try { File.Delete(_temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal void Clear()
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(_root, _prefix + "*.seg"))
                if (SegmentName().IsMatch(Path.GetFileName(path)) && new FileInfo(path).LinkTarget == null)
                    TryRemove(new FileInfo(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [GeneratedRegex(@"^[0-9A-F]{40}-[0-9]+-[0-9]+\.seg(-[0-9a-f]{32})?$", RegexOptions.CultureInvariant)]
    private static partial Regex SegmentName();

    internal static VerifiedSegments? TryCreate(string? digest, long size)
    {
        if (size <= 0 || digest is not { Length: 40 } || !digest.All(char.IsAsciiHexDigit)) return null;
        try { return new VerifiedSegments(digest, size); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void TryRemove(FileInfo file)
    {
        try { file.Delete(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void Trim(long budget = 2L * 1024 * 1024 * 1024)
    {
        try
        {
            var dir = new DirectoryInfo(Path.Combine(NexoPaths.CacheDirectory, "ranges"));
            if (!dir.Exists || !LauncherCleanup.SafePath(dir, NexoPaths.DataRoot)) return;
            var now = DateTime.UtcNow;
            long used = 0;
            foreach (var f in dir.EnumerateFiles("*.seg*").OrderByDescending(f => f.LastWriteTimeUtc))
            {
                if (!SegmentName().IsMatch(f.Name) || f.LinkTarget != null) continue;
                var age = now - f.LastWriteTimeUtc;
                if (!f.Name.EndsWith(".seg", StringComparison.Ordinal))
                {
                    if (age > TimeSpan.FromDays(1)) TryRemove(f);
                    continue;
                }
                if (age > TimeSpan.FromDays(7) || f.Length > budget - used) TryRemove(f);
                else used += f.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
