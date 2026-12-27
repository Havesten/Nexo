using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using CmlLib.Core;
using CmlLib.Core.Installers;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;

namespace Nexo.Core.Minecraft;

/// <summary>
/// Creates CmlLib launchers with the same network policy used by the launcher UI.
/// Aligns with PCL's network policy: HTTP/2 multiplexing, cookie-free downloads,
/// BMCLAPI (/maven + /libraries + /assets + MCIM + UVMC) with fast fallback & JSON validation,
/// 30s per-read stall timeout, task-level cancel/pause, and global bandwidth throttling.
/// </summary>
public sealed class MinecraftLauncherFactory(GlobalBandwidthLimiter? sharedLimiter = null)
{
    private readonly GlobalBandwidthLimiter _sharedLimiter = sharedLimiter ?? new();
    private readonly GameTransferPool _gameTransfers = new();
    internal SemaphoreSlim Connections(DownloadSettings settings) => _gameTransfers.Connections(settings.MaxConcurrentThreads);
    public ConfiguredMinecraftLauncher Create(
        MinecraftPath path,
        GlobalSettings settings,
        CancellationToken taskCancellationToken = default,
        Func<CancellationToken, Task>? waitIfPaused = null,
        Action<long>? onBytesReceived = null,
        GlobalBandwidthLimiter? bandwidthLimiter = null)
    {
        HttpMessageHandler clientHandler = CreateHandler(settings.Network);
        var mirrorHandler = new MinecraftMirrorFallbackHandler(clientHandler, settings.Download.PinnedSourceId, policy: settings.Download);
        var limitKbps = settings.Download.BandwidthLimitKbps;
        bandwidthLimiter ??= _sharedLimiter;
        var pipeline = new TaskControlledHttpHandler(mirrorHandler, taskCancellationToken, waitIfPaused, onBytesReceived, bandwidthLimiter, limitKbps);
        var http = new HttpClient(pipeline, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("NexoOpen", LauncherRelease.Version));

        var cancelReg = taskCancellationToken.CanBeCanceled
            ? taskCancellationToken.Register(() =>
            {
                try { http.CancelPendingRequests(); }
                catch { }
            })
            : default;

        var parameters = MinecraftLauncherParameters.CreateDefault(path, http);
        // Nexo manages Java runtimes explicitly via JavaManagerService (matching PCL);
        // removing CmlLib's bundled Mojang JRE extractor prevents silent 200+ MB stalls
        // on java-runtime-epsilon/delta during game installation.
        if (parameters.FileExtractors is { } extractors)
        {
            foreach (var javaExt in extractors
                .Where(x => x.GetType().Name.Contains("Java", StringComparison.OrdinalIgnoreCase))
                .ToArray())
            {
                extractors.Remove(javaExt);
            }
        }

        var installer = new VerifiedGameInstaller(http, path, settings.Download, _gameTransfers, bandwidthLimiter, waitIfPaused);
        parameters.GameInstaller = installer;
        if (parameters.FileExtractors is { } files &&
            files.OfType<CmlLib.Core.FileExtractors.AssetFileExtractor>().FirstOrDefault() is { } assets)
        {
            files.Remove(assets);
            files.Add(new VerifiedAssetExtractor(installer));
        }
        return new ConfiguredMinecraftLauncher(new MinecraftLauncher(parameters), http, cancelReg);
    }

    internal static SocketsHttpHandler CreateHandler(NetworkSettings network)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 20,
            UseCookies = false,
            EnableMultipleHttp2Connections = true,
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = 256,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        switch (network.ProxyMode)
        {
            case ProxyMode.Direct:
                handler.UseProxy = false;
                break;
            case ProxyMode.Custom when TryParseProxyUri(network.ProxyAddress, out var proxyUri):
                handler.UseProxy = true;
                var proxy = new WebProxy(proxyUri);
                if (!string.IsNullOrWhiteSpace(network.ProxyUsername))
                    proxy.Credentials = new NetworkCredential(network.ProxyUsername.Trim(), network.ProxyPassword ?? "");
                handler.Proxy = proxy;
                break;
            default:
                // Follows Windows/system proxy by default.
                handler.UseProxy = true;
                break;
        }
        if (network.UseDownloadNodes && network.ProxyMode != ProxyMode.Custom &&
            OfficialDownloadNodes.Normalize(network).DownloadNodes is { Length: > 0 } pins)
        {
            var preferred = pins.ToDictionary(p => p.Host, OfficialDownloadNodes.Addresses, StringComparer.OrdinalIgnoreCase);
            handler.ConnectCallback = (context, ct) =>
                DohAddressResolver.ConnectPreferredAsync(context, preferred, network.EnableDoH, ct);
        }
        else if (network.EnableDoH)
            handler.ConnectCallback = DohAddressResolver.ConnectAsync;
        return handler;
    }

    internal static bool TryParseProxyUri(string? raw, out Uri proxyUri)
    {
        proxyUri = default!;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = "http://" + trimmed;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            && parsed.Scheme is "http" or "https" or "socks4" or "socks4a" or "socks5"
            && !string.IsNullOrWhiteSpace(parsed.Host))
        {
            proxyUri = parsed;
            return true;
        }
        return false;
    }
}

public sealed class ConfiguredMinecraftLauncher : IDisposable
{
    private readonly HttpClient _http;
    private readonly CancellationTokenRegistration _cancelReg;

    internal ConfiguredMinecraftLauncher(MinecraftLauncher launcher, HttpClient http, CancellationTokenRegistration cancelReg = default)
    {
        Launcher = launcher;
        _http = http;
        _cancelReg = cancelReg;
    }

    public MinecraftLauncher Launcher { get; }

    public void Dispose()
    {
        _cancelReg.Dispose();
        _http.Dispose();
    }
}

/// <summary>
/// Enforces task-level cancellation, cooperative pause/resume, 30s per-read stall detection,
/// bandwidth throttling, and real-time byte accounting on every HTTP request made by CmlLib.
/// </summary>
internal sealed class TaskControlledHttpHandler : DelegatingHandler
{
    private static readonly TimeSpan ReadStallTimeout = TimeSpan.FromSeconds(30);
    private readonly CancellationToken _taskCt;
    private readonly Func<CancellationToken, Task>? _waitIfPaused;
    private readonly Action<long>? _onBytesReceived;
    private readonly GlobalBandwidthLimiter? _bandwidthLimiter;
    private readonly int _bandwidthLimitKbps;

    public TaskControlledHttpHandler(
        HttpMessageHandler inner,
        CancellationToken taskCt,
        Func<CancellationToken, Task>? waitIfPaused,
        Action<long>? onBytesReceived,
        GlobalBandwidthLimiter? bandwidthLimiter = null,
        int bandwidthLimitKbps = 0)
        : base(inner)
    {
        _taskCt = taskCt;
        _waitIfPaused = waitIfPaused;
        _onBytesReceived = onBytesReceived;
        _bandwidthLimiter = bandwidthLimiter;
        _bandwidthLimitKbps = bandwidthLimitKbps;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _taskCt);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        var wait = _waitIfPaused;
        if (request.Options.TryGetValue(TransferSlot.RequestKey, out var slot)) wait = slot.WaitAsync;
        if (wait is not null) await wait(ct).ConfigureAwait(false);

        var response = await base.SendAsync(request, ct).ConfigureAwait(false);
        if (response.Content is not null)
        {
            response.Content = new TaskControlledHttpContent(
                response.Content, _taskCt, wait, _onBytesReceived, _bandwidthLimiter, _bandwidthLimitKbps);
        }
        return response;
    }

    private sealed class TaskControlledHttpContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly CancellationToken _taskCt;
        private readonly Func<CancellationToken, Task>? _waitIfPaused;
        private readonly Action<long>? _onBytesReceived;
        private readonly GlobalBandwidthLimiter? _bandwidthLimiter;
        private readonly int _bandwidthLimitKbps;

        public TaskControlledHttpContent(
            HttpContent inner,
            CancellationToken taskCt,
            Func<CancellationToken, Task>? waitIfPaused,
            Action<long>? onBytesReceived,
            GlobalBandwidthLimiter? bandwidthLimiter,
            int bandwidthLimitKbps)
        {
            _inner = inner;
            _taskCt = taskCt;
            _waitIfPaused = waitIfPaused;
            _onBytesReceived = onBytesReceived;
            _bandwidthLimiter = bandwidthLimiter;
            _bandwidthLimitKbps = bandwidthLimitKbps;
            foreach (var header in inner.Headers)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _taskCt);
            var innerStream = await _inner.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            return new TaskControlledReadStream(innerStream, _taskCt, _waitIfPaused, _onBytesReceived, _bandwidthLimiter, _bandwidthLimitKbps);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await using var src = await CreateContentReadStreamAsync(cancellationToken).ConfigureAwait(false);
            await src.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, _taskCt);

        protected override bool TryComputeLength(out long length)
        {
            if (_inner.Headers.ContentLength is { } cl)
            {
                length = cl;
                return true;
            }
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class TaskControlledReadStream(
        Stream inner,
        CancellationToken taskCt,
        Func<CancellationToken, Task>? waitIfPaused,
        Action<long>? onBytesReceived,
        GlobalBandwidthLimiter? bandwidthLimiter,
        int bandwidthLimitKbps) : Stream
    {
        private readonly TransferMetrics? _metrics = inner is TaskControlledReadStream ? null : InstallTransferScope.Current?.Metrics;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            taskCt.ThrowIfCancellationRequested();
            if (waitIfPaused is not null)
                waitIfPaused(taskCt).GetAwaiter().GetResult();
            var n = inner.Read(buffer, offset, count);
            if (n > 0)
            {
                _metrics?.Received(n);
                onBytesReceived?.Invoke(n);
            }
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ReadWithTimeoutAsync(buffer, ReadStallTimeout, cancellationToken);

        internal async ValueTask<int> ReadWithTimeoutAsync(Memory<byte> buffer, TimeSpan stallTimeout, CancellationToken cancellationToken)
        {
            using var linked = taskCt.CanBeCanceled && cancellationToken.CanBeCanceled && taskCt != cancellationToken
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, taskCt) : null;
            var ct = linked?.Token ?? (taskCt.CanBeCanceled ? taskCt : cancellationToken);
            ct.ThrowIfCancellationRequested();
            if (waitIfPaused is not null)
                await waitIfPaused(ct).ConfigureAwait(false);
            using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stallCts.CancelAfter(stallTimeout);
            var n = await inner.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
            stallCts.CancelAfter(Timeout.InfiniteTimeSpan);
            if (n > 0)
            {
                _metrics?.Received(n);
                onBytesReceived?.Invoke(n);
                if (bandwidthLimiter is not null && bandwidthLimitKbps > 0)
                    await bandwidthLimiter.WaitAsync(n, bandwidthLimitKbps, ct).ConfigureAwait(false);
            }
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}

internal sealed class MinecraftMirrorFallbackHandler : DelegatingHandler
{
    private const string MirrorBase = "https://bmclapi2.bangbang93.com";
    private const string McimBase = "https://mod.mcimirror.top";
    private readonly bool _mirrorFirst;
    private readonly DownloadSettings? _policy;
    private readonly TimeSpan _mirrorTimeout;
    private readonly TimeSpan _officialTimeout;

    public MinecraftMirrorFallbackHandler(
        HttpMessageHandler inner,
        string? pinnedSourceId,
        TimeSpan? mirrorTimeout = null,
        TimeSpan? officialTimeout = null,
        DownloadSettings? policy = null)
        : base(inner)
    {
        _policy = policy;
        _mirrorFirst = !string.Equals(pinnedSourceId, "official", StringComparison.OrdinalIgnoreCase);
        _mirrorTimeout = mirrorTimeout ?? TimeSpan.FromSeconds(8);
        _officialTimeout = officialTimeout ?? TimeSpan.FromSeconds(30);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head ||
            request.Options.TryGetValue(DownloadNetworkPolicy.DirectAddress, out var direct) && direct)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        DownloadNetworkPolicy.ApplyHttpVersion(request, _policy?.HttpMode ?? 0, smallOrBatch: true);
        if (request.Headers.Authorization is not null || request.Headers.Contains("Cookie") || request.RequestUri is null)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var source = request.RequestUri;
        var catalogue = source.AbsolutePath is "/mc/game/version_manifest_v2.json" or "/mc/game/version_manifest.json";
        var candidates = _policy is not null
            ? DownloadNetworkPolicy.FileCandidates(source, _policy, catalogue) : BuildCandidateUris(source, _mirrorFirst);
        if (candidates.Count == 0)
            throw new HttpRequestException("当前仅使用官方源，缺少可用的官方下载地址。");

        Exception? lastError = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (uri, isMirror) = candidates[i];
            var isLast = i == candidates.Count - 1;
            var timeout = isMirror ? _mirrorTimeout : _officialTimeout;

            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                budget.CancelAfter(timeout);
                using var attemptReq = CloneRequest(request, uri);
                var resp = await base.SendAsync(attemptReq, budget.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    if (isMirror
                        && request.Method == HttpMethod.Get
                        && uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        using var buffered = resp;
                        var bytes = await buffered.Content.ReadAsByteArrayAsync(budget.Token).ConfigureAwait(false);
                        var contentType = buffered.Content.Headers.ContentType;
                        if (IsValidJsonPayload(bytes))
                        {
                            var validated = new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                RequestMessage = request,
                                Content = new ByteArrayContent(bytes)
                            };
                            if (contentType is not null)
                                validated.Content.Headers.ContentType = contentType;
                            return validated;
                        }
                        continue; // Truncated/corrupt mirror JSON -> try next candidate!
                    }
                    return resp;
                }

                if (isLast)
                {
                    resp.ReasonPhrase = $"{resp.ReasonPhrase} ({uri.Host}{uri.AbsolutePath})";
                    return resp;
                }
                resp.Dispose();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastError = new HttpRequestException($"请求失败：{uri.Host}{uri.AbsolutePath}，{ex.Message}", ex);
                if (isLast) throw lastError;
            }
        }

        throw lastError ?? new HttpRequestException($"All download candidates failed for {request.RequestUri}.");
    }

    internal static List<(Uri Uri, bool IsMirror)> BuildCandidateUris(Uri? source, bool mirrorFirst)
    {
        var list = new List<(Uri Uri, bool IsMirror)>();
        if (source is null) return list;

        if (!mirrorFirst)
        {
            list.Add((source, false));
            return list;
        }

        var path = source.AbsolutePath;
        var host = source.Host;

        if (host.Equals("piston-meta.mojang.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("launchermeta.mojang.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("launcher.mojang.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("piston-data.mojang.com", StringComparison.OrdinalIgnoreCase))
        {
            list.Add((new Uri(MirrorBase + path + source.Query), true));
            list.Add((source, false));
            return list;
        }

        if (host.Equals("resources.download.minecraft.net", StringComparison.OrdinalIgnoreCase))
        {
            list.Add((new Uri(MirrorBase + "/assets" + path + source.Query), true));
            list.Add((source, false));
            return list;
        }

        if (host.Equals("libraries.minecraft.net", StringComparison.OrdinalIgnoreCase))
        {
            // PCL DlSourceLibraryGet: BMCLAPI /maven -> BMCLAPI /libraries -> Official
            list.Add((new Uri(MirrorBase + "/maven" + path + source.Query), true));
            list.Add((new Uri(MirrorBase + "/libraries" + path + source.Query), true));
            list.Add((source, false));
            return list;
        }

        if (host.Equals("maven.fabricmc.net", StringComparison.OrdinalIgnoreCase)
            || host.Equals("maven.minecraftforge.net", StringComparison.OrdinalIgnoreCase)
            || host.Equals("maven.quiltmc.org", StringComparison.OrdinalIgnoreCase)
            || host.Equals("maven.legacyfabric.net", StringComparison.OrdinalIgnoreCase))
        {
            list.Add((new Uri(MirrorBase + "/maven" + path + source.Query), true));
            list.Add((source, false));
            return list;
        }

        if (host.Equals("maven.neoforged.net", StringComparison.OrdinalIgnoreCase))
        {
            var rel = path.StartsWith("/releases/", StringComparison.OrdinalIgnoreCase) ? path["/releases".Length..] : path;
            list.Add((new Uri(MirrorBase + "/maven" + rel + source.Query), true));
            list.Add((source, false));
            return list;
        }

        if (host.Equals("files.minecraftforge.net", StringComparison.OrdinalIgnoreCase)
            && path.StartsWith("/maven/", StringComparison.OrdinalIgnoreCase))
        {
            list.Add((new Uri(MirrorBase + path + source.Query), true));
            list.Add((source, false));
            return list;
        }

        if (host.Equals("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("edge.forgecdn.net", StringComparison.OrdinalIgnoreCase)
            || host.Equals("mediafilez.forgecdn.net", StringComparison.OrdinalIgnoreCase))
        {
            list.Add((new Uri(McimBase + path + source.Query), true));
            list.Add((source, false));
            return list;
        }

        if (host.Equals("zkitefly.github.io", StringComparison.OrdinalIgnoreCase)
            && path.StartsWith("/unlisted-versions-of-minecraft/", StringComparison.OrdinalIgnoreCase))
        {
            var rel = path["/unlisted-versions-of-minecraft".Length..];
            list.Add((new Uri("https://alist.8mi.tech/d/mirror/unlisted-versions-of-minecraft/Auto" + rel + source.Query), true));
            list.Add((source, false));
            return list;
        }

        list.Add((source, false));
        return list;
    }

    private static bool IsValidJsonPayload(byte[] bytes)
    {
        if (bytes.Length < 2) return false;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            return doc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        }
        catch
        {
            return false;
        }
    }

    private static HttpRequestMessage CloneRequest(HttpRequestMessage source, Uri uri)
    {
        var clone = new HttpRequestMessage(source.Method, uri)
        {
            Version = source.Version,
            VersionPolicy = source.VersionPolicy
        };
        foreach (var header in source.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return clone;
    }
}
