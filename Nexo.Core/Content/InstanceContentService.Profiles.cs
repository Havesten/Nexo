using System.Text.Json;
using System.Text.Json.Nodes;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private static bool IsProfileRepository(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri is
        {
            Scheme: "https", IsDefaultPort: true, Query.Length: 0, UserInfo.Length: 0, Fragment.Length: 0,
            Host: "maven.fabricmc.net" or "maven.quiltmc.org" or "maven.legacyfabric.net"
        };

    // Fabric-style manifests put metadata directly on the library. Normalize
    // this once, so subsequent file repairs also know the exact Maven artifact.
    private async Task<string> CompleteProfileLibrariesAsync(string profileJson, CancellationToken ct)
    {
        if (JsonNode.Parse(profileJson) is not JsonObject root || root["libraries"] is not JsonArray libraries)
            return profileJson;
        var pending = new List<(JsonObject Library, string Path, string Url, string? Digest)>();
        foreach (var lib in libraries.OfType<JsonObject>())
        {
            if (lib["downloads"] is not null || lib["natives"] is not null ||
                lib["name"]?.GetValue<string>() is not { Length: > 0 } coordinate ||
                lib["url"]?.GetValue<string>() is not { Length: > 0 } repository || !IsProfileRepository(repository) ||
                BuildMavenRelativePath(coordinate) is not { } path || !path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                continue;
            _ = ResolveLibraryFile("", path);
            var url = repository.TrimEnd('/') + "/" + path;
            if (!IsProfileRepository(url)) throw new InvalidDataException($"运行库路径无效：{coordinate}");
            pending.Add((lib, path, url, lib["sha1"]?.GetValue<string>()?.Trim()));
        }
        if (pending.Count == 0) return profileJson;
        var policy = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        var results = new string?[pending.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, pending.Count), new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(policy.MaxConcurrentThreads, 1, 6), CancellationToken = ct
        }, async (i, token) =>
        {
            var item = pending[i];
            results[i] = item.Digest is { Length: > 0 } ? item.Digest :
                await TryReadMavenDigestAsync(item.Url, policy, token).ConfigureAwait(false);
        }).ConfigureAwait(false);
        for (var index = 0; index < pending.Count; index++)
        {
            var (library, path, url, _) = pending[index];
            var artifact = new JsonObject { ["path"] = path, ["url"] = url };
            if (results[index] is { Length: > 0 } sha1) artifact["sha1"] = sha1;
            if (library["size"] is JsonValue size && size.TryGetValue<long>(out var bytes) && bytes > 0)
                artifact["size"] = bytes;
            library["downloads"] = new JsonObject { ["artifact"] = artifact };
        }
        return root.ToJsonString();
    }

    private async Task<string?> TryReadMavenDigestAsync(string url, DownloadSettings policy, CancellationToken ct)
    {
        // Only the original repository may supply a missing checksum. Do not accept
        // a digest obtained from the same fallback mirror as a downloaded jar.
        using var slot = await TransferSlot.AcquireAsync(_launcherFactory.Connections(policy),
            InstallTransferScope.WaitAsync, ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url + ".sha1");
            request.Options.Set(SettingsAwareHttpMessageHandler.NoRedirect, true);
            DownloadNetworkPolicy.ApplyHttpVersion(request, policy.HttpMode, smallOrBatch: true);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 1024) return null;
            await response.Content.LoadIntoBufferAsync(1024, timeout.Token).ConfigureAwait(false);
            var data = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            var digest = System.Text.Encoding.ASCII.GetString(data).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return digest is { Length: 40 } && digest.All(char.IsAsciiHexDigit) ? digest : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { return null; }
    }

    internal static async Task WriteVersionProfileAsync(string runtimeDirectory, GameInstance inst, bool requireBase,
        CancellationToken ct)
    {
        var root = Path.Combine(runtimeDirectory, "versions");
        var name = VersionProfile.RequireName(Path.GetFileName(Path.TrimEndingDirectorySeparator(inst.Directory)));
        var game = VersionProfile.RequireName(inst.GameVersion);
        var vanilla = Path.Combine(root, game, game);
        var output = Path.Combine(inst.Directory, name);
        var hasBase = File.Exists(vanilla + ".json");
        if (requireBase && (!hasBase || !File.Exists(vanilla + ".jar") || new FileInfo(vanilla + ".jar").Length == 0))
            throw new InvalidDataException($"缺少 Minecraft {game} 的本体清单或客户端文件。");
        var node = hasBase ? await ReadObjectAsync(vanilla + ".json", ct).ConfigureAwait(false) : null;
        var additional = inst.Loaders.Where(l => l.Type != LoaderType.Vanilla).DistinctBy(l => l.Type).ToArray();
        if (additional.Any(l => l.Type == LoaderType.LabyMod) && additional.Length > 1)
            throw new InvalidDataException("LabyMod 不能和其他加载器同时安装。");
        foreach (var loader in additional.OrderBy(l => l.Type == LoaderType.LiteLoader ? 1 : 0))
        {
            if (loader.Type == LoaderType.OptiFine && inst.HasModLoader) continue;
            var id = VersionProfile.FindLoader(root, game, loader, inst.Directory)
                ?? throw new InvalidDataException($"找不到 Minecraft {game} 的 {loader.Type} {loader.Version} 安装清单。");
            var child = await ReadObjectAsync(Path.Combine(root, id, id + ".json"), ct).ConfigureAwait(false);
            // LabyMod ships a full client manifest with its own classpath and JVM options.
            if (node is null || loader.Type == LoaderType.LabyMod) node = child;
            else MergeSecondaryProfileJson(node, child);
        }
        if (node is null) throw new InvalidDataException($"缺少 Minecraft {game} 的启动配置。");
        if (requireBase && (node["mainClass"] is null || node["libraries"] is not JsonArray))
            throw new InvalidDataException("合并后的启动配置缺少入口类或游戏依赖库。");
        StripConflictingLwjgl2Libraries(node);
        RemoveReplacedLegacyLibraries(node);
        node["id"] = name;
        node["clientVersion"] = game;
        node.Remove("_comment_");
        if (hasBase)
        {
            node.Remove("inheritsFrom");
            node.Remove("jar");
        }
        if (string.Equals(name, node["inheritsFrom"]?.GetValue<string>(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("版本不能继承自身，请先补全游戏本体。");
        Directory.CreateDirectory(inst.Directory);
        var laby = Path.Combine(runtimeDirectory, "labymod-neo");
        if (additional.Any(l => l.Type == LoaderType.LabyMod) && Directory.Exists(laby))
        {
            var dest = Path.Combine(inst.Directory, "labymod-neo");
            Directory.CreateDirectory(Path.Combine(dest, "libraries"));
            foreach (var asset in Directory.EnumerateFiles(Path.Combine(laby, "assets"), "*.jar"))
            {
                Directory.CreateDirectory(Path.Combine(dest, "assets"));
                await CopyFileAtomicAsync(asset, Path.Combine(dest, "assets", Path.GetFileName(asset)), ct).ConfigureAwait(false);
            }
        }
        var temp = output + ".json.tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = File.Create(temp))
                await JsonSerializer.SerializeAsync(stream, node, cancellationToken: ct).ConfigureAwait(false);
            if (hasBase && !string.Equals(vanilla, output, StringComparison.OrdinalIgnoreCase) && File.Exists(vanilla + ".jar"))
                await CopyFileAtomicAsync(vanilla + ".jar", output + ".jar", ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, output + ".json", overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static async Task<JsonObject> ReadObjectAsync(string file, CancellationToken ct)
    {
        await using var stream = File.OpenRead(file);
        return (await JsonNode.ParseAsync(stream, documentOptions:
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip },
            cancellationToken: ct).ConfigureAwait(false)) as JsonObject
            ?? throw new InvalidDataException($"版本清单格式错误：{Path.GetFileName(file)}");
    }

    private static async Task CopyFileAtomicAsync(string source, string destination, CancellationToken ct)
    {
        var temp = destination + ".part-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var src = File.OpenRead(source))
            await using (var dst = File.Create(temp))
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            File.Move(temp, destination, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    internal static void RemoveReplacedLegacyLibraries(JsonObject profile)
    {
        if (profile["libraries"] is not JsonArray libraries) return;
        var names = libraries.OfType<JsonObject>().Select(l => l["name"]?.GetValue<string>() ?? "").ToArray();
        // These artifact names changed over time, but both jars still export the same classes.
        var hasIcu = names.Any(n => n.StartsWith("com.ibm.icu:icu4j:", StringComparison.OrdinalIgnoreCase));
        var hasJna = names.Any(n => n.StartsWith("net.java.dev.jna:jna-platform:", StringComparison.OrdinalIgnoreCase));
        if (!hasIcu && !hasJna) return;
        for (var i = libraries.Count - 1; i >= 0; i--)
        {
            var name = libraries[i]?["name"]?.GetValue<string>() ?? "";
            if ((hasIcu && name.StartsWith("com.ibm.icu:icu4j-core-mojang:", StringComparison.OrdinalIgnoreCase))
                || (hasJna && name.StartsWith("net.java.dev.jna:platform:", StringComparison.OrdinalIgnoreCase)))
                libraries.RemoveAt(i);
        }
    }

    internal static void MergeSecondaryProfileJson(JsonObject primary, JsonObject secondary)
    {
        foreach (var (key, value) in secondary)
        {
            if (key is "id" or "time" or "releaseTime" or "jar" or "inheritsFrom" or "_comment_" || value is null) continue;
            if (key == "libraries" && value is JsonArray libraries && primary[key] is JsonArray current)
            {
                // Use a single version per Maven artifact in the classpath. Native classifiers,
                // platform rules and artifacts with different packaging must stay independent.
                var seen = new Dictionary<string, (int Index, string Version)>(StringComparer.Ordinal);
                var merged = new JsonArray();
                foreach (var lib in current.Concat(libraries).OfType<JsonObject>())
                {
                    var name = lib["name"]?.GetValue<string>() ?? "";
                    var parts = name.Split('@', 2);
                    var coordinate = parts[0].Split(':', 4);
                    if (coordinate.Length < 3)
                    {
                        merged.Add(lib.DeepClone());
                        continue;
                    }
                    var artifactKey = $"{coordinate[0]}:{coordinate[1]}:{coordinate.ElementAtOrDefault(3)}@{parts.ElementAtOrDefault(1) ?? "jar"}|{lib["rules"]}|{lib["natives"]}";
                    if (!seen.TryGetValue(artifactKey, out var old))
                    {
                        seen[artifactKey] = (merged.Count, coordinate[2]);
                        merged.Add(lib.DeepClone());
                        continue;
                    }
                    var comparison = MinecraftVersionHelper.CompareLooseVersion(coordinate[2], old.Version);
                    if (comparison < 0 || (comparison == 0 && lib["downloads"] is null && merged[old.Index]?["downloads"] is not null)) continue;
                    merged[old.Index] = lib.DeepClone();
                    seen[artifactKey] = (old.Index, coordinate[2]);
                }
                primary[key] = merged;
            }
            else if (key == "minecraftArguments")
            {
                var commands = SplitArguments(primary[key]?.GetValue<string>()).Concat(SplitArguments(value.GetValue<string>()));
                primary[key] = string.Join(' ', commands.Distinct(StringComparer.Ordinal));
            }
            else if (value is JsonObject map && primary[key] is JsonObject existing)
                MergeObject(existing, map);
            else primary[key] = value.DeepClone();
        }

        static void MergeObject(JsonObject dest, JsonObject src)
        {
            foreach (var (key, value) in src)
            {
                if (value is JsonObject map && dest[key] is JsonObject existing) MergeObject(existing, map);
                else if (value is JsonArray array && dest[key] is JsonArray entries)
                    foreach (var entry in array) entries.Add(entry?.DeepClone());
                else dest[key] = value?.DeepClone();
            }
        }
        static IEnumerable<string> SplitArguments(string? args)
        {
            if (string.IsNullOrWhiteSpace(args)) yield break;
            var parts = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length; ++i)
            {
                var part = parts[i];
                if (part.StartsWith('-') && i + 1 < parts.Length && !parts[i + 1].StartsWith('-'))
                    part += " " + parts[++i];
                yield return part;
            }
        }
    }
}
