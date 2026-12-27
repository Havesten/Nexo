using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private const string LabyApi = "https://releases.r2.labymod.net/api/v1";
    private sealed record LabyRelease(string Channel, string Version, string Commit, JsonObject Manifest)
    {
        public string Id => $"{Channel}-{Version}";
        public bool Supports(string game) => Manifest["minecraftVersions"] is JsonArray versions
            && versions.Any(v => v?["version"]?.ToString() == game);
    }

    private readonly ConcurrentDictionary<string, (DateTimeOffset At, LabyRelease Value)> _labyReleases = new();

    private async Task<JsonObject> GetLabyObjectAsync(string relative, CancellationToken ct)
    {
        var json = await TryGetSingleStringAsync($"{LabyApi}/{relative}", static s => s.TrimStart().StartsWith('{'), ct)
            .ConfigureAwait(false) ?? throw new IOException("无法获取 LabyMod 版本信息。");
        return JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("LabyMod 版本信息格式错误。");
    }

    private async Task<LabyRelease?> ReadLabyReleaseAsync(string channel, bool refresh, CancellationToken ct)
    {
        if (!refresh && _labyReleases.TryGetValue(channel, out var cached)
            && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(15)) return cached.Value;
        try
        {
            var manifest = await GetLabyObjectAsync($"manifest/{channel}/latest.json", ct).ConfigureAwait(false);
            var version = manifest["labyModVersion"]?.ToString();
            var commit = manifest["commitReference"]?.ToString();
            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(commit)
                || !commit.All(char.IsAsciiLetterOrDigit)) return null;
            var release = new LabyRelease(channel, VersionProfile.RequireName(version), commit, manifest);
            _labyReleases[channel] = (DateTimeOffset.UtcNow, release);
            return release;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { return null; }
    }

    private async Task<ImmutableArray<LoaderVersionOption>> FetchLabyModVersionsAsync(string game, bool refresh, CancellationToken ct)
    {
        var manifests = await Task.WhenAll(ReadLabyReleaseAsync("production", refresh, ct),
            ReadLabyReleaseAsync("snapshot", refresh, ct)).ConfigureAwait(false);
        if (manifests.All(x => x is null)) throw new IOException("无法获取 LabyMod 版本列表。");
        return manifests.OfType<LabyRelease>().Where(x => x.Supports(game)).Select(x =>
        {
            var stable = x.Channel == "production";
            var label = stable ? "正式版" : "快照版";
            return new LoaderVersionOption(x.Id, $"{x.Version} {label}", stable, stable, label,
                Branch: x.Channel, DownloadUrl: $"https://releases.labymod.net/api/v1/installer/{x.Channel}/java",
                FileName: stable ? "LabyMod4ProductionInstaller.jar" : "LabyMod4SnapshotInstaller.jar");
        }).ToImmutableArray();
    }

    private async Task<LoaderInfo> InstallLabyModAsync(string runtime, string game, string version,
        IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var channel = version.StartsWith("snapshot-", StringComparison.OrdinalIgnoreCase) ? "snapshot" : "production";
        var release = await ReadLabyReleaseAsync(channel, false, ct).ConfigureAwait(false)
            ?? throw new IOException("无法读取 LabyMod 发布信息。");
        if (!release.Supports(game)) throw new InvalidDataException($"LabyMod 不支持 Minecraft {game}。");
        if (version != release.Id && version != release.Version)
            throw new InvalidDataException("所选 LabyMod 版本已更新，请刷新列表后重新选择。");
        var manifestTask = GetLabyObjectAsync($"download/manifest/labymod4/{channel}/{Uri.EscapeDataString(game)}/{release.Commit}.json", ct);
        var librariesTask = GetLabyObjectAsync($"libraries/{channel}.json", ct);
        await Task.WhenAll(manifestTask, librariesTask).ConfigureAwait(false);
        var profile = await manifestTask.ConfigureAwait(false);
        var metadata = await librariesTask.ConfigureAwait(false);
        if (profile["libraries"] is not JsonArray original || metadata["libraries"] is not JsonArray required
            || string.IsNullOrWhiteSpace(profile["mainClass"]?.ToString())
            || (profile["_minecraftVersion"] is { } listed && listed.ToString() != game))
            throw new InvalidDataException("LabyMod 客户端清单不完整或游戏版本不匹配。");

        var isolated = new HashSet<string>(StringComparer.Ordinal);
        if (metadata["isolated_libraries"] is JsonArray replacements)
            foreach (var entry in replacements.OfType<JsonObject>())
                if (entry["versions"] is JsonArray versions && versions.Any(v => v?.ToString() == game)
                    && entry["name"]?.ToString() is { Length: > 0 } name) isolated.Add(name);

        for (var i = original.Count - 1; i >= 0; --i)
        {
            var parts = original[i]?["name"]?.ToString().Split(':');
            if (parts is ["org.lwjgl" or "org.lwjgl.lwjgl", var artifact, ..] && isolated.Contains(artifact))
                original.RemoveAt(i);
        }

        var additions = new JsonArray();
        foreach (var library in required.OfType<JsonObject>())
        {
            var name = library["name"]?.ToString() ?? "";
            var url = library["url"]?.ToString() ?? "";
            const string baseUrl = "https://releases.r2.labymod.net/libraries/";
            if (name.Length == 0 || !url.StartsWith(baseUrl, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("LabyMod 返回了无效的依赖信息。");
            var path = Uri.UnescapeDataString(url[baseUrl.Length..]);
            _ = ResolveLibraryFile(runtime, path);
            additions.Add(LabyLibrary(name, url, path, library));
        }

        // Keep the revisions separate. Installing a snapshot must not replace another profile's core.
        var key = $"4-{channel}-{release.Commit}";
        if (release.Manifest["sha1"]?.ToString() is not { Length: 40 } digest || !digest.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("LabyMod 缺少完整的客户端校验值。");
        // This endpoint occasionally reports the size before jar finalization.
        // Require its published SHA-1, then store the verified size in the local profile.
        var core = LabyLibrary($"net.labymod:LabyMod:{key}",
            $"{LabyApi}/download/labymod4/{channel}/{release.Commit}.jar", $"net/labymod/LabyMod/{key}/LabyMod-{key}.jar", release.Manifest);
        core["downloads"]!["artifact"]!.AsObject().Remove("size");
        additions.Add(core);
        MergeSecondaryProfileJson(profile, new JsonObject { ["libraries"] = additions });
        profile["clientVersion"] = game;
        profile["id"] = $"labymod-{release.Commit}-{game}";
        profile["labymod_data"] = new JsonObject
        {
            ["channelType"] = channel, ["commitReference"] = release.Commit, ["version"] = release.Version, ["versionType"] = "release"
        };
        progress?.Report(new("准备依赖", 89, 100, "正在校验 LabyMod 运行库…"));
        using var doc = JsonDocument.Parse(profile.ToJsonString());
        await DownloadProfileLibrariesAsync(doc.RootElement, runtime, ct).ConfigureAwait(false);
        var coreFile = profile["libraries"]!.AsArray().OfType<JsonObject>()
            .Single(x => x["name"]?.ToString() == $"net.labymod:LabyMod:{key}")["downloads"]!["artifact"]!;
        coreFile["size"] = new FileInfo(ResolveLibraryFile(runtime, coreFile["path"]!.ToString())).Length;
        progress?.Report(new("准备资源", 93, 100, "正在下载 LabyMod 资源…"));
        var data = Path.Combine(runtime, "labymod-neo");
        Directory.CreateDirectory(Path.Combine(data, "libraries"));
        Directory.CreateDirectory(Path.Combine(data, "assets"));
        if (release.Manifest["assets"] is JsonObject assets)
        {
            var dir = Directory.CreateDirectory(Path.Combine(data, "assets")).FullName;
            var concurrency = await GetConfiguredDownloadConcurrencyAsync(ct).ConfigureAwait(false);
            await Parallel.ForEachAsync(assets, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct },
                async (entry, token) =>
                {
                    var name = VersionProfile.RequireName(entry.Key);
                    var sha1 = entry.Value?.ToString() ?? "";
                    if (sha1.Length != 40 || !sha1.All(char.IsAsciiHexDigit)) throw new InvalidDataException("LabyMod 资源校验信息错误。");
                    var url = $"{LabyApi}/download/assets/labymod4/{channel}/{release.Commit}/{Uri.EscapeDataString(name)}/{sha1}.jar";
                    var file = Path.Combine(dir, name + ".jar");
                    if (!await IsValidLibraryAsync(file, null, sha1, token).ConfigureAwait(false)
                        && !await DownloadFileWithVerificationAsync([url], file, sha1, null, token).ConfigureAwait(false))
                        throw new IOException($"无法下载或校验 LabyMod 资源 {name}。");
                }).ConfigureAwait(false);
        }

        var id = VersionProfile.RequireName(profile["id"]!.ToString());
        var folder = Directory.CreateDirectory(Path.Combine(runtime, "versions", id)).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, id + ".json"), profile.ToJsonString(), ct).ConfigureAwait(false);
        return new LoaderInfo(LoaderType.LabyMod, release.Id);
    }

    private static JsonObject LabyLibrary(string name, string url, string path, JsonObject metadata) => new()
    {
        ["name"] = name,
        ["downloads"] = new JsonObject
        {
            ["artifact"] = new JsonObject
            {
                ["url"] = url, ["path"] = path, ["sha1"] = metadata["sha1"]?.DeepClone(), ["size"] = metadata["size"]?.DeepClone()
            }
        }
    };
}
