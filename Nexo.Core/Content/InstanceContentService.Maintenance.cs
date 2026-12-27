using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private static readonly StringComparer FileNames = StringComparer.OrdinalIgnoreCase;
    private static string ContentRecord(GameInstance game, string kind) =>
        Path.Combine(NexoPaths.DataRoot, "maintenance", game.Id.ToString("N"), kind);

    internal sealed record ModPlans(Dictionary<string, Dictionary<string, bool>> Groups, HashSet<string> Locked);
    internal static ModPlans ReadPlans(GameInstance game) =>
        LauncherStore.Read(ContentRecord(game, "mod-plans")) is { } json
            ? JsonSerializer.Deserialize<ModPlans>(json) ?? new([], []) : new([], []);
    internal static void WritePlans(GameInstance game, ModPlans plans) =>
        LauncherStore.Write(ContentRecord(game, "mod-plans"), JsonSerializer.Serialize(plans));

    internal async Task<int> ApplyPlanAsync(Guid id, Dictionary<string, bool> states, CancellationToken ct)
    {
        var game = await RequireInstanceAsync(id, ct).ConfigureAwait(false);
        using var guard = await _instances.BeginMaintenanceAsync(game, ct).ConfigureAwait(false);
        using var lease = GameInstallWorkspace.ReservePath(game.Directory);
        RequireNoModTrial(game);
        var mods = await GetModsAsync(id, ct).ConfigureAwait(false);
        var applied = new Stack<(string Original, string Moved)>();
        try
        {
            foreach (var mod in mods)
            {
                if (!states.TryGetValue(mod.Id, out var enable) || mod.IsEnabled == enable) continue;
                ct.ThrowIfCancellationRequested();
                var source = ValidModPath(game, mod.FilePath);
                var target = enable ? EnabledModName(source) : source + ".disabled";
                var file = new FileInfo(source);
                if (!file.Exists || file.Length != mod.SizeBytes || file.LastWriteTimeUtc != mod.ModifiedUtc)
                    throw new IOException($"文件已变化：{mod.FileName}");
                File.Move(source, target);
                applied.Push((source, target));
            }
            return applied.Count;
        }
        catch
        {
            while (applied.TryPop(out var move)) File.Move(move.Moved, move.Original);
            throw;
        }
    }

    private sealed record InstalledFile(string Relative, long Size, DateTime Written, string? Digest = null);
    private sealed record Snapshot(Guid Id, string Root, string Version, string Hash, InstalledFile[] Installed, DateTime Created, GameInstance? Previous = null);
    private static string ArchivePath(GameInstance game, Guid id)
    {
        var dir = DirectChild(game.Directory, Path.Combine(game.Directory, "NexoSnapshots"), "快照路径无效。");
        return DirectChild(dir, Path.Combine(dir, id.ToString("N") + ".zip"), "快照路径无效。");
    }

    private static Snapshot? ReadSnapshot(GameInstance game, string kind) =>
        LauncherStore.Read(ContentRecord(game, kind)) is { } json ? JsonSerializer.Deserialize<Snapshot>(json) : null;

    private static void RemoveArchive(GameInstance game, Snapshot? entry)
    {
        if (entry == null) return;
        try { File.Delete(ArchivePath(game, entry.Id)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    private static IEnumerable<FileInfo> SnapshotSources(GameInstance game, bool configs)
    {
        var root = game.GameDirectory;
        var mods = DirectChild(root, Path.Combine(root, "mods"), "模组目录无效。");
        foreach (var file in ModArchives(mods)) yield return file;
        if (LegacyModFolder(mods, game.GameVersion) is { } old)
            foreach (var file in ModArchives(old)) yield return file;
        if (!configs) yield break;
        foreach (var name in new[] { "options.txt", "optionsof.txt", "optionsshaders.txt" })
            if (new FileInfo(Path.Combine(root, name)) is { Exists: true, LinkTarget: null } opt) yield return opt;
        var config = DirectChild(root, Path.Combine(root, "config"), "配置目录无效。");
        if (!Directory.Exists(config)) yield break;
        foreach (var file in WorldFiles(config))
        {
            var relative = Path.GetRelativePath(config, file.FullName).ToLowerInvariant();
            if (ModpackExportRules.IsPrivateFile(file.Name) || new[] { "secret", "auth", "token", "password", "key", "account", "credential", "login", "session" }.Any(relative.Contains))
                continue;
            if (file.Extension.ToLowerInvariant() is ".json" or ".toml" or ".properties" or ".cfg" or ".conf" or ".ini" or ".yaml" or ".yml" or ".json5")
                yield return file;
        }
    }

    private static async Task SaveSnapshotAsync(GameInstance game, string kind, FileInfo[] files, InstalledFile[] installed,
        Func<Func<Task>, Task> publish, CancellationToken ct, GameInstance? previous = null)
    {
        if (files.Length == 0) throw new IOException("没有可保存的文件。");
        var old = ReadSnapshot(game, kind);
        var id = Guid.NewGuid();
        var path = ArchivePath(game, id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var archive = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete, 65536, true);
        try
        {
            using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, true))
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var relative = Path.GetRelativePath(game.GameDirectory, file.FullName);
                    GameTransfer.RequireRegularPath(file.DirectoryName!);
                    var stamp = new ExportSource(file.FullName, relative, file.Length, file.LastWriteTimeUtc);
                    stamp.CheckUnchanged();
                    var entry = zip.CreateEntry(relative.Replace('\\', '/'), CompressionLevel.NoCompression);
                    await using var output = entry.Open();
                    await CopyWorldFileAsync(file, output, ct).ConfigureAwait(false);
                    stamp.CheckUnchanged();
                }
            archive.Position = 0;
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(archive, ct).ConfigureAwait(false));
            var snapshot = new Snapshot(id, game.GameDirectory, game.GameVersion, hash, installed, DateTime.UtcNow, previous);
            ct.ThrowIfCancellationRequested();
            await publish(() =>
            {
                LauncherStore.Write(ContentRecord(game, kind), JsonSerializer.Serialize(snapshot));
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        catch
        {
            try { File.Delete(path); } catch (IOException) { }
            throw;
        }
        RemoveArchive(game, old);
    }

    private static void ExpectFile(GameInstallWorkspace workspace, GameInstance game, string relative)
    {
        var file = new FileInfo(Path.Combine(game.GameDirectory, relative));
        workspace.ExpectContent(game, relative, file.Exists ? file.Length : -1, file.Exists ? file.LastWriteTimeUtc : default);
    }

    internal sealed class RollbackConflict(string relative, string digest, Guid snapshotId) : IOException($"文件已修改：{relative}")
    {
        internal string Relative => relative;
        internal string Digest => digest;
        internal Guid SnapshotId => snapshotId;
    }

    internal async Task<string> SnapshotAsync(Guid id, string operation, CancellationToken ct, int slot = 0,
        IReadOnlyDictionary<string, RollbackConflict>? confirmed = null)
    {
        var game = await RequireInstanceAsync(id, ct).ConfigureAwait(false);
        if (operation == "pack") await _instances.ValidateEditAsync(game, ct).ConfigureAwait(false);
        using var guard = operation == "pack" ? null : await _instances.BeginMaintenanceAsync(game, ct).ConfigureAwait(false);
        using var workspace = GameInstallWorkspace.Edit(game.MinecraftRoot(""), game);
        if (operation is not ("pack" or "save" or "undo" or "restore")) throw new ArgumentOutOfRangeException(nameof(operation));
        RequireNoModTrial(game);
        var kind = operation == "undo" ? "batch" : "manual";
        if (operation == "pack") kind = "pack";
        if (slot is < 0 or > 4) throw new ArgumentOutOfRangeException(nameof(slot));
        if (kind == "manual" && slot > 0) kind += "-" + slot;
        var manual = operation is "save" or "restore";
        if (operation == "save")
        {
            var files = SnapshotSources(game, true).ToArray();
            await SaveSnapshotAsync(game, kind, files, [], apply => apply(), ct).ConfigureAwait(false);
            return $"快照已保存，共 {files.Length} 个文件";
        }
        var snapshot = ReadSnapshot(game, kind) ?? throw new IOException("暂无可用快照。");
        if (!FileNames.Equals(snapshot.Root, game.GameDirectory) || snapshot.Version != game.GameVersion)
            throw new IOException("游戏版本或目录已变更。");
        await using var stream = File.OpenRead(ArchivePath(game, snapshot.Id));
        if (snapshot.Hash != Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)))
            throw new InvalidDataException("快照校验失败。");
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        if (manual)
        {
            var names = archive.Entries.Select(e => e.FullName.Replace('/', '\\')).ToHashSet(FileNames);
            foreach (var mod in SnapshotSources(game, false))
            {
                var relative = Path.GetRelativePath(game.GameDirectory, mod.FullName);
                if (!names.Contains(relative)) ExpectFile(workspace, game, relative);
            }
        }
        else
        {
            // Do not undo a later user edit, reinstall or manual rename.
            foreach (var item in snapshot.Installed)
            {
                var path = Path.Combine(game.GameDirectory, item.Relative);
                var current = new FileInfo(path);
                if (!current.Exists || current.LinkTarget != null) throw new IOException($"文件已移动：{item.Relative}");
                workspace.ExpectContent(game, item.Relative, current.Length, current.LastWriteTimeUtc);
                var digest = await ArchiveDigestAsync(path, ct).ConfigureAwait(false);
                if (item.Digest != digest || item.Size != current.Length || item.Written != current.LastWriteTimeUtc)
                {
                    if (kind != "batch") throw new IOException($"文件已修改：{item.Relative}");
                    if (confirmed == null || !confirmed.TryGetValue(item.Relative, out var accepted) ||
                        accepted.SnapshotId != snapshot.Id || accepted.Digest != digest)
                        throw new RollbackConflict(item.Relative, digest, snapshot.Id);
                }
            }
        }
        var installedPaths = snapshot.Installed.Select(item => item.Relative).ToHashSet(FileNames);
        foreach (var item in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var relative = item.FullName.Replace('/', '\\');
            if (manual) ExpectFile(workspace, game, relative);
            else if (!installedPaths.Contains(relative))
                workspace.ExpectContent(game, relative, -1, default);
            var target = Path.Combine(workspace.Instance.Directory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            await using var input = item.Open();
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
        }
        if (kind == "pack")
        {
            if (snapshot.Previous is not { } previous || previous.Id != game.Id || game.SharedDirectory != null ||
                !FileNames.Equals(previous.Directory, game.Directory)) throw new IOException("整合包快照与当前实例不匹配。");
            await _instances.CommitEditAsync(game, previous, workspace, ct).ConfigureAwait(false);
            LauncherStore.Delete(ContentRecord(game, kind));
        }
        else await workspace.CommitEditAsync(game, () =>
        {
            if (!manual) LauncherStore.Delete(ContentRecord(game, kind));
            return Task.CompletedTask;
        }, ct).ConfigureAwait(false);
        var restoredCount = archive.Entries.Count;
        if (!manual) { archive.Dispose(); stream.Close(); RemoveArchive(game, snapshot); }
        return $"已恢复 {snapshot.Created.ToLocalTime():MM-dd HH:mm} 的快照，共 {restoredCount} 个文件";
    }

    public async Task<int> UpdateBatchAsync(Guid instanceId, IReadOnlyList<ModEntry> targets,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        if (targets.Count == 0) return 0;
        var game = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        await RequireUpdatesEnabledAsync(instanceId, ct).ConfigureAwait(false);
        using var guard = await _instances.BeginMaintenanceAsync(game, ct).ConfigureAwait(false);
        using var workspace = GameInstallWorkspace.Edit(game.MinecraftRoot(""), game);
        RequireNoModTrial(game);
        var locked = ReadPlans(game).Locked;
        targets = targets.Where(m => !locked.Contains(m.Id)).ToArray();
        if (targets.Count == 0) return 0;
        var staged = new Dictionary<string, string>(FileNames);
        var files = new List<FileInfo>();
        var jobs = new List<(string Source, string Target, ModEntry Mod, string Stage)>();
        var added = new HashSet<string>(FileNames);
        foreach (var mod in targets)
        {
            ct.ThrowIfCancellationRequested();
            var source = ValidModPath(game, mod.FilePath);
            var name = VersionProfile.RequireName(mod.UpdateFileName ?? "");
            if (!mod.HasUpdate || name != EnabledModName(name) || mod.IsEnabled != (source == EnabledModName(source)))
                throw new InvalidDataException("模组信息已变更。");
            var target = ValidModPath(game, Path.Combine(Path.GetDirectoryName(source)!, mod.IsEnabled ? name : name + Path.GetExtension(source)));
            var relative = Path.GetRelativePath(game.GameDirectory, target);
            var stage = Path.Combine(workspace.Instance.Directory, relative);
            if (!staged.TryAdd(source, stage)) throw new IOException("选择了重复的模组。");
            workspace.ExpectContent(game, Path.GetRelativePath(game.GameDirectory, source), mod.SizeBytes, mod.ModifiedUtc);
            files.Add(new FileInfo(source));
            if (!FileNames.Equals(source, target))
            {
                if (!added.Add(relative)) throw new IOException($"文件名重复：{name}");
                workspace.ExpectContent(game, relative, -1, default);
            }
            jobs.Add((source, target, mod, stage));
        }
        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        var concurrency = Math.Clamp(settings.Download.MaxConcurrentThreads, 1, settings.Appearance.LowLoadMode ? 2 : 4);
        var installed = new InstalledFile[jobs.Count];
        int done = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, jobs.Count), new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = concurrency
        }, async (index, token) =>
        {
            var job = jobs[index];
            await ReplaceAssetAsync(job.Source, job.Target, job.Mod, token, stage: job.Stage).ConfigureAwait(false);
            var info = new FileInfo(job.Stage);
            installed[index] = new(Path.GetRelativePath(workspace.Instance.Directory, info.FullName), info.Length,
                info.LastWriteTimeUtc, await ArchiveDigestAsync(job.Stage, token).ConfigureAwait(false));
            lock (jobs) progress?.Report(new("校验更新", ++done, jobs.Count, $"已校验 {job.Mod.DisplayName}"));
        }).ConfigureAwait(false);
        await ValidateBatchAsync(game, staged, ct).ConfigureAwait(false);
        progress?.Report(new("应用更新", targets.Count, targets.Count));
        await SaveSnapshotAsync(game, "batch", files.ToArray(), installed,
            apply => workspace.CommitEditAsync(game, apply, ct), ct).ConfigureAwait(false);
        return staged.Count;
    }

    private async Task ValidateBatchAsync(GameInstance game, Dictionary<string, string> staged, CancellationToken ct,
        HashSet<string>? retire = null, IEnumerable<string>? packFiles = null)
    {
        await _modScanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                var before = ScanMods(game, ct);
                var input = new List<(ModEntry, InspectedMod)>();
                var budget = new ModArchiveReader.ScanBudget();
                foreach (var mod in before)
                {
                    if (retire?.Contains(mod.FilePath) == true) continue;
                    var meta = _modSnapshot!.Files[mod.FilePath].Metadata;
                    if (staged.TryGetValue(mod.FilePath, out var path))
                    {
                        var next = ModArchiveReader.Inspect(path, Path.GetFileNameWithoutExtension(EnabledModName(path)), ModLoader(game), budget, ct);
                        if (next.Error != null) throw new InvalidDataException($"无法读取更新：{mod.DisplayName}");
                        input.Add((new(next.Id, next.DisplayName, Path.GetFileName(path), path, next.Version, mod.IsEnabled), next));
                    }
                    else input.Add((mod, meta));
                }
                if (packFiles != null)
                {
                    foreach (var file in packFiles)
                    {
                        var name = Path.GetFileName(file);
                        var next = ModArchiveReader.Inspect(file, Path.GetFileNameWithoutExtension(EnabledModName(name)), ModLoader(game), budget, ct);
                        if (next.Identified && next.Error == null)
                            input.Add((new(next.Id, next.DisplayName, name, file, next.Version, name == EnabledModName(name)), next));
                    }
                }
                var after = ModDependencyIndex.Build(input, game.GameVersion, ct);
                static IEnumerable<string> Issues(ImmutableArray<ModEntry> list)
                {
                    foreach (var mod in list.Where(m => m.IsEnabled))
                    {
                        if (mod.HasConflict) yield return $"{mod.Id}：{mod.ConflictReason}";
                        if (mod.IsDuplicate) yield return $"重复模组：{mod.Id}";
                        foreach (var dep in mod.Dependencies.Where(d => d.IsProblem))
                            yield return $"{mod.Id}：{dep.StateLabel} {dep.Dependency.Id} {dep.Dependency.VersionRange}";
                    }
                }
                if (Issues(after).Except(Issues(before)).FirstOrDefault() is { } issue)
                    throw new InvalidDataException($"更新已停止：{issue}");
            }, ct).ConfigureAwait(false);
        }
        finally { _modScanGate.Release(); }
    }
}
