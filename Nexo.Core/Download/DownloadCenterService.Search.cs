using System.Collections.Immutable;
using System.Text.Json;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Core.Download;

public sealed partial class DownloadCenterService
{
    internal readonly record struct SearchWords(string Modrinth, string CurseForge);

    private static string NormalizedTitle(string title)
    {
        var end = title.IndexOf(" (", StringComparison.Ordinal);
        return new string(title.Take(end < 0 ? title.Length : end)
            .Where(c => !char.IsWhiteSpace(c) && !char.IsSurrogate(c)).ToArray()).ToLowerInvariant();
    }

    private static string CleanSearch(string query)
    {
        var plain = query.ToLowerInvariant();
        var compact = plain.Replace(" ", "");
        if (compact.Contains("optiforge")) return "optiforge";
        if (compact.Contains("optifabric")) return "optifabric";
        var cleaned = string.Join(' ', plain.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim('[', ']'))
            .Where(w => w is not ("" or "forge" or "fabric" or "for" or "mod" or "quilt"))
            .Distinct());
        return cleaned.Length == 0 ? query : cleaned;
    }

    private static IEnumerable<string> TitleWords(string slug, string title)
    {
        var start = title.IndexOf(" (", StringComparison.Ordinal);
        var english = start < 0 ? "" : title[(start + 2)..].Split(" - ", 2)[0];
        return (slug + " " + english).ToLowerInvariant().Split(
                [' ', '-', '_', '/', ':', '(', ')', '[', ']', '{', '}'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 1 && w.Any(char.IsAsciiLetter) &&
                w is not ("the" or "of" or "for" or "mod" or "and" or "forge" or "fabric" or "quilt" or "neoforge"))
            .Distinct();
    }

    internal static SearchWords SearchKeywords(ResourceSearchQuery query, CancellationToken ct)
    {
        var raw = query.Keyword.Trim();
        var plain = CleanSearch(raw);
        if (query.Category is not (ResourceCategory.Mod or ResourceCategory.DataPack) ||
            !raw.Any(c => c is >= '\u3400' and <= '\u9fff')) return new(plain, plain);

        // Only Chinese searches need the reverse lookup. Use the existing catalog without
        // allocating or maintaining a second dictionary of every translated project name.
        var key = NormalizedTitle(raw);
        if (key.Length == 0 || key.Length > 128) return new(plain, plain);
        var hits = new List<(string Slug, string Title, string Name)>();
        foreach (var (slug, title) in ModTranslations.Value)
        {
            ct.ThrowIfCancellationRequested();
            if (!title.Contains(key[0], StringComparison.OrdinalIgnoreCase)) continue;
            var name = NormalizedTitle(title);
            if (name.Contains(key, StringComparison.Ordinal)) hits.Add((slug, title, name));
        }
        if (hits.Count == 0) return new(plain, plain);
        var nearest = hits.OrderByDescending(hit => hit.Name == key).ThenByDescending(hit => hit.Name.StartsWith(key, StringComparison.Ordinal))
            .ThenBy(hit => hit.Name.Length).ThenBy(hit => hit.Slug.Length).Take(20).ToArray();
        var best = nearest[0];
        var words = TitleWords(best.Slug, best.Title).Take(6).ToArray();
        if (best.Name == key || nearest.Length == 1)
        {
            var mr = words.Length == 0 ? best.Slug : string.Join(' ', words);
            // Slugs for different loader ports can share the same translated name.
            var cf = nearest.Count(hit => hit.Name == key) == 1 ? best.Slug : mr;
            return new(mr, cf);
        }

        var common = nearest.SelectMany(hit => TitleWords(hit.Slug, hit.Title).Select(word => (word, hit.Name)))
            .Distinct().GroupBy(pair => pair.word).OrderByDescending(group => group.Count())
            .Where(group => group.Count() > 1).Select(group => group.Key).Take(2).ToArray();
        var partial = string.Join(' ', common.Length == 0 ? words : common);
        return partial.Length > 0 ? new(partial, partial) : new(plain, plain);
    }

    private static ImmutableArray<ResourceSearchItem> SortSearchResults(ResourceSearchQuery query,
        ImmutableArray<ResourceSearchItem> items)
    {
        if (items.Length <= 1) return items;
        if (query.SortOrder == ResourceSortOrder.Downloads)
            return [.. items.OrderByDescending(i => i.Downloads)];
        if (query.SortOrder != ResourceSortOrder.Default) return items;
        var key = NormalizedTitle(query.Keyword);
        double Score(ResourceSearchItem item)
        {
            var cf = item.Source == "CurseForge";
            var weight = query.Category switch
            {
                ResourceCategory.Mod or ResourceCategory.Modpack => cf ? 1 : 7,
                ResourceCategory.DataPack => cf ? 10 : 1,
                ResourceCategory.ResourcePack or ResourceCategory.Shader => cf ? 1 : 5,
                _ => 1
            };
            var popularity = Math.Max(1d, item.Downloads) * weight;
            if (key.Length == 0) return popularity;
            var translated = item.TranslatedTitle ?? GetModTranslation(item.TranslationKey);
            var english = NormalizedTitle(item.Title);
            var chinese = translated is null ? "" : NormalizedTitle(translated);
            var relevance = english == key || chinese == key || string.Equals(item.TranslationKey, key, StringComparison.OrdinalIgnoreCase) ? 1d
                : english.StartsWith(key, StringComparison.Ordinal) || chinese.StartsWith(key, StringComparison.Ordinal) ? .65
                : english.Contains(key) || chinese.Contains(key) ? .4
                : item.Description.Contains(query.Keyword, StringComparison.OrdinalIgnoreCase) ? .05 : 0;
            return relevance + Math.Log10(popularity) / 9 + (translated is null ? 0 : .2);
        }
        return [.. items.OrderByDescending(Score)];
    }

    private static DateTimeOffset? LastChange(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        value.TryGetDateTimeOffset(out var stamp) ? stamp : null;

    private static string VersionGroups(IEnumerable<string> versions) =>
        string.Join(';', versions.Select(v => Version.TryParse(v, out var game) ? $"{game.Major}.{game.Minor}" : v)
            .Distinct().Order(StringComparer.Ordinal));

    private static ImmutableArray<string> CurseTags(JsonElement item) =>
        item.TryGetProperty("latestFilesIndexes", out var indexes) && indexes.ValueKind == JsonValueKind.Array
            ? [.. indexes.EnumerateArray().Select(i => Field(i, "modLoader") switch
            {
                "1" or "Forge" => "forge", "3" or "LiteLoader" => "liteloader", "4" or "Fabric" => "fabric",
                "5" or "Quilt" => "quilt", "6" or "NeoForge" => "neoforge", _ => null
            }).OfType<string>().Distinct()] : [];

    private static string LoaderNames(ResourceSearchItem item) => string.Join(';', item.Tags
        .Select(t => t.ToLowerInvariant()).Where(t => t is "forge" or "fabric" or "neoforge" or "quilt" or "liteloader")
        .Distinct().Order(StringComparer.Ordinal));

    private sealed class SeenProjects
    {
        private readonly HashSet<(string Source, string Id)> _ids = [];
        private readonly Dictionary<string, List<ResourceSearchItem>> _names = new(StringComparer.OrdinalIgnoreCase);

        private static IEnumerable<string> Keys(ResourceSearchItem item)
        {
            if (item.TranslationKey is { Length: > 0 } slug)
            {
                yield return "s:" + new string(slug.Where(char.IsLetterOrDigit).ToArray());
                if (GetModTranslation(slug) is { } translated) yield return "t:" + translated;
            }
            if (!string.IsNullOrWhiteSpace(item.Title)) yield return "t:" + item.Title;
            if (!string.IsNullOrWhiteSpace(item.Description)) yield return "d:" + item.Description;
        }

        public static bool Compatible(ResourceSearchItem item, ResourceSearchItem other) =>
            item.Source != other.Source &&
            (item.Loader == "shader" || item.SearchVersions == other.SearchVersions) &&
            (item.SearchUpdated is not { } a || other.SearchUpdated is not { } b || Math.Abs((a - b).TotalDays) <= 7) &&
            LoaderNames(item) == LoaderNames(other);

        public bool Contains(ResourceSearchItem item)
        {
            if (_ids.Contains((item.Source, item.Id))) return true;
            foreach (var key in Keys(item))
                if (_names.TryGetValue(key, out var group) && group.Any(x => Compatible(item, x))) return true;
            return false;
        }

        public void Add(ResourceSearchItem item)
        {
            if (!_ids.Add((item.Source, item.Id))) return;
            foreach (var key in Keys(item))
            {
                if (!_names.TryGetValue(key, out var matches)) _names.Add(key, matches = []);
                matches.Add(item);
            }
        }
    }

    private static string ModrinthGameVersion(JsonElement hit, string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested)) return requested;
        if (!hit.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Array) return "";
        string? latest = null, release = null;
        foreach (var candidate in versions.EnumerateArray())
        {
            if (candidate.ValueKind != JsonValueKind.String || candidate.GetString() is not { Length: > 0 } id) continue;
            latest = id;
            if (Version.TryParse(id, out _)) release = id;
        }
        return release ?? latest ?? "";
    }
}
