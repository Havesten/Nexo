using System.Collections.Immutable;
using Nexo.Core.Contracts.Content;

namespace Nexo.Core.Content;

/// <summary>Resolves the loadable subset of the archive tree before indexing providers, conflicts and dependents.</summary>
internal static class ModDependencyIndex
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> Platform = new(
        ["minecraft", "java", "fabricloader", "quilt_loader", "quilt", "forge", "neoforge", "mcp",
            "modlauncher", "fmlloader", "cleanroom", "liteloader"], Ids);

    private sealed record Provider(int Key, int Host, string Id, string Version, string Name);
    private static bool Known(string? value) => !string.IsNullOrWhiteSpace(value) && value != "未知" && !value.Contains('$');

    private static bool Satisfies(string loader, string range, string version) =>
        !Known(version) || range == "*" || McConstraintMatcher.Satisfies(range, loader, McConstraintMatcher.StripV(version));

    private static bool Fits(InspectedMod node, string game)
    {
        if (game.Length == 0) return true;
        foreach (var dep in node.Dependencies)
            if (dep.IsRequired && Ids.Equals(dep.Id, "minecraft") && !Satisfies(node.Loader, dep.VersionRange, game))
                return McConstraintMatcher.ContainsVersionToken(node.FileName, game)
                    || McConstraintMatcher.ContainsVersionToken(node.Version, game);
        return true;
    }

    private static IEnumerable<InspectedMod> Walk(InspectedMod parent, Func<InspectedMod, bool>? eligible = null)
    {
        foreach (var node in parent.Children)
        {
            if (eligible is not null && !eligible(node)) continue;
            yield return node;
            foreach (var child in Walk(node, eligible)) yield return child;
        }
    }

    private static bool InJarRange(string? range, string value)
    {
        if (string.IsNullOrWhiteSpace(range)) return true;
        range = range.Trim();
        return range[0] is '[' or '(' ? McConstraintMatcher.Satisfies(range, "Forge", value)
            : McConstraintMatcher.CompareMavenVersions(range, value) == 0;
    }

    private static HashSet<InspectedMod> Resolve(InspectedMod[] roots, string game, CancellationToken ct)
    {
        var eligible = roots.SelectMany(host => Walk(host, node => Fits(node, game))).ToHashSet();
        if (eligible.Count == 0) return [];

        foreach (var group in eligible.Where(n => n.Coordinate != null).GroupBy(n => n.Coordinate!, Ids).ToArray())
        {
            ct.ThrowIfCancellationRequested();
            var chosen = group.Select(n => n.ArtifactVersion ?? n.Version).Where(Known).Distinct(Ids)
                .OrderDescending(Comparer<string>.Create(McConstraintMatcher.CompareMavenVersions))
                .FirstOrDefault(candidate => group.All(n => InJarRange(n.ArtifactRange, candidate)));
            foreach (var node in group)
                if (chosen is null || McConstraintMatcher.CompareMavenVersions(node.ArtifactVersion ?? node.Version, chosen) != 0)
                    eligible.Remove(node);
        }

        // A rejected parent also rejects its whole subtree. Requirements from a rejected subtree
        // must not force a different Fabric version in a later round.
        var candidates = roots.SelectMany(host => Walk(host, eligible.Contains))
            .Where(n => n.Identified && n.Loader is "Fabric" or "Quilt")
            .GroupBy(n => n.Id, Ids).Select(g => g.OrderByDescending(n => n.Version,
                Comparer<string>.Create(McConstraintMatcher.CompareFabricVersions)).ToArray()).ToArray();
        if (candidates.Length == 0) return roots.SelectMany(host => Walk(host, eligible.Contains)).ToHashSet();

        var selected = new HashSet<InspectedMod>();
        var seen = new HashSet<string>();
        for (var pass = 0; pass <= Math.Min(eligible.Count + 1, 128); pass++)
        {
            ct.ThrowIfCancellationRequested();
            var requirements = roots.Concat(selected)
                .SelectMany(node => node.Dependencies.Where(d => d.IsRequired).Select(dep => (node.Loader, Dep: dep)))
                .ToLookup(x => x.Dep.Id, Ids);
            var active = new HashSet<InspectedMod>(eligible);
            var signature = new System.Text.StringBuilder();
            foreach (var group in candidates)
            {
                var rules = requirements[group[0].Id];
                var index = Array.FindIndex(group, node => rules.All(rule =>
                    Satisfies(rule.Loader, rule.Dep.VersionRange, node.Version)));
                signature.Append(index).Append(',');
                foreach (var node in group)
                    if (index < 0 || McConstraintMatcher.CompareFabricVersions(node.Version, group[index].Version) != 0)
                        active.Remove(node);
            }
            if (!seen.Add(signature.ToString())) break;
            selected = roots.SelectMany(host => Walk(host, active.Contains)).ToHashSet();
        }
        return selected;
    }

    internal static ImmutableArray<EmbeddedModInfo> Describe(InspectedMod root, HashSet<InspectedMod>? selected = null, bool enabled = true)
    {
        if (root.Children.Count == 0) return [];
        return [.. Walk(root).Select(node =>
        {
            var active = enabled && (selected is null || selected.Contains(node)) && (node.Identified || node.Error is null);
            return new EmbeddedModInfo(node.Id, node.DisplayName, node.Version, node.FileName)
            {
                Loader = node.Loader, Depth = node.Depth, PathInArchive = node.NestedPath,
                IsSelected = active, Note = node.Error ?? (active ? null : enabled ? "未选中" : "宿主已禁用")
            };
        })];
    }

    internal static ImmutableArray<ModEntry> Build(List<(ModEntry File, InspectedMod Root)> files, string game, CancellationToken ct)
    {
        if (files.Count == 0) return [];
        var selected = Resolve(files.Where(f => f.File.IsEnabled).Select(f => f.Root).ToArray(), game, ct);
        var providers = new Dictionary<string, List<Provider>>(Ids);
        var sources = new Dictionary<InspectedMod, Provider>();
        var siblings = new Dictionary<(InspectedMod, string), Provider>();
        var nodes = new List<InspectedMod>[files.Count];
        var conflictRows = new List<ModConflict>[files.Count];
        var next = 0;
        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (file, root) = files[i];
            nodes[i] = [root, .. Walk(root, node => file.IsEnabled ? selected.Contains(node) : Fits(node, game))];
            conflictRows[i] = [];
            foreach (var node in nodes[i])
            {
                if (!node.Identified) continue;
                var source = new Provider(next++, i, node.Id, node.Version, node.DisplayName);
                sources.Add(node, source);
                Add(source.Id, source);
                foreach (var (id, version) in node.Aliases)
                {
                    if (Ids.Equals(id, node.Id)) continue;
                    var provider = version is null ? source : new Provider(next++, i, id, version, id);
                    siblings[(node, id.ToLowerInvariant())] = provider;
                    Add(id, provider);
                }
            }
        }

        void Add(string id, Provider source)
        {
            if (!providers.TryGetValue(id, out var list)) providers[id] = list = [];
            list.Add(source);
        }

        var pairs = new Dictionary<(Provider Left, Provider Right), bool>();
        foreach (var (node, owner) in sources)
        {
            ct.ThrowIfCancellationRequested();
            if (!files[owner.Host].File.IsEnabled) continue;
            foreach (var conflict in node.Conflicts)
            {
                if (!providers.TryGetValue(conflict.Target, out var options)) continue;
                var from = siblings.GetValueOrDefault((node, conflict.Owner.ToLowerInvariant())) ?? owner;
                foreach (var to in options)
                {
                    if (to == from || !files[to.Host].File.IsEnabled) continue;
                    if (conflict.Range != "*" && (!Known(to.Version) || !Satisfies(node.Loader, conflict.Range, to.Version))) continue;
                    var pair = from.Key < to.Key ? (from, to) : (to, from);
                    pairs[pair] = conflict.Hard || pairs.GetValueOrDefault(pair);
                }
            }
        }
        foreach (var ((a, b), hard) in pairs)
        {
            conflictRows[a.Host].Add(new(a.Id, b.Id, hard, files[b.Host].File.FilePath));
            if (a.Host != b.Host) conflictRows[b.Host].Add(new(b.Id, a.Id, hard, files[a.Host].File.FilePath));
        }

        var duplicateIds = Duplicates(m => m.Id);
        var duplicateNames = Duplicates(m => m.DisplayName);
        HashSet<string> Duplicates(Func<ModEntry, string> key) => files.Where(f => f.File.IsEnabled)
            .GroupBy(f => key(f.File).Trim(), Ids).Where(group => group.Count() > 1).Select(g => g.Key).ToHashSet(Ids);

        var result = new List<ModEntry>(files.Count);
        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (file, root) = files[i];
            var warnings = new List<string>();
            var duplicate = file.IsEnabled && duplicateIds.Contains(file.Id.Trim());
            if (duplicate) warnings.Add($"模组 ID「{file.Id}」重复。");
            else if (file.IsEnabled && duplicateNames.Contains(file.DisplayName.Trim()))
            {
                duplicate = true;
                warnings.Add($"检测到同名模组「{file.DisplayName}」，可能存在重复或冲突。");
            }
            if (root.Error is not null) warnings.Add(root.Error);
            var gameRules = root.Dependencies
                .Where(d => d.IsRequired && Ids.Equals(d.Id, "minecraft") && d.VersionRange != "*")
                .Select(d => d.VersionRange).Distinct().ToArray();
            if (file.IsEnabled && gameRules.Length > 0 && Version.TryParse(game, out _) &&
                gameRules.All(McConstraintMatcher.HasComparableBound) && !Fits(root, game))
                warnings.Add($"与 Minecraft {game} 不兼容");
            var rows = new List<ModDependencyRelation>();
            foreach (var node in nodes[i])
            foreach (var dep in node.Dependencies.Distinct())
            {
                if (Platform.Contains(dep.Id)) continue;
                List<Provider> options = providers.GetValueOrDefault(dep.Id) ?? [];
                var matching = options.Where(p => Satisfies(node.Loader, dep.VersionRange, p.Version)).ToList();
                var active = matching.Where(p => files[p.Host].File.IsEnabled).Select(p => files[p.Host].File.FilePath)
                    .Distinct(Ids).ToImmutableArray();
                var status = matching.Any(p => p.Host == i) ? ModDependencyStatus.Bundled
                    : !active.IsEmpty ? ModDependencyStatus.Installed
                    : matching.Count > 0 ? ModDependencyStatus.Disabled
                    : options.Count > 0 ? ModDependencyStatus.VersionMismatch : ModDependencyStatus.Missing;
                rows.Add(new(node.Id, dep, status, [.. options.Select(p =>
                    $"{p.Name} {p.Version}（{files[p.Host].File.FileName}）" + (files[p.Host].File.IsEnabled ? "" : "（已禁用）")).Distinct(Ids)], active));
            }

            var missing = ImmutableArray<ModDependencyInfo>.Empty;
            if (file.IsEnabled)
            {
                missing = [.. rows.Where(r => r.IsProblem && r.Status == ModDependencyStatus.Missing)
                    .Select(r => r.Dependency).DistinctBy(d => d.Id, Ids)];
                if (missing.Length > 0) warnings.Add($"缺少必需前置：{string.Join("、", missing.Select(x => x.Id))}。");
                foreach (var row in rows.Where(r => r.IsProblem && r.Status != ModDependencyStatus.Missing))
                    warnings.Add($"{row.StateLabel}：{row.Dependency.Id} {row.Dependency.VersionRange}。");
                foreach (var conflict in conflictRows[i])
                    warnings.Add(conflict.Hard ? $"与 {conflict.Other} 冲突。" : $"不建议与 {conflict.Other} 同时使用。");
            }
            var tree = Describe(root, selected, file.IsEnabled);
            result.Add(file with
            {
                IsDuplicate = duplicate, EmbeddedModCount = tree.Length, EmbeddedMods = tree,
                IconEntry = root.Icon, Description = root.Description, Authors = root.Authors, Homepage = root.Homepage,
                License = root.License, MinecraftRange = gameRules.Length == 0 ? null : string.Join(" & ", gameRules),
                Loader = root.Loader, ClientOnly = root.ClientOnly, Dependencies = [.. rows], Conflicts = [.. conflictRows[i]],
                ConflictReason = warnings.Count == 0 ? null : string.Join(" ", warnings.Distinct()), MissingDependencies = missing
            });
        }
        return [.. result.OrderByDescending(m => m.HasConflict).ThenByDescending(m => m.IsEnabled)
            .ThenBy(m => m.DisplayName, Ids)];
    }

    internal static ModEntry[] Affected(IReadOnlyCollection<ModEntry> mods, IReadOnlyCollection<ModEntry> targets)
    {
        if (targets.Count == 0) return [];
        var removed = targets.Select(m => m.FilePath).ToHashSet(Ids);
        var queue = new Queue<string>(removed);
        var byProvider = new Dictionary<string, List<ModEntry>>(Ids);
        foreach (var mod in mods.Where(m => m.IsEnabled && !removed.Contains(m.FilePath)))
        foreach (var dep in mod.Dependencies)
        {
            if (!dep.Dependency.IsRequired || dep.Status != ModDependencyStatus.Installed) continue;
            foreach (var path in dep.ActiveProviderPaths)
            {
                if (!byProvider.TryGetValue(path, out var users)) byProvider[path] = users = [];
                users.Add(mod);
            }
        }

        var affected = new List<ModEntry>();
        while (queue.TryDequeue(out var path))
        {
            if (!byProvider.TryGetValue(path, out var users)) continue;
            foreach (var mod in users)
            {
                if (removed.Contains(mod.FilePath) || !mod.Dependencies.Any(d => d.Dependency.IsRequired &&
                        d.Status == ModDependencyStatus.Installed && d.ActiveProviderPaths.All(removed.Contains))) continue;
                affected.Add(mod);
                removed.Add(mod.FilePath);
                queue.Enqueue(mod.FilePath);
            }
        }
        return [.. affected];
    }
}
