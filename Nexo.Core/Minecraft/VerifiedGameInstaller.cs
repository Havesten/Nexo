using System.Collections.Concurrent;
using System.Security.Cryptography;
using CmlLib.Core;
using CmlLib.Core.Files;
using CmlLib.Core.Installers;
using CmlLib.Core.Tasks;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;

namespace Nexo.Core.Minecraft;

/// <summary>One connection budget for installations, repairs and pre-launch checks using the same factory.</summary>
internal sealed class GameTransferPool
{
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _limits = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _writers = new(StringComparer.OrdinalIgnoreCase);
    internal SemaphoreSlim Connections(int count) =>
        _limits.GetOrAdd(Math.Clamp(count, 1, 256), static n => new SemaphoreSlim(n, n));

    internal async Task WriteOnceAsync(string path, Func<Task<bool>> isValid, Func<Task> write, CancellationToken ct)
    {
        var owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var active = _writers.GetOrAdd(path, owner);
            if (active == owner) break;
            await active.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        try
        {
            // Another task may have just repaired this path, even if its queue was later cancelled.
            if (!await isValid().ConfigureAwait(false)) await write().ConfigureAwait(false);
        }
        finally
        {
            _writers.TryRemove(path, out _);
            owner.TrySetResult();
        }
    }
}

/// <summary>
/// A single cancellable worker loop avoids blocking a bounded producer when the download side faults.
/// All versions still use CmlLib's file extractors, platform rules and post-install tasks.
/// </summary>
internal sealed class VerifiedGameInstaller : GameInstallerBase
{
    private readonly HttpClient _http;
    private readonly DownloadSettings _settings;
    private readonly GameTransferPool _pool;
    private readonly GameFileReuse _reuse;
    private readonly Func<CancellationToken, Task>? _pause;
    private readonly string[] _roots;
    private readonly SemaphoreSlim _connections;
    private readonly GlobalBandwidthLimiter _limiter;
    internal HttpClient Client => _http;
    internal DownloadSettings Settings => _settings;
    internal int MaxDownloader { get; }
    internal int MaxChecker { get; }

    internal VerifiedGameInstaller(HttpClient http, MinecraftPath path, DownloadSettings settings, GameTransferPool pool,
        GlobalBandwidthLimiter limiter, Func<CancellationToken, Task>? pause = null) : base(http)
    {
        _http = http;
        _settings = settings;
        _pool = pool;
        _pause = pause;
        _limiter = limiter;
        _roots = new[] { path.Assets, path.Versions, path.Library, path.Resource }
            .Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar).ToArray();
        _reuse = new GameFileReuse(settings, Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(_roots[0])));
        MaxDownloader = Math.Clamp(settings.MaxConcurrentThreads, 1, 256);
        MaxChecker = Math.Min(32, MaxDownloader);
        _connections = pool.Connections(MaxDownloader);
        CheckFileChecksum = true;
        CheckFileSize = true;
    }

    private string RequireTarget(string file)
    {
        var full = Path.GetFullPath(file);
        if (!_roots.Any(root => full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            || full.AsSpan(Path.GetPathRoot(full)!.Length).Contains(':'))
            throw new InvalidDataException($"版本清单包含无效的安装路径：{Path.GetFileName(file)}");
        return full;
    }

    protected override async ValueTask Install(IEnumerable<GameFile> gameFiles, CancellationToken cancellationToken)
    {
        var queue = new Dictionary<string, GameFile>(StringComparer.OrdinalIgnoreCase);
        var alternatives = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in gameFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(file.Path) || IsExcludedPath(file.Path)) continue;
            var target = RequireTarget(file.Path);
            var tasks = file.UpdateTask.ToArray();
            foreach (var copy in tasks.OfType<FileCopyTask>()) RequireTarget(copy.DestinationPath);
            if (queue.TryGetValue(target, out var previous))
            {
                // The same library may occur in a parent and a child profile. Validate
                // all claims before touching disk, even when only one entry has a URL.
                if (previous.Size > 0 && file.Size > 0 && previous.Size != file.Size ||
                    !string.IsNullOrWhiteSpace(previous.Hash) && !string.IsNullOrWhiteSpace(file.Hash) &&
                    !string.Equals(file.Hash, previous.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"游戏文件清单含有相互冲突的校验信息：{file.Name}");
                var url = string.IsNullOrWhiteSpace(previous.Url) ? file.Url : previous.Url;
                if (!string.IsNullOrWhiteSpace(file.Url) && file.Url != url)
                {
                    if (!alternatives.TryGetValue(target, out var urls)) alternatives[target] = urls = [url!];
                    if (!urls.Contains(file.Url, StringComparer.Ordinal)) urls.Add(file.Url);
                }
                queue[target] = previous with
                {
                    Url = url,
                    Hash = string.IsNullOrWhiteSpace(previous.Hash) ? file.Hash : previous.Hash,
                    Size = previous.Size > 0 ? previous.Size : file.Size,
                    UpdateTask = tasks.Length == 0 ? previous.UpdateTask : previous.UpdateTask.Concat(tasks)
                };
                continue;
            }
            queue.Add(target, file with { Path = target, UpdateTask = tasks });
        }
        foreach (var (path, file) in queue)
        {
            if (string.IsNullOrWhiteSpace(file.Url)) queue.Remove(path);
            else if (CheckFileChecksum && !string.IsNullOrWhiteSpace(file.Hash) &&
                     (file.Hash.Length != 40 || !file.Hash.All(char.IsAsciiHexDigit)))
                throw new InvalidDataException($"游戏文件 {file.Name} 的 SHA-1 校验值无效。");
        }
        InstallEstimate.CheckFiles(queue.Select(pair => (pair.Key, (long)pair.Value.Size)), cancellationToken);
        var total = queue.Count;
        using var batch = InstallTransferScope.TrackFiles(total);
        var size = queue.Values.Sum(x => Math.Max(0, x.Size));
        var done = 0;
        long bytes = 0;
        using var checkers = new SemaphoreSlim(MaxChecker);
        var options = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = MaxDownloader };
        await Parallel.ForEachAsync(queue.Values, options, async (file, ct) =>
        {
            if (_pause is not null) await _pause(ct).ConfigureAwait(false);
            await checkers.WaitAsync(ct).ConfigureAwait(false);
            bool valid;
            try { valid = await ValidAsync(file.Path!, file, ct).ConfigureAwait(false); }
            finally { checkers.Release(); }
            if (!valid)
                await _pool.WriteOnceAsync(file.Path!, () => ValidAsync(file.Path!, file, ct),
                    async () =>
                    {
                        if (_reuse.Enabled && file.Hash is { Length: 40 })
                        {
                            await checkers.WaitAsync(ct).ConfigureAwait(false);
                            try
                            {
                                if (await TryReuseAsync(file, ct).ConfigureAwait(false)) return;
                            }
                            finally { checkers.Release(); }
                        }
                        await DownloadVerifiedAsync(file, alternatives.GetValueOrDefault(file.Path!), ct).ConfigureAwait(false);
                    }, ct).ConfigureAwait(false);
            foreach (var task in file.UpdateTask)
            {
                if (task is FileCopyTask copy)
                {
                    var path = RequireTarget(copy.DestinationPath);
                    if (path.Equals(file.Path, StringComparison.OrdinalIgnoreCase)) continue;
                    await _pool.WriteOnceAsync(path, () => ValidAsync(path, file, ct),
                        () => CopyAssetAsync(file, path, ct), ct).ConfigureAwait(false);
                }
                else await task.Execute(file, ct).ConfigureAwait(false);
            }
            batch?.Completed();
            var completed = Interlocked.Increment(ref done);
            var written = Interlocked.Add(ref bytes, Math.Max(0, file.Size));
            FireFileProgress(total, completed, file.Name, InstallerEventType.Done);
            if (completed % 128 == 0) FireByteProgress(new ByteProgress(size, written));
        }).ConfigureAwait(false);
        FireByteProgress(new ByteProgress(size, size));
    }

    private Task<bool> TryReuseAsync(GameFile file, CancellationToken ct)
    {
        var path = file.Path!;
        var index = Array.FindIndex(_roots, root => path.StartsWith(root, StringComparison.OrdinalIgnoreCase));
        var folder = index switch { 0 => "assets", 1 => "versions", 2 => "libraries", _ => null };
        if (folder is null) return Task.FromResult(false);
        CheckParents(path);
        return _reuse.TryRestoreAsync(path, folder, path[_roots[index].Length..], file.Size, file.Hash, _pause, ct);
    }

    private async Task<bool> ValidAsync(string path, GameFile file, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            CheckFileSize && file.Size > 0 && info.Length != file.Size) return false;
        if (!CheckFileChecksum || string.IsNullOrWhiteSpace(file.Hash)) return info.Length > 0;
        if (file.Hash.Length != 40 || !file.Hash.All(char.IsAsciiHexDigit))
            throw new InvalidDataException($"游戏文件 {file.Name} 的 SHA-1 校验值无效。");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).Equals(file.Hash, StringComparison.OrdinalIgnoreCase);
    }

    private void CheckParents(string path)
    {
        var root = _roots.First(r => path.StartsWith(r, StringComparison.OrdinalIgnoreCase));
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(path)!); dir is not null && dir.FullName.Length >= root.Length - 1; dir = dir.Parent)
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("游戏文件路径中包含指向其他位置的链接。");
    }

    private async Task CopyAssetAsync(GameFile file, string path, CancellationToken ct)
    {
        CheckParents(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await using var input = new FileStream(file.Path!, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private async Task DownloadVerifiedAsync(GameFile file, IReadOnlyList<string>? alternatives, CancellationToken ct)
    {
        var path = file.Path!;
        CheckParents(path);
        var urls = DownloadNetworkPolicy.ExpandFileUrls(alternatives ?? [file.Url!], _settings);
        if (urls.Length == 0) throw new InvalidDataException($"未找到符合下载源设置的地址：{file.Name}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        var resume = CheckFileChecksum && file.Hash is {Length:40} digest && file.Size>8*1024*1024 ?
            VerifiedSegments.TryCreate(digest, file.Size) : null;
        Exception? error = null;
        for (var attempt = 0; attempt < Math.Max(3, urls.Length); ++attempt)
        {
            var uri = new Uri(urls[attempt % urls.Length]);
            ct.ThrowIfCancellationRequested();
            if (attempt >= urls.Length) await Task.Delay(250 * attempt, ct).ConfigureAwait(false);
            if (_pause is not null) await _pause(ct).ConfigureAwait(false);
            try
            {
                var wanted = Math.Min(MaxDownloader, Math.Clamp(_settings.FileConnectionLimit, 1, 8));
                // The controlled HTTP content already reports actual transferred bytes and enforces the shared rate limit.
                var segmented = attempt == 0 && wanted > 1 && file.Size >= AdaptiveRangeDownloader.MinSegmentedBytes &&
                    await AdaptiveRangeDownloader.TryDownloadAsync(_http, uri, temp, file.Size,
                        _pause ?? InstallTransferScope.WaitAsync, _limiter, 0, static (_, _, _) => { }, ct, wanted,
                        _settings.HttpMode, customAddress: true, connections: _connections,resume:resume).ConfigureAwait(false);
                if (segmented)
                {
                    if (!await ValidAsync(temp, file, ct).ConfigureAwait(false))
                        throw new InvalidDataException($"文件长度或校验值不符（{uri.Host}）。");
                }
                else await ReceiveAsync(uri, temp, file, ct).ConfigureAwait(false);
                if (_pause is not null) await _pause(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                File.Move(temp, path, overwrite: true);
                resume?.Clear();
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                if (ex is InvalidDataException) resume?.Clear();
                error = ex;
            }
            finally
            {
                File.Delete(temp);
            }
        }
        ct.ThrowIfCancellationRequested();
        throw new IOException($"下载游戏文件 {file.Name} 失败：{error?.Message}", error);
    }

    private async Task ReceiveAsync(Uri uri, string target, GameFile file, CancellationToken ct)
    {
        using var slot = await TransferSlot.AcquireAsync(_connections, _pause, ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Options.Set(TransferSlot.RequestKey, slot);
        request.Options.Set(DownloadNetworkPolicy.DirectAddress, true);
        DownloadNetworkPolicy.ApplyHttpVersion(request, _settings.HttpMode, smallOrBatch: file.Size < 4 * 1024 * 1024);
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headers.CancelAfter(TimeSpan.FromSeconds(DownloadNetworkPolicy.IsMirror(uri) ? 10 : 30));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (file.Size > 0 && response.Content.Headers.ContentLength is { } size && size != file.Size)
            throw new InvalidDataException($"文件长度不符（{uri.Host}）。");
        if (response.Content.Headers.ContentType?.MediaType == "text/html")
            throw new InvalidDataException($"下载源返回了网页（{uri.Host}）。");
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
        await VerifiedTransfer.CopyAsync(input, output, file.Size,
            CheckFileChecksum ? file.Hash : null, ct).ConfigureAwait(false);
    }
}
