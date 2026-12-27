using System.IO.Compression;
using System.Text.Json;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    // Shared by preview and installation so they use identical paths, loaders and client filters.
    private sealed record PackDownload(string RelPath, string[] Urls, string? Sha1, long? Size, bool Optional,
        string? Client = null, string? Server = null);
    private sealed class PackPlan(PackKind kind, string prefix, string name)
    {
        public PackKind Kind { get; } = kind;
        public string Prefix { get; } = prefix;
        public string Name { get; set; } = name;
        public string? Version;
        public string Game = "";
        public readonly List<LoaderInfo> Loaders = [];
        public readonly List<(string Prefix, string Destination)> Folders = [];
        public readonly Dictionary<string, ZipArchiveEntry> Overrides = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<PackDownload> Downloads = [];
        public readonly List<(int Project, int File, string? Folder, bool Required)> Curse = [];
        public Dictionary<string, string>? Mmc;
        public readonly HashSet<string> Components = new(StringComparer.OrdinalIgnoreCase);
        public VersionSetup? Setup;
        public string Format => Kind switch
        {
            PackKind.MultiMc => "MultiMC / Prism", PackKind.Mcbbs => "MCBBS", PackKind.Hmcl => "HMCL", _ => Kind.ToString()
        };
    }

    private const int MaxPackEntries = 100_000;
    private const long MaxPackFile = 4L << 30;
    private const long MaxPackSize = 32L << 30;

    private static void ValidatePackEntries(ZipArchive zip, CancellationToken ct)
    {
        if (zip.Entries.Count > MaxPackEntries) throw new InvalidDataException("整合包文件过多。");
        long total = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var path = entry.FullName.Replace('\\', '/');
            if (path.EndsWith('/')) path = path[..^1];
            if (path.Length > 4096 || !seen.Add(PackPath(path)))
                throw new InvalidDataException($"整合包路径重复或过长：{entry.Name}");
            if ((entry.ExternalAttributes >> 16 & 0xf000) == 0xa000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"整合包中含有链接：{entry.Name}");
            if (entry.Length > MaxPackFile || (total += entry.Length) > MaxPackSize)
                throw new InvalidDataException("整合包解压后过大。");
        }
    }

    private static async Task<PackPlan> PlanPackAsync(ZipArchive zip, PackKind kind, ZipArchiveEntry? entry, string fallback, CancellationToken ct)
    {
        if (entry is null || kind is PackKind.Unknown or PackKind.Bundle)
            throw new InvalidDataException("未找到支持的整合包清单。");
        var prefix = GetEntryPrefix(entry.FullName, Path.GetFileName(entry.FullName.Replace('\\', '/')));
        var plan = new PackPlan(kind, prefix, fallback);
        if (kind == PackKind.MultiMc)
            await PlanMultiMcAsync(plan, zip, entry, ct).ConfigureAwait(false);
        else
        {
            using var doc = ReadManifest(entry);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("整合包清单格式有误。");
            plan.Name = PackText(root, "name") ?? fallback;
            plan.Version = PackText(root, kind == PackKind.Modrinth ? "versionId" : "version");
            switch (kind)
            {
                case PackKind.Modrinth: PlanModrinth(plan, root, ct); break;
                case PackKind.CurseForge: PlanCurseForge(plan, root, ct); break;
                case PackKind.Mcbbs: PlanMcbbs(plan, root); break;
                case PackKind.Hmcl:
                    plan.Game = PackText(root, "gameVersion") ?? throw new InvalidDataException("HMCL 清单缺少 Minecraft 版本。");
                    break;
            }
        }

        VersionProfile.RequireName(plan.Game);
        plan.Loaders.Insert(0, new(LoaderType.Vanilla, plan.Game));
        if (kind is PackKind.MultiMc or PackKind.Hmcl) plan.Folders.AddRange([("minecraft/", ""), (".minecraft/", "")]);
        if (kind != PackKind.CurseForge) plan.Folders.Add(("overrides/", ""));
        if (kind == PackKind.Modrinth) plan.Folders.Add(("client-overrides/", ""));
        if (kind == PackKind.MultiMc) plan.Folders.Add(("libraries/", "libraries/"));
        foreach (var (from, to) in plan.Folders)
        {
            var start = prefix + from;
            foreach (var file in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var path = file.FullName.Replace('\\', '/');
                if (path.EndsWith('/') || !path.StartsWith(start, StringComparison.OrdinalIgnoreCase)) continue;
                // Client overrides and the later instance folders intentionally take priority.
                plan.Overrides[to + PackPath(path[start.Length..])] = file;
            }
        }
        if (plan.Downloads.Count + plan.Curse.Count + plan.Overrides.Count > MaxPackEntries)
            throw new InvalidDataException("整合包文件过多。");
        if (plan.Downloads.Sum(f => f.Size ?? 0L) + plan.Overrides.Values.Sum(e => e.Length) > MaxPackSize)
            throw new InvalidDataException("整合包解压后过大。");
        return plan;
    }

    private static void PlanModrinth(PackPlan plan, JsonElement root, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
        {
            if (!deps.TryGetProperty("minecraft", out var mv) || mv.GetString() is not { Length: > 0 } s)
                throw new InvalidDataException("Modrinth 清单缺少 Minecraft 版本。");
            plan.Game = s;
            if (deps.TryGetProperty("fabric-loader", out var fl) && fl.GetString() is { Length: > 0 } flv) plan.Loaders.Add(new LoaderInfo(LoaderType.Fabric, flv));
            if ((deps.TryGetProperty("neoforge", out var nf) || deps.TryGetProperty("neo-forge", out nf)) && nf.GetString() is { Length: > 0 } nfv) plan.Loaders.Add(new LoaderInfo(LoaderType.NeoForge, nfv));
            if (deps.TryGetProperty("forge", out var fg) && fg.GetString() is { Length: > 0 } fgv) plan.Loaders.Add(new LoaderInfo(LoaderType.Forge, fgv));
            if (deps.TryGetProperty("cleanroom", out var clean) && clean.GetString() is { Length: > 0 } crv) plan.Loaders.Add(new(LoaderType.Cleanroom, crv));
            if (deps.TryGetProperty("legacy-fabric-loader", out var legacy) && legacy.GetString() is { Length: > 0 } lfv) plan.Loaders.Add(new(LoaderType.LegacyFabric, lfv));
            if (deps.TryGetProperty("liteloader", out var lite) && lite.GetString() is { Length: > 0 } llv) plan.Loaders.Add(new(LoaderType.LiteLoader, llv));
            if (deps.TryGetProperty("quilt-loader", out var ql) && ql.GetString() is { Length: > 0 } qlv) plan.Loaders.Add(new LoaderInfo(LoaderType.Quilt, qlv));
        }
        else throw new InvalidDataException("Modrinth 清单缺少 dependencies 配置。");

        if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in files.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                JsonElement cl = default;
                if (f.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object && env.TryGetProperty("client", out cl)
                    && string.Equals(cl.GetString(), "unsupported", StringComparison.OrdinalIgnoreCase))
                    continue;
                var rel = f.TryGetProperty("path", out var pEl) ? pEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(rel) || Path.IsPathRooted(rel) || rel.Split('/', '\\').Contains(".."))
                    throw new InvalidDataException("整合包文件路径无效。");
                if (f.TryGetProperty("downloads", out var dls) && dls.ValueKind == JsonValueKind.Array && dls.GetArrayLength() > 0)
                {
                    var urls = dls.EnumerateArray()
                        .Select(x => x.GetString())
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Cast<string>()
                        .ToArray();
                    var sha1 = f.TryGetProperty("hashes", out var hEl) && hEl.TryGetProperty("sha1", out var s1) ? s1.GetString() : null;
                    long? fSize = f.TryGetProperty("fileSize", out var szEl) && szEl.TryGetInt64(out var szv) ? szv : null;
                    if (fSize is < 0 or > MaxPackFile)
                        throw new InvalidDataException($"整合包文件大小无效：{rel}");
                    if (urls.Length == 0) throw new InvalidDataException($"整合包文件 {rel} 缺少下载链接。");
                    var safe = PackPath(rel);
                    if (!seen.Add(safe)) throw new InvalidDataException($"整合包重复声明了 {safe}。");
                    plan.Downloads.Add(new(safe, urls, sha1, fSize, cl.ValueKind == JsonValueKind.String && cl.GetString() == "optional",
                        cl.ValueKind == JsonValueKind.String ? cl.GetString() : null,
                        env.ValueKind == JsonValueKind.Object ? PackText(env, "server") : null));
                }
                else throw new InvalidDataException($"整合包文件 {rel} 缺少下载链接。");
            }
        }
    }

    private static void PlanCurseForge(PackPlan plan, JsonElement root, CancellationToken ct)
    {
        var minecraft = root.TryGetProperty("minecraft", out var mc) ? mc : default;
        var mcVersion = minecraft.ValueKind == JsonValueKind.Object && minecraft.TryGetProperty("version", out var mv) ? mv.GetString() : null;
        if (string.IsNullOrWhiteSpace(mcVersion)) throw new InvalidDataException("CurseForge 清单缺少 Minecraft 版本。");
        plan.Game = mcVersion;
        if (minecraft.TryGetProperty("modLoaders", out var modLoaders) && modLoaders.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in modLoaders.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id)) continue;
                var normalized = id.Trim();
                var split = normalized.Split('-', 2);
                var loaderKey = split.Length > 0 ? split[0] : "";
                var loaderVersion = split.Length > 1 ? split[1] : "";
                if (normalized.StartsWith("fabric-loader-", StringComparison.OrdinalIgnoreCase)) { loaderKey = "fabric"; loaderVersion = normalized[14..]; }
                if (normalized.StartsWith("quilt-loader-", StringComparison.OrdinalIgnoreCase)) { loaderKey = "quilt"; loaderVersion = normalized[13..]; }
                if (split.Length != 2 || !Enum.TryParse<LoaderType>(loaderKey, true, out var loaderType))
                {
                    loaderType = loaderKey.ToLowerInvariant() switch
                    {
                        "neoforge" => LoaderType.NeoForge,
                        "forge" => LoaderType.Forge,
                        "fabric-loader" or "fabric" => LoaderType.Fabric,
                        "quilt-loader" or "quilt" => LoaderType.Quilt,
                        "liteloader" or "lite-loader" => LoaderType.LiteLoader,
                        "cleanroom" => LoaderType.Cleanroom,
                        _ => LoaderType.Vanilla
                    };
                }
                if (loaderType != LoaderType.Vanilla && Enum.IsDefined(loaderType)) plan.Loaders.Add(new LoaderInfo(loaderType, loaderVersion));
            }
        }
        var overridesFolder = root.TryGetProperty("overrides", out var ovEl) && ovEl.GetString() is { Length: > 0 } ovRaw
            ? ovRaw.Trim().Trim('/', '\\')
            : "overrides";
        plan.Folders.Add((overridesFolder == "." ? "" : PackPath(overridesFolder) + "/", ""));
        var seen = new HashSet<int>();
        if (root.TryGetProperty("files", out var manifestFiles) && manifestFiles.ValueKind == JsonValueKind.Array)
        {
            foreach (var file in manifestFiles.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var required = !file.TryGetProperty("required", out var reqEl) || reqEl.ValueKind != JsonValueKind.False;
                if (!TryReadIntProp(file, "projectID", "projectId", out var projectId) || projectId <= 0
                    || !TryReadIntProp(file, "fileID", "fileId", out var fileId) || fileId <= 0)
                {
                    if (required) throw new InvalidDataException("CurseForge 必需文件缺少有效的项目编号或文件编号。");
                    continue;
                }
                var folder = file.TryGetProperty("folder", out var fEl) && fEl.GetString() is { Length: > 0 } fn ? PackPath(fn.Trim('/', '\\')) + "/" : null;
                if (seen.Add(fileId)) plan.Curse.Add((projectId, fileId, folder, required));
            }
        }
    }

    private static void PlanMcbbs(PackPlan plan, JsonElement root)
    {
        if (root.TryGetProperty("addons", out var addons) && addons.ValueKind == JsonValueKind.Array)
        {
            foreach (var addon in addons.EnumerateArray())
            {
                var id = addon.TryGetProperty("id", out var idEl) ? idEl.GetString()?.Trim().ToLowerInvariant() ?? "" : "";
                var ver = addon.TryGetProperty("version", out var vEl) ? vEl.GetString()?.Trim() ?? "" : "";
                if (string.IsNullOrWhiteSpace(ver)) continue;
                switch (id)
                {
                    case "game": plan.Game = ver; break;
                    case "forge": plan.Loaders.Add(new(LoaderType.Forge, ver)); break;
                    case "neoforge": plan.Loaders.Add(new(LoaderType.NeoForge, ver)); break;
                    case "fabric": plan.Loaders.Add(new(LoaderType.Fabric, ver)); break;
                    case "quilt": plan.Loaders.Add(new(LoaderType.Quilt, ver)); break;
                    case "optifine": plan.Loaders.Add(new(LoaderType.OptiFine, ver)); break;
                    case "liteloader": plan.Loaders.Add(new(LoaderType.LiteLoader, ver)); break;
                    case "cleanroom": plan.Loaders.Add(new(LoaderType.Cleanroom, ver)); break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(plan.Game)) throw new InvalidDataException("MCBBS 清单缺少 Minecraft 版本。");
        plan.Setup = root.TryGetProperty("launchInfo", out var info) && info.ValueKind == JsonValueKind.Object
            ? new VersionSetup(PendingImport: PendingOptions(PackArguments(info, "javaArgument"), PackArguments(info, "launchArgument"), null))
            : null;
    }

    private static async Task PlanMultiMcAsync(PackPlan plan, ZipArchive zip, ZipArchiveEntry entry, CancellationToken ct)
    {
        var pack = entry.FullName.EndsWith("mmc-pack.json", StringComparison.OrdinalIgnoreCase) ? entry : null;
        var cfgEntry = pack is null ? entry : zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/')
            .Equals(plan.Prefix + "instance.cfg", StringComparison.OrdinalIgnoreCase));
        var mcVersion = "";
        var componentIds = plan.Components;
        if (pack is not null)
        {
            using var doc = ReadManifest(pack);
            if (doc.RootElement.TryGetProperty("components", out var components) && components.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in components.EnumerateArray())
                {
                    var uid = c.TryGetProperty("uid", out var u) ? u.GetString() ?? "" : "";
                    var version = c.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
                    if (uid.Length == 0) continue;
                    componentIds.Add(uid);
                    if (uid.Equals("net.minecraft", StringComparison.OrdinalIgnoreCase)) mcVersion = version;
                    else if (uid.Contains("fabric-loader", StringComparison.OrdinalIgnoreCase)) plan.Loaders.Add(new(LoaderType.Fabric, version));
                    else if (uid.Contains("quilt-loader", StringComparison.OrdinalIgnoreCase)) plan.Loaders.Add(new(LoaderType.Quilt, version));
                    else if (uid.Contains("neoforge", StringComparison.OrdinalIgnoreCase)) plan.Loaders.Add(new(LoaderType.NeoForge, version));
                    else if (uid.Contains("cleanroom", StringComparison.OrdinalIgnoreCase)
                        || (uid.Equals("net.minecraftforge", StringComparison.OrdinalIgnoreCase) && version.StartsWith("0.", StringComparison.Ordinal)))
                        plan.Loaders.Add(new(LoaderType.Cleanroom, version));
                    else if (uid.Contains("forge", StringComparison.OrdinalIgnoreCase)) plan.Loaders.Add(new(LoaderType.Forge, version));
                    else if (uid.Contains("liteloader", StringComparison.OrdinalIgnoreCase)) plan.Loaders.Add(new(LoaderType.LiteLoader, version));
                }
            }
        }
        var config = plan.Mmc = await ReadMmcSettingsAsync(cfgEntry, ct).ConfigureAwait(false);
        var cfgName = config.GetValueOrDefault("name");
        if (mcVersion.Length == 0) mcVersion = config.GetValueOrDefault("IntendedVersion") ?? "";
        if (string.IsNullOrWhiteSpace(mcVersion)) throw new InvalidDataException("MultiMC 清单缺少 Minecraft 版本。");
        plan.Game = mcVersion;
        if (!string.IsNullOrWhiteSpace(cfgName)) plan.Name = cfgName;
    }
}
