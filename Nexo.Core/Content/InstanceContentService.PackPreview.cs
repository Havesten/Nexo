using System.Collections.Immutable;
using System.Text.Json;
using Nexo.Core.Download;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    public Task<PackPreview> PreviewPackAsync(string path, CancellationToken ct = default) =>
        Task.Run(() => InspectPackAsync(Path.GetFullPath(path), null, null, ct), ct);

    public async Task<PackPreview> PreviewPackAsync(ResourceSearchItem pack,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (pack.Source is not ("CurseForge" or "Modrinth") || pack.Loader != "modpack" ||
            !Uri.TryCreate(pack.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            pack.SizeBytes > MaxPackFile)
            throw new InvalidDataException("请选择可下载的整合包版本。");
        var directory = Directory.CreateTempSubdirectory("NexoPreview-");
        var path = Path.Combine(directory.FullName, "pack.zip");
        try
        {
            if (!await DownloadFileWithVerificationAsync([uri.AbsoluteUri], path, pack.Sha1,
                pack.SizeBytes > 0 ? pack.SizeBytes : null, ct,
                reportBytes: (done, total) => progress?.Report(new("读取整合包", done, total)),
                maxBytes: MaxPackFile).ConfigureAwait(false))
                throw new IOException("整合包下载或校验失败。");
            return await Task.Run(() => InspectPackAsync(path, directory.FullName, pack, ct), ct).ConfigureAwait(false);
        }
        catch
        {
            try { File.Delete(path); directory.Delete(); } catch (IOException) { }
            throw;
        }
    }

    private static async Task<PackPreview> InspectPackAsync(string path, string? temporary, ResourceSearchItem? resource, CancellationToken ct)
    {
        var archive = new PackPreview.Archive(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read), temporary);
        try
        {
            return await WithPackAsync(path, resource?.DisplayTitle ?? Path.GetFileNameWithoutExtension(path), (_, plan) =>
            {
                var files = new Dictionary<string, PackFile>(StringComparer.OrdinalIgnoreCase);
                var embedded = new List<(ModEntry File, InspectedMod Root)>();
                var budget = new ModArchiveReader.ScanBudget { Remaining = 256L * 1024 * 1024 };
                var loader = plan.Loaders.FirstOrDefault(l => l.Type != LoaderType.Vanilla)?.Type.ToString() ?? "";
                foreach (var (relative, entry) in plan.Overrides)
                {
                    ct.ThrowIfCancellationRequested();
                    var file = files[relative] = new(relative, "随包", entry.Length);
                    if (!file.IsMod || embedded.Count >= 2000 ||
                        ModArchiveReader.InspectBundled(entry, Path.GetFileNameWithoutExtension(relative), loader, budget, ct) is not { } meta)
                        continue;
                    embedded.Add((new(meta.Id, meta.DisplayName, Path.GetFileName(relative), relative, meta.Version,
                        !file.Disabled) { SizeBytes = entry.Length }, meta));
                }
                if (embedded.Count != 0)
                    foreach (var mod in ModDependencyIndex.Build(embedded, plan.Game, ct))
                        files[mod.FilePath] = files[mod.FilePath] with
                        {
                            Bundled = mod with { IconEntry = null }, Version = mod.Version,
                            ServerSide = mod.ClientOnly ? "unsupported" : null
                        };
                foreach (var file in plan.Downloads)
                    files[file.RelPath] = new(file.RelPath, "Modrinth", file.Size, file.Optional)
                        { Hash = file.Sha1, ClientSide = file.Client, ServerSide = file.Server };
                foreach (var (project, id, folder, required) in plan.Curse)
                {
                    var relative = $"{folder ?? "mods/"}#{project} (#{id})";
                    files[relative] = new(relative, "CurseForge", null, !required, project, id, folder) { ProjectId = project.ToString() };
                }
                ct.ThrowIfCancellationRequested();
                var result = new PackPreview(archive, resource, plan.Name, plan.Version, plan.Format, plan.Game,
                    [..plan.Loaders.DistinctBy(x => x.Type)], [..files.Values.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)]);
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(result);
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    public async Task<ImmutableArray<PackFile>> ResolvePackFilesAsync(ImmutableArray<PackFile> files, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var meta = await ResolveCurseFilesAsync(files.Where(x => x.Unresolved).Select(x => x.CurseFile!.Value), ct).ConfigureAwait(false);
        var hashes = files.Where(f => f.ProjectId is null && f.Hash is { Length: 40 } hash && hash.All(char.IsAsciiHexDigit))
            .Select(f => f.Hash!.ToLowerInvariant()).Distinct().Take(5000);
        var versions = new Dictionary<string, (string Id, string? Release, string? Tag,
            ImmutableArray<ResourceDependency> Deps, ImmutableArray<RelatedReference> Extra)>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in hashes.Chunk(250))
        {
            using var doc = await QueryHostedAsync("https://api.modrinth.com/v2/version_files",
                new { hashes = chunk, algorithm = "sha1" }, ct).ConfigureAwait(false);
            if (doc?.RootElement.ValueKind != JsonValueKind.Object) continue;
            foreach (var row in doc.RootElement.EnumerateObject())
            {
                ct.ThrowIfCancellationRequested();
                if (row.Value.ValueKind != JsonValueKind.Object ||
                    PackText(row.Value, "project_id") is not { } id || !ResourceProjectLink.ValidIdentifier(id)) continue;
                var extras = new List<RelatedReference>();
                versions[row.Name] = (id, PackText(row.Value, "id"), PackText(row.Value, "version_number"),
                    DownloadCenterService.ParseModrinthDependencies(row.Value, extras), [.. extras]);
            }
        }
        if (meta.Count == 0 && versions.Count == 0) return files;
        var updated = files.ToBuilder();
        for (var index = 0; index < files.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[index];
            if (file.Hash is { } hash && versions.TryGetValue(hash, out var version))
            {
                updated[index] = file with { ProjectId = version.Id, ReleaseId = version.Release, Version = version.Tag,
                    Dependencies = version.Deps, AdditionalRelations = version.Extra };
                continue;
            }
            if (!file.Unresolved || !meta.TryGetValue(file.CurseFile!.Value, out var data)) continue;
            var path = (file.Folder ?? data.Folder) + VersionProfile.RequireName(data.FileName);
            updated[index] = file with { Path = PackPath(path), Size = data.Size, Version = data.Version, Unresolved = false,
                Dependencies = data.Dependencies, AdditionalRelations = data.AdditionalRelations };
        }
        updated.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
        return updated.MoveToImmutable();
    }

    internal static async Task<ImmutableArray<PackFile>> DescribePackFilesAsync(IDownloadCenterService downloads,
        ImmutableArray<PackFile> files, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!files.Any(f => f.ProjectId != null && f.Project is null)) return files;
        var owners = files.Where(f => f.ProjectId != null && f.ReleaseId != null)
            .GroupBy(f => f.ReleaseId!).ToDictionary(g => g.Key, g => g.First().ProjectId!);
        var pins = files.SelectMany(f => f.Dependencies)
            .Concat(files.SelectMany(f => f.AdditionalRelations).Select(r => r.Dependency))
            .Where(d => d.Id.Length == 0 && d.VersionId != null && !owners.ContainsKey(d.VersionId))
            .DistinctBy(d => d.VersionId).Take(256).ToImmutableArray();
        if (!pins.IsEmpty)
            foreach (var resolved in await downloads.ResolveDependencyIdsAsync(pins, ct).ConfigureAwait(false))
                if (resolved.Id.Length > 0) owners[resolved.VersionId!] = resolved.Id;

        string Id(ResourceDependency d) => d.Id.Length > 0 || d.VersionId is null ? d.Id : owners.GetValueOrDefault(d.VersionId, "");
        var requests = files.Where(f => f.ProjectId != null && f.Project is null)
            .Select(f => new ResourceProjectLink(f.Source, "mod", f.ProjectId!))
            .Concat(files.SelectMany(f => f.Dependencies).Where(d => d.IsRequired && d.Source != null && Id(d).Length > 0)
                .Select(d => new ResourceProjectLink(d.Source!, "mod", Id(d))))
            .Distinct().Take(3000).ToArray();
        if (requests.Length == 0) return files;
        var projects = files.Select(f => f.Project).OfType<ResourceSearchItem>()
            .DistinctBy(p => (p.Source, p.Id)).ToDictionary(p => (p.Source, p.Id));
        var pending = requests.Where(p => !projects.ContainsKey((p.Source, p.IdOrSlug)));
        foreach (var found in await downloads.ResolveProjectsAsync(pending, ct).ConfigureAwait(false))
            projects[(found.Source, found.Id)] = found;
        ResourceDependency Describe(string source, ResourceDependency dependency)
        {
            var id = Id(dependency);
            var name = projects.GetValueOrDefault((dependency.Source ?? source, id))?.DisplayTitle ?? dependency.Name;
            return dependency with { Id = id, Name = name };
        }
        return [.. files.Select(f =>
        {
            ct.ThrowIfCancellationRequested();
            if (f.ProjectId == null) return f;
            projects.TryGetValue((f.Source, f.ProjectId), out var project);
            return f with
            {
                Project = project, ClientSide = f.ClientSide ?? project?.ClientSide, ServerSide = f.ServerSide ?? project?.ServerSide,
                Dependencies = [.. f.Dependencies.Select(dep => Describe(f.Source, dep))],
                AdditionalRelations = [.. f.AdditionalRelations.Select(r => r with { Dependency = Describe(f.Source, r.Dependency) })]
            };
        })];
    }
}
