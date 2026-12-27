using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Core.Minecraft;

/// <summary>Reads both inherited and merged launcher profiles, including renamed versions.</summary>
internal sealed partial record VersionProfile(string GameVersion, ImmutableArray<LoaderInfo> Loaders)
{
    internal DateTimeOffset ReleasedAt { get; init; }
    internal string? Kind { get; init; }
    internal string? InheritsFrom { get; init; }
    internal string? Jar { get; init; }
    internal bool InheritsGameVersion { get; init; }
    internal bool HasVanillaEntryPoint { get; init; }

    internal static string RequireName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || value.Length > 240
            || value.EndsWith('.') || value.EndsWith(' ') || value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || ReservedDeviceName().IsMatch(value))
            throw new InvalidDataException("版本名称无效，请使用有效的文件夹名称。");
        return value;
    }

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedDeviceName();

    [GeneratedRegex(@"^(?<mc>1\.\d+(?:\.\d+)?|2\d\.\d+(?:\.\d+)?|\d\dw\d\d[a-z])(?:-|_|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex McPrefix();

    public static VersionProfile Read(string file)
    {
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > MaxProfileBytes) throw new InvalidDataException("版本配置文件过大。");
        using var doc = JsonDocument.Parse(stream, LocalOptions);
        var name = Path.GetFileNameWithoutExtension(file);
        using var merged = MergeLocalPatches(doc.RootElement, name);
        return Parse((merged ?? doc).RootElement, name, file);
    }

    internal static VersionProfile Parse(JsonElement root, string name, string? jsonFile = null)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("游戏版本配置格式不正确。");
        var id = Text(root, "id") ?? name;
        var game = Text(root, "clientVersion") ?? Text(root, "minecraftVersion");
        var inherits = Text(root, "inheritsFrom");
        var jar = Text(root, "jar");
        var loaders = new Dictionary<LoaderType, string>();
        if (root.TryGetProperty("labymod_data", out var laby) && laby.ValueKind == JsonValueKind.Object)
        {
            game ??= Text(root, "_minecraftVersion");
            loaders[LoaderType.LabyMod] = $"{Text(laby, "channelType") ?? "production"}-{Text(laby, "version") ?? "4"}";
        }
        if (root.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty("game", out var gameArgs) && gameArgs.ValueKind == JsonValueKind.Array)
        {
            string? last = null;
            foreach (var arg in gameArgs.EnumerateArray())
            {
                var value = arg.ValueKind == JsonValueKind.String ? arg.GetString() : null;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    if (last == "--fml.mcVersion") game ??= value;
                    if (last == "--fml.forgeVersion") loaders[LoaderType.Forge] = value;
                    if (last == "--fml.neoForgeVersion") loaders[LoaderType.NeoForge] = value;
                }
                last = value;
            }
        }
        const string labyVersion = "-Dnet.labymod.running-version=";
        if (game is null && args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty("jvm", out var jvm) && jvm.ValueKind == JsonValueKind.Array)
            foreach (var argument in jvm.EnumerateArray())
                if (argument.ValueKind == JsonValueKind.String && argument.GetString() is { } property &&
                    property.StartsWith(labyVersion, StringComparison.Ordinal) && property.Length > labyVersion.Length)
                {
                    game = property[labyVersion.Length..];
                    break;
                }
        var inheritedGame = game is null;
        if (inherits is not null) game ??= jar ?? inherits;
        game ??= DownloadVersion(root);
        var legacyFabric = id.Contains("legacy-fabric", StringComparison.OrdinalIgnoreCase);
        if (root.TryGetProperty("libraries", out var libs) && libs.ValueKind == JsonValueKind.Array)
        {
            foreach (var lib in libs.EnumerateArray())
            {
                var parts = Text(lib, "name")?.Split(':');
                if (parts is not { Length: >= 3 }) continue;
                var version = parts[2];
                switch (parts[0].ToLowerInvariant(), parts[1].ToLowerInvariant())
                {
                    case ("net.fabricmc", "fabric-loader"): loaders[LoaderType.Fabric] = version; break;
                    case ("net.fabricmc" or "org.quiltmc", "intermediary"): game ??= version; break;
                    case ("net.legacyfabric", "intermediary"):
                        legacyFabric = true;
                        game ??= version;
                        break;
                    case ("net.legacyfabric", "fabric-loader"): loaders[LoaderType.LegacyFabric] = version; break;
                    case ("org.quiltmc", "quilt-loader"): loaders[LoaderType.Quilt] = version; break;
                    case ("net.minecraftforge", "forge" or "minecraftforge" or "fmlloader"):
                    case ("net.neoforged", "forge"):
                        if (McPrefix().Match(version) is { Success: true } match && version.Length > match.Length)
                        {
                            game ??= match.Groups["mc"].Value;
                            version = version[match.Length..].Split('-')[0];
                        }
                        loaders[parts[0].Equals("net.neoforged", StringComparison.OrdinalIgnoreCase) ? LoaderType.NeoForge : LoaderType.Forge] = version;
                        break;
                    case ("net.neoforged", "neoforge"): loaders[LoaderType.NeoForge] = version; break;
                    case ("com.cleanroommc", "cleanroom"): loaders[LoaderType.Cleanroom] = version; game ??= "1.12.2"; break;
                    case ("net.labymod", "labymod"): loaders.TryAdd(LoaderType.LabyMod, version); break;
                    case ("com.mumfrey", "liteloader"): loaders[LoaderType.LiteLoader] = version; break;
                    case ("optifine" or "net.optifine", "optifine"):
                        if (McPrefix().Match(version) is { Success: true } optiMc) game ??= optiMc.Groups["mc"].Value;
                        var patch = version.IndexOf("HD_U_", StringComparison.OrdinalIgnoreCase);
                        loaders[LoaderType.OptiFine] = patch < 0 ? version : "HD_U/" + version[(patch + 5)..];
                        break;
                }
            }
        }
        if (legacyFabric && loaders.Remove(LoaderType.Fabric, out var fabric))
            loaders[LoaderType.LegacyFabric] = fabric;
        if (loaders.ContainsKey(LoaderType.NeoForge) || loaders.ContainsKey(LoaderType.Cleanroom))
            loaders.Remove(LoaderType.Forge);
        if (loaders.ContainsKey(LoaderType.Quilt)) loaders.Remove(LoaderType.Fabric);
        game ??= jar;
        if (loaders.Count == 0 && Text(root, "mainClass") != "net.minecraft.client.main.Main")
        {
            var fallback = FromId(id);
            if (fallback is not null) loaders.Add(fallback.Type, fallback.Version);
        }
        (DateTime Timestamp, long Length)? clientStamp = null;
        if (game is null && jsonFile is not null)
        {
            clientStamp = ReadClientStamp(jsonFile);
            game = ReadClientMetadata(jsonFile, clientStamp).Version;
        }
        if (game is null && loaders.Count > 0)
        {
            if (McPrefix().Match(id) is { Success: true } mc) game = mc.Groups["mc"].Value;
            else if (loaders.Keys.Any(t => t is LoaderType.Fabric or LoaderType.LegacyFabric or LoaderType.Quilt))
            {
                var parts = id.Split("-loader-", 2, StringSplitOptions.None);
                if (parts.Length > 1 && parts[1].Split('-', 2) is [_, var version]) game = version;
            }
        }
        if (game is null && LocalGameName().Match(id) is { Success: true } fromId) game = fromId.Value;
        if (game is null && LocalGameName().Match(name) is { Success: true } fromName) game = fromName.Value;
        game = RequireName(game ?? id);
        return new(game, [new(LoaderType.Vanilla, game), .. loaders.Select(x => new LoaderInfo(x.Key, x.Value))])
        {
            ClientStamp = clientStamp,
            ReleasedAt = root.TryGetProperty("releaseTime", out var date) && date.ValueKind == JsonValueKind.String
                && date.TryGetDateTimeOffset(out var time) ? time : default,
            Kind = Text(root, "type"),
            InheritsFrom = inherits,
            Jar = jar,
            InheritsGameVersion = inheritedGame,
            HasVanillaEntryPoint = Text(root, "mainClass") is "net.minecraft.client.main.Main" or "net.minecraft.client.Minecraft"
        };
    }

    private static string? Text(JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var el)
        && el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } s ? s : null;

    private static LoaderInfo? FromId(string id)
    {
        var lower = id.ToLowerInvariant();
        foreach (var (marker, type) in Markers)
        {
            var index = lower.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0) continue;
            var suffix = id[(index + marker.Length)..].TrimStart('-', '_');
            if (type is LoaderType.Forge or LoaderType.NeoForge
                && McPrefix().Match(suffix) is { Success: true } prefix && suffix.Length > prefix.Length)
                suffix = suffix[prefix.Length..].Split('-')[0];
            if (type == LoaderType.Forge && suffix.StartsWith("forge", StringComparison.OrdinalIgnoreCase))
                suffix = suffix[5..];
            return new(type, type is LoaderType.LegacyFabric or LoaderType.Fabric or LoaderType.Quilt
                ? suffix.Split('-')[0] : suffix);
        }
        return null;
    }

    private static readonly (string Marker, LoaderType Type)[] Markers =
    [
        ("legacy-fabric-loader-", LoaderType.LegacyFabric), ("legacyfabric-", LoaderType.LegacyFabric),
        ("fabric-loader-", LoaderType.Fabric), ("quilt-loader-", LoaderType.Quilt),
        ("neoforge-", LoaderType.NeoForge), ("forge-", LoaderType.Forge), ("-forge", LoaderType.Forge),
        ("-optifine", LoaderType.OptiFine), ("cleanroom-", LoaderType.Cleanroom), ("-liteloader", LoaderType.LiteLoader)
    ];

    public static string? FindLoader(string root, string minecraft, LoaderInfo loader, string? exclude = null)
    {
        if (!Directory.Exists(root)) return null;
        var comparison = StringComparison.OrdinalIgnoreCase;
        var requested = loader.Version.Replace('/', '_');
        // A substring score could silently select NeoForge for Forge, Fabric for
        // Legacy Fabric, or 1.20.10 for 1.20.1. Check both the base and the loader.
        foreach (var dir in Directory.EnumerateDirectories(root)
                     .Where(dir => !string.Equals(dir, exclude, comparison))
                     .OrderByDescending(dir => Path.GetFileName(dir).Contains(requested, comparison)))
        {
            var id = Path.GetFileName(dir);
            if (id.StartsWith(".nexo-", comparison)) continue;
            var path = Path.Combine(dir, id + ".json");
            if (!File.Exists(path)) continue;
            try
            {
                if (new DirectoryInfo(dir).LinkTarget is not null || new FileInfo(path).LinkTarget is not null ||
                    File.Exists(Path.Combine(dir, ".pclignore"))) continue;
                var profile = Read(path);
                if (!string.Equals(profile.GameVersion, minecraft, comparison)) continue;
                if (profile.Loaders.Any(x => x.Type == loader.Type
                    && (string.IsNullOrEmpty(requested) || requested.Equals("latest", comparison)
                    || requested.Equals(id, comparison) || x.Version.Replace('/', '_').Equals(requested, comparison)
                    || requested.Equals(minecraft + "-" + x.Version, comparison)
                    || (loader.Type == LoaderType.LiteLoader && x.Version.Length == 0)
                    || (loader.Type == LoaderType.OptiFine && id.EndsWith("_" + requested, comparison)))))
                    return id;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { }
        }
        return null;
    }
}
