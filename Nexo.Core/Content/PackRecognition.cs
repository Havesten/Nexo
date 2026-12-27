using System.Text.Json;
using System.Text.RegularExpressions;
using Nexo.Core.Storage;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;

namespace Nexo.Core.Content;

internal static class PackRecognition
{
    internal sealed record Project(ResourceSearchItem Item, string? RequestedRelease = null)
    {
        public string Name => $"{Item.DisplayTitle}（{Item.Source}）";

        // A release link can refer to an older build. A missing target must
        // never silently select the newest file. IDs are case-sensitive.
        internal Release? Preferred(Release[] choices, GameInstance game)
        {
            var loader = PrimaryLoader(game);
            bool Compatible(Release release) => release.Supports(game.GameVersion, loader);
            if (RequestedRelease == null) return choices.FirstOrDefault(Compatible);
            if (choices.FirstOrDefault(r => r.File.Id == RequestedRelease) is { } exact) return exact;
            if (Item.Source != "Modrinth") return null;
            var labeled = choices.Where(r => r.File.VersionNumber == RequestedRelease);
            return labeled.FirstOrDefault(Compatible) ?? labeled.FirstOrDefault();
        }

        internal IEnumerable<Release> Candidates(Release[] choices, GameInstance game) =>
            RequestedRelease == null ? choices : Preferred(choices, game) is { } specific ? [specific] : [];
    }

    private static LoaderType? PrimaryLoader(GameInstance game) => game.Loaders.IsDefaultOrEmpty ? null :
        game.Loaders.FirstOrDefault(l => l.Type is not (LoaderType.OptiFine or LoaderType.LiteLoader or LoaderType.Vanilla))?.Type;

    internal sealed record Release(ResourceFileVersion File)
    {
        public string Name => $"{File.DisplayName}（{File.Channel}，{File.SizeLabel}）";
        internal bool Supports(string game, LoaderType? loader) => File.SupportsMinecraftVersion(game) &&
            (loader == null || File.SupportsLoader(loader.Value.ToString()));
        internal ResourceSearchItem Select(Project project) => project.Item with
        {
            DownloadUrl = File.DownloadUrl, SelectedFileId = File.Id, SelectedFileName = File.FileName,
            SizeBytes = File.SizeBytes, Sha1 = File.Sha1
        };
    }

    // These are hints, never authorization to install or replace files. Ignore unrelated
    // launcher settings, overrides, URLs, accounts and paths in imported manifests.
    internal sealed record Hint(string Name, string? Version = null, ModpackProject? Project = null, string? FileId = null);

    internal static async Task<Hint> LocalHintAsync(GameInstance version, CancellationToken ct)
    {
        foreach (var file in new[] { "minecraftinstance.json", "profile.json", "modrinth.index.json", "manifest.json" })
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var path = new FileInfo(Path.Combine(version.Directory, file));
                if (!path.Exists || path.Length is <= 0 or > 4 * 1024 * 1024 || path.LinkTarget != null) continue;
                GameTransfer.RequireRegularPath(path.DirectoryName!);
                await using var input = path.OpenRead();
                if (input.Length > 4 * 1024 * 1024) continue;
                using var doc = await JsonDocument.ParseAsync(input, new() { MaxDepth = 48 }, ct).ConfigureAwait(false);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                static string? Text(JsonElement obj, string key) =>
                    obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value)
                    && value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? ModpackProject.Label(value.ToString()) : null;
                string? name = Text(root, "name"), packVersion = null, id = null;
                if (file == "profile.json" && root.TryGetProperty("metadata", out var metadata) &&
                    metadata.ValueKind == JsonValueKind.Object)
                {
                    name ??= Text(metadata, "name");
                    if (metadata.TryGetProperty("linked_data", out _)) root = metadata;
                }
                ModpackProject? project = null;
                if (file == "minecraftinstance.json" && root.TryGetProperty("installedModpack", out var pack))
                {
                    name = Text(pack, "name") ?? name;
                    project = ModpackProject.From("CurseForge", Text(pack, "addonID") ?? Text(pack, "addonId"), name);
                    id = Text(pack, "fileID") ?? Text(pack, "fileId");
                    if (project == null) continue;
                }
                else if (file == "profile.json" && root.TryGetProperty("linked_data", out var link))
                {
                    project = ModpackProject.From("Modrinth", Text(link, "project_id"), name);
                    id = Text(link, "version_id");
                    if (project == null) continue;
                }
                else if (file == "modrinth.index.json" && Text(root, "game") == "minecraft" &&
                         root.TryGetProperty("dependencies", out _)) packVersion = Text(root, "versionId");
                else if (file == "manifest.json" && Text(root, "manifestType") == "minecraftModpack")
                    packVersion = Text(root, "version");
                else continue;
                if (project != null && (string.IsNullOrEmpty(name) || !SafeQuery(name))) name = project.Id;
                if (string.IsNullOrEmpty(name) || !SafeQuery(name)) continue;
                return new(name, packVersion, project, id != null && ResourceProjectLink.ValidIdentifier(id) ? id : null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { }
        }
        return new(CleanName(version.Modpack?.Title ?? version.Name), version.ModpackVersion, version.Modpack);
    }

    private static bool SafeQuery(string value) => value.Length is > 0 and <= 180 && !value.Any(char.IsControl)
        && !value.Contains('\\') && !value.Contains("://", StringComparison.Ordinal) && !value.StartsWith('/')
        && !value.Contains(":/", StringComparison.Ordinal) && !value.Contains('@');

    internal static string CleanName(string name)
    {
        name = name.Trim();
        if (!SafeQuery(name)) return "";
        var simple = Regex.Replace(name, @"(?:\.mrpack|\.zip)$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // Keep meaningful single integers, such as the 9 in All the Mods 9.
        simple = Regex.Replace(simple, @"(?:[ _+\-\[\(]+(?:forge|neoforge|fabric|quilt|mc|minecraft|v\d+|(?:mc|v)?\d+(?:\.\d+)+(?:[-+][a-z0-9.]+)?)[\]\)]?)+$", "",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        // Old releases often include a genre or edition in square brackets.
        // Keep the full name as an alternate query, including meaningful numbers.
        var plain = Regex.Replace(simple, @"(?:\s*\[[^\[\]]{1,40}\])+\s*$", "",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking).Trim();
        if (plain.Length >= 2 && plain.Any(char.IsLetter)) simple = plain;
        return simple.Length < 2 ? name : simple.Replace('_', ' ').Trim();
    }

    internal static async Task<Project[]> ProjectsAsync(IDownloadCenterService downloads, string query, string? game,
        CancellationToken ct, ModpackProject? known = null, PackOrigin? origin = null)
    {
        ct.ThrowIfCancellationRequested();
        query = query.Trim();
        if (ResourceProjectLink.ParseSingle(query, out var requested) is { } link)
        {
            if (link.Type is not ("modpack" or "project")) return [];
            var match = await downloads.GetProjectAsync(link, ct).ConfigureAwait(false);
            return match is { Loader: "modpack" } && match.Source == link.Source &&
                ModpackProject.From(match.Source, match.Id) != null ? [new(match, requested)] : [];
        }
        if (known != null && ModpackProject.From(known.Source, known.Id) != null)
        {
            try
            {
                var exact = await downloads.GetProjectAsync(new(known.Source, "modpack", known.Id), ct).ConfigureAwait(false);
                if (exact is { Loader: "modpack" } && exact.Source == known.Source && exact.Id == known.Id) return [new(exact)];
            }
            catch (Exception ex) when (Recoverable(ex, ct) && SafeQuery(query)) { }
        }
        ct.ThrowIfCancellationRequested();
        if (!SafeQuery(query)) return [];
        var simple = CleanName(query);
        // A saved archive digest can only match its original distribution.
        // Manual searches and instances without an index still use both sites.
        var filter = origin switch
        {
            { HasArchiveIndex: true, Format: "Modrinth" } => DownloadSourceFilter.Modrinth,
            { HasArchiveIndex: true, Format: "CurseForge" } => DownloadSourceFilter.CurseForge,
            _ => DownloadSourceFilter.All
        };
        var terms = new[] { simple, query }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var results = new List<ResourceSearchItem>();
        string? warning = null;
        async Task<bool> Search(string term, string? target)
        {
            var page = await downloads.SearchPageAsync(new(term, ResourceCategory.Modpack, target, Limit: 16, SourceFilter: filter), ct: ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            results.AddRange(page.Items);
            warning ??= page.SourceWarning;
            return page.Items.Any(x => terms.Contains(x.Title, StringComparer.OrdinalIgnoreCase) ||
                x.Title.StartsWith(term + ":", StringComparison.OrdinalIgnoreCase));
        }
        foreach (var term in terms)
        {
            if (term.Length == 0) continue;
            if (await Search(term, game).ConfigureAwait(false)) break;
        }
        if (results.Count == 0 && game is not null && simple.Length > 0)
            await Search(simple, null).ConfigureAwait(false);
        if (results.Count == 0 && !string.IsNullOrWhiteSpace(warning)) throw new IOException(warning);
        return Expand(results, query, simple);
    }

    internal static Project[] Expand(IEnumerable<ResourceSearchItem> results, params string[] terms)
    {
        static IEnumerable<ResourceSearchItem> Sources(ResourceSearchItem row)
        {
            yield return row;
            if (row.OtherSource is { } peer) yield return peer;
        }
        return results.SelectMany(Sources).Where(r => r.Loader == "modpack" && ModpackProject.From(r.Source, r.Id) != null)
            .DistinctBy(r => (r.Source, r.Id))
            .OrderBy(r => Array.FindIndex(terms, t => r.Title.Equals(t, StringComparison.OrdinalIgnoreCase)) is >= 0 and var index
                ? index : terms.Length)
            .ThenByDescending(r => terms.Any(t => r.Title.StartsWith(t, StringComparison.OrdinalIgnoreCase)))
            .Select(r => new Project(r with { OtherSource = null })).ToArray();
    }

    internal static async Task<Release[]> ReleasesAsync(IDownloadCenterService downloads, Project project, CancellationToken ct)
    {
        var files = await downloads.GetPackCatalogueAsync(project.Item, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return files.Where(f => Uri.TryCreate(f.DownloadUrl, UriKind.Absolute, out var u) && u is { Scheme: "https", UserInfo.Length: 0, IsLoopback: false, IsDefaultPort: true })
            .OrderByDescending(f => f.PublishedAt).Select(f => new Release(f)).ToArray();
    }

    // Scoped to the open pack manager. A search, source switch and identification
    // can share the same public catalogue. Never cache file comparisons or errors.
    internal sealed class ReleaseCache(IDownloadCenterService downloads)
    {
        private readonly Dictionary<(string Source, string Id), (long Time, Release[] Rows)> _items = [];

        internal async Task<Release[]> GetAsync(Project project, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var key = (project.Item.Source, project.Item.Id);
            lock (_items)
            {
                if (_items.TryGetValue(key, out var hit) && Environment.TickCount64 - hit.Time < 180_000)
                    return hit.Rows;
            }
            var rows = await ReleasesAsync(downloads, project, ct).ConfigureAwait(false);
            if (rows.Length is > 0 and <= 2048)
            {
                lock (_items)
                {
                    ct.ThrowIfCancellationRequested();
                    _items.Remove(key);
                    while (_items.Count >= 8 || _items.Values.Sum(item => item.Rows.Length) + rows.Length > 4096)
                        _items.Remove(_items.MinBy(item => item.Value.Time).Key);
                    _items[key] = (Environment.TickCount64, rows);
                }
            }
            return rows;
        }
    }

    internal static bool Matches(Release release, PackOrigin? origin, string? installed)
    {
        if (!string.IsNullOrEmpty(origin?.FileId)) return release.File.Id == origin.FileId;
        if (string.IsNullOrWhiteSpace(installed)) return false;
        return release.File.VersionNumber.Equals(installed, StringComparison.OrdinalIgnoreCase)
            || release.File.DisplayName.Equals(installed, StringComparison.OrdinalIgnoreCase);
    }

    internal sealed record Match(Project Project, Release[] Choices, Release Selected, PackChanges Changes, bool Exact)
    {
        internal double Ratio => Changes.Matched / (double)Math.Max(1, Changes.Targets.Count);
    }

    private static bool Recoverable(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested &&
        ex is IOException or HttpRequestException or TimeoutException or InvalidDataException or JsonException or OperationCanceledException;

    // Metadata is fetched in pairs. Archives are inspected one at a time with a shared
    // read-only fingerprint cache and a bounded total download. Never apply a guess.
    internal static async Task<Match?> IdentifyAsync(IInstanceContentService content, IDownloadCenterService downloads,
        GameInstance version, Project[] projects, PackOrigin? origin, IProgress<OperationProgress>? progress, CancellationToken ct,
        Hint? hint = null, ReleaseCache? releases = null)
    {
        ct.ThrowIfCancellationRequested();
        releases ??= new(downloads);
        Match? best = null;
        Exception? error = null;
        int examined = 0;
        long remaining = 128L << 20;
        var session = new PackReadSession(version.Id);
        var installed = origin?.Version ?? version.ModpackVersion ?? hint?.Version;
        var assigned = version.Modpack ?? hint?.Project;
        var primary = PrimaryLoader(version);
        bool SameProject(Project p) => assigned?.Source == p.Item.Source && assigned.Id == p.Item.Id;
        bool SameFile(Project p, Release r) => SameProject(p) && (origin?.FileId ??
            (hint?.Project?.Source == p.Item.Source && hint.Project.Id == p.Item.Id ? hint.FileId : null)) == r.File.Id;
        bool SameArchive(Project p, Release r) => origin?.MatchesCatalogue(p.Item.Source, r.File.Sha1, r.File.SizeBytes) == true;
        bool indexed = origin?.HasArchiveIndex == true;
        // A locally indexed distribution is not interchangeable with another
        // site's repack, even if most of the files are shared. Users can still
        // explicitly compare any project or archive from the selector.
        bool PossibleArchive(Project project, Release release) => !indexed ||
            (project.Item.Source == origin!.Format && release.File.SizeBytes == origin.ArchiveSize &&
                (release.File.Sha1 is not { Length: 40 } || SameArchive(project, release)));
        var ordered = projects.OrderByDescending(SameProject).ThenByDescending(p => origin?.Format == p.Item.Source).Take(8).ToArray();
        var fetched = new Dictionary<Project, Release[]>();
        async Task<(Project Project, Release[] Choices)> Choices(Project project, CancellationToken token)
        {
            if (fetched.TryGetValue(project, out var available)) return (project, available);
            try { return (project, await releases.GetAsync(project, token).ConfigureAwait(false)); }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !ct.IsCancellationRequested)
            { return (project, []); }
            catch (Exception ex) when (Recoverable(ex, ct)) { Interlocked.Exchange(ref error, ex); return (project, []); }
        }
        bool Compatible(Release r) => r.Supports(version.GameVersion, primary);
        try
        {
            // Check the original catalogue first, even when other projects rank
            // higher in search. A match needs no archive or per-mod network calls.
            if (indexed && origin != null)
            {
                foreach (var pair in ordered.Where(p => p.Item.Source == origin.Format).Chunk(2))
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report(new("识别整合包", 0, null, pair[0].Name));
                    using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var pending = pair.Select(p => Choices(p, lookup.Token)).ToList();
                    try
                    {
                        // A verified catalogue match need not wait for a slow namesake.
                        while (pending.Count > 0)
                        {
                            var ready = await Task.WhenAny(pending).ConfigureAwait(false);
                            pending.Remove(ready);
                            var (project, choices) = await ready.ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                            fetched[project] = choices;
                            var release = project.Candidates(choices, version).FirstOrDefault(r => SameArchive(project, r) && Compatible(r));
                            if (release == null) continue;
                            var local = await content.MatchPackIndexAsync(version.Id, origin, release.Select(project), session, progress, ct)
                                .ConfigureAwait(false);
                            if (local == null) continue;
                            best = new(project, choices, release, local, true);
                            ct.ThrowIfCancellationRequested();
                            return best;
                        }
                    }
                    finally
                    {
                        if (pending.Count > 0)
                        {
                            await lookup.CancelAsync().ConfigureAwait(false);
                            await Task.WhenAll(pending).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                        }
                    }
                }
            }
            foreach (var pair in ordered.Where(p => !indexed || p.Item.Source == origin!.Format).Chunk(2))
            {
                ct.ThrowIfCancellationRequested();
                var group = await Task.WhenAll(pair.Select(p => Choices(p, ct))).ConfigureAwait(false);
                var candidates = group.SelectMany(entry => entry.Project.Candidates(entry.Choices, version)
                    .Where(r => Compatible(r) && PossibleArchive(entry.Project, r))
                    .OrderByDescending(r => SameArchive(entry.Project, r)).ThenByDescending(r => SameFile(entry.Project, r))
                    .ThenByDescending(r => Matches(r, null, installed))
                    .ThenByDescending(r => !string.IsNullOrEmpty(installed) && r.File.DisplayName.Contains(installed, StringComparison.OrdinalIgnoreCase))
                    .Take(3).Select((r, rank) => (entry.Project, entry.Choices, Release: r, Rank: rank)))
                    .OrderByDescending(c => SameArchive(c.Project, c.Release)).ThenByDescending(c => SameFile(c.Project, c.Release))
                    .ThenByDescending(c => Matches(c.Release, null, installed))
                    .ThenBy(c => c.Rank);
                foreach (var (project, choices, release, _) in candidates)
                {
                    ct.ThrowIfCancellationRequested();
                    if (release.File.SizeBytes is <= 0 or > (48L << 20) || release.File.SizeBytes > remaining) continue;
                    remaining -= release.File.SizeBytes;
                    progress?.Report(new("识别整合包", 0, null, project.Name + " " + release.File.DisplayName));
                    try
                    {
                        using var preview = await content.PreviewPackAsync(release.Select(project), null, ct).ConfigureAwait(false);
                        if (preview.Format != project.Item.Source || preview.Game != version.GameVersion ||
                            primary != null && !preview.Loaders.Any(l => l.Type == primary)) continue;
                        var plan = await content.ComparePackAsync(version.Id, preview, false, null, ct, session).ConfigureAwait(false);
                        examined++;
                        bool digest = origin?.ArchiveSha256?.Equals(plan.Origin.ArchiveSha256, StringComparison.OrdinalIgnoreCase) == true;
                        var candidate = new Match(project, choices, release, plan,
                            digest || origin?.ArchiveSha256 == null && SameFile(project, release));
                        bool plausible = plan.Matched > 0 && (candidate.Exact || candidate.Ratio >= .35 &&
                            (plan.Matched >= 2 || plan.Targets.Count == 1 && project.Item.Title.Equals(plan.Origin.Name, StringComparison.OrdinalIgnoreCase)));
                        if (plausible && (best == null || digest || candidate.Exact && !best.Exact ||
                            candidate.Exact == best.Exact && candidate.Ratio > best.Ratio))
                        {
                            best?.Changes.Dispose();
                            best = candidate;
                        }
                        else plan.Dispose();
                        ct.ThrowIfCancellationRequested();
                        if (digest && plausible || best is { Exact: true, Ratio: >= .9 }) return best;
                    }
                    catch (Exception ex) when (Recoverable(ex, ct)) { error = ex; }
                }
                if (best is { Ratio: 1 } && origin?.ArchiveSha256 == null) return best;
            }
            ct.ThrowIfCancellationRequested();
            if (examined == 0 && best == null && error is not null) throw new IOException("读取整合包失败。", error);
            return best;
        }
        catch { best?.Changes.Dispose(); throw; }
    }
}
