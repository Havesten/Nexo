using System.Collections.Concurrent;
using System.Collections.Immutable;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Core.Download;

public sealed partial class DownloadCenterService
{
    private static readonly ResourceCategory[] AggregateCategories =
        [ResourceCategory.Mod, ResourceCategory.Modpack, ResourceCategory.ResourcePack,
         ResourceCategory.Shader, ResourceCategory.DataPack, ResourceCategory.World];

    private sealed record AggregatePage(DateTimeOffset Created, ResourceSearchPage Result, int[] Pages,
        ImmutableArray<ResourceSearchItem> Overflow);
    private readonly ConcurrentDictionary<(ResourceSearchQuery Query, bool Chinese, int Mode), AggregatePage> _aggregatePages = new();

    // Each provider/category has a separate cursor. Keep unused rows for the following page.
    private async Task<ResourceSearchPage> SearchAllSitesAsync(ResourceSearchQuery query, bool refresh,
        int threads, bool chinese, int mode, CancellationToken ct)
    {
        if (query.Keyword.Length == 0) return new([], false, "输入关键词，搜索 Modrinth 和 CurseForge。");
        var searches = (from category in AggregateCategories
                        where string.IsNullOrEmpty(query.Tag) || category.ToString() == query.Tag
                        where string.IsNullOrEmpty(query.Loader) || category is ResourceCategory.Mod or ResourceCategory.Modpack
                        from source in new[] { DownloadSourceFilter.Modrinth, DownloadSourceFilter.CurseForge }
                        where query.SourceFilter is DownloadSourceFilter.All || query.SourceFilter == source
                        where category != ResourceCategory.World || source != DownloadSourceFilter.Modrinth
                        select (category, source)).ToArray();
        if (searches.Length == 0) return new([], false, "当前来源或加载器不支持该分类。");
        var key = (query, chinese, mode);
        var now = DateTimeOffset.UtcNow;
        if (!refresh && _aggregatePages.TryGetValue(key, out var cached) && now - cached.Created < TimeSpan.FromMinutes(3))
            return cached.Result;
        if (refresh)
            foreach (var old in _aggregatePages.Keys)
                if (old.Query.Page >= query.Page && (old.Query with { Page = query.Page }) == query)
                    _aggregatePages.TryRemove(old, out _);
        var cursor = new int[searches.Length];
        var prior = query with { Page = query.Page - 1 };
        var overflow = ImmutableArray<ResourceSearchItem>.Empty;
        if (query.Page > 1)
        {
            if (!_aggregatePages.TryGetValue((prior, chinese, mode), out var previous))
            {
                if (query.Page > 96) return new([], false, "搜索已过期，请从第一页重新搜索。");
                for (int p = 1; p < query.Page; p++)
                {
                    var earlier = await SearchAllSitesAsync(query with { Page = p }, false, threads, chinese, mode, ct).ConfigureAwait(false);
                    if (!earlier.HasNext) return new([], false, earlier.SourceWarning);
                }
                _aggregatePages.TryGetValue((prior, chinese, mode), out previous);
            }
            if (previous is null || !previous.Result.HasNext) return new([], false, previous?.Result.SourceWarning);
            cursor = (int[])previous.Pages.Clone();
            overflow = previous.Overflow;
        }
        var perSite = Math.Clamp((query.Limit * 2 + searches.Length - 1) / searches.Length, 3, 40);
        var pages = new List<ResourceSearchPage> { new(overflow, false) };
        var combined = CombineSites(query, pages);
        for (var pass = 0; pass < 3 && combined.Items.Length < query.Limit; pass++)
        {
            var pending = Enumerable.Range(0, cursor.Length).Where(i => cursor[i] >= 0).ToArray();
            if (pending.Length == 0) break;
            var results = new ResourceSearchPage[pending.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, pending.Length), new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(threads, 1, 4), CancellationToken = ct
            }, async (index, token) =>
            {
                var i = pending[index];
                var (category, source) = searches[i];
                var result = await SearchPageAsync(query with { Category = category, SourceFilter = source,
                    Tag = null, Page = cursor[i] + 1, Limit = perSite }, refresh, token).ConfigureAwait(false);
                results[index] = result;
                cursor[i] = result.HasNext ? cursor[i] + 1 : -1;
            }).ConfigureAwait(false);
            pages.AddRange(results);
            combined = CombineSites(query, pages);
        }

        ct.ThrowIfCancellationRequested();
        var remaining = combined.Items.Length <= query.Limit ? [] : combined.Items[query.Limit..];
        var page = combined with { Items = [..combined.Items.Take(query.Limit)], HasNext = !remaining.IsEmpty || cursor.Any(c => c >= 0) };
        if (page.SourceWarning is null || !page.Items.IsEmpty)
        {
            if (_aggregatePages.Count >= 48)
                foreach (var old in _aggregatePages.OrderBy(entry => entry.Value.Created).Take(12))
                    _aggregatePages.TryRemove(old.Key, out _);
            _aggregatePages[key] = new(now, page, cursor, remaining);
        }
        return page;
    }

    internal static string? CategoryLabel(string type) => type switch
    {
        "mod" => "Mod", "modpack" => "整合包", "resourcepack" => "资源包",
        "shader" => "光影", "datapack" => "数据包", "world" => "世界", _ => null
    };

    internal static string? FormatCompatibility(IEnumerable<string> versions, IEnumerable<string> loaders)
    {
        var game = versions.Where(v => v.Length <= 40 && !v.Any(char.IsControl)).Distinct().Take(500)
            .Select(v => Version.TryParse(v, out var value) ? value : null).OfType<Version>().OrderDescending().ToArray();
        var range = game.Length switch { 0 => "", 1 => game[0].ToString(), _ => $"{game[^1]} – {game[0]}" };
        var platforms = loaders.Where(l => l.Length < 30).Select(l => l.ToLowerInvariant() switch
        {
            "forge" => "Forge", "neoforge" => "NeoForge", "fabric" => "Fabric", "quilt" => "Quilt",
            "liteloader" => "LiteLoader", "iris" => "Iris", "optifine" => "OptiFine", _ => null
        }).OfType<string>().Distinct().ToArray();
        var platform = string.Join(" / ", platforms);
        var text = range.Length == 0 ? platform : platform.Length == 0 ? range : $"{range}（{platform}）";
        return text.Length == 0 ? null : text;
    }

    internal static ResourceSearchPage CombineSites(ResourceSearchQuery query, IReadOnlyList<ResourceSearchPage> pages)
    {
        var cards = new List<ResourceSearchItem>();
        var ids = new HashSet<(string, string)>();
        var items = pages.SelectMany(p => p.Items.Select((item, rank) => (item, rank))).OrderBy(r => r.rank);
        foreach (var (item, _) in items)
        {
            if (!ids.Add((item.Source, item.Id))) continue;
            if (item.OtherSource is { } peer) ids.Add((peer.Source, peer.Id));
            int alternate = cards.FindIndex(other => other.Loader == item.Loader && other.Source != item.Source &&
                other.OtherSource == null && SameProject(other, item));
            if (alternate < 0)
            {
                cards.Add(item with { AggregateCategory = CategoryLabel(item.Loader) });
            }
            else cards[alternate] = cards[alternate] with { OtherSource = item };
        }
        var sorted = query.SortOrder is ResourceSortOrder.Updated
            ? cards.OrderByDescending(i => i.SearchUpdated).ToImmutableArray() : SortSearchResults(query, [.. cards]);
        var warnings = pages.Select(p => p.SourceWarning).Where(w => !string.IsNullOrEmpty(w)).Distinct().ToArray();
        var warning = string.Join(" ", warnings.Select(w =>
        {
            foreach (var source in new[] { "Modrinth", "CurseForge" })
                if (w == source + " 暂时不可用。" && sorted.Any(i => i.Source == source || i.OtherSourceName == source))
                    return source + " 部分分类加载失败。";
            return w;
        }));
        return new(sorted, pages.Any(p => p.HasNext), warning.Length == 0 ? null : warning);
    }

    private static bool SameProject(ResourceSearchItem a, ResourceSearchItem b)
    {
        var slug = !string.IsNullOrWhiteSpace(a.TranslationKey) &&
            a.TranslationKey.Equals(b.TranslationKey, StringComparison.OrdinalIgnoreCase);
        var title = !string.IsNullOrWhiteSpace(a.Title) && NormalizedTitle(a.Title) == NormalizedTitle(b.Title);
        var author = !string.IsNullOrWhiteSpace(a.Author) && a.Author.Equals(b.Author, StringComparison.OrdinalIgnoreCase);
        return slug && (title || author) || author && title;
    }
}
