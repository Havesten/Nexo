using Nexo.Core.Contracts.Downloads;

namespace Nexo.Core.Download;

// Acronyms come from project names, never from paths or player-supplied URLs.
internal static class ModNames
{
    internal static string Initials(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        Span<char> letters = stackalloc char[12];
        int n = 0;
        for (int i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c is '(' or '[' && n >= 2) break;
            if (!char.IsAsciiLetterOrDigit(c)) continue;
            if (i > 0 && char.IsAsciiLetterOrDigit(name[i - 1]) &&
                !(char.IsAsciiDigit(c) != char.IsAsciiDigit(name[i - 1]) ||
                 char.IsAsciiLetterUpper(c) && (char.IsAsciiLetterLower(name[i - 1]) ||
                    (i + 1 < name.Length && char.IsAsciiLetterLower(name[i + 1]))))) continue;
            if (n == letters.Length) return "";
            letters[n++] = char.ToLowerInvariant(c);
        }
        return n > 1 ? new string(letters[..n]) : "";
    }

    internal static string? Known(string term) => term switch
    {
        "dh" => "Distant Horizons", "jei" => "Just Enough Items", "rei" => "Roughly Enough Items",
        "nei" => "Not Enough Items", "ae2" => "Applied Energistics 2", "ae" => "Applied Energistics",
        "ic2" => "Industrial Craft 2", "bop" => "Biomes O Plenty", "tfc" => "TerraFirmaCraft",
        "tcon" => "Tinkers Construct", "xa" => "Xaero", "ftbq" => "FTB Quests",
        "xmm" => "Xaero's Minimap", "xwm" => "Xaero's World Map",
        "wthit" => "What The Hell Is That", "ea" => "Eating Animation",
        "mek" => "Mekanism", "oc" => "OpenComputers", "bcc" => "Better Compatibility Checker",
        "fapi" => "Fabric API", "c2me" => "Concurrent Chunk Management Engine", "cc" => "ComputerCraft",
        "rs" => "Refined Storage", "tf" => "Twilight Forest", "aa" => "Actually Additions",
        "eio" => "Ender IO", "etf" => "Entity Texture Features", "emf" => "Entity Model Features",
        "yacl" => "YetAnotherConfigLib",
        _ => null
    };

    internal static bool IsShort(string text) => text.Length is >= 2 and <= 8 && text.All(char.IsAsciiLetterOrDigit);
}

public sealed partial class DownloadCenterService
{
    private static readonly Lazy<Dictionary<string, string>> ShortNames = new(() =>
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var caption in ModTranslations.Value.Values)
        {
            var start = caption.IndexOf(" (", StringComparison.Ordinal);
            if (start < 0) continue;
            var end = caption.IndexOf(')', start + 2);
            if (end < 0) continue;
            var name = caption[(start + 2)..end].Trim();
            if (name.Length is < 4 or > 100 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '\'')) continue;
            var key = ModNames.Initials(name);
            if (key.Length is < 3 or > 8) continue;
            if (result.TryGetValue(key, out var other) && !name.Equals(other, StringComparison.OrdinalIgnoreCase))
                result[key] = ""; // Ambiguous initials only work for local filtering.
            else result[key] = name;
        }
        return result;
    });

    internal static string? ExpandedName(string text)
    {
        if (!ModNames.IsShort(text)) return null;
        var key = text.ToLowerInvariant();
        var expansion = ModNames.Known(key);
        if (expansion == null && text.Length >= 3)
            expansion = ShortNames.Value.GetValueOrDefault(key);
        return string.IsNullOrEmpty(expansion) || text.Equals(expansion, StringComparison.OrdinalIgnoreCase) ? null : expansion;
    }

    // Merge a small set of exact expanded matches with the unmodified query.
    // Reuse cached source pages and leave their provider cursors untouched.
    private static async Task<ResourceSearchPage> WithAliasesAsync(ResourceSearchQuery query, bool refresh,
        Func<ResourceSearchQuery, bool, Task<ResourceSearchPage>> fetch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var text = query.Keyword?.Trim() ?? "";
        if (query.Category is not (ResourceCategory.Mod or ResourceCategory.Aggregate) ||
            query.Category == ResourceCategory.Aggregate && !string.IsNullOrEmpty(query.Tag) && query.Tag != "Mod" ||
            !ModNames.IsShort(text) || query.Page > 96)
            return await fetch(query, refresh).ConfigureAwait(false);
        var expansion = ModNames.Known(text.ToLowerInvariant());
        if (expansion == null && text.Length > 2)
            expansion = await Task.Run(() => ExpandedName(text), ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(expansion) || text.Equals(expansion, StringComparison.OrdinalIgnoreCase))
            return await fetch(query, refresh).ConfigureAwait(false);

        var limit = Math.Clamp(query.Limit, 1, 40);
        var page = Math.Max(1, query.Page);
        var expanded = fetch(query with { Category = ResourceCategory.Mod, Tag = query.Category == ResourceCategory.Mod
            ? query.Tag : null, Keyword = expansion, Page = 1, Limit = 8 }, refresh && page == 1);
        var first = fetch(query with { Page = 1 }, refresh && page == 1);
        await Task.WhenAll(expanded, first).ConfigureAwait(false);
        var extra = await expanded.ConfigureAwait(false);
        var primary = await first.ConfigureAwait(false);
        var name = NormalizedTitle(expansion);
        bool Full(ResourceSearchItem i) => NormalizedTitle(i.Title).StartsWith(name, StringComparison.Ordinal)
            || ModNames.Initials(i.Title).Equals(text, StringComparison.OrdinalIgnoreCase)
            || string.Equals(i.TranslationKey?.Replace("-", ""), name, StringComparison.OrdinalIgnoreCase);
        var candidates = extra.Items.Where(Full).Take(4).ToList();
        if (candidates.Count == 0) return page == 1 ? primary : await fetch(query, refresh).ConfigureAwait(false);

        var seen = new HashSet<(string, string)>();
        var output = new List<ResourceSearchItem>();
        void Add(ResourceSearchItem item)
        {
            if (!seen.Add((item.Source, item.Id))) return;
            if (item.OtherSource is { } peer) seen.Add((peer.Source, peer.Id));
            output.Add(query.Category == ResourceCategory.Aggregate && item.AggregateCategory == null
                ? item with { AggregateCategory = CategoryLabel(item.Loader) } : item);
        }
        int Rank(ResourceSearchItem item) => item.Title.Equals(text, StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.TranslationKey, text, StringComparison.OrdinalIgnoreCase) ? 0
            : NormalizedTitle(item.Title) == name ? 1 : Full(item) ? 2 : 3;
        var merged = primary.Items.Concat(candidates);
        foreach (var item in query.SortOrder switch
        {
            ResourceSortOrder.Downloads => merged.OrderByDescending(i => i.Downloads),
            ResourceSortOrder.Updated => merged.OrderByDescending(i => i.SearchUpdated),
            ResourceSortOrder.Default or ResourceSortOrder.Relevance => merged.OrderBy(Rank),
            _ => merged
        }) Add(item);
        var end = page * limit;
        for (int p = 2; output.Count <= end && primary.HasNext && p <= page + 4; p++)
        {
            ct.ThrowIfCancellationRequested();
            primary = await fetch(query with { Page = p }, refresh && p == page).ConfigureAwait(false);
            foreach (var item in primary.Items) Add(item);
        }
        return new([.. output.Skip(end - limit).Take(limit)], output.Count > end || primary.HasNext,
            primary.SourceWarning ?? extra.SourceWarning);
    }
}
