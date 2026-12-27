using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Desktop.ViewModels;

internal enum ModEdgeKind { Required, Optional, Embedded, Conflict, Discouraged, Integration, Incompatible }

internal sealed record ModEdge(string Label, string Description, ModEdgeKind Kind, ModEntry? Target, bool Issue, string? MissingId = null)
{
    internal bool Optional => Kind is ModEdgeKind.Optional or ModEdgeKind.Embedded or ModEdgeKind.Integration;
    internal string Color => Kind switch
    {
        ModEdgeKind.Conflict or ModEdgeKind.Incompatible => "Red",
        ModEdgeKind.Embedded or ModEdgeKind.Integration => "Accent",
        _ when Issue => "Amber",
        ModEdgeKind.Optional => "TextSecondary",
        _ => "Green"
    };
}

internal sealed class ModGraph
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, List<ModEdge>> _incoming = new(Ids);
    private readonly Dictionary<string, List<ModEdge>> _outgoing = new(Ids);
    private readonly Lazy<ModSearchRow[]> _search;

    // A host's nested libraries and aliases can be providers. Link by the resolved archive path
    // rather than a title so two versions with identical display names stay distinct.
    internal ModGraph(IReadOnlyList<ModEntry> mods, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _search = new(() => mods.Select(ModSearchRow.Create).ToArray());
        var files = mods.ToDictionary(m => m.FilePath, Ids);
        var aliases = new Dictionary<string, List<ModEntry>>(Ids);
        foreach (var mod in mods)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var id in mod.EmbeddedMods.Select(m => m.Id).Prepend(mod.Id).Distinct(Ids))
            {
                if (!aliases.TryGetValue(id, out var group)) aliases[id] = group = [];
                group.Add(mod);
            }
            _incoming.Add(mod.FilePath, []);
            _outgoing.Add(mod.FilePath, []);
        }
        foreach (var mod in mods)
        {
            ct.ThrowIfCancellationRequested();
            var edges = _outgoing[mod.FilePath];
            foreach (var row in mod.Dependencies)
            {
                var dep = row.Dependency;
                var issue = row.IsProblem && mod.IsEnabled;
                var optional = !dep.IsRequired;
                var state = UiText.Get(row.StateLabel);
                var detail = $"{row.DeclaredBy} → {dep.Id} {dep.VersionRange}".TrimEnd();
                var kind = optional ? ModEdgeKind.Optional : ModEdgeKind.Required;
                var label = $"{UiText.Get(optional ? "可选" : "前置")}（{state}）";
                var targets = row.ActiveProviderPaths.Select(p => files.GetValueOrDefault(p)).OfType<ModEntry>()
                    .Where(m => !Ids.Equals(m.FilePath, mod.FilePath)).ToArray();
                if (targets.Length == 0 && row.Status is ModDependencyStatus.Disabled or ModDependencyStatus.VersionMismatch)
                {
                    if (!row.OtherProviderPaths.IsDefaultOrEmpty)
                        targets = row.OtherProviderPaths.Select(p => files.GetValueOrDefault(p)).OfType<ModEntry>().ToArray();
                    else if (dep.Identity == null && aliases.TryGetValue(dep.Id, out var known))
                        targets = known.Where(m => !Ids.Equals(m.FilePath, mod.FilePath)).ToArray();
                }
                if (targets.Length == 0)
                    edges.Add(new(dep.DisplayName ?? dep.Id, $"{label} {detail}", kind, null, issue,
                        issue && row.Status == ModDependencyStatus.Missing ? dep.Identity ?? dep.Id : null));
                foreach (var target in targets)
                {
                    edges.Add(new(target.DisplayName, $"{label} {detail}", kind, target, issue));
                    _incoming[target.FilePath].Add(new(mod.DisplayName, $"{UiText.Get("被依赖")}（{state}） {detail}", kind, mod, issue));
                }
            }
            foreach (var conflict in mod.Conflicts)
            {
                var other = files.GetValueOrDefault(conflict.OtherFilePath);
                edges.Add(new(other?.DisplayName ?? conflict.Other, $"{UiText.Get(conflict.Hard ? "冲突" : "不建议共用")} {conflict.Source} ↔ {conflict.Other}",
                    conflict.Hard ? ModEdgeKind.Conflict : ModEdgeKind.Discouraged, other, true));
            }
            foreach (var child in mod.EmbeddedMods)
                edges.Add(new(child.Name, $"{UiText.Get("内嵌")} {child.Id} {child.Version}（{child.Note ?? child.FileName}）", ModEdgeKind.Embedded, null, false));
        }
    }

    internal static (ModEntry[] Items, ModGraph Graph) Online(ProjectRelations data, CancellationToken ct)
    {
        var items = new Dictionary<string, ModEntry>(StringComparer.Ordinal);
        foreach (var project in data.Projects)
        {
            ct.ThrowIfCancellationRequested();
            // The archive key in the UI is case-insensitive, while provider IDs are case-sensitive.
            var path = "online/" + items.Count;
            items.Add(project.Key, new(project.Id, project.Name, "", path, project.Version ?? "", true)
            {
                Loader = project.Source,
                Description = project.Unresolved ? UiText.Get("未找到兼容版本。") : project.Description,
                ProjectId = project.Id, ProjectSource = project.Source, ProjectVersion = project.FileId,
                Homepage = project.Wiki
            });
        }
        var entries = items.Values.ToArray();
        var graph = new ModGraph(entries, ct);
        foreach (var link in data.Edges)
        {
            ct.ThrowIfCancellationRequested();
            var provider = items[link.Provider];
            var consumer = items[link.Consumer];
            var (kind, label) = link.Kind switch
            {
                ProjectRelationKind.Optional => (ModEdgeKind.Optional, "可选"),
                ProjectRelationKind.Embedded => (ModEdgeKind.Embedded, "内嵌"),
                ProjectRelationKind.Incompatible => (ModEdgeKind.Incompatible, "不兼容"),
                ProjectRelationKind.Integration => (ModEdgeKind.Integration, "联动"),
                _ => (ModEdgeKind.Required, "前置")
            };
            var note = link.Issue ? UiText.Get("未找到兼容版本。") : link.Scope;
            string Detail(string type, ModEntry target) => string.Join(" ",
                new[] { UiText.Get(type), target.Version, target.Loader, note }.Where(s => !string.IsNullOrWhiteSpace(s)));
            graph._outgoing[consumer.FilePath].Add(new(provider.DisplayName, Detail(label, provider), kind, provider, link.Issue));
            graph._incoming[provider.FilePath].Add(new(consumer.DisplayName,
                Detail(kind is ModEdgeKind.Required or ModEdgeKind.Optional ? "被依赖" : label, consumer), kind, consumer, link.Issue));
        }
        return (entries, graph);
    }

    internal IReadOnlyList<ModEdge> Links(ModEntry mod) => _outgoing[mod.FilePath];

    internal ModEntry[] Search(string term, bool problems, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return LocalModIndex.Match(_search.Value, term, problems ? "problems" : "", this, ct);
    }

    internal bool MatchesDetail(ModEntry item, string query)
    {
        bool Contains(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        if (Contains(item.Authors) || Contains(item.License) || Contains(item.MinecraftRange)) return true;
        foreach (var edge in _outgoing[item.FilePath])
            if (edge.MissingId != null && (Contains(edge.MissingId) || Contains(edge.Label))) return true;
        return false;
    }

    internal bool HasProblem(ModEntry mod) => mod.HasMissingDependencies || mod.HasConflict || mod.IsDuplicate ||
        _incoming[mod.FilePath].Any(e => e.Issue) || _outgoing[mod.FilePath].Any(e => e.Issue);

    internal ModEdge[] Edges(ModEntry focus, bool incoming, bool optional, bool issues) =>
        (incoming ? _incoming : _outgoing)[focus.FilePath].Where(edge => (!issues || edge.Issue) && (optional || !edge.Optional))
            .OrderByDescending(edge => edge.Issue).ThenBy(edge => edge.Optional).ThenBy(edge => edge.Label, Ids).ToArray();
}
