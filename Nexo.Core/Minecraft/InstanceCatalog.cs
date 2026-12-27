using Nexo.Core.Contracts.Instances;

namespace Nexo.Core.Minecraft;

internal static class InstanceCatalog
{
    private static readonly HashSet<string> KnownAprilFools = new(StringComparer.OrdinalIgnoreCase)
    {
        "2.0", "15w14a", "1.RV-Pre1", "3D Shareware v1.34",
        "20w14infinite", "20w14~", "22w13oneBlockAtATime",
        "23w13a_or_b", "24w14potato", "25w14craftmine"
    };

    internal static bool IsAprilFools(string id, DateTimeOffset releasedAt, string? kind)
    {
        if (KnownAprilFools.Contains(id)) return true;
        if (id.Contains("potato", StringComparison.OrdinalIgnoreCase)
            || id.Contains("infinite", StringComparison.OrdinalIgnoreCase)
            || id.Contains("shareware", StringComparison.OrdinalIgnoreCase)
            || id.Contains("oneblock", StringComparison.OrdinalIgnoreCase)
            || id.Contains("craftmine", StringComparison.OrdinalIgnoreCase))
            return true;
        // Official April 1st special releases (non-standard release)
        var utc = releasedAt.UtcDateTime;
        return utc.Month == 4 && utc.Day == 1 && !string.Equals(kind, "release", StringComparison.OrdinalIgnoreCase);
    }

    internal static IEnumerable<GameInstance> Classify(IEnumerable<GameInstance> source)
    {
        foreach (var group in source.GroupBy(x => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(x.Directory)),
                     StringComparer.OrdinalIgnoreCase))
        {
            var ordinary = new List<GameInstance>();
            var newest = new Dictionary<(int Major, int Minor), GameInstance>();
            var snapshots = new HashSet<Guid>();
            GameInstance? latest = null;
            foreach (var game in group)
            {
                var id = game.GameVersion;
                var kind = game.VersionKind;
                var category = game.Category;
                if (game.ProfileError is not null && category != InstanceCategory.Hidden) category = InstanceCategory.Error;
                if (category == InstanceCategory.Automatic)
                {
                    if (IsAprilFools(id, game.ReleasedAt, kind)) category = InstanceCategory.AprilFools;
                    else if (game.HasModLoader) category = InstanceCategory.Modded;
                    else if (kind is "old_alpha" or "old_beta") category = InstanceCategory.LessUsed;
                }
                if (category != InstanceCategory.Automatic || game.IsFavorite)
                {
                    yield return game with { EffectiveCategory = category == InstanceCategory.Automatic ? InstanceCategory.Regular : category };
                    continue;
                }

                ordinary.Add(game);
                var release = MinecraftVersionHelper.TryParseReleaseNumbers(id, out var major, out var minor, out var patch);
                if (kind == "snapshot" || id.Contains("pre", StringComparison.OrdinalIgnoreCase) ||
                    id.Contains("rc", StringComparison.OrdinalIgnoreCase) || id.Contains("snapshot", StringComparison.OrdinalIgnoreCase) ||
                    id.Length >= 6 && id[2] is 'w' or 'W')
                    snapshots.Add(game.Id);
                if (!HasOptiFine(game) && (latest is null || game.ReleasedAt > latest.ReleasedAt)) latest = game;
                if (!release || snapshots.Contains(game.Id)) continue;
                if (!newest.TryGetValue((major, minor), out var before) || IsNewer(game, before, patch))
                    newest[(major, minor)] = game;
            }
            var regular = newest.Values.Select(v => v.Id).ToHashSet();
            if (latest is not null && latest.ReleasedAt.Year > 2000 && snapshots.Contains(latest.Id)) regular.Add(latest.Id);
            foreach (var game in ordinary)
                yield return game with { EffectiveCategory = regular.Contains(game.Id) ? InstanceCategory.Regular : InstanceCategory.LessUsed };
        }
    }

    private static bool HasOptiFine(GameInstance game) => !game.Loaders.IsDefaultOrEmpty &&
        game.Loaders.Any(x => x.Type == LoaderType.OptiFine);

    private static bool IsNewer(GameInstance game, GameInstance before, int patch)
    {
        if (HasOptiFine(game) != HasOptiFine(before)) return HasOptiFine(game);
        if (HasOptiFine(game)) return ComponentCode(game) > ComponentCode(before);
        if (game.ReleasedAt != before.ReleasedAt) return game.ReleasedAt > before.ReleasedAt;
        MinecraftVersionHelper.TryParseReleaseNumbers(before.GameVersion, out _, out _, out var oldPatch);
        if (patch != oldPatch) return patch > oldPatch;
        return false;
    }

    internal static IEnumerable<GameInstance> Filter(IEnumerable<GameInstance> source, InstanceQuery query)
    {
        var text = query.Search?.Trim();
        foreach (var item in source)
        {
            if (!query.IncludeHidden && item.IsHidden != query.HiddenOnly) continue;
            if (query.Category is { } category && item.EffectiveCategory != category) continue;
            if (query.FavoritesOnly && !item.IsFavorite) continue;
            if (!string.IsNullOrWhiteSpace(query.Group) && !string.Equals(item.Group, query.Group, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrEmpty(text) && !item.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                && !item.VersionAndLoadersSummary.Contains(text, StringComparison.OrdinalIgnoreCase)
                && item.SummaryNote?.Contains(text, StringComparison.OrdinalIgnoreCase) != true
                && item.Modpack?.Title?.Contains(text, StringComparison.OrdinalIgnoreCase) != true
                && item.ModpackVersion?.Contains(text, StringComparison.OrdinalIgnoreCase) != true
                && !MatchesComponentVersion(item, text)) continue;
            yield return item;
        }
    }

    private static bool MatchesComponentVersion(GameInstance game, string query)
    {
        if (game.Loaders.IsDefaultOrEmpty) return false;
        foreach (var loader in game.Loaders)
        {
            var name = loader.Type == LoaderType.LegacyFabric ? "Legacy Fabric" : loader.Type.ToString();
            if ((name + " " + loader.Version).Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static IOrderedEnumerable<GameInstance> Sorted(IEnumerable<GameInstance> source) =>
        source.OrderBy(Order).ThenByDescending(x => x.ReleasedAt.Year >= 2000 ? x.ReleasedAt : default)
            .ThenByDescending(LoaderFlags).ThenByDescending(ComponentCode)
            .ThenByDescending(x => x.Name, StringComparer.Ordinal);

    internal static int Order(GameInstance instance) => instance.IsFavorite && !instance.IsHidden ? 0 : (int)instance.EffectiveCategory;

    private static int Priority(LoaderType type) => type switch
    {
        LoaderType.Fabric => 0, LoaderType.Quilt => 1, LoaderType.LegacyFabric => 2,
        LoaderType.NeoForge => 3, LoaderType.Forge => 4, LoaderType.Cleanroom => 5,
        LoaderType.LabyMod => 6, LoaderType.OptiFine => 7, LoaderType.LiteLoader => 8, _ => 9
    };

    internal static int LoaderOrder(GameInstance instance)
    {
        var order = 9;
        if (!instance.Loaders.IsDefaultOrEmpty)
            foreach (var loader in instance.Loaders) order = Math.Min(order, Priority(loader.Type));
        return order;
    }

    // Sort every present loader in priority order, including secondary components.
    internal static int LoaderFlags(GameInstance instance)
    {
        var flags = 0;
        if (!instance.Loaders.IsDefaultOrEmpty)
            foreach (var loader in instance.Loaders)
                if (Priority(loader.Type) is var rank and < 9) flags |= 1 << (8 - rank);
        return flags;
    }

    internal static long ComponentCode(GameInstance instance)
    {
        if (instance.Loaders.IsDefaultOrEmpty) return 0;
        long opti = 0;
        foreach (var loader in instance.Loaders)
        {
            if (string.IsNullOrEmpty(loader.Version)) continue;
            var version = loader.Version.AsSpan();
            if (loader.Type == LoaderType.OptiFine) opti = OptiFineCode(version);
            if (loader.Type is not (LoaderType.Forge or LoaderType.NeoForge or LoaderType.Cleanroom)) continue;
            var dash = version.IndexOf('-');
            if (dash > 0 && version[..dash].SequenceEqual(instance.GameVersion)) version = version[(dash + 1)..];
            var code = ForgeCode(version);
            if (code > 0) return code;
        }
        return opti;
    }

    private static long ForgeCode(ReadOnlySpan<char> version)
    {
        Span<int> parts = stackalloc int[4];
        var count = 0;
        while (count < parts.Length && version.IndexOfAnyInRange('0', '9') is >= 0 and var index)
        {
            version = version[index..];
            parts[count++] = ReadDigits(ref version);
        }
        if (count == 0) return 0;
        return parts[0] * 1_000_000L + (count > 1 ? parts[1] * 10_000L : 0) +
            (count > 2 ? parts[count - 1] : 0);
    }

    private static long OptiFineCode(ReadOnlySpan<char> version)
    {
        // Both HD_U/I7_pre10 and the older I7_pre10 form occur in saved profiles.
        var marker = version.LastIndexOf("HD_U", StringComparison.OrdinalIgnoreCase);
        if (marker >= 0) version = version[(marker + 4)..].TrimStart("/_ -");
        if (version.Length < 2 || !char.IsAsciiLetter(version[0]) || !char.IsAsciiDigit(version[1])) return 0;
        var letter = char.ToUpperInvariant(version[0]) - 'A' + 1;
        version = version[1..];
        var code = (letter * 100L + ReadDigits(ref version)) * 100;
        var pre = version.IndexOf("pre", StringComparison.OrdinalIgnoreCase);
        var beta = version.IndexOf("beta", StringComparison.OrdinalIgnoreCase);
        if (pre < 0 && beta < 0) return code + 99;
        version = version[(pre >= 0 ? pre + 3 : beta + 4)..].TrimStart("_ -");
        return code + (pre >= 0 ? 50 : 0) + (version.IsEmpty ? 1 : ReadDigits(ref version));
    }

    private static int ReadDigits(ref ReadOnlySpan<char> value)
    {
        var length = value.IndexOfAnyExceptInRange('0', '9');
        if (length < 0) length = value.Length;
        _ = int.TryParse(value[..length], out var number);
        value = value[length..];
        return number;
    }
}
