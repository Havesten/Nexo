using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Core.Java;

public sealed partial class JavaManagerService
{
    private const string RuntimeIndex = "https://piston-meta.mojang.com/v1/products/java-runtime/2ec0cc96c44e5a76b9c8b7c39df7210883d12871/all.json";
    private readonly IGlobalSettingsService? _settings;
    private readonly GlobalBandwidthLimiter _limiter;
    private readonly SemaphoreSlim _runtimeLock = new(1, 1);

    public JavaManagerService([Microsoft.Extensions.DependencyInjection.FromKeyedServices("resources")] HttpClient http, IGlobalSettingsService? settings = null, GlobalBandwidthLimiter? limiter = null)
    {
        _http = http;
        _settings = settings;
        _limiter = limiter ?? new();
    }

    private sealed record RuntimeFile(string Name, Uri Source, string Hash, long Size);

    public async Task<JavaRuntimeInfo> InstallManagedAsync(int majorVersion, IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(majorVersion);
        if (!GetInstallOptions().Any(opt => opt.MajorVersion == majorVersion))
            throw new ArgumentOutOfRangeException(nameof(majorVersion), "此 Java 版本需要手动安装。");

        await _runtimeLock.WaitAsync(ct).ConfigureAwait(false);
        var staging = Path.Combine(NexoPaths.ManagedRuntimesDirectory, ".install-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = _settings is null ? new DownloadSettings() :
                (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
            var architecture = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "windows-arm64" : "windows-x64";
            progress?.Report(new("获取运行时", 0, null, $"正在获取 Java {majorVersion} 下载信息…"));
            var (component, manifest) = await ResolveRuntimeManifestAsync(majorVersion, architecture, options, ct).ConfigureAwait(false);
            var files = ReadRuntimeFiles(manifest, staging);
            var target = Path.Combine(NexoPaths.ManagedRuntimesDirectory, component);
            var previous = File.Exists(Path.Combine(target, "release")) && !HasLink(target);
            var total = files.Sum(file => file.Size);
            long processed = 0, lastReport = 0;
            void Report(long delta)
            {
                var done = Interlocked.Add(ref processed, delta);
                var now = Environment.TickCount64;
                var last = Volatile.Read(ref lastReport);
                if (now - last < 125 || Interlocked.CompareExchange(ref lastReport, now, last) != last) return;
                progress?.Report(new("下载 Java", done, total,
                    $"正在准备 Java {majorVersion}　{done / 1048576d:0.0} / {total / 1048576d:0.0} MB"));
            }

            Directory.CreateDirectory(staging);
            await Parallel.ForEachAsync(files, new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(options.MaxConcurrentThreads, 1, 32),
                CancellationToken = ct
            }, async (file, token) =>
            {
                await InstallTransferScope.WaitAsync(token).ConfigureAwait(false);
                var destination = Path.Combine(staging, file.Name);
                var existing = Path.Combine(target, file.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (previous && await MatchesAsync(existing, file, token).ConfigureAwait(false))
                {
                    File.Copy(existing, destination);
                    Report(file.Size);
                    return;
                }
                await FetchRuntimeFileAsync(file, destination, options, Report, progress as ITransferProgress, token)
                    .ConfigureAwait(false);
            }).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            progress?.Report(new("校验 Java", total, total, "正在验证 Java 运行环境…"));
            var exe = Path.Combine("bin", File.Exists(Path.Combine(staging, "bin", "javaw.exe")) ? "javaw.exe" : "java.exe");
            if (!File.Exists(Path.Combine(staging, "bin", "java.exe")) ||
                TryProbeFromReleaseFile(Path.Combine(staging, exe)) is not { } info || info.MajorVersion != majorVersion)
                throw new InvalidDataException("Java 运行时版本不匹配，请刷新后重试。");

            var verified = await ProbeJavaAsync(Path.Combine(staging, exe), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (verified?.MajorVersion != majorVersion)
                throw new InvalidDataException("Java 无法正常启动，已保留原有运行时。");
            await ScanAsync(false, ct).ConfigureAwait(false);
            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var installed = info with { ExecutablePath = Path.Combine(target, exe), IsManaged = true, IsJdk = IsJdk(Path.Combine(staging, exe)) };
                var registry = (_cached ?? []).ToList();
                if (registry.Any(x => x.IsPreferred && PathEquals(x.ExecutablePath, installed.ExecutablePath)))
                    installed = installed with { IsPreferred = true };
                registry.RemoveAll(x => x.ExecutablePath.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
                registry.Insert(0, installed);
                ct.ThrowIfCancellationRequested();
                CommitManagedRuntime(staging, target, registry);
                _cached = registry;
                progress?.Report(new("完成", 100, 100, $"Java {majorVersion} 已就绪"));
                return installed;
            }
            finally { _lock.Release(); }
        }
        finally
        {
            try { RemoveTemporaryRuntime(staging); }
            finally { _runtimeLock.Release(); }
        }
    }

    private static bool PathEquals(string a, string b) =>
        string.Equals(InstallationKey(a), InstallationKey(b), StringComparison.OrdinalIgnoreCase);
    private static bool HasLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static void CommitManagedRuntime(string staging, string target, List<JavaRuntimeInfo> registry)
    {
        var backup = Path.Combine(Path.GetDirectoryName(staging)!, ".previous-" + Guid.NewGuid().ToString("N"));
        var existed = Directory.Exists(target);
        if (existed)
        {
            if (HasLink(target)) throw new IOException("运行时目录不可为链接。");
            Directory.Move(target, backup);
        }
        var moved = false;
        try
        {
            Directory.Move(staging, target);
            moved = true;
            SaveRegistry(registry, throwOnError: true);
        }
        catch
        {
            // Leave the old installation in place if its registry entry could not be replaced.
            if (moved) Directory.Move(target, staging);
            if (existed && !Directory.Exists(target)) Directory.Move(backup, target);
            throw;
        }
        if (existed) RemoveTemporaryRuntime(backup);
    }

    private static void RemoveTemporaryRuntime(string path)
    {
        try
        {
            if (Directory.Exists(path) && !HasLink(path)) Directory.Delete(path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task<(string Component, byte[] Manifest)> ResolveRuntimeManifestAsync(int major, string platform,
        DownloadSettings options, CancellationToken ct)
    {
        var component = major switch
        {
            8 => "jre-legacy", 16 => "java-runtime-alpha", 17 => "java-runtime-gamma",
            21 => "java-runtime-delta", 25 => "java-runtime-epsilon", _ => throw new ArgumentOutOfRangeException(nameof(major))
        };
        var urls = DownloadNetworkPolicy.FileCandidates(new Uri(RuntimeIndex), options);
        foreach (var url in urls)
        {
            try
            {
                using var index = JsonDocument.Parse(await GetMetadataBytesAsync(url.Uri, options.HttpMode, ct).ConfigureAwait(false));
                var r = index.RootElement;
                if (!r.TryGetProperty(platform, out var platformData) || !platformData.TryGetProperty(component, out var rows)
                    || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() == 0) continue;
                var meta = ReadDownload(component, rows[0].GetProperty("manifest"));
                foreach (var source in DownloadNetworkPolicy.FileCandidates(meta.Source, options))
                {
                    try
                    {
                        var manifest = await GetMetadataBytesAsync(source.Uri, options.HttpMode, ct).ConfigureAwait(false);
                        if (manifest.LongLength == meta.Size && Convert.ToHexString(SHA1.HashData(manifest))
                            .Equals(meta.Hash, StringComparison.OrdinalIgnoreCase)) return (component, manifest);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) { }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or OperationCanceledException
                                      or KeyNotFoundException or InvalidOperationException or InvalidDataException) { }
        }
        throw new IOException($"无法获取适用于 {platform} 的 Java {major} 清单，请稍后重试或手动导入。");
    }

    private async Task<byte[]> GetMetadataBytesAsync(Uri url, int httpMode, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        DownloadNetworkPolicy.ApplyHttpVersion(request, httpMode, smallOrBatch: true);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(8 * 1024 * 1024, budget.Token).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(budget.Token).ConfigureAwait(false);
    }

    private static RuntimeFile ReadDownload(string name, JsonElement raw)
    {
        var hash = raw.GetProperty("sha1").GetString();
        var size = raw.GetProperty("size").GetInt64();
        if (hash is not { Length: 40 } || !hash.All(Uri.IsHexDigit) || size is < 0 or > 512 * 1024 * 1024 ||
            !Uri.TryCreate(raw.GetProperty("url").GetString(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Host is not ("piston-meta.mojang.com" or "piston-data.mojang.com" or "launcher.mojang.com" or "launchermeta.mojang.com"))
            throw new InvalidDataException($"Java 清单项无效：{name}");
        return new(name, uri, hash, size);
    }

    private static List<RuntimeFile> ReadRuntimeFiles(byte[] manifest, string staging)
    {
        using var doc = JsonDocument.Parse(manifest);
        var files = new List<RuntimeFile>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefix = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
        long total = 0;
        foreach (var entry in doc.RootElement.GetProperty("files").EnumerateObject())
        {
            if (entry.Value.GetProperty("type").GetString() == "directory") continue;
            if (!entry.Value.TryGetProperty("downloads", out var downloads) || !downloads.TryGetProperty("raw", out var raw))
                throw new InvalidDataException("Java 文件缺少下载信息。");
            var path = entry.Name.Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(path) || path.Split(Path.DirectorySeparatorChar).Any(p =>
                    string.IsNullOrWhiteSpace(p) || p.EndsWith('.') || p.EndsWith(' ') ||
                    p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
                !Path.GetFullPath(Path.Combine(staging, path)).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !names.Add(path)) throw new InvalidDataException("Java 文件路径无效或重复。");
            var file = ReadDownload(path, raw);
            total += file.Size;
            if (total > 1024L * 1024 * 1024 || files.Count >= 20_000) throw new InvalidDataException("Java 运行时大小超出合理范围。");
            files.Add(file);
        }
        if (!names.Contains(Path.Combine("bin", "java.exe")) || !names.Contains("release"))
            throw new InvalidDataException("Java 运行时清单缺少必要文件。");
        return files;
    }

    private static async Task<bool> MatchesAsync(string path, RuntimeFile file, CancellationToken ct)
    {
        if (!File.Exists(path) || HasLink(path) || new FileInfo(path).Length != file.Size) return false;
        await using var input = File.OpenRead(path);
        return Convert.ToHexString(await SHA1.HashDataAsync(input, ct).ConfigureAwait(false))
            .Equals(file.Hash, StringComparison.OrdinalIgnoreCase);
    }

    private async Task FetchRuntimeFileAsync(RuntimeFile file, string destination, DownloadSettings options,
        Action<long> progress, ITransferProgress? transfer, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            foreach (var (uri, mirror) in DownloadNetworkPolicy.FileCandidates(file.Source, options))
            {
                long received = 0;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(mirror ? 8 : 25));
                    using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    DownloadNetworkPolicy.ApplyHttpVersion(request, options.HttpMode, smallOrBatch: true);
                    using var result = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    result.EnsureSuccessStatusCode();
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                    await using var source = await result.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                    while (true)
                    {
                        timeout.CancelAfter(Timeout.Infinite);
                        await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
                        timeout.CancelAfter(TimeSpan.FromSeconds(30));
                        var count = await source.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
                        if (count == 0) break;
                        timeout.CancelAfter(Timeout.Infinite);
                        if (received + count > file.Size) throw new IOException("文件大小不符。");
                        await _limiter.WaitAsync(count, options.BandwidthLimitKbps, ct).ConfigureAwait(false);
                        await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                        hash.AppendData(buffer, 0, count);
                        received += count;
                        InstallTransferScope.Current?.BytesReceived?.Invoke(count);
                        transfer?.Received(count);
                        progress(count);
                    }
                    if (received == file.Size && Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Hash, StringComparison.OrdinalIgnoreCase))
                        return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException) { }
                progress(-received);
            }
            throw new IOException($"Java 文件下载或校验失败：{file.Name}");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
