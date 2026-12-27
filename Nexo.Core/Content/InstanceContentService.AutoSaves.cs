using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    internal sealed record SavePolicy(int Mode = 0, int Keep = 5, int GiB = 10)
    {
        internal SavePolicy Normalize() => new(Mode is 1 or 2 ? Mode : 0, Math.Clamp(Keep, 1, 50), Math.Clamp(GiB, 1, 100));
    }

    private sealed record AutoWorld(string Name, string World, string Stamp, DateTime Written, long Bytes,
        string? Digest = null, long ChangeTime = 0, long FileId = 0);

    private static string PolicyKey(Guid id) => Path.Combine(NexoPaths.DataRoot, "maintenance", id.ToString("N"), "save-policy");
    internal static SavePolicy ReadPolicy(Guid id) =>
        LauncherStore.Read(PolicyKey(id)) is { } json ? JsonSerializer.Deserialize<SavePolicy>(json)?.Normalize() ?? new() : new();
    internal static void WritePolicy(Guid id, SavePolicy policy) =>
        LauncherStore.Write(PolicyKey(id), JsonSerializer.Serialize(policy.Normalize()));

    private sealed record WorldSource(FileInfo File, string EntryName, string Stamp);

    private static async Task<(WorldSource[] Files, string Stamp)> ScanWorldAsync(string world, CancellationToken ct)
    {
        var name = Path.GetFileName(world);
        var files = new List<WorldSource>();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var group in WorldFiles(world).GroupBy(f => f.DirectoryName!, FileNames).OrderBy(g => g.Key, FileNames))
        {
            ct.ThrowIfCancellationRequested();
            var identities = ChangeTimes(group.Key, ct);
            foreach (var file in group.OrderBy(f => f.Name, FileNames))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(world, file.FullName).Replace('\\', '/');
                if (FileNames.Equals(relative, "session.lock")) continue;
                // Some filesystems cannot return change times. Fall back to the actual content there.
                var identity = identities.GetValueOrDefault(file.Name);
                var change = identity.Change != 0 && identity.Id != 0
                    ? $"{identity.Change}/{identity.Id}"
                    : await ArchiveDigestAsync(file.FullName, ct).ConfigureAwait(false);
                var stamp = $"{file.Length}/{file.LastWriteTimeUtc.Ticks}/{file.CreationTimeUtc.Ticks}/{change}";
                files.Add(new(file, name + "/" + relative, stamp));
                hash.AppendData(Encoding.UTF8.GetBytes($"{relative}\0{stamp}\0"));
            }
        }
        return (files.ToArray(), Convert.ToHexString(hash.GetHashAndReset()));
    }

    internal async Task<int> BackupChangedWorldsAsync(Guid id, CancellationToken ct, IProgress<string>? progress = null, List<string>? errors = null, string? retryWorld = null, List<string>? failed = null)
    {
        var policy = ReadPolicy(id);
        if (policy.Mode == 0) return 0;
        var game = await RequireInstanceAsync(id, ct).ConfigureAwait(false);
        var root = WorldFolder(game);
        if (!Directory.Exists(root)) return 0;
        using var guard = await _instances.BeginMaintenanceAsync(game, ct).ConfigureAwait(false);
        using var lease = GameInstallWorkspace.ReservePath(game.Directory);
        var folder = BackupFolder(game);
        var key = ContentRecord(game, "automatic-worlds");
        var records = LauncherStore.Read(key) is { } json ? JsonSerializer.Deserialize<List<AutoWorld>>(json) ?? [] : new List<AutoWorld>();
        FileInfo Archive(AutoWorld item) => new(DirectChild(folder, Path.Combine(folder, item.Name), "备份路径无效。"));
        bool Owned(AutoWorld item) => item.Name.StartsWith("Nexo-Auto-", StringComparison.Ordinal) &&
            Archive(item) is { Exists: true, LinkTarget: null } f && f.Length == item.Bytes && f.LastWriteTimeUtc == item.Written;
        records.RemoveAll(item => !Owned(item));
        var archiveIds = ChangeTimes(folder, ct);
        var count = 0;
        foreach (var world in Directory.EnumerateDirectories(root))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(world);
            if (retryWorld != null && !FileNames.Equals(name, retryWorld)) continue;
            try
            {
                if (name.StartsWith(".nexo-", StringComparison.OrdinalIgnoreCase) || name.Contains(".before-restore-") ||
                    new DirectoryInfo(world).LinkTarget != null || ResolveLevelDatPath(world) is not { } level ||
                    new FileInfo(level).LinkTarget != null) continue;
                var recent = records.FirstOrDefault(x => FileNames.Equals(x.World, world));
                // A replaced or damaged ZIP cannot satisfy the daily limit or the unchanged-world check.
                if (recent?.Digest != null)
                {
                    var identity = archiveIds.GetValueOrDefault(recent.Name);
                    if ((identity.Change == 0 || identity.Id == 0 || identity != (recent.ChangeTime, recent.FileId)) &&
                        await ArchiveDigestAsync(Archive(recent).FullName, ct).ConfigureAwait(false) != recent.Digest)
                    {
                        records.Remove(recent);
                        recent = null;
                    }
                }
                if (retryWorld == null && policy.Mode == 2 && recent?.Digest != null && recent.Written.ToLocalTime().Date == DateTime.Today) continue;
                var (files, stamp) = await ScanWorldAsync(world, ct).ConfigureAwait(false);
                if (retryWorld == null && recent?.Stamp == stamp && recent.Digest != null) continue;
                var output = Path.Combine(folder, $"Nexo-Auto-{name}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.zip");
                var prior = recent is { Digest: not null, Bytes: <= MaxZipUpdateBytes } ? Archive(recent).FullName : null;
                if (prior != null && await ArchiveDigestAsync(prior, ct).ConfigureAwait(false) != recent!.Digest) prior = null;
                await WriteWorldArchiveAsync(world, output, false, ct, files, prior, progress).ConfigureAwait(false);
                var file = new FileInfo(output);
                try
                {
                    if (file.Length > (long)policy.GiB << 30) throw new IOException("超出备份上限");
                    progress?.Report($"正在校验 {name}");
                    await VerifyWorldArchiveAsync(output, ct).ConfigureAwait(false);
                    if ((await ScanWorldAsync(world, ct).ConfigureAwait(false)).Stamp != stamp) throw new IOException("存档正在使用");
                    var protectedSize = records.Where(x => !FileNames.Equals(x.World, world))
                        .DistinctBy(x => x.World, FileNames).Sum(x => x.Bytes);
                    if (protectedSize + file.Length > ((long)policy.GiB << 30))
                        throw new IOException("空间不足，已保留各世界的最后一份备份，请调高总上限");
                    var digest = await ArchiveDigestAsync(output, ct).ConfigureAwait(false);
                    var archiveId = ChangeTimes(folder, ct).GetValueOrDefault(file.Name);
                    var next = new AutoWorld(file.Name, world, stamp, file.LastWriteTimeUtc, file.Length, digest,
                        archiveId.Change, archiveId.Id);
                    LauncherStore.Write(key, JsonSerializer.Serialize(records.Prepend(next)));
                    records.Insert(0, next);
                }
                catch { File.Delete(output); throw; }
                count++;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                failed?.Add(name);
                errors?.Add($"{name}：{ex.Message}");
                continue;
            }
            var latest = records.DistinctBy(x => x.World, FileNames).ToHashSet();
            long used = latest.Sum(x => x.Bytes);
            var copies = new Dictionary<string, int>(FileNames);
            foreach (var item in records.ToArray())
            {
                copies[item.World] = copies.GetValueOrDefault(item.World) + 1;
                if (latest.Contains(item)) continue;
                if (copies[item.World] <= policy.Keep && used + item.Bytes <= ((long)policy.GiB << 30))
                {
                    used += item.Bytes;
                    continue;
                }
                try
                {
                    if (Owned(item) && (item.Digest == null || item.Digest == await ArchiveDigestAsync(Archive(item).FullName, ct).ConfigureAwait(false)))
                        Archive(item).Delete();
                    records.Remove(item);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors?.Add($"清理 {item.Name} 失败：{ex.Message}");
                }
            }
            LauncherStore.Write(key, JsonSerializer.Serialize(records));
        }
        return count;
    }

    internal static long MeasureWorld(string path, CancellationToken ct)
    {
        long size = 0;
        try
        {
            if (new DirectoryInfo(path).LinkTarget != null) return 0;
            foreach (var file in WorldFiles(path, ignoreInaccessible: true))
            {
                ct.ThrowIfCancellationRequested();
                size += file.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return size;
    }
}
