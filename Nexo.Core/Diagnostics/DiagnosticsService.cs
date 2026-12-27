using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Nexo.Core.Contracts.Launcher;
using Nexo.Core.Storage;

namespace Nexo.Core.Diagnostics;

public sealed partial class DiagnosticsService : IDiagnosticsService, IDisposable
{
    private const int MaxEntries = 1000;
    private const int MaxQueued = 2048;
    private const int MaxHistory = 16;
    private const int MaxMessage = 32 * 1024;
    private readonly object _sync = new();
    private readonly Queue<LogEntry> _ring = new();
    private readonly Queue<LogEntry> _pending = new();
    private readonly string _directory;
    private readonly string _prefix;
    private readonly long _maxFileBytes;
    private readonly HashSet<string> _current = new(StringComparer.OrdinalIgnoreCase);
    private Task? _writing;
    private bool _disposed;
    private int _skipped;
    private string? _file;
    private long _fileBytes;
    private int _part;

    public DiagnosticsService() : this(32L * 1024 * 1024) { }

    internal DiagnosticsService(long maxFileBytes)
    {
        _maxFileBytes = maxFileBytes;
        _directory = Path.GetFullPath(NexoPaths.LogsDirectory);
        _prefix = $"nexo-{DateTime.Now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid().ToString("N")[..8]}";
        Record("INFO", "Core", "Nexo 已启动。");
    }

    public void Record(string level, string category, string message)
    {
        var entry = new LogEntry(DateTimeOffset.Now, level.ToUpperInvariant(), category,
            message.Length > MaxMessage ? "[Nexo] 已省略超长日志行。" : LogText.Sanitize(message));
        lock (_sync)
        {
            if (_disposed) return;
            _ring.Enqueue(entry);
            if (_ring.Count > MaxEntries) _ring.Dequeue();
            if (_pending.Count >= MaxQueued)
            {
                _pending.Dequeue();
                _skipped++;
            }
            _pending.Enqueue(entry);
            _writing ??= Task.Run(Drain);
        }
    }

    // Only the writer touches the stream. No caller waits for a disk operation while holding _sync.
    private void Drain()
    {
        while (true)
        {
            LogEntry[] batch;
            int skipped;
            lock (_sync)
            {
                if (_pending.Count == 0)
                {
                    _writing = null;
                    return;
                }
                batch = _pending.ToArray();
                _pending.Clear();
                skipped = _skipped;
                _skipped = 0;
            }

            try
            {
                StreamWriter? writer = null;
                try
                {
                    if (skipped > 0) Write($"[WARN] 写入队列已满，跳过 {skipped} 条记录。");
                    foreach (var item in batch)
                        Write($"[{item.Timestamp:HH:mm:ss.fff}] [{item.Level}] [{item.Category}] {item.Message}");
                }
                finally { writer?.Dispose(); }

                void Write(string line)
                {
                    var bytes = Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
                    if (_file is null || _fileBytes > 0 && _fileBytes + bytes > _maxFileBytes)
                    {
                        writer?.Dispose();
                        writer = StartLog();
                    }
                    writer ??= new StreamWriter(new FileStream(_file!, FileMode.Append, FileAccess.Write, FileShare.Read), Encoding.UTF8);
                    writer.WriteLine(line);
                    _fileBytes += bytes;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _file = null;
                // Keep the in-memory ring available when the log directory is temporarily unwritable.
            }
        }
    }

    private StreamWriter StartLog()
    {
        var directory = Directory.CreateDirectory(_directory);
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("日志目录指向其他位置。");
        var file = Path.Combine(_directory, $"{_prefix}-{++_part:D4}.log");
        var writer = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read), Encoding.UTF8);
        _file = file;
        _fileBytes = 0;
        lock (_sync) _current.Add(file);
        if (_part == 1) TrimOldSessions();
        return writer;
    }

    [GeneratedRegex(@"^nexo-[0-9]{8}-[0-9]{9}-[0-9a-f]{8}-[0-9]{4,}\.log$", RegexOptions.CultureInvariant)]
    private static partial Regex SessionName();

    [GeneratedRegex(@"^nexo-[0-9]{8}\.log$", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyName();

    private void TrimOldSessions()
    {
        try
        {
            // Automatic rotation applies only to files created by the session logger. Keep old daily logs
            // and manually exported game logs until explicitly managed by their owner.
            foreach (var file in EnumerateLogs(default).Where(x => !x.IsCurrent && SessionName().IsMatch(x.Name)).Skip(MaxHistory))
            {
                try { File.Delete(file.Path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private LauncherLogFile[] EnumerateLogs(CancellationToken ct)
    {
        var folder = new DirectoryInfo(_directory);
        if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return [];
        var result = new List<LauncherLogFile>();
        foreach (var file in folder.EnumerateFiles("*.log", new EnumerationOptions
            { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }))
        {
            ct.ThrowIfCancellationRequested();
            if (!SessionName().IsMatch(file.Name) && !LegacyName().IsMatch(file.Name)) continue;
            bool current;
            lock (_sync) current = _current.Contains(file.FullName);
            result.Add(new(file.FullName, file.LastWriteTimeUtc, file.Length, current));
        }
        return result.OrderByDescending(x => x.Modified).ThenByDescending(x => x.Name, StringComparer.Ordinal).ToArray();
    }

    public Task<ImmutableArray<LogEntry>> GetRecentLogsAsync(int maxCount = 200, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_sync) return Task.FromResult(_ring.TakeLast(Math.Max(1, maxCount)).ToImmutableArray());
    }

    private Task FlushAsync(CancellationToken ct)
    {
        lock (_sync) return (_writing ?? Task.CompletedTask).WaitAsync(ct);
    }

    public async Task<ImmutableArray<LauncherLogFile>> GetLauncherLogsAsync(CancellationToken ct = default)
    {
        await FlushAsync(ct).ConfigureAwait(false);
        return await Task.Run(() => EnumerateLogs(ct).ToImmutableArray(), ct).ConfigureAwait(false);
    }

    public async Task<int> ClearLauncherLogsAsync(IReadOnlyCollection<LauncherLogFile> files, CancellationToken ct = default)
    {
        var approved = files.Where(f => !f.IsCurrent).ToHashSet();
        if (approved.Count == 0) return 0;
        await FlushAsync(ct).ConfigureAwait(false);
        var plan = await Task.Run(() =>
        {
            var cleanup = new CleanupPlan();
            foreach (var file in EnumerateLogs(ct))
            {
                if (file.IsCurrent || !approved.Contains(file)) continue;
                var info = new FileInfo(file.Path);
                if (info.Exists && info.Length == file.Size && info.LastWriteTimeUtc == file.Modified.UtcDateTime)
                    cleanup.Include(info, _directory);
            }
            return cleanup;
        }, ct).ConfigureAwait(false);
        return await plan.ExecuteAsync(ct).ConfigureAwait(false);
    }

    public string GetLogsDirectory() => _directory;

    public void Dispose()
    {
        Task? pending;
        lock (_sync)
        {
            _disposed = true;
            pending = _writing;
        }
        pending?.GetAwaiter().GetResult();
    }
}
