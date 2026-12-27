using System.Security.Cryptography;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    // For an archive previously imported here, compare the catalogue entry
    // against our index locally. No mod paths, hashes or file contents are sent.
    Task<PackChanges?> IInstanceContentService.MatchPackIndexAsync(Guid id, PackOrigin origin, ResourceSearchItem release,
        PackReadSession session, IProgress<OperationProgress>? progress, CancellationToken ct) => Task.Run(async () =>
    {
        if (id != session.InstanceId || release.Loader != "modpack" ||
            !origin.MatchesCatalogue(release.Source, release.Sha1, release.SizeBytes) ||
            ModpackProject.From(release.Source, release.Id, release.DisplayTitle) is not { } project ||
            FileId(release.SelectedFileId) is not { } fileId) return null;
        var current = await RequireInstanceAsync(id, ct).ConfigureAwait(false);
        if (current.SharedDirectory != null) return null;
        var index = await InspectLocalAsync(current.Directory, PackIndex, ct).ConfigureAwait(false);
        var state = await ReadPackIndexAsync(current.Directory, ct).ConfigureAwait(false);
        if (state == null || state.Origin != origin || state.Files.Count == 0 || index.Fingerprint == null) return null;
        var changes = new PackChanges(current, null, origin with { FileId = fileId }, project, current.GameVersion,
            current.Loaders, false) { Tracked = true };
        changes.Local[PackIndex] = index;
        foreach (var (path, file) in state.Files) changes.Targets.Add(path, new(file, null));
        await CompareFilesAsync(changes, state, progress, ct, session).ConfigureAwait(false);
        return changes.Matched > 0 ? changes : null;
    }, ct);

    Task<PackChanges> IInstanceContentService.ComparePackAsync(Guid id, PackPreview preview, bool restore,
        IProgress<OperationProgress>? progress, CancellationToken ct, PackReadSession? session) => Task.Run(async () =>
    {
        var current = await RequireInstanceAsync(id, ct).ConfigureAwait(false);
        if (current.SharedDirectory is not null)
            throw new InvalidOperationException("请先为这个版本启用版本隔离，避免影响其他版本。");
        if (preview.Format is not ("Modrinth" or "CurseForge"))
            throw new InvalidDataException("请选择 Modrinth 或 CurseForge 整合包。");
        var project = preview.Resource is { } item ? ModpackProject.From(item.Source, item.Id, item.DisplayTitle) : null;
        var origin = await ReadPackOriginAsync(preview.ArchivePath, preview.Name, preview.Version,
            preview.Resource?.SelectedFileId, preview.Format, ct).ConfigureAwait(false);
        var state = await ReadPackIndexAsync(current.Directory, ct).ConfigureAwait(false);
        if (restore)
        {
            // A matching version label alone does not identify a local archive. Older indexes did
            // not store a digest. For those, also require a matching name and online identity.
            if (state == null || state.Origin.Format != origin.Format || state.Origin.Version != origin.Version ||
                state.Origin.ArchiveSha256 is { } digest && !digest.Equals(origin.ArchiveSha256, StringComparison.OrdinalIgnoreCase) ||
                state.Origin.ArchiveSha256 == null && state.Origin.Name != origin.Name ||
                state.Origin.FileId != null && state.Origin.FileId != origin.FileId ||
                current.Modpack is { } assigned && (project?.Source != assigned.Source || project.Id != assigned.Id))
                throw new InvalidDataException("该文件与已安装的整合包版本不一致。");
        }
        var changes = new PackChanges(current, preview.TakeArchive(), origin, project, preview.Game, preview.Loaders, restore)
            { Tracked = state is not null };
        try
        {
            changes.Local[PackIndex] = await InspectLocalAsync(current.Directory, PackIndex, ct).ConfigureAwait(false);
            progress?.Report(new("读取整合包", 0, null, "正在读取整合包文件…"));
            await WithPackAsync(changes.Archive.Path, origin.Name, async (_, plan) =>
            {
                await CollectTargetsAsync(plan, changes.Targets, ct).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
            await CompareFilesAsync(changes, state, progress, ct, session?.InstanceId == id ? session : null).ConfigureAwait(false);
            return changes;
        }
        catch { changes.Dispose(); throw; }
    }, ct);

    private async Task CollectTargetsAsync(PackPlan plan, Dictionary<string, PackSource> targets, CancellationToken ct)
    {
        foreach (var (relative, entry) in plan.Overrides)
        {
            ct.ThrowIfCancellationRequested();
            if (!ManagedPackPath(relative)) continue;
            await using var stream = entry.Open();
            var hash = Convert.ToHexString(await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false));
            targets.Add(relative, new(new(entry.Length, hash), null));
        }
        void Add(string path, string[] urls, long? size, string? hash, bool clientOnly = false)
        {
            path = PackPath(path);
            if (!ManagedPackPath(path)) return;
            if (size is < 0 or > MaxPackFile ||
                hash is not null && (hash.Length != 40 || !hash.All(char.IsAsciiHexDigit)) ||
                targets.TryGetValue(path, out var item) && item.Downloads is not null)
                throw new InvalidDataException($"整合包文件记录无效或重复：{path}");
            targets[path] = new(new(size ?? -1, hash, clientOnly), urls);
        }
        foreach (var file in plan.Downloads) Add(file.RelPath, file.Urls, file.Size, file.Sha1,
            file.Server == "unsupported" && file.Client != "unsupported");
        if (plan.Curse.Count != 0)
        {
            var resolved = await ResolveCurseFilesAsync(plan.Curse.Select(i => i.File), ct).ConfigureAwait(false);
            var results = new CurseFileMeta?[plan.Curse.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, results.Length), new ParallelOptions
            {
                CancellationToken = ct, MaxDegreeOfParallelism = Math.Min(6, await GetConfiguredDownloadConcurrencyAsync(ct).ConfigureAwait(false))
            }, async (index, token) =>
            {
                var item = plan.Curse[index];
                results[index] = await GetCurseFileAsync(item, resolved, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
            for (int i = 0; i < results.Length; ++i)
            {
                var meta = results[i]!;
                Add((plan.Curse[i].Folder ?? meta.Folder) + meta.FileName, [meta.Url], meta.Size, meta.Sha1);
            }
        }
        if (targets.Values.Sum(source => Math.Max(0, source.Fingerprint.Size)) > MaxPackSize)
            throw new InvalidDataException("整合包解压后过大。");
    }

    private async Task CompareFilesAsync(PackChanges changes, PackState? state,
        IProgress<OperationProgress>? progress, CancellationToken ct, PackReadSession? session)
    {
        var root = changes.Instance.Directory;
        var files = changes.Targets;
        var old = state?.Files ?? new(StringComparer.OrdinalIgnoreCase);
        var checks = 0;
        var total = files.Count + old.Keys.Count(path => !files.ContainsKey(path));
        var last = Environment.TickCount64;
        void Accept(string name, PackLocal local)
        {
            ct.ThrowIfCancellationRequested();
            changes.Local[name] = local;
            checks++;
            if (checks == total || Environment.TickCount64 - last > 100)
            {
                progress?.Report(new("比较文件", checks, total, $"正在比较 {checks} / {total}"));
                last = Environment.TickCount64;
            }
        }
        await InspectPackFilesAsync(root, files.Keys.Concat(old.Keys.Where(path => !files.ContainsKey(path))),
            total, Accept, ct, session).ConfigureAwait(false);
        async Task<PackFingerprint?> Local(string name)
        {
            if (!changes.Local.TryGetValue(name, out var data))
                changes.Local[name] = data = await InspectLocalAsync(root, name, ct, session).ConfigureAwait(false);
            return data.Fingerprint;
        }
        static bool Mod(string s) => s.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) &&
            (s.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || s.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                || s.EndsWith(".litemod", StringComparison.OrdinalIgnoreCase));

        // Old launchers also disable mods with .old. Only look for an alternate
        // when the active file is absent. A backup next to a live mod is unrelated.
        async ValueTask<string> DisabledSuffix(string path)
        {
            if (changes.Local[path].Fingerprint != null || !Mod(path)) return "";
            foreach (var suffix in ModDisabledSuffixes)
            {
                var name = path + suffix;
                if (!files.ContainsKey(name) && !old.ContainsKey(name) && await Local(name).ConfigureAwait(false) != null)
                    return suffix;
            }
            return "";
        }

        foreach (var (path, target) in files)
        {
            ct.ThrowIfCancellationRequested();
            var suffix = await DisabledSuffix(path).ConfigureAwait(false);
            var now = changes.Local[path + suffix].Fingerprint;
            var want = target.Fingerprint;
            if (suffix.Length != 0 && changes.Restore)
            {
                // Treat re-enabling a disabled mod as one decision, never an addition and an
                // unrelated extra file. A kept edit leaves only the disabled copy on disk.
                changes.Items.Add(new(path, PackChangeKind.Update, Math.Max(0, want.Size), true, Previous: path + suffix));
                continue;
            }
            if (want.Matches(now)) { changes.Matched++; continue; }
            if (changes.LinkOnly) continue;
            var modified = now is not null || !changes.Restore && old.ContainsKey(path);
            if (now is not null && !changes.Restore && old.TryGetValue(path, out var original))
            {
                modified = !original.Matches(now);
                // The pack author did not change this file. Keep the player's edits silently.
                if (modified && want.Matches(original)) continue;
            }
            changes.Items.Add(new(path, now is null ? PackChangeKind.Add : PackChangeKind.Update,
                Math.Max(0, want.Size), modified, DisabledSuffix: suffix));
        }
        foreach (var (path, original) in old)
        {
            if (files.ContainsKey(path)) continue;
            ct.ThrowIfCancellationRequested();
            var previous = path + await DisabledSuffix(path).ConfigureAwait(false);
            if (changes.Local[previous].Fingerprint is { } found)
                changes.Items.Add(new(previous, PackChangeKind.Remove, 0, !original.Matches(found)));
        }
        if (changes.Restore)
        {
            // Only inspect folders owned by the pack. New files are a separate opt-in removal.
            var seen = changes.Items.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var row in changes.Items)
                if (row.Previous != null) seen.Add(row.Previous);
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var folder in files.Keys.Select(p => p.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var start = Path.Combine(root, folder);
                if (!Directory.Exists(start)) continue;
                Storage.GameTransfer.RequireRegularPath(start);
                foreach (var file in Directory.EnumerateFiles(start, "*", options))
                {
                    ct.ThrowIfCancellationRequested();
                    var name = Path.GetRelativePath(root, file).Replace('\\', '/');
                    if (!ManagedPackPath(name) || files.ContainsKey(name) || !seen.Add(name)) continue;
                    if (seen.Count > MaxPackEntries) throw new InvalidDataException("本地文件过多。");
                    if (await Local(name).ConfigureAwait(false) is not null)
                        changes.Items.Add(new(name, PackChangeKind.Remove, 0, Extra: true));
                }
            }
        }
        else
        {
            var identities = new Dictionary<string, string>(FileNames);
            var candidates = changes.Items.Where(i => i.Path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) &&
                i.Kind != PackChangeKind.Update && IsModFile(i.Path)).ToArray();
            if (candidates.Any(i => i.Kind == PackChangeKind.Remove) && candidates.Any(i => i.Kind == PackChangeKind.Add))
            {
                var budget = new ModArchiveReader.ScanBudget();
                var loader = ModLoader(changes.Instance);
                foreach (var row in candidates.Where(i => i.Kind == PackChangeKind.Remove))
                {
                    var local = ModArchiveReader.Inspect(Path.Combine(root, row.Path), row.Path, loader, budget, ct);
                    if (local.Identified && local.Error == null) identities[row.Path] = local.Id;
                }
                if (!changes.LinkOnly && identities.Count > 0)
                    await WithPackAsync(changes.Archive.Path, changes.Origin.Name, (_, plan) =>
                    {
                        foreach (var row in candidates.Where(i => i.Kind == PackChangeKind.Add))
                            if (plan.Overrides.TryGetValue(row.Path, out var entry) &&
                                ModArchiveReader.InspectBundled(entry, row.Path, loader, budget, ct) is { Error: null } mod)
                                identities[row.Path] = mod.Id;
                        return Task.FromResult(true);
                    }, ct).ConfigureAwait(false);
            }
            PairReplacements(changes, identities);
        }
        changes.Items.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
    }

    private static readonly string[] ModDisabledSuffixes = [".disabled", ".old"];

    private static void PairReplacements(PackChanges changes, Dictionary<string, string> identities)
    {
        static string Family(string path)
        {
            path = EnabledModName(path);
            var end = path.LastIndexOf('.');
            if (end < 0) return path;
            var start = path.LastIndexOf('/') + 1;
            for (var i = start + 1; i < end - 1; i++)
            {
                if (path[i] is not ('-' or '_' or '+' or ' ')) continue;
                var version = i + 1;
                if (path[version] is 'v' or 'V') version++;
                if (version < end && char.IsAsciiDigit(path[version])) return path[..i] + path[end..];
            }
            return path;
        }

        // Pair only unambiguous replacements. Never retire changed or unrelated local files.
        var candidates = changes.Items.Where(i => i.Kind != PackChangeKind.Update &&
            i.Path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)).ToArray();
        var byId = candidates.Where(i => identities.ContainsKey(i.Path)).GroupBy(i => identities[i.Path], FileNames);
        var byName = candidates.Where(i => !i.Modified).GroupBy(i => Family(i.Path), FileNames);
        var removed = new HashSet<PackChange>();
        var replaced = new Dictionary<PackChange, PackChange>();
        foreach (var group in byId.Concat(byName))
        {
            if (group.Count() != 2 || group.First().Kind == group.Last().Kind) continue;
            var old = group.First(i => i.Kind == PackChangeKind.Remove);
            var next = group.First(i => i.Kind == PackChangeKind.Add);
            if (removed.Contains(old) || replaced.ContainsKey(next) || next.Modified) continue;
            if (identities.TryGetValue(old.Path, out var left) && identities.TryGetValue(next.Path, out var right) &&
                !FileNames.Equals(left, right)) continue;
            var suffix = old.Path[EnabledModName(old.Path).Length..];
            if (suffix.Length != 0 && (changes.Targets.ContainsKey(next.Path + suffix) ||
                !changes.Local.TryGetValue(next.Path + suffix, out var local) || local.Fingerprint is not null)) continue;
            removed.Add(old);
            replaced[next] = next with { Kind = PackChangeKind.Update, Previous = old.Path, Modified = old.Modified, DisabledSuffix = suffix };
        }
        changes.Items.RemoveAll(removed.Contains);
        for (int i = 0; i < changes.Items.Count; i++)
            if (replaced.TryGetValue(changes.Items[i], out var update)) changes.Items[i] = update;
    }
}
