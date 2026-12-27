using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    Task IInstanceContentService.ApplyPackAsync(PackChanges changes, IReadOnlySet<string> keep, bool bindOnly,
        IProgress<OperationProgress>? progress, CancellationToken ct) => Task.Run(async () =>
    {
        ct.ThrowIfCancellationRequested();
        var current = changes.Instance;
        if (changes.LinkOnly && !bindOnly) throw new InvalidOperationException("请先比较文件。");
        if (bindOnly && (changes.Project is null || changes.Matched == 0 || current.GameVersion != changes.Game))
            throw new InvalidOperationException("没有找到匹配的整合包文件。");
        if (current.SharedDirectory is not null) throw new InvalidOperationException("请先启用版本隔离。");
        await _instances.ValidateEditAsync(current, ct).ConfigureAwait(false);
        var target = bindOnly ? current : current with { GameVersion = changes.Game, Loaders = changes.Loaders };
        var root = current.MinecraftRoot("");
        if (root == "") throw new InvalidOperationException("无法确定游戏目录。");
        using var workspace = GameInstallWorkspace.Edit(root, target);
        if (!bindOnly) RequireNoModTrial(current);
        var owned = changes.Targets.Where(item => item.Value.Fingerprint is { Size: >= 0, Sha1.Length: 40 })
            .ToDictionary(item => item.Key, item => item.Value.Fingerprint, StringComparer.OrdinalIgnoreCase);
        var active = bindOnly ? [] : changes.Items.Where(i => !i.CanKeep || !keep.Contains(i.Path)).ToArray();
        void Expect(string relative)
        {
            var was = changes.Local[relative];
            workspace.ExpectPackFile(relative, was.Fingerprint?.Size ?? -1, was.Written);
        }
        // Re-check the exact content of files we are going to replace. Timestamp-only
        // matching can miss edits made between identification and confirmation.
        foreach (var path in active.SelectMany(row => row.Previous is { } old
                     ? new[] { old, row.Output } : [row.Output]).Append(PackIndex).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (await InspectLocalAsync(current.Directory, path, ct).ConfigureAwait(false) != changes.Local[path])
                throw new IOException($"文件已变化，请重新比较：{path}");
        }
        Expect(PackIndex);
        foreach (var item in active)
        {
            ct.ThrowIfCancellationRequested();
            Expect(item.Output);
            if (item.Previous != null) Expect(item.Previous);
        }

        if (active.Length > 0)
        {
            Download.InstallEstimate.Require(workspace.Instance.Directory, active.Sum(item => item.Bytes));
            var downloads = new List<PackDownload>();
            var overrides = new List<PackChange>();
            foreach (var item in active)
            {
                if (item.Kind == PackChangeKind.Remove) continue;
                var source = changes.Targets[item.Path];
                if (source.Downloads is not { } urls) overrides.Add(item);
                else downloads.Add(new(item.Output, urls, source.Fingerprint.Sha1,
                    source.Fingerprint.Size < 0 ? null : source.Fingerprint.Size, false));
            }
            if (overrides.Count > 0)
            {
                progress?.Report(new("提取文件", 10, 100, "正在准备整合包文件…"));
                await WithPackAsync(changes.Archive.Path, changes.Origin.Name, async (_, plan) =>
                {
                    foreach (var row in overrides)
                        await CopyPackEntryAsync(plan.Overrides[row.Path], Path.Combine(workspace.Instance.Directory, row.Output), ct)
                            .ConfigureAwait(false);
                    return true;
                }, ct).ConfigureAwait(false);
            }
            await DownloadModrinthFilesAsync(downloads, workspace.Instance.Directory, progress, ct).ConfigureAwait(false);
            foreach (var item in active.Where(i => i.Kind != PackChangeKind.Remove && !owned.ContainsKey(i.Path)))
            {
                var file = await InspectLocalAsync(workspace.Instance.Directory, item.Output, ct).ConfigureAwait(false);
                owned[item.Path] = (file.Fingerprint ?? throw new IOException("整合包文件丢失。")) with
                    { ClientOnly = changes.Targets[item.Path].Fingerprint.ClientOnly };
            }
        }

        foreach (var item in active.Where(i => changes.DisablePrevious.Contains(i.Path)))
        {
            if (!item.Modified || item.Previous is not { } old || !old.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)
                || !old.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("无效的模组版本选择。");
            var disabled = old + ".disabled";
            if (changes.Targets.ContainsKey(disabled)) throw new IOException($"整合包已包含 {disabled}");
            workspace.ExpectPackFile(disabled, -1, default);
            var copy = Path.Combine(workspace.Instance.Directory, disabled);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            await using var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            await CopyWorldFileAsync(new FileInfo(Path.Combine(current.Directory, old)), output, ct).ConfigureAwait(false);
        }

        var modChanges = active.Where(i => i.Path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) && IsModFile(i.Path)).ToArray();
        if (modChanges.Length != 0)
        {
            progress?.Report(new("模拟模组依赖", 90, 100));
            var retired = modChanges.Where(i => i.Kind != PackChangeKind.Add)
                .Select(i => Path.GetFullPath(Path.Combine(current.GameDirectory, i.Previous ?? i.Output))).ToHashSet(FileNames);
            var incoming = modChanges.Where(i => i.Kind != PackChangeKind.Remove)
                .Select(i => Path.Combine(workspace.Instance.Directory, i.Output));
            await ValidateBatchAsync(target, new(FileNames), ct, retire: retired, packFiles: incoming).ConfigureAwait(false);
        }

        if (!bindOnly && (changes.RuntimeChanged || !File.Exists(Path.Combine(current.Directory, workspace.VersionName + ".json"))
            || !File.Exists(Path.Combine(current.Directory, workspace.VersionName + ".jar"))))
        {
            if (target.Loaders.Count(Primary) > 1) throw new InvalidDataException("整合包指定了多个主加载器。");
            GameInstance staged;
            if (_prepareImportedRuntime is not null)
            {
                staged = workspace.Instance;
                await _prepareImportedRuntime(staged, staged.Loaders, progress, ct).ConfigureAwait(false);
            }
            else staged = await PrepareRuntimeAsync(workspace, target.Loaders, progress, ct).ConfigureAwait(false);
            var path = Path.Combine(staged.Directory, workspace.VersionName);
            var profile = VersionProfile.Read(path + ".json");
            if (profile.GameVersion != target.GameVersion || new FileInfo(path + ".jar").Length <= 0)
                throw new InvalidDataException("整合包的游戏核心不完整。");
            target = target with { Loaders = staged.Loaders, HasVersionFile = true, ProfileError = null,
                ReleasedAt = profile.ReleasedAt, VersionKind = profile.Kind };
        }
        var assigned = changes.Project ?? (changes.Restore ? current.Modpack : null);
        target = target with { ModpackVersion = changes.Origin.Version, Modpack = assigned };
        await WritePackIndexAsync(workspace.Instance.Directory, new(changes.Origin, owned), ct).ConfigureAwait(false);
        progress?.Report(new("应用更改", 98, 100, "正在备份并应用更改…"));
        if (bindOnly) await _instances.CommitEditAsync(current, target, workspace, ct).ConfigureAwait(false);
        else
        {
            var stagedRoot = workspace.Instance.Directory;
            var originals = new List<FileInfo>();
            var installed = new List<InstalledFile>();
            var paths = active.SelectMany(row => row.Previous is { } old ? new[] { old, row.Output } : [row.Output])
                .Select(p => p.Replace('/', Path.DirectorySeparatorChar)).ToHashSet(FileNames);
            foreach (var staged in WorldFiles(stagedRoot))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(stagedRoot, staged.FullName);
                paths.Add(relative);
                installed.Add(new(relative, staged.Length, staged.LastWriteTimeUtc,
                    await ArchiveDigestAsync(staged.FullName, ct).ConfigureAwait(false)));
            }
            foreach (var path in paths)
            {
                var local = new FileInfo(Path.Combine(current.Directory, path));
                if (local.Exists) originals.Add(local);
            }
            foreach (var path in paths)
            {
                var relative = path.Replace(Path.DirectorySeparatorChar, '/');
                if (changes.Local.TryGetValue(relative, out var expected) &&
                    await InspectLocalAsync(current.Directory, relative, ct).ConfigureAwait(false) != expected)
                    throw new IOException($"文件已变化，请重新比较：{relative}");
            }
            var key = ContentRecord(current, "pack");
            var prior = LauncherStore.Read(key);
            await SaveSnapshotAsync(target, "pack", originals.ToArray(), installed.ToArray(), async publish =>
            {
                await publish().ConfigureAwait(false);
                try { await _instances.CommitEditAsync(current, target, workspace, ct).ConfigureAwait(false); }
                catch
                {
                    if (prior == null) LauncherStore.Delete(key);
                    else LauncherStore.Write(key, prior);
                    throw;
                }
            }, ct, current).ConfigureAwait(false);
        }
        progress?.Report(new("完成", 100, 100, bindOnly ? "已关联整合包。" : "整合包已更新。"));
    }, ct);
}
