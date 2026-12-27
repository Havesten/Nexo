using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private static string? PackText(JsonElement data, string key) =>
        data.TryGetProperty(key, out var prop) && prop.ValueKind is JsonValueKind.Number or JsonValueKind.String
            && prop.ToString().Trim() is { Length: > 0 } text ? text : null;

    private static string? PackArguments(JsonElement data, string key)
    {
        if (!data.TryGetProperty(key, out var value)) return null;
        return value.ValueKind == JsonValueKind.Array
            ? string.Join(' ', value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)))
            : PackText(data, key);
    }

    private static ImportedLaunchOptions? PendingOptions(string? jvm, string? game, string? command) =>
        string.IsNullOrWhiteSpace(jvm) && string.IsNullOrWhiteSpace(game) && string.IsNullOrWhiteSpace(command)
            ? null : new(jvm, game, command);

    private static async Task<Dictionary<string, string>> ReadMmcSettingsAsync(ZipArchiveEntry? entry, CancellationToken ct)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (entry is null) return values;
        if (entry.Length > 1024 * 1024) throw new InvalidDataException("MultiMC 实例配置文件过大。");
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            var eq = line.IndexOf('=');
            if (eq <= 0 || line[0] is '#' or ';') continue;
            values[line[..eq].Trim()] = line[(eq + 1)..].Trim().Replace("\\\"", "\"");
        }
        return values;
    }

    private async Task<VersionSetup> MigrateMmcSettingsAsync(Dictionary<string, string> values, ZipArchive zip,
        string prefix, string directory, CancellationToken ct)
    {
        bool Flag(string key) => values.GetValueOrDefault(key)?.ToLowerInvariant() is "true" or "1";
        if (Path.GetFileName(values.GetValueOrDefault("iconKey")) is { Length: > 0 } icon)
        {
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').Equals(prefix + icon + ".png",
                StringComparison.OrdinalIgnoreCase));
            if (entry is { Length: > 0 and <= 4194304 })
                await CopyPackEntryAsync(entry, Path.Combine(directory, "icon.png"), ct).ConfigureAwait(false);
        }
        var jvm = values.GetValueOrDefault("JvmArgs");
        if (!string.IsNullOrWhiteSpace(jvm) && !Flag("OverrideJavaArgs"))
        {
            var global = await _settings.GetAsync(ct).ConfigureAwait(false);
            jvm = (jvm + " " + global.Launch.DefaultJvmPrefixArgs).Trim();
        }
        var command = Flag("OverrideCommands") ? values.GetValueOrDefault("PreLaunchCommand")?
            .Replace("$INST_JAVA", "{java}java.exe")
            .Replace(@"$INST_MC_DIR\", "{minecraft}").Replace("$INST_MC_DIR", "{minecraft}")
            .Replace(@"$INST_DIR\", "{verpath}").Replace("$INST_DIR", "{verpath}")
            .Replace("$INST_ID", "{name}").Replace("$INST_NAME", "{name}") : null;
        return new VersionSetup(
            AutoJoinServer: Flag("JoinServerOnLaunch") ? values.GetValueOrDefault("JoinServerOnLaunchAddress") : null,
            IgnoreJavaCompatibility: Flag("IgnoreJavaCompatibility"),
            PendingImport: PendingOptions(jvm, null, command));
    }

    internal sealed record MmcPatches(JsonObject Profile, List<string> Game, List<string> Jvm, string? Tweaker);

    internal static MmcPatches? ReadMmcPatches(ZipArchive archive, string prefix,
        HashSet<string> components, CancellationToken ct)
    {
        var patches = new List<(int Order, JsonObject Patch)>();
        var baseDir = prefix + "patches/";
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!entry.FullName.Replace('\\', '/').StartsWith(baseDir, StringComparison.OrdinalIgnoreCase)
                || !entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            using var document = ReadManifest(entry);
            var root = document.RootElement;
            if (PackText(root, "uid") is not { } uid || !components.Contains(uid)) continue;
            int.TryParse(PackText(root, "order"), out var order);
            patches.Add((order, JsonObject.Create(root.Clone()) ?? throw new InvalidDataException("MultiMC 补丁格式有误。")));
        }
        if (patches.Count == 0) return null;
        var profile = new JsonObject();
        var libraries = new JsonArray();
        List<string> game = [], jvm = [];
        string? tweaker = null;
        int[]? java = null;
        foreach (var (_, patch) in patches.OrderBy(p => p.Order))
        {
            if (patch["mainClass"] is JsonValue main) profile["mainClass"] = main.DeepClone();
            if (patch["assetIndex"] is JsonObject index)
            {
                VersionProfile.RequireName(index["id"]?.ToString() ?? "");
                if (index["url"] is { } url && (!Uri.TryCreate(url.ToString(), UriKind.Absolute, out var uri)
                    || uri.Scheme is not ("http" or "https"))) throw new InvalidDataException("MultiMC 资源索引地址无效。");
                profile["assetIndex"] = index.DeepClone();
            }
            if (patch["minecraftArguments"] is JsonValue args) game.AddRange(InstanceService.SplitCommandLineArgs(args.ToString()));
            if (patch["+jvmArgs"] is JsonArray jvmArgs) jvm.AddRange(jvmArgs.OfType<JsonValue>().Select(x => x.GetValue<string>()));
            if (patch["+tweakers"] is JsonArray { Count: > 0 } tweakers) tweaker = tweakers[0]?.GetValue<string>();
            if (patch["compatibleJavaMajors"] is JsonArray majorValues)
            {
                var majors = majorValues.Select(x => int.TryParse(x?.ToString(), out var n) ? n : 0)
                    .Where(n => n is > 0 and < 1000).Distinct().Order().ToArray();
                if (majors.Length > 0)
                    java = java?.Intersect(majors).ToArray() is { Length: > 0 } common ? common : majors;
            }
            foreach (var field in new[] { "libraries", "+libraries" })
            {
                if (patch[field] is not JsonArray list) continue;
                foreach (var library in list.OfType<JsonObject>())
                {
                    var lib = library.DeepClone().AsObject();
                    if (lib["MMC-hint"] is { } hint)
                    {
                        lib["hint"] = hint.DeepClone();
                        lib.Remove("MMC-hint");
                    }
                    var coordinate = lib["name"]?.GetValue<string>() ?? "";
                    if (BuildMavenRelativePath(coordinate) is not { } path)
                        throw new InvalidDataException($"MultiMC 依赖库坐标无效：{coordinate}");
                    PackPath(path);
                    if (lib["downloads"] is JsonObject downloads)
                    {
                        CheckArtifact(downloads["artifact"] as JsonObject);
                        if (downloads["classifiers"] is JsonObject classifiers)
                            foreach (var (_, item) in classifiers) CheckArtifact(item as JsonObject);
                    }
                    libraries.Add(lib);
                }
            }
        }
        if (libraries.Count > 0) profile["libraries"] = libraries;
        if (java is not null)
        {
            profile["compatibleJavaMajors"] = JsonSerializer.SerializeToNode(java);
            var version = new JsonObject { ["majorVersion"] = java[0] };
            var runtime = java[0] switch
            {
                8 => "jre-legacy", 16 => "java-runtime-alpha", 17 => "java-runtime-gamma",
                21 => "java-runtime-delta", 25 => "java-runtime-epsilon", _ => null
            };
            if (runtime is not null) version["component"] = runtime;
            profile["javaVersion"] = version;
        }
        return new(profile, game, jvm, tweaker);

        static void CheckArtifact(JsonObject? artifact)
        {
            if (artifact?["path"] is { } path) PackPath(path.GetValue<string>());
            if (artifact?["url"]?.ToString() is { Length: > 0 } url && (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https"))) throw new InvalidDataException("MultiMC 依赖库地址无效。");
        }
    }

    private async Task ApplyMmcPatchesAsync(GameInstallWorkspace workspace, MmcPatches patches, CancellationToken ct)
    {
        var path = Path.Combine(workspace.Instance.Directory, workspace.VersionName + ".json");
        var profile = await ReadObjectAsync(path, ct).ConfigureAwait(false);
        if (patches.Profile["libraries"] is JsonArray libraries)
        {
            foreach (var lib in libraries.OfType<JsonObject>().Where(l => l["hint"]?.ToString() == "local"))
            {
                var relative = BuildMavenRelativePath(lib["name"]!.GetValue<string>())!;
                var source = ResolveLibraryFile(workspace.Instance.Directory, relative);
                if (!File.Exists(source)) source = ResolveLibraryFile(workspace.Instance.Directory, Path.GetFileName(relative));
                if (!File.Exists(source)) throw new InvalidDataException($"缺少整合包附带的依赖库：{Path.GetFileName(relative)}");
                await using var input = File.OpenRead(source);
                var hash = Convert.ToHexStringLower(await SHA1.HashDataAsync(input, ct).ConfigureAwait(false));
                var destination = $"nexo/local/{hash}/{Path.GetFileName(relative)}";
                var target = ResolveLibraryFile(workspace.RuntimeDirectory, destination);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await CopyFileAtomicAsync(source, target, ct).ConfigureAwait(false);
                lib["downloads"] = new JsonObject
                {
                    ["artifact"] = new JsonObject { ["path"] = destination, ["sha1"] = hash, ["size"] = input.Length, ["url"] = "" }
                };
            }
            await DownloadProfileLibrariesAsync(JsonSerializer.SerializeToElement(patches.Profile), workspace.RuntimeDirectory, ct)
                .ConfigureAwait(false);
        }
        MergeMmcProfile(profile, patches);
        await using var output = File.Create(path);
        await JsonSerializer.SerializeAsync(output, profile, cancellationToken: ct).ConfigureAwait(false);
    }

    internal static void MergeMmcProfile(JsonObject profile, MmcPatches patch)
    {
        MergeSecondaryProfileJson(profile, patch.Profile);
        if (patch.Profile["assetIndex"] is { } index) profile["assetIndex"] = index.DeepClone();
        if (patch.Profile["javaVersion"] is { } java) profile["javaVersion"] = java.DeepClone();
        var legacy = profile["minecraftArguments"]?.GetValue<string>();
        var args = profile["arguments"] as JsonObject;
        var modern = args?["game"] is JsonArray || patch.Jvm.Count > 0;
        if (!modern)
        {
            var raw = patch.Game.Count > 0
                ? string.Join(' ', patch.Game.Select(x => x.Contains(' ') ? $"\"{x}\"" : x)) : legacy;
            if (patch.Tweaker is { Length: > 0 }) raw += " --tweakClass " + patch.Tweaker;
            if (!string.IsNullOrWhiteSpace(raw)) profile["minecraftArguments"] = raw.Trim();
            return;
        }
        args ??= new JsonObject();
        if (profile["arguments"] is null) profile["arguments"] = args;
        if (args["game"] is null || patch.Game.Count > 0)
            args["game"] = JsonSerializer.SerializeToNode(patch.Game.Count > 0 ? patch.Game : InstanceService.SplitCommandLineArgs(legacy));
        profile.Remove("minecraftArguments");
        if (patch.Tweaker is { Length: > 0 })
        {
            args["game"]!.AsArray().Add("--tweakClass");
            args["game"]!.AsArray().Add(patch.Tweaker);
        }
        if (patch.Jvm.Count > 0)
        {
            args["jvm"] ??= new JsonArray("-Djava.library.path=${natives_directory}", "-Dminecraft.launcher.brand=${launcher_name}",
                "-Dminecraft.launcher.version=${launcher_version}", "-cp", "${classpath}");
            foreach (var jvm in patch.Jvm) args["jvm"]!.AsArray().Add(jvm);
        }
    }
}
