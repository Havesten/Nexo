using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CmlLib.Core;
using CmlLib.Core.Version;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Core.Download;

internal static class GameVersionCatalog
{
    internal const string Archive = "https://zkitefly.github.io/unlisted-versions-of-minecraft/";
    private const string ArchiveMirror = "https://alist.8mi.tech/d/mirror/unlisted-versions-of-minecraft/Auto/";
    internal const int MaxManifestSize = 8 * 1024 * 1024;

    internal static string CacheFile(int mode) =>
        Path.Combine(NexoPaths.CacheDirectory, mode == 1 ? "version-manifest-v2.json" : $"version-manifest-v2-{mode}.json");

    internal static ImmutableArray<GameVersionManifestItem> Parse(string json, bool archived = false)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("versions", out var vers)
            || vers.ValueKind != JsonValueKind.Array) return [];
        var items = ImmutableArray.CreateBuilder<GameVersionManifestItem>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in vers.EnumerateArray())
        {
            if (v.ValueKind != JsonValueKind.Object) continue;
            string? Text(string key) => v.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var id = Text("id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            try { VersionProfile.RequireName(id); }
            catch (InvalidDataException) { continue; }
            var type = Text("type") ?? "release";
            var url = Text("url");
            var date = DateTimeOffset.TryParse(Text("releaseTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var rt) ? rt : DateTimeOffset.MinValue;
            if (archived)
            {
                if (type is not ("old_alpha" or "old_beta" or "pending" or "snapshot") || date == DateTimeOffset.MinValue
                    || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    || !(uri.AbsoluteUri.StartsWith(Archive + "files/", StringComparison.Ordinal) ||
                         uri.AbsoluteUri.StartsWith(ArchiveMirror + "files/", StringComparison.Ordinal))
                    || !uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                url = uri.AbsoluteUri.Replace(ArchiveMirror, Archive, StringComparison.Ordinal);
            }
            if (ids.Add(id)) items.Add(new(id, type, date, url, Text("sha1")) { IsUnlisted = archived });
        }
        return items.ToImmutable();
    }

    internal static async Task SaveAsync(string path, string data, CancellationToken ct)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(temp, data, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally { try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    internal static async Task<ImmutableArray<GameVersionManifestItem>> LoadAsync(
        HttpClient http, DownloadSettings settings, bool archived, bool refresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var mode = DownloadNetworkPolicy.SourceSelection(settings, catalogue: true);
        if (archived && mode == 3) return [];
        var file = archived ? Path.Combine(NexoPaths.CacheDirectory, "uvmc-download.json") : CacheFile(mode);
        ImmutableArray<GameVersionManifestItem> cached = [];
        try
        {
            var info = new FileInfo(file);
            if (info.Exists && info.Length <= MaxManifestSize)
            {
                cached = Parse(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false), archived);
                if (!refresh && !cached.IsEmpty && (DateTime.UtcNow - info.LastWriteTimeUtc) <
                    (archived ? TimeSpan.FromDays(7) : TimeSpan.FromHours(12))) return cached;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }

        string[] urls = archived ? [Archive + "version_manifest.json", ArchiveMirror + "version_manifest.json"]
            : ["https://piston-meta.mojang.com/mc/game/version_manifest_v2.json", "https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json"];
        var ordered = DownloadNetworkPolicy.GameUrls(urls, settings, mode == 1 ? 2 : mode);
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        race.CancelAfter(TimeSpan.FromSeconds(archived ? 4 : mode is 2 or 3 ? 10 : 6));
        var token = race.Token;
        async Task<(ImmutableArray<GameVersionManifestItem> List, string Data)?> Fetch(string url)
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                var bytes = await FetchAsync(http, new Uri(url), settings, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var json = Encoding.UTF8.GetString(bytes);
                var list = Parse(json, archived);
                if (list.IsEmpty) return null;
                if (!archived && url == urls[0])
                    DownloadNetworkPolicy.ObserveOfficialManifest(settings, System.Diagnostics.Stopwatch.GetElapsedTime(started));
                return (list, json);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException) { return null; }
        }

        var primary = Fetch(ordered[0]);
        var tasks = new List<Task<(ImmutableArray<GameVersionManifestItem> List, string Data)?>> { primary };
        if (ordered.Length > 1)
        {
            await Task.WhenAny(primary, Task.Delay(archived ? 750 : 1500, token)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!token.IsCancellationRequested && (!primary.IsCompletedSuccessfully || primary.Result is null))
                foreach (var next in ordered.Skip(1)) tasks.Add(Fetch(next));
        }
        while (tasks.Count > 0)
        {
            Task<(ImmutableArray<GameVersionManifestItem> List, string Data)?> finished;
            try { finished = await Task.WhenAny(tasks).WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
            tasks.Remove(finished);
            ct.ThrowIfCancellationRequested();
            if (await finished.ConfigureAwait(false) is not { } result) continue;
            race.Cancel();
            await SaveAsync(file, result.Data, ct).ConfigureAwait(false);
            return result.List;
        }
        ct.ThrowIfCancellationRequested();
        return cached;
    }

    internal static async Task<byte[]> FetchAsync(HttpClient client, Uri uri, DownloadSettings settings, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Options.Set(DownloadNetworkPolicy.DirectAddress, true);
        DownloadNetworkPolicy.ApplyHttpVersion(req, settings.HttpMode, true);
        using var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(MaxManifestSize, ct).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Local versions override online IDs, including renamed or modified vanilla profiles.</summary>
    internal static async Task<IVersion> ResolveAsync(MinecraftLauncher launcher, string id, CancellationToken ct)
    {
        if (launcher.GameInstaller is not VerifiedGameInstaller installer)
            return await launcher.GetVersionAsync(id, ct).ConfigureAwait(false);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selectedFolder = id;
        string? explicitJar = null;
        var hasForge = false;
        string? baseFolder = null;
        IVersion? first = null, child = null;
        while (!string.IsNullOrWhiteSpace(id))
        {
            ct.ThrowIfCancellationRequested();
            VersionProfile.RequireName(id);
            if (!visited.Add(id) || visited.Count > VersionProfile.MaxInheritance) throw new InvalidDataException("游戏版本配置循环继承或层级过多。");
            var file = Path.Combine(launcher.MinecraftPath.Versions, id, id + ".json");
            baseFolder = id;
            IVersion version;
            if (File.Exists(file))
            {
                var doc = await VersionProfile.ReadLocalAsync(file, id, ct).ConfigureAwait(false);
                version = new JsonVersion(doc, new JsonVersionParserOptions());
                if (version.InheritsFrom is { Length: > 0 })
                    hasForge |= VersionProfile.Parse(doc.RootElement, id).Loaders.Any(l => l.Type is LoaderType.Forge or LoaderType.NeoForge);
            }
            else
            {
                var client = installer.Client;
                var settings = installer.Settings;
                var item = await FindVersionAsync(client, settings, id, ct).ConfigureAwait(false);
                version = await DownloadProfileAsync(client, settings, item, file, ct).ConfigureAwait(false);
            }
            if (version.Jar is { Length: > 0 } jar)
            {
                VersionProfile.RequireName(jar);
                explicitJar ??= jar;
            }
            if (version.AssetIndex?.Id is { Length: > 0 } asset) VersionProfile.RequireName(asset);
            if (child is not null) child.ParentVersion = version;
            first ??= version;
            child = version;
            id = version.InheritsFrom ?? "";
        }
        if (first is null || baseFolder is null) throw new InvalidDataException("游戏版本名称为空。");

        // A renamed folder owns its jar. Ordinary inherited versions share the base client. Forge
        // since 1.17 expects the jar in the loader directory; explicit 'jar' takes precedence.
        var useChild = hasForge && MinecraftVersionHelper.IsAtLeast(child!.Id, "1.17", snapshotDefault: false);
        var target = explicitJar ?? (useChild || first.Client is not null ? selectedFolder : baseFolder);
        if (first.MainJarId == target) return first;
        var copy = first.ToMutableVersion();
        copy.MainJarId = target;
        return copy;
    }

    internal static async Task<GameVersionManifestItem> FindVersionAsync(
        HttpClient client, DownloadSettings settings, string id, CancellationToken ct)
    {
        VersionProfile.RequireName(id);
        var mode = DownloadNetworkPolicy.SourceSelection(settings, catalogue: true);
        var known = new FileInfo(CacheFile(mode));
        var recent = known.Exists && known.Length <= MaxManifestSize && DateTime.UtcNow - known.LastWriteTimeUtc < TimeSpan.FromHours(12);
        var primary = await LoadAsync(client, settings, false, false, ct).ConfigureAwait(false);
        var item = primary.FirstOrDefault(x => x.Id == id && x.ManifestUrl is not null);
        if (item is not null) return item;
        if (mode != 3)
        {
            var unlisted = await LoadAsync(client, settings, true, false, ct).ConfigureAwait(false);
            item = unlisted.FirstOrDefault(x => x.Id == id);
            if (item is not null) return item;
        }
        // A just-released version might have been requested by a modpack while our list is still fresh.
        if (recent)
        {
            primary = await LoadAsync(client, settings, false, true, ct).ConfigureAwait(false);
            item = primary.FirstOrDefault(x => x.Id == id && x.ManifestUrl is not null);
            if (item is not null) return item;
        }
        throw new InvalidDataException($"找不到 Minecraft {id} 的版本清单，请刷新游戏版本列表或检查下载源。");
    }

    internal static bool IsArchivedProfile(string? link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var url) &&
        (url.AbsoluteUri.StartsWith(Archive + "files/", StringComparison.Ordinal) ||
         url.AbsoluteUri.StartsWith(ArchiveMirror + "files/", StringComparison.Ordinal));

    internal static bool IsGameBinaryUrl(Uri url) =>
        url is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (url.Host is "piston-data.mojang.com" or "launcher.mojang.com" or "launcher.mojang.net" or
            "resources.download.minecraft.net" or "bmclapi2.bangbang93.com" or "s3.amazonaws.com" ||
            IsArchivedProfile(url.AbsoluteUri));

    internal static async Task<IVersion> DownloadProfileAsync(HttpClient client, DownloadSettings settings,
        GameVersionManifestItem item, string? file, CancellationToken ct, Action<ReadOnlyMemory<byte>>? preview = null)
    {
        if (!Uri.TryCreate(item.ManifestUrl, UriKind.Absolute, out var url) || url is not { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 }
            || (item.IsUnlisted ? !url.AbsoluteUri.StartsWith(Archive + "files/", StringComparison.Ordinal)
                : url.Host is not ("piston-meta.mojang.com" or "launchermeta.mojang.com" or "bmclapi2.bangbang93.com")))
            throw new InvalidDataException($"Minecraft {item.Id} 的版本清单地址无效。");
        Exception? error = null;
        foreach (var (address, mirror) in DownloadNetworkPolicy.FileCandidates(url, settings))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(mirror ? 8 : 25));
                var bytes = await FetchAsync(client, address, settings, timeout.Token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(item.Sha1) &&
                    !Convert.ToHexString(SHA1.HashData(bytes)).Equals(item.Sha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("版本清单校验失败。");
                if (item.IsUnlisted) bytes = NormalizeArchiveProfile(bytes);
                var version = new JsonVersion(JsonDocument.Parse(bytes), new JsonVersionParserOptions { SkipError = false });
                if (version.Id != item.Id || string.IsNullOrWhiteSpace(version.MainClass) ||
                    version.Client is not { Size: > 0, Sha1.Length: 40 } clientInfo || !clientInfo.Sha1.All(char.IsAsciiHexDigit)
                    || !Uri.TryCreate(clientInfo.Url, UriKind.Absolute, out var jar) || !IsGameBinaryUrl(jar)
                    || version.MainClass.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '$'))
                    || !string.IsNullOrWhiteSpace(version.InheritsFrom) || !string.IsNullOrWhiteSpace(version.Jar))
                    throw new InvalidDataException("版本清单与下载的游戏不匹配或缺少客户端信息。");
                if (version.AssetIndex?.Id is { Length: > 0 } index) VersionProfile.RequireName(index);
                if (file == null)
                {
                    preview?.Invoke(bytes);
                    return version;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var temporary = file + ".part-" + Guid.NewGuid().ToString("N");
                try
                {
                    await File.WriteAllBytesAsync(temporary, bytes, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    File.Move(temporary, file, overwrite: false);
                }
                finally { File.Delete(temporary); }
                return version;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException
                or OperationCanceledException or InvalidDataException or ArgumentException or InvalidOperationException) { error = ex; }
        }
        throw new IOException($"获取 Minecraft {item.Id} 版本清单失败：{error?.Message}", error);
    }

    internal static byte[] NormalizeArchiveProfile(byte[] data)
    {
        // Several pre-launcher manifests encode numeric file sizes as strings.
        var root = JsonNode.Parse(data) as JsonObject ?? throw new InvalidDataException("历史版本清单格式错误。");
        static void Normalize(JsonNode? node)
        {
            if (node is JsonArray array) foreach (var element in array) Normalize(element);
            if (node is not JsonObject obj) return;
            if (obj["size"] is JsonValue size && size.TryGetValue<string>(out var value) && long.TryParse(value, out var number))
                obj["size"] = number;
            foreach (var (_, child) in obj) Normalize(child);
        }
        Normalize(root);
        return JsonSerializer.SerializeToUtf8Bytes(root);
    }
}
