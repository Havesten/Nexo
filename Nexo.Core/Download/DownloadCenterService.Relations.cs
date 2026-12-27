using System.Collections.Immutable;
using System.Text.Json;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Core.Download;

public sealed partial class DownloadCenterService
{
    Task<ProjectRelations> IDownloadCenterService.ReadProjectRelationsAsync(ResourceSearchItem project,
        ResourceFileVersion file, string? minecraft, string? loader, bool includeWiki, CancellationToken ct) =>
        ReadProjectRelationsAsync(project, file, minecraft, loader, includeWiki, ct);

    // This is a read-only view of the selected release. Do not require an installed game or
    // use optional, embedded, incompatible or encyclopedia links in the installer.
    internal async Task<ProjectRelations> ReadProjectRelationsAsync(ResourceSearchItem project,
        ResourceFileVersion file, string? minecraft, string? loader, bool includeWiki, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (project.Loader != "mod" || project.Source is not ("Modrinth" or "CurseForge") ||
            !ResourceProjectLink.ValidIdentifier(project.Id)) throw new InvalidDataException("无效的模组项目。");
        var settings = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        var source = project.Source;
        var root = source + ":" + project.Id;
        var wiki = includeWiki ? ReadWikiLinksAsync(project, settings.PreferChineseModNames, ct)
            : Task.FromResult(EmptyWiki);
        var projects = new Dictionary<string, RelatedProject>(StringComparer.Ordinal)
        {
            [root] = new(root, project.DisplayTitle, source, project.Id, file.VersionNumber,
                file.Id, project.Description, ValidWikiUrl(project.WikiUrl))
        };
        var links = new HashSet<ProjectRelation>();
        // A direct optional link can be required by another project later. Reuse its
        // catalogue so that a newly pinned file can replace the preview and be walked once.
        var walked = new HashSet<string>(StringComparer.Ordinal) { root };
        var optional = new Dictionary<string, ImmutableArray<ResourceFileVersion>>(StringComparer.Ordinal);
        var partial = false;
        const int projectLimit = 128, depthLimit = 6;
        var level = new List<(string Key, ResourceFileVersion File)> { (root, file) };
        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Clamp(settings.MaxConcurrentThreads, 1, 4) };
        for (int depth = 1; depth <= depthLimit && level.Count != 0; depth++)
        {
            ct.ThrowIfCancellationRequested();
            var requests = new List<(string Parent, RelatedReference Ref)>();
            foreach (var (parent, version) in level)
            {
                if (!version.Dependencies.IsDefaultOrEmpty)
                    foreach (var dep in version.Dependencies)
                    {
                        if (requests.Count >= 1024) { partial = true; break; }
                        if (depth == 1 || dep.IsRequired)
                            requests.Add((parent, new(dep, dep.IsRequired ? ProjectRelationKind.Required : ProjectRelationKind.Optional)));
                    }
                if (depth == 1)
                    foreach (var other in version.AdditionalRelations)
                    {
                        if (requests.Count >= 1024) { partial = true; break; }
                        requests.Add((parent, other));
                    }
            }
            if (requests.Count == 0) break;
            // Resolve a version-only reference without changing its original relation kind.
            var deps = await ResolveDependencyIdsAsync([.. requests.Select(r => r.Ref.Dependency with
                { Source = r.Ref.Dependency.Source ?? source, IsRequired = true })], ct).ConfigureAwait(false);
            var discover = new List<ResourceProjectLink>();
            var resolve = new Dictionary<string, (ResourceDependency Dep, bool Walk)>(StringComparer.Ordinal);
            var edges = new List<(string Parent, string Key, ProjectRelationKind Kind, string? Pin)>();
            for (int index = 0; index < requests.Count; index++)
            {
                var (parent, relation) = requests[index];
                var dep = deps[index];
                var site = dep.Source!;
                if (site is not ("Modrinth" or "CurseForge") || !ResourceProjectLink.ValidIdentifier(dep.Id))
                {
                    if (relation.Kind == ProjectRelationKind.Required) partial = true;
                    continue;
                }
                var key = site + ":" + dep.Id;
                if (key == parent) continue;
                if (!projects.ContainsKey(key))
                {
                    if (projects.Count >= projectLimit) { partial = true; continue; }
                    projects[key] = new(key, dep.Name, site, dep.Id);
                    discover.Add(new(site, "mod", dep.Id));
                }
                edges.Add((parent, key, relation.Kind, dep.VersionId));
                if (relation.Kind is not (ProjectRelationKind.Optional or ProjectRelationKind.Required) || walked.Contains(key)) continue;
                var required = relation.Kind == ProjectRelationKind.Required;
                if (!resolve.TryGetValue(key, out var previous)) resolve[key] = (dep, required);
                else if (required && (!previous.Walk || string.IsNullOrEmpty(previous.Dep.VersionId)))
                    resolve[key] = (dep, true);
            }
            var describe = ResolveProjectsAsync(discover, ct);
            var fetch = resolve.ToArray();
            var selected = new ResourceFileVersion?[fetch.Length];
            var catalogues = new ImmutableArray<ResourceFileVersion>[fetch.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, fetch.Length), options, async (i, token) =>
            {
                var dep = fetch[i].Value.Dep;
                try
                {
                    if (!optional.TryGetValue(fetch[i].Key, out var choices))
                        choices = dep.Source == "Modrinth"
                            ? await GetModrinthFilesAsync(dep.Id, minecraft, loader, token, requireProjectMatch: true).ConfigureAwait(false)
                            : await GetCurseForgeFilesAsync(dep.Id, minecraft, loader, token).ConfigureAwait(false);
                    if (!fetch[i].Value.Walk) catalogues[i] = choices;
                    selected[i] = choices.Where(f => (string.IsNullOrEmpty(dep.VersionId) || dep.VersionId == f.Id) &&
                            (string.IsNullOrEmpty(minecraft) || f.SupportsMinecraftVersion(minecraft)) &&
                            (string.IsNullOrEmpty(loader) || f.SupportsLoader(loader)) && ResourceDownloadPolicy.MatchesType("mod", f))
                        .OrderBy(f => f.Channel.ToLowerInvariant() switch { "release" => 0, "beta" => 1, _ => 2 })
                        .ThenByDescending(f => f.PublishedAt).FirstOrDefault();
                }
                catch (Exception ex) when (!token.IsCancellationRequested && RelationReadError(ex)) { }
            }).ConfigureAwait(false);
            foreach (var info in await describe.ConfigureAwait(false))
            {
                var key = info.Source + ":" + info.Id;
                if (info.Loader == "mod" && projects.TryGetValue(key, out var item))
                    projects[key] = item with { Name = info.DisplayTitle, Description = info.Description };
            }
            level.Clear();
            for (int i = 0; i < fetch.Length; i++)
            {
                var (key, request) = fetch[i];
                if (request.Walk)
                {
                    walked.Add(key);
                    optional.Remove(key);
                }
                else if (!catalogues[i].IsDefault) optional[key] = catalogues[i];
                var version = selected[i];
                projects[key] = projects[key] with
                {
                    Version = version?.VersionNumber, FileId = version?.Id ?? request.Dep.VersionId,
                    Unresolved = version == null
                };
                if (request.Walk && version != null)
                {
                    if (depth == depthLimit && !version.Dependencies.IsDefaultOrEmpty && version.Dependencies.Any(d => d.IsRequired))
                        partial = true;
                    level.Add((key, version));
                }
            }
            foreach (var (parent, key, kind, pin) in edges)
            {
                var target = projects[key];
                bool issue = kind == ProjectRelationKind.Required &&
                    (target.Unresolved || !string.IsNullOrEmpty(pin) && pin != target.FileId);
                links.Add(new(parent, key, kind, pin, issue));
            }
        }
        var articles = await wiki.ConfigureAwait(false);
        foreach (var article in articles.Items)
        {
            if (!projects.TryAdd(article.Project.Key, article.Project)) continue;
            links.Add(article.Reverse
                ? new(article.Project.Key, root, ProjectRelationKind.Required, article.Scope)
                : new(root, article.Project.Key, ProjectRelationKind.Integration, article.Scope));
        }
        ct.ThrowIfCancellationRequested();
        return new(root, [.. projects.Values], [.. links], partial || articles.Partial);
    }

    private static bool RelationReadError(Exception error) => error is OperationCanceledException or TimeoutException
        or HttpRequestException or JsonException or IOException or InvalidOperationException or InvalidDataException;
}
