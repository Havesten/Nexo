using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using ProjectKey = (string Source, string Id);

namespace Nexo.Core.Download;

public sealed partial class DownloadCenterService
{
    private readonly ConcurrentDictionary<string, string> _dependencyOwners =
        new(StringComparer.Ordinal);

    // A file can declare just a version ID. Resolve references for the selected file only,
    // never for every entry in a long version catalogue. A failed lookup remains visible.
    public async Task<ImmutableArray<ResourceDependency>> ResolveDependencyIdsAsync(
        ImmutableArray<ResourceDependency> dependencies, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (dependencies.IsDefaultOrEmpty) return [];
        var missing = dependencies.Where(d => d is { Source: "Modrinth", IsRequired: true, Id.Length: 0, VersionId.Length: > 0 })
            .Select(d => d.VersionId!).Where(ResourceProjectLink.ValidIdentifier)
            .Distinct(StringComparer.Ordinal).Take(256).ToArray();
        if (missing.Length == 0) return dependencies;
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var version in missing)
            if (_dependencyOwners.TryGetValue(version, out var owner)) found[version] = owner;

        foreach (var batch in missing.Where(id => !found.ContainsKey(id)).Chunk(50))
        {
            ct.ThrowIfCancellationRequested();
            var ids = batch.ToHashSet(StringComparer.Ordinal);
            var url = "https://api.modrinth.com/v2/versions?ids=" + Uri.EscapeDataString(JsonSerializer.Serialize(batch));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
            try
            {
                using var reply = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (!reply.IsSuccessStatusCode) continue;
                await reply.Content.LoadIntoBufferAsync(8 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
                using var data = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
                if (data.RootElement.ValueKind != JsonValueKind.Array) continue;
                var owners = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var item in data.RootElement.EnumerateArray())
                {
                    if (Field(item, "id") is not { } id || !ids.Contains(id) ||
                        Field(item, "project_id") is not { } project || !ResourceProjectLink.ValidIdentifier(project)) continue;
                    if (!owners.TryAdd(id, project) && owners[id] != project) owners[id] = null;
                }
                if (_dependencyOwners.Count >= 512) _dependencyOwners.Clear();
                foreach (var (id, project) in owners)
                    if (project is not null) found[id] = _dependencyOwners[id] = project;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException
                or JsonException or OperationCanceledException or InvalidOperationException or TimeoutException) { }
        }
        ct.ThrowIfCancellationRequested();
        return [.. dependencies.Select(d => d is { Source: "Modrinth", Id.Length: 0, VersionId: { } id }
            && found.TryGetValue(id, out var owner) ? d with { Id = owner, Name = d.Name == id ? owner : d.Name } : d)];
    }

    private sealed record DependencyChoice(string Label, ImmutableArray<ResourceDependency> Children = default,
        ResourceSearchItem? Download = null, string? FileName = null, string? Problem = null);

    // Each project has a single writer per pass. A late version pin can change the
    // chosen file without fetching its catalogue or hashing the local mods again.
    private sealed class DependencyCatalogue
    {
        internal ResourceFileVersion[]? Files;
        internal ResourceSearchItem? Metadata;
        internal bool MetadataChecked;
        internal Dictionary<string, DependencyChoice> Choices { get; } = new(StringComparer.Ordinal);
    }

    public async Task<DependencyPlan> ResolveDependenciesAsync(ResourceSearchItem project, GameInstance target, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (project.Loader != "mod" || project.Dependencies.IsDefaultOrEmpty) return new([], [], []);
        var settings = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        var mods = Path.Combine(target.GameDirectory, "mods");
        var local = await Task.Run(() => InstalledFiles(mods, target.GameVersion, ct), ct).ConfigureAwait(false);
        var hashes = new ConcurrentDictionary<string, Lazy<Task<string>>>(StringComparer.OrdinalIgnoreCase);
        var catalogues = new Dictionary<ProjectKey, DependencyCatalogue>();
        var current = new Dictionary<ProjectKey, DependencyChoice>();
        var root = (project.Source, project.Id);
        var rootName = string.IsNullOrEmpty(project.SelectedFileName) ? null :
            ResourceDownloadPolicy.FormatName(project, project.SelectedFileName, settings.FileNameFormat);
        var first = await RequiredLinksAsync(project.Dependencies, project.Source, ct).ConfigureAwait(false);
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(settings.MaxConcurrentThreads, 1, 4), CancellationToken = ct };
        const string tooMany = "前置依赖层级或数量过多";

        // Rebuild just the reachable graph after each change. A discarded version
        // must not leave its children, name conflicts or warnings in the final plan.
        for (var pass = 0; pass < 72; pass++)
        {
            ct.ThrowIfCancellationRequested();
            var requirements = new Dictionary<ProjectKey, ResourceDependency>();
            var conflicts = new HashSet<ProjectKey>();
            var problems = new List<string>();
            var pending = new Queue<(ImmutableArray<ResourceDependency> Links, int Depth)>();
            pending.Enqueue((first, 0));
            while (pending.TryDequeue(out var level))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var dep in level.Links)
                {
                    if (string.IsNullOrWhiteSpace(dep.Id))
                    {
                        problems.Add($"{dep.Name}（找不到前置项目）");
                        continue;
                    }
                    ProjectKey key = (dep.Source!, dep.Id);
                    if (key == root)
                    {
                        if (dep.VersionId is { Length: > 0 } required && project.SelectedFileId is { Length: > 0 } selectedId && required != selectedId)
                            problems.Add($"{project.DisplayTitle}（需要不同的文件版本）");
                        continue;
                    }
                    if (requirements.TryGetValue(key, out var other))
                    {
                        if (dep.VersionId is not { Length: > 0 }) continue;
                        if (string.IsNullOrEmpty(other.VersionId)) requirements[key] = dep;
                        else if (other.VersionId != dep.VersionId) conflicts.Add(key);
                        continue;
                    }
                    if (level.Depth > 32 || !catalogues.ContainsKey(key) && catalogues.Count >= 256)
                    {
                        if (!problems.Contains(tooMany)) problems.Add(tooMany);
                        continue;
                    }
                    requirements.Add(key, dep);
                    if (!catalogues.ContainsKey(key)) catalogues.Add(key, new());
                    if (current.TryGetValue(key, out var choice) && !choice.Children.IsDefaultOrEmpty)
                        pending.Enqueue((choice.Children, level.Depth + 1));
                }
            }

            var missing = requirements.Where(r => !conflicts.Contains(r.Key) &&
                !catalogues[r.Key].Choices.ContainsKey(r.Value.VersionId ?? "")).ToArray();
            await Parallel.ForEachAsync(missing, parallel, async (pair, token) =>
            {
                var catalogue = catalogues[pair.Key];
                catalogue.Choices[pair.Value.VersionId ?? ""] = await SelectDependencyAsync(
                    pair.Value, target, catalogue, local, hashes, settings.FileNameFormat, token).ConfigureAwait(false);
            }).ConfigureAwait(false);

            var next = new Dictionary<ProjectKey, DependencyChoice>();
            var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (rootName is not null) destinations.Add(rootName);
            foreach (var (key, dep) in requirements)
            {
                if (conflicts.Contains(key))
                {
                    problems.Add($"{dep.Name}（需要不同的文件版本）");
                    continue;
                }
                var choice = catalogues[key].Choices[dep.VersionId ?? ""];
                if (choice.Problem is { } issue)
                    problems.Add($"{choice.Label}（{issue}）");
                else if (choice.FileName is { } name && !destinations.Add(name))
                    problems.Add($"{choice.Label}（多个项目使用同一文件名）");
                else next.Add(key, choice);
            }
            if (current.Count == next.Count && next.All(p => ReferenceEquals(current.GetValueOrDefault(p.Key), p.Value)))
                return new([.. next.Values.Where(v => v.Download is not null).Select(v => v.Download!)],
                    [.. problems.Distinct()], [.. next.Values.Where(v => v.Download is null).Select(v => v.Label)]);
            current = next;
        }
        return new([], ["前置版本要求相互冲突，请手动选择文件版本。"], []);
    }

    private Task<ImmutableArray<ResourceDependency>> RequiredLinksAsync(ImmutableArray<ResourceDependency> dependencies,
        string source, CancellationToken ct) => dependencies.IsDefaultOrEmpty ? Task.FromResult(ImmutableArray<ResourceDependency>.Empty)
        : ResolveDependencyIdsAsync([.. dependencies.Where(d => d.IsRequired).Select(d =>
            string.IsNullOrWhiteSpace(d.Source) ? d with { Source = source } : d)], ct);

    private async Task<DependencyChoice> SelectDependencyAsync(ResourceDependency dep, GameInstance target,
        DependencyCatalogue catalogue, FileInfo[] local, ConcurrentDictionary<string, Lazy<Task<string>>> hashes,
        int fileNameFormat, CancellationToken ct)
    {
        var source = dep.Source!;
        var label = dep.Name;
        DependencyChoice Issue(string message) => new(label, Problem: message);
        try
        {
            if (!ResourceProjectLink.ValidIdentifier(dep.Id) || source is not ("Modrinth" or "CurseForge"))
                return Issue("无效的前置项目");
            var stub = new ResourceSearchItem(dep.Id, label, source, "前置模组", target.GameVersion, "mod", 0, null, null, null, []);
            if (catalogue.Files is null)
            {
                var files = source == "Modrinth"
                    ? await GetModrinthFilesAsync(dep.Id, target.GameVersion, null, ct, requireProjectMatch: true).ConfigureAwait(false)
                    : await GetCurseForgeFilesAsync(dep.Id, target.GameVersion, null, ct).ConfigureAwait(false);
                catalogue.Files = files.Where(f => Uri.TryCreate(f.DownloadUrl, UriKind.Absolute, out var uri)
                        && uri is { Scheme: "https", UserInfo.Length: 0 }
                        && Path.GetFileName(f.FileName) == f.FileName &&
                            Path.GetExtension(f.FileName).ToLowerInvariant() is ".jar" or ".zip" or ".litemod"
                        && (!f.SupportedMinecraftVersions.IsDefaultOrEmpty || !string.IsNullOrWhiteSpace(f.MinecraftVersion))
                        && f.SupportsMinecraftVersion(target.GameVersion) && ResourceDownloadPolicy.MatchesType("mod", f)
                        && ResourceDownloadPolicy.MatchesLoader(target, f, stub))
                    .OrderByDescending(f => !f.SupportedLoaders.IsDefaultOrEmpty)
                    .ThenBy(f => f.Channel.ToLowerInvariant() switch { "release" => 1, "beta" => 2, "alpha" => 3, _ => 4 })
                    .ThenByDescending(f => f.PublishedAt).ToArray();
            }
            var compatible = catalogue.Files;
            var candidates = dep.VersionId is { Length: > 0 } pin ? compatible.Where(f => f.Id == pin).ToArray() : compatible;
            if (candidates.Length == 0) return Issue("没有兼容版本");
            var match = await FindInstalledFileAsync(candidates, local, hashes, ct).ConfigureAwait(false);
            if (match.File is { } present)
            {
                if (match.Disabled) return Issue("已禁用，请在模组管理中启用");
                return new(label, await RequiredLinksAsync(present.Dependencies, source, ct).ConfigureAwait(false));
            }
            if (compatible.Length != candidates.Length)
            {
                var other = await FindInstalledFileAsync(compatible, local, hashes, ct).ConfigureAwait(false);
                if (other is { File: not null, Disabled: false })
                    return Issue("已安装其他版本，请先在模组管理中更换");
            }
            // The file remains usable if only the optional title lookup fails.
            if (!catalogue.MetadataChecked)
            {
                catalogue.MetadataChecked = true;
                try { catalogue.Metadata = await GetProjectAsync(new(source, "mod", dep.Id), ct).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException
                    or JsonException or OperationCanceledException or InvalidOperationException or TimeoutException) { }
            }
            var metadata = catalogue.Metadata;
            if (metadata is { } info && (info.Loader != "mod" || info.Id != dep.Id)) return Issue("前置项目不匹配");
            var chosen = candidates.FirstOrDefault(f => ResourceDownloadPolicy.MatchesLoader(target, f, metadata ?? stub));
            if (chosen is null) return Issue("没有兼容的加载器");
            if (metadata is null && label == dep.Id) stub = stub with { Title = chosen.DisplayName };
            var item = ResourceDownloadPolicy.SelectFile(metadata ?? stub, chosen, ResourceDownloadPolicy.CompatibleLoader(target));
            label = item.DisplayTitle;
            var name = ResourceDownloadPolicy.FormatName(item, chosen.FileName, fileNameFormat);
            if (local.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return Issue("本地同名文件校验不一致");
            return new(label, await RequiredLinksAsync(chosen.Dependencies, source, ct).ConfigureAwait(false), item, name);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
            or InvalidDataException or JsonException or OperationCanceledException or InvalidOperationException or TimeoutException)
        {
            return Issue("未能解析");
        }
    }

    private static FileInfo[] InstalledFiles(string root, string version, CancellationToken ct)
    {
        var files = new List<FileInfo>();
        if (new DirectoryInfo(root) is not { Exists: true, LinkTarget: null }) return [];
        void Collect(string directory)
        {
            foreach (var file in InstanceContentService.ModArchives(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (!file.Extension.Equals(".old", StringComparison.OrdinalIgnoreCase)) files.Add(file);
            }
        }
        Collect(root);
        if (InstanceContentService.LegacyModFolder(root, version) is { } legacy) Collect(legacy);
        return [.. files];
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.SequentialScan | FileOptions.Asynchronous);
        return Convert.ToHexString(await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    private static async Task<(ResourceFileVersion? File, bool Disabled)> FindInstalledFileAsync(
        IEnumerable<ResourceFileVersion> candidates, FileInfo[] local, ConcurrentDictionary<string, Lazy<Task<string>>> hashes, CancellationToken ct)
    {
        ResourceFileVersion? disabled = null;
        foreach (var candidate in candidates)
        {
            foreach (var file in local)
            {
                ct.ThrowIfCancellationRequested();
                if (candidate.SizeBytes > 0 && file.Length != candidate.SizeBytes) continue;
                var off = file.Extension.Equals(".disabled", StringComparison.OrdinalIgnoreCase);
                var name = off ? Path.GetFileNameWithoutExtension(file.Name) : file.Name;
                var named = name.Equals(candidate.FileName, StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("] " + candidate.FileName, StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("】" + candidate.FileName, StringComparison.OrdinalIgnoreCase);
                if (candidate.Sha1 is not { Length: 40 })
                {
                    if (!named || file.Length <= 0) continue;
                }
                else
                {
                    if (candidate.SizeBytes <= 0 && !named) continue;
                    var digest = await hashes.GetOrAdd(file.FullName, static (path, token) =>
                        new Lazy<Task<string>>(() => HashFileAsync(path, token)), ct).Value.ConfigureAwait(false);
                    if (!digest.Equals(candidate.Sha1, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (!off) return (candidate, false);
                disabled ??= candidate;
            }
        }
        return (disabled, disabled is not null);
    }
}
