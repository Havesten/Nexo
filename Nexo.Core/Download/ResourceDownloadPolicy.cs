using System.Collections.Immutable;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Download;

public static class ResourceDownloadPolicy
{
    private static readonly HashSet<string> ModLoaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "fabric", "forge", "quilt", "neoforge", "liteloader", "legacyfabric", "cleanroom"
    };

    public static string FormatName(ResourceSearchItem item, string original, int format)
    {
        if (string.IsNullOrWhiteSpace(original))
            original = item.Title + (item.Loader == "mod" ? ".jar" : item.Loader == "modpack" && item.Source == "Modrinth" ? ".mrpack" : ".zip");
        var source = original.Trim();
        VersionProfile.RequireName(source);
        if (item.Loader == "mod") source = source.Replace('~', '-');
        var localized = item.TranslatedTitle ?? DownloadCenterService.GetModTranslation(item.TranslationKey);
        if (format == 4 || string.IsNullOrWhiteSpace(localized)
            || localized.Equals(item.Title, StringComparison.OrdinalIgnoreCase)) return source;
        var translation = localized.Split([" (", " - "], 2, StringSplitOptions.None)[0].Trim()
            .Replace('\\', '＼').Replace('/', '／').Replace('|', '｜').Replace(':', '：').Replace('<', '＜')
            .Replace('>', '＞').Replace('*', '＊').Replace('?', '？').Replace("\"", "").Replace("： ", "：");
        translation = string.Concat(translation.Where(c => !char.IsControl(c)));
        if (translation.Length == 0 || source.StartsWith($"[{translation}] ", StringComparison.OrdinalIgnoreCase)
            || source.StartsWith($"【{translation}】", StringComparison.OrdinalIgnoreCase)) return source;
        var result = format switch
        {
            0 => $"【{translation}】{source}",
            1 => $"[{translation}] {source}",
            2 => $"{translation}-{source}",
            3 => $"{Path.GetFileNameWithoutExtension(source)}-{translation}{Path.GetExtension(source)}",
            _ => source
        };
        return result.Length > 240 ? source : VersionProfile.RequireName(result);
    }

    public static string? CompatibleLoader(GameInstance instance) => instance.Loaders.IsDefaultOrEmpty ? null : instance.Loaders
        .Select(x => x.Type switch
        {
            LoaderType.Cleanroom => "Forge", LoaderType.LegacyFabric => "Fabric",
            LoaderType.Fabric or LoaderType.Forge or LoaderType.Quilt or LoaderType.NeoForge or LoaderType.LiteLoader => x.Type.ToString(),
            _ => null
        }).FirstOrDefault(x => x is not null);

    private static IEnumerable<string> Tags(ResourceFileVersion file) =>
        file.SupportedLoaders.IsDefaultOrEmpty ? (string.IsNullOrWhiteSpace(file.Loader) ? [] : [file.Loader]) : file.SupportedLoaders;

    public static bool MatchesType(string type, ResourceFileVersion file)
    {
        var tags = Tags(file);
        if (!tags.Any()) return true;
        if (type == "mod") return tags.Any(ModLoaders.Contains);
        if (type == "datapack") return tags.Contains("datapack", StringComparer.OrdinalIgnoreCase);
        return true;
    }

    public static bool ShowLoader(string tag, bool hideQuilt, bool hasMultipleLoaders) =>
        !hideQuilt || !hasMultipleLoaders || !tag.Equals("quilt", StringComparison.OrdinalIgnoreCase);

    public static bool HasMultipleModLoaders(IEnumerable<ResourceFileVersion> files) =>
        files.SelectMany(Tags).Where(ModLoaders.Contains).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();

    public static bool MatchesLoader(GameInstance instance, ResourceFileVersion file, ResourceSearchItem item)
    {
        if (item.Loader != "mod") return true;
        var tags = Tags(file).Where(ModLoaders.Contains).ToArray();
        if (tags.Length == 0 && !item.Tags.IsDefaultOrEmpty) tags = item.Tags.Where(ModLoaders.Contains).ToArray();
        return tags.Length == 0 || !instance.Loaders.IsDefaultOrEmpty && instance.Loaders.Any(loader => tags.Contains(loader.Type.ToString(), StringComparer.OrdinalIgnoreCase)
            || loader.Type == LoaderType.Cleanroom && tags.Contains("forge", StringComparer.OrdinalIgnoreCase)
            || loader.Type == LoaderType.LegacyFabric && tags.Contains("fabric", StringComparer.OrdinalIgnoreCase));
    }

    public static ResourceFileVersion? Latest(ResourceSearchItem item, IEnumerable<ResourceFileVersion> files,
        GameInstance? target = null, string? requiredVersionId = null)
    {
        return files.Where(f => !string.IsNullOrWhiteSpace(f.DownloadUrl) && MatchesType(item.Loader, f) &&
                (requiredVersionId is null || f.Id == requiredVersionId) &&
                (target is null || (item.Loader is not ("mod" or "datapack") || f.SupportsMinecraftVersion(target.GameVersion))
                    && MatchesLoader(target, f, item)))
            .OrderByDescending(f => f.Channel.Equals("release", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(f => f.PublishedAt).FirstOrDefault();
    }

    public static ResourceSearchItem SelectFile(ResourceSearchItem item, ResourceFileVersion file, string? loader = null) =>
        item with
        {
            DownloadUrl = file.DownloadUrl, SelectedFileId = file.Id, SelectedFileName = file.FileName,
            SelectedLoader = loader, SizeBytes = file.SizeBytes, Sha1 = file.Sha1,
            Files = [file], Dependencies = file.Dependencies.IsDefault ? [] : file.Dependencies
        };

    public static IReadOnlyList<string> CommonLoaders(IEnumerable<ResourceSearchItem> projects)
    {
        HashSet<string>? common = null;
        foreach (var item in projects.Where(x => x.Loader == "mod"))
        {
            var tags = item.Files.SelectMany(Tags).Where(ModLoaders.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (tags.Count == 0) continue;
            if (common is null) common = tags;
            else common.IntersectWith(tags);
        }
        return common is null ? ["不限加载器"] : common.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static bool MatchesBatchLoader(string? loader, ResourceSearchItem item, ResourceFileVersion file) =>
        item.Loader != "mod" || loader is null or "不限加载器"
        || !Tags(file).Any(ModLoaders.Contains) || Tags(file).Contains(loader, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> CommonVersions(IEnumerable<ResourceSearchItem> projects, string? loader)
    {
        HashSet<string>? common = null;
        foreach (var item in projects)
        {
            var files = item.Files.Where(file => MatchesBatchLoader(loader, item, file)).ToArray();
            if (files.Length == 0) return [];
            var versions = files.SelectMany(file => file.SupportedMinecraftVersions.IsDefaultOrEmpty
                ? new[] { file.MinecraftVersion }.AsEnumerable() : file.SupportedMinecraftVersions)
                .Where(v => !string.IsNullOrWhiteSpace(v)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (versions.Count == 0) continue;
            if (common is null) common = versions;
            else common.IntersectWith(versions);
        }
        return common is null ? ["不限版本"] : common.OrderByDescending(v =>
            Version.TryParse(v, out var version) ? version : new Version(0, 0)).ThenByDescending(x => x).ToArray();
    }

    public static ResourceFileVersion? BatchFile(ResourceSearchItem project, string? loader, string version) =>
        Latest(project, project.Files.Where(f => MatchesBatchLoader(loader, project, f)
            && (version == "不限版本" || f.SupportsMinecraftVersion(version))));
}
