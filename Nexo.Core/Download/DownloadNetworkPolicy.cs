using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Download;

internal static class DownloadNetworkPolicy
{
    internal static readonly HttpRequestOptionsKey<bool> DirectAddress = new("Nexo.CustomAddress");

    internal static void ApplyHttpVersion(HttpRequestMessage request, int mode, bool smallOrBatch)
    {
        var http2 = mode == 2 || mode == 0 && smallOrBatch && request.Headers.Range is null;
        request.Version = http2 ? HttpVersion.Version20 : HttpVersion.Version11;
        request.VersionPolicy = http2 ? HttpVersionPolicy.RequestVersionOrLower : HttpVersionPolicy.RequestVersionExact;
    }

    // Preference belongs to this settings snapshot. A change of proxy/source starts a new measurement.
    private static readonly ConditionalWeakTable<DownloadSettings, object> FastOfficial = new();

    internal static void ObserveOfficialManifest(DownloadSettings settings, TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.FromSeconds(4)) FastOfficial.GetOrCreateValue(settings);
    }

    internal static int SourceSelection(DownloadSettings settings, bool catalogue = false)
    {
        var mode = catalogue ? settings.VersionListSource : settings.FileSource;
        if (mode != 1) return mode;
        return settings.PinnedSourceId switch { "official" => 2, "bmclapi" => 0, _ => 1 };
    }

    internal static int GameMode(DownloadSettings settings, bool catalogue = false)
    {
        var mode = SourceSelection(settings, catalogue);
        return mode == 1 && FastOfficial.TryGetValue(settings, out _) ? 2 : mode;
    }

    internal static int CommunityMode(DownloadSettings settings) =>
        settings.PinnedSourceId == "modrinth" && settings.CommunitySource == 0 ? 2 : settings.CommunitySource;

    internal static bool IsCommunityFile(Uri source) =>
        source.Host is "cdn.modrinth.com" or "edge.forgecdn.net" or "mediafilez.forgecdn.net";

    internal static bool IsMirror(Uri uri) => uri.Host is "bmclapi2.bangbang93.com" or "mod.mcimirror.top"
        or "mirrors.cloud.tencent.com" or "alist.8mi.tech";

    // Some version manifests already contain a mirror URL. Restore known public paths first
    // so "only official" and fallback use the same origin as an unmodified official manifest.
    private static Uri? OriginalFile(Uri uri)
    {
        if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
        var path = uri.AbsolutePath;
        Uri At(string host, string suffix) => new("https://" + host + suffix + uri.Query);
        if (uri.Host == "bmclapi2.bangbang93.com")
        {
            if (path.StartsWith("/v1/packages/", StringComparison.Ordinal) || path.StartsWith("/mc/game/", StringComparison.Ordinal))
                return At("piston-meta.mojang.com", path);
            if (path.StartsWith("/v1/objects/", StringComparison.Ordinal)) return At("piston-data.mojang.com", path);
            if (path.StartsWith("/assets/", StringComparison.Ordinal)) return At("resources.download.minecraft.net", path[7..]);
            if (path.StartsWith("/libraries/", StringComparison.Ordinal)) return At("libraries.minecraft.net", path[10..]);
            if (path.StartsWith("/maven/", StringComparison.Ordinal))
            {
                var maven = path[6..];
                if (maven.StartsWith("/net/neoforged/", StringComparison.Ordinal)) return At("maven.neoforged.net", "/releases" + maven);
                if (maven.StartsWith("/net/minecraftforge/", StringComparison.Ordinal)) return At("maven.minecraftforge.net", maven);
                if (maven.StartsWith("/net/fabricmc/", StringComparison.Ordinal)) return At("maven.fabricmc.net", maven);
                if (maven.StartsWith("/net/legacyfabric/", StringComparison.Ordinal)) return At("maven.legacyfabric.net", maven);
                if (maven.StartsWith("/org/quiltmc/", StringComparison.Ordinal)) return At("maven.quiltmc.org", "/repository/release" + maven);
                if (maven.StartsWith("/repository/release/org/quiltmc/", StringComparison.Ordinal)) return At("maven.quiltmc.org", maven);
                return At("libraries.minecraft.net", maven);
            }
        }
        if (uri.Host == "mod.mcimirror.top")
        {
            if (path.StartsWith("/data/", StringComparison.Ordinal)) return At("cdn.modrinth.com", path);
            if (path.StartsWith("/files/", StringComparison.Ordinal)) return At("edge.forgecdn.net", path);
        }
        const string archive = "/d/mirror/unlisted-versions-of-minecraft/Auto/";
        if (uri.Host == "alist.8mi.tech" && path.StartsWith(archive, StringComparison.Ordinal))
            return At("zkitefly.github.io", "/unlisted-versions-of-minecraft/" + path[archive.Length..]);
        return null;
    }

    internal static List<(Uri Uri, bool IsMirror)> FileCandidates(Uri source, DownloadSettings settings, bool catalogue = false)
    {
        if (source is { Scheme: "http", IsDefaultPort: true, UserInfo.Length: 0 } &&
            source.Host is "resources.download.minecraft.net" or "libraries.minecraft.net" or "launcher.mojang.com" or "launchermeta.mojang.com")
            source = new UriBuilder(source) { Scheme = "https", Port = -1 }.Uri;
        var original = IsMirror(source) ? OriginalFile(source) : source;
        var community = source.Host == "mod.mcimirror.top" || IsCommunityFile(source);
        var mode = community ? CommunityMode(settings) : GameMode(settings, catalogue);
        if (original is null) return mode == 3 ? [] : [(source, true)];
        if (original.Scheme != Uri.UriSchemeHttps || !original.IsDefaultPort || original.UserInfo.Length != 0) return [(original, false)];
        var choices = MinecraftMirrorFallbackHandler.BuildCandidateUris(original, mode != 3);
        if (source != original && mode != 3)
        {
            choices.RemoveAll(x => x.Uri == source);
            choices.Insert(0, (source, true));
        }
        if (mode == 2 || community && mode == 1) choices = choices.OrderBy(x => x.IsMirror).ToList();
        return choices;
    }

    internal static string[] ExpandFileUrls(IReadOnlyList<string> urls, DownloadSettings settings)
    {
        var result = new List<string>();
        var community = urls.Any(url => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (IsCommunityFile(uri) || uri.Host == "mod.mcimirror.top"));
        foreach (var url in urls)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) continue;
            foreach (var candidate in FileCandidates(uri, settings)) result.Add(candidate.Uri.AbsoluteUri);
        }
        if (community) return OrderedUrls(result, CommunityMode(settings), true);
        return GameUrls(result, settings, GameMode(settings));
    }

    internal static string[] GameUrls(IEnumerable<string> urls, DownloadSettings settings, int mode)
    {
        var result = OrderedUrls(urls, mode);
        if (settings.PinnedSourceId == "bmclapi" && mode == 0)
            return [.. result.OrderByDescending(x => x.StartsWith("https://bmclapi2.bangbang93.com/", StringComparison.Ordinal))];
        return result;
    }

    internal static string[] OrderedUrls(IEnumerable<string> urls, int mode, bool community = false)
    {
        static bool Mirror(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && IsMirror(uri);
        var unique = urls.Distinct(StringComparer.Ordinal);
        if (mode == 3) return [.. unique.Where(url => !Mirror(url))];
        if (mode == 2 || community && mode == 1) return [.. unique.OrderBy(Mirror)];
        return [.. unique.OrderByDescending(Mirror)];
    }

    internal static Uri? CommunityMirror(HttpRequestMessage request)
    {
        if (request.RequestUri is not { Scheme: "https", IsDefaultPort: true } uri
            || (request.Method != HttpMethod.Get && request.Method != HttpMethod.Post)
            || uri.UserInfo.Length > 0 || request.Headers.Authorization is not null || request.Headers.Contains("Cookie")
            || request.Headers.Contains("X-Api-Key") || request.Headers.Range is not null
            || request.Options.TryGetValue(DirectAddress, out var bypass) && bypass) return null;
        var path = uri.AbsolutePath;
        if (request.Method == HttpMethod.Post && path is not ("/v2/version_files" or "/v2/version_files/update")) return null;
        if (uri.Host == "api.modrinth.com" && path.StartsWith("/v2/", StringComparison.Ordinal)
            && (path.StartsWith("/v2/project", StringComparison.Ordinal) || path.StartsWith("/v2/version", StringComparison.Ordinal)
                || path is "/v2/search" or "/v2/tag/loader"))
            return new Uri("https://mod.mcimirror.top/modrinth" + uri.PathAndQuery);
        return null;
    }

    internal static async Task<HttpResponseMessage> SendCommunityAsync(HttpMessageInvoker transport, HttpRequestMessage source,
        Uri mirror, int mode, CancellationToken ct)
    {
        var official = source.RequestUri!;
        Uri[] targets = mode switch
        {
            0 => [mirror, mirror, official],
            1 => [official, mirror, official, mirror],
            2 => [official, official, mirror],
            _ => [official, official]
        };
        var body = source.Content is null ? null : await source.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        for (var i = 0; i < targets.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var final = i == targets.Length - 1;
            using var attempt = new HttpRequestMessage(source.Method, targets[i])
            {
                Version = source.Version, VersionPolicy = source.VersionPolicy
            };
            if (body is not null)
            {
                attempt.Content = new ByteArrayContent(body);
                attempt.Content.Headers.ContentType = source.Content?.Headers.ContentType;
            }
            attempt.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (!final) budget.CancelAfter(TimeSpan.FromMilliseconds(i == 0 ? 1900 : 2500));
            try
            {
                var response = await transport.SendAsync(attempt, budget.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    // Reject HTML maintenance pages and truncated JSON before handing data to the parser.
                    try
                    {
                        await response.Content.LoadIntoBufferAsync(32 * 1024 * 1024, budget.Token).ConfigureAwait(false);
                        var bytes = await response.Content.ReadAsByteArrayAsync(budget.Token).ConfigureAwait(false);
                        if (bytes.Length > 0)
                        {
                            using var json = JsonDocument.Parse(bytes);
                            if (json.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                                throw new JsonException("资源接口返回的内容无效。");
                        }
                        else throw new JsonException("资源接口没有返回内容。");
                        response.RequestMessage = source;
                        return response;
                    }
                    catch { response.Dispose(); throw; }
                }
                if (final || targets[i] == official && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
                {
                    response.RequestMessage = source;
                    return response;
                }
                response.Dispose();
            }
            catch (Exception ex) when (!final && !ct.IsCancellationRequested
                && ex is HttpRequestException or IOException or OperationCanceledException or JsonException) { }
        }
        throw new HttpRequestException("无法获取资源信息。");
    }
}
