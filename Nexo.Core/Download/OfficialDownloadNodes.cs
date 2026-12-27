using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Download;

internal sealed record DownloadNode(string Host, IPAddress Address, double MedianMs, double AverageMs, int Successes,
    double? BytesPerSecond = null)
{
    internal bool IsV6 => Address.AddressFamily == AddressFamily.InterNetworkV6;
}

internal readonly record struct NodeTestProgress(int Done, int Total, string Host, double? Speed = null);

/// <summary>Latency and bounded transfer measurements for the game's own HTTPS download endpoints.</summary>
internal static class OfficialDownloadNodes
{
    internal const int Rounds = 15, Parallelism = 8, MaxSamples = 3, TopPerFamily = 5, SampleLimit = 1024 * 1024;
    internal sealed record Target(string Group, string Host, string? Payload = null);
    // Immutable client, asset and loader versions provide a stable file size across candidates.
    internal static readonly Target[] Targets =
    [
        new("Minecraft", "launchermeta.mojang.com", "/mc/game/version_manifest.json"),
        new("Minecraft", "piston-meta.mojang.com", "/mc/game/version_manifest_v2.json"),
        new("Minecraft", "piston-data.mojang.com", "/v1/objects/30c73b1c5da787909b2f73340419fdf13b9def88/client.jar"),
        new("Minecraft", "launcher.mojang.com"),
        new("Minecraft", "libraries.minecraft.net", "/com/google/guava/guava/32.1.2-jre/guava-32.1.2-jre.jar"),
        new("Minecraft", "resources.download.minecraft.net", "/66/666999116c467f10622db1527a06ddc0a6efad2a"),
        new("加载器", "files.minecraftforge.net"),
        new("加载器", "maven.minecraftforge.net", "/net/minecraftforge/forge/1.20.1-47.2.0/forge-1.20.1-47.2.0-installer.jar"),
        new("加载器", "maven.neoforged.net", "/releases/net/neoforged/neoforge/20.4.167/neoforge-20.4.167-installer.jar"),
        new("加载器", "maven.fabricmc.net", "/net/fabricmc/fabric-loader/0.15.0/fabric-loader-0.15.0.jar"),
        new("加载器", "meta.fabricmc.net"),
        new("CurseForge", "api.curseforge.com"),
        new("CurseForge", "edge.forgecdn.net"),
        new("CurseForge", "mediafilez.forgecdn.net"),
        new("Modrinth", "api.modrinth.com"),
        new("Modrinth", "cdn.modrinth.com", "/data/P7dR8mSH/versions/xAFIszFy/fabric-api-0.116.19%2B1.21.1.jar")
    ];

    private static readonly Dictionary<string, Target> ByHost = Targets.ToDictionary(x => x.Host, StringComparer.OrdinalIgnoreCase);

    internal static bool IsProxied(NetworkSettings network, string host)
    {
        if (network.ProxyMode == ProxyMode.Direct) return false;
        if (network.ProxyMode == ProxyMode.Custom && MinecraftLauncherFactory.TryParseProxyUri(network.ProxyAddress, out _)) return true;
        try
        {
            var uri = new Uri($"https://{host}/");
            return !HttpClient.DefaultProxy.IsBypassed(uri) && HttpClient.DefaultProxy.GetProxy(uri) is { } proxy && proxy != uri;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or WebException) { return true; }
    }

    private static bool Public(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.IsIPv4MappedToIPv6) return false;
        var b = address.GetAddressBytes();
        if (b.Length == 16) return (b[0] & 0xe0) == 0x20 && address.ScopeId == 0;
        return b[0] is not (0 or 10 or 127 or >= 224)
            && !(b[0] == 169 && b[1] == 254 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
                b[0] == 192 && b[1] == 168 || b[0] == 100 && b[1] is >= 64 and <= 127 ||
                b[0] == 198 && b[1] is 18 or 19);
    }

    private static IPAddress? Valid(string? text, AddressFamily family) =>
        IPAddress.TryParse(text, out var address) && address.AddressFamily == family && Public(address) ? address : null;

    internal static NetworkSettings Normalize(NetworkSettings network)
    {
        if (network.DownloadNodes is not { Length: > 0 } pins)
            return network with { UseDownloadNodes = false, DownloadNodes = null };
        var valid = pins.Where(p => p is { Host.Length: > 0 } && ByHost.ContainsKey(p.Host))
            .DistinctBy(p => p.Host, StringComparer.OrdinalIgnoreCase)
            .Select(p => new DownloadNodePin(ByHost[p.Host].Host,
                Valid(p.IPv4, AddressFamily.InterNetwork)?.ToString(),
                Valid(p.IPv6, AddressFamily.InterNetworkV6)?.ToString()))
            .Where(p => p.IPv4 is not null || p.IPv6 is not null).ToArray();
        if (valid.Length == 0) return network with { UseDownloadNodes = false, DownloadNodes = null };
        return valid.SequenceEqual(pins) ? network : network with { DownloadNodes = valid };
    }

    internal static IPAddress[] Addresses(DownloadNodePin pin) =>
        new[] { Valid(pin.IPv4, AddressFamily.InterNetwork), Valid(pin.IPv6, AddressFamily.InterNetworkV6) }
            .OfType<IPAddress>().ToArray();

    internal static DownloadNodePin[] Best(IEnumerable<DownloadNode> nodes, bool speed)
    {
        return nodes.Where(n => n.Successes > 0 && ByHost.ContainsKey(n.Host)).GroupBy(n => n.Host).Select(group =>
        {
            string? Pick(bool ipv6) => group.Where(n => n.IsV6 == ipv6)
                .OrderByDescending(n => speed ? n.BytesPerSecond ?? 0 : 0)
                .ThenBy(n => n.MedianMs).ThenBy(n => n.AverageMs).FirstOrDefault()?.Address.ToString();
            return new DownloadNodePin(group.Key, Pick(false), Pick(true));
        }).ToArray();
    }

    internal static DownloadNode FromSamples(string host, IPAddress address, List<double> samples)
    {
        if (samples.Count == 0) return new(host, address, double.PositiveInfinity, double.PositiveInfinity, 0);
        samples.Sort();
        var mid = samples.Count / 2;
        return new(host, address, (samples[(samples.Count - 1) / 2] + samples[mid]) / 2, samples.Average(), samples.Count);
    }

    internal static async Task<DownloadNode[]> MeasureLatencyAsync(NetworkSettings network,
        IProgress<NodeTestProgress>? progress, CancellationToken ct, string? onlyHost = null)
    {
        var endpoints = new List<(string Host, IPAddress Address)>();
        var parallel = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Parallelism };
        await Parallel.ForEachAsync(Targets.Where(x => onlyHost is null || x.Host == onlyHost), parallel, async (target, token) =>
        {
            // Only use the direct path when downloads to this host also use it.
            if (IsProxied(network, target.Host)) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(5000);
            try
            {
                var addresses = network.EnableDoH
                    ? await DohAddressResolver.ResolveAsync(target.Host, timeout.Token).ConfigureAwait(false)
                    : await Dns.GetHostAddressesAsync(target.Host, timeout.Token).ConfigureAwait(false);
                lock (endpoints)
                    endpoints.AddRange(addresses.Distinct().Where(Public).Select(address => (target.Host, address)));
            }
            catch (Exception ex) when (Recoverable(ex, token)) { }
        }).ConfigureAwait(false);

        var results = new DownloadNode[endpoints.Count];
        var completed = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, endpoints.Count), parallel, async (index, token) =>
        {
            var (host, address) = endpoints[index];
            var samples = new List<double>(Rounds);
            for (var round = 1; round <= Rounds; round++)
            {
                token.ThrowIfCancellationRequested();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(3000);
                try
                {
                    var started = Stopwatch.GetTimestamp();
                    using var socket = await DohAddressResolver.ConnectSocketAsync(address, 443, timeout.Token).ConfigureAwait(false);
                    await using var secure = new SslStream(new NetworkStream(socket), leaveInnerStreamOpen: false);
                    await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, timeout.Token)
                        .ConfigureAwait(false);
                    samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                catch (Exception ex) when (Recoverable(ex, token)) { }
                var abandon = round == 4 && samples.Count == 0;
                var count = Interlocked.Add(ref completed, abandon ? Rounds - round + 1 : 1);
                progress?.Report(new(count, endpoints.Count * Rounds, host));
                if (abandon || round == Rounds) break;
                await Task.Delay(150, token).ConfigureAwait(false);
            }
            results[index] = FromSamples(host, address, samples);
        }).ConfigureAwait(false);
        return results.OrderBy(n => n.Host).ThenBy(n => n.MedianMs).ThenBy(n => n.AverageMs).ToArray();
    }

    private static bool Recoverable(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is IOException or HttpRequestException or SocketException or AuthenticationException
            or OperationCanceledException or InvalidDataException;

    internal static DownloadNode[] Candidates(IEnumerable<DownloadNode> latency) => latency
        .Where(n => n.Successes > 0 && ByHost.TryGetValue(n.Host, out var target) && target.Payload is not null)
        .GroupBy(n => (n.Host, n.IsV6))
        .SelectMany(group => group.OrderBy(n => n.MedianMs).ThenBy(n => n.AverageMs).Take(TopPerFamily)).ToArray();

    internal static async Task<DownloadNode[]> MeasureSpeedAsync(DownloadNode[] latency, NetworkSettings network,
        IProgress<NodeTestProgress>? progress, CancellationToken ct)
    {
        var selected = Candidates(latency).Where(n => !IsProxied(network, n.Host)).ToArray();
        var speeds = new Dictionary<(string Host, IPAddress Address), double>();
        var completed = 0;
        foreach (var node in selected)
        {
            ct.ThrowIfCancellationRequested();
            var uri = new Uri($"https://{node.Host}{ByHost[node.Host].Payload}");
            using var client = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseProxy = false, UseCookies = false, MaxResponseDrainSize = 0,
                ConnectCallback = async (context, token) =>
                {
                    if (context.DnsEndPoint.Port != 443 || context.DnsEndPoint.Host != node.Host)
                        throw new HttpRequestException("下载地址已变更。");
                    return new NetworkStream(await DohAddressResolver.ConnectSocketAsync(node.Address, 443, token).ConfigureAwait(false), true);
                }
            }) { Timeout = Timeout.InfiniteTimeSpan };
            var speed = await SampleAsync(client, uri, value =>
                progress?.Report(new(++completed, selected.Length * MaxSamples, node.Host, value)), ct).ConfigureAwait(false);
            if (speed > 0) speeds[(node.Host, node.Address)] = speed;
        }
        ct.ThrowIfCancellationRequested();
        return latency.Select(n => n with { BytesPerSecond = speeds.TryGetValue((n.Host, n.Address), out var value) ? value : null }).ToArray();
    }

    internal static async Task<double> SampleAsync(HttpClient client, Uri uri, Action<double> report, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        long total = 0;
        double seconds = 0;
        try
        {
            for (var index = 0; index < MaxSamples; index++)
            {
                if (index > 0) await Task.Delay(120, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(2500);
                var count = 0;
                long start = 0;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    request.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
                    request.Headers.Range = new(0, SampleLimit - 1);
                    request.Headers.CacheControl = new() { NoCache = true };
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token)
                        .ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentType?.MediaType == "text/html") throw new InvalidDataException();
                    await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
                    start = Stopwatch.GetTimestamp();
                    while (count < SampleLimit)
                    {
                        var bytes = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(SampleLimit - count, 65536)), limit.Token)
                            .ConfigureAwait(false);
                        if (bytes <= 0) break;
                        count += bytes;
                    }
                }
                catch (Exception ex) when (Recoverable(ex, ct)) { }
                ct.ThrowIfCancellationRequested();
                if (count > 0)
                {
                    total += count;
                    seconds += Stopwatch.GetElapsedTime(start).TotalSeconds;
                }
                report(seconds > 0 ? total / seconds : 0);
            }
            return seconds > 0 ? total / seconds : 0;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
