using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private sealed record ArchiveStamp(string Path, long Size, DateTime WriteUtc, DateTime CreatedUtc, long ChangeTime = 0, long FileId = 0);
    private sealed record ScannedMod(ArchiveStamp Stamp, InspectedMod Metadata, DateTime RetryAt = default)
    {
        public bool NeedsRetry => Metadata.Error != null && RetryAt <= DateTime.UtcNow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, [Out] byte[] data, int length);

    // FILE_ID_BOTH_DIR_INFO exposes ChangeTime in one directory query, even when a tool restores LastWriteTime.
    private static Dictionary<string, (long Change, long Id)> ChangeTimes(string directory, CancellationToken ct)
    {
        var result = new Dictionary<string, (long, long)>(FileNames);
        if (!OperatingSystem.IsWindows()) return result;
        using var handle = CreateFileW(directory, 1, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            FileMode.Open, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) return result;
        var data = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            const int fileIdBothDirectoryInfo = 10;
            while (GetFileInformationByHandleEx(handle, fileIdBothDirectoryInfo, data, 65536))
            {
                ct.ThrowIfCancellationRequested();
                int offset = 0;
                while (true)
                {
                    var length = BitConverter.ToInt32(data, offset + 60);
                    var name = System.Text.Encoding.Unicode.GetString(data, offset + 104, length);
                    result[name] = (BitConverter.ToInt64(data, offset + 32), BitConverter.ToInt64(data, offset + 96));
                    var next = BitConverter.ToInt32(data, offset);
                    if (next == 0) break;
                    offset += next;
                }
            }
            return result;
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(data); }
    }

    private sealed record ModSnapshot(string Game, string Loader, Dictionary<string, ScannedMod> Files, ImmutableArray<ModEntry> Entries);
    private readonly SemaphoreSlim _modScanGate = new(1, 1);
    private volatile ModSnapshot? _modSnapshot;
    // All writes occur under _modScanGate. Keep immutable results, never open archives.
    private readonly LinkedList<(string Root, ModSnapshot Data)> _recentMods = new();

    internal sealed record ModScanProgress(string[]? Names, int Done, int Total);

    public async Task<ImmutableArray<ModEntry>> GetModsAsync(Guid instanceId, CancellationToken ct = default)
    {
        var lowLoad = (await _settings.GetAsync(ct).ConfigureAwait(false)).Appearance.LowLoadMode;
        return await GetModsAsync(instanceId, null, ct, lowLoad).ConfigureAwait(false);
    }

    internal async Task<ImmutableArray<ModEntry>> GetModsAsync(Guid instanceId, IProgress<ModScanProgress>? progress,
        CancellationToken ct, bool lowLoad = false)
    {
        var instance = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        await _modScanGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await Task.Run(() => ScanMods(instance, ct, progress, lowLoad), ct).ConfigureAwait(false); }
        finally { _modScanGate.Release(); }
    }

    internal static string? LegacyModFolder(string root, string gameVersion)
    {
        if (MinecraftVersionHelper.IsAtLeast(gameVersion, "1.13") || string.IsNullOrWhiteSpace(gameVersion) ||
            Path.GetFileName(gameVersion) != gameVersion || gameVersion is "." or ".." || gameVersion.Contains(':')) return null;
        var sub = Path.Combine(root, gameVersion);
        return Directory.Exists(sub) && (File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0 ? sub : null;
    }

    private static readonly EnumerationOptions ModEnumeration = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true
    };

    internal static IEnumerable<FileInfo> ModArchives(string directory)
    {
        var folder = new DirectoryInfo(directory);
        if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0) yield break;
        foreach (var file in folder.EnumerateFiles("*", ModEnumeration))
        {
            var extension = Path.GetExtension(EnabledModName(file.Name).AsSpan());
            if (extension.Equals(".jar", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".litemod", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                yield return file;
        }
    }

    internal static bool IsModFile(string path) => Path.GetExtension(EnabledModName(path)).ToLowerInvariant() is ".jar" or ".litemod";

    public async Task<ImmutableArray<ModEntry>> PreviewModsAsync(Guid? instanceId, IReadOnlyList<string> paths,
        CancellationToken ct = default)
    {
        var instance = instanceId is { } id ? await RequireInstanceAsync(id, ct).ConfigureAwait(false) : null;
        var lowLoad = (await _settings.GetAsync(ct).ConfigureAwait(false)).Appearance.LowLoadMode;
        await _modScanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var mods = new List<(ModEntry File, InspectedMod Root)>();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (instance is not null)
                {
                    ScanMods(instance, ct, lowLoad: lowLoad);
                    if (_modSnapshot is { } snapshot)
                        foreach (var file in snapshot.Entries)
                            mods.Add((file, snapshot.Files[file.FilePath].Metadata));
                }
                var existing = mods.Select(m => m.File.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var loader = instance is null ? "" : ModLoader(instance);
                var budget = new ModArchiveReader.ScanBudget();
                foreach (var raw in paths)
                {
                    ct.ThrowIfCancellationRequested();
                    var info = new FileInfo(raw);
                    if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || !IsModFile(info.Name))
                        throw new InvalidDataException($"无法读取模组「{info.Name}」。");
                    var name = VersionProfile.RequireName(EnabledModName(info.Name));
                    if (!names.Add(name) || existing.Contains(info.FullName) || instance is not null &&
                        File.Exists(Path.Combine(instance.GameDirectory, "mods", name)))
                        throw new IOException($"「{name}」已存在，请重命名后再导入。");
                    var meta = ModArchiveReader.Inspect(info.FullName, Path.GetFileNameWithoutExtension(name), loader, budget, ct);
                    mods.Add((new(meta.Id, meta.DisplayName, info.Name, info.FullName, meta.Version, true)
                        { ModifiedUtc = info.LastWriteTimeUtc, SizeBytes = info.Length }, meta));
                }
                return ModDependencyIndex.Build(mods, instance?.GameVersion ?? "", ct);
            }, ct).ConfigureAwait(false);
        }
        finally { _modScanGate.Release(); }
    }

    private static string ModLoader(GameInstance instance) => instance.Loaders.Select(l => l.Type switch
    {
        LoaderType.Cleanroom or LoaderType.Forge => "Forge",
        LoaderType.Fabric or LoaderType.LegacyFabric => "Fabric",
        LoaderType.Quilt => "Quilt", LoaderType.NeoForge => "NeoForge", _ => ""
    }).FirstOrDefault(name => name.Length > 0) ?? "";

    private ImmutableArray<ModEntry> ScanMods(GameInstance instance, CancellationToken ct, IProgress<ModScanProgress>? progress = null, bool lowLoad = false)
    {
        var root = Path.Combine(instance.GameDirectory, "mods");
        var old = _recentMods.First;
        while (old != null && !string.Equals(old.Value.Root, root, StringComparison.OrdinalIgnoreCase)) old = old.Next;
        if (!Directory.Exists(root))
        {
            if (old != null) _recentMods.Remove(old);
            _modSnapshot = null;
            return [];
        }
        var directories = new List<string> { root };
        if (LegacyModFolder(root, instance.GameVersion) is { } sub) directories.Add(sub);
        var loader = ModLoader(instance);
        var previous = old?.Value.Data;
        if (previous?.Loader != loader) previous = null;
        var files = new List<(ArchiveStamp Stamp, string Name, ScannedMod? Cached)>(previous?.Files.Count ?? 128);
        var changed = new List<int>();
        foreach (var dir in directories)
        {
            var times = ChangeTimes(dir, ct);
            foreach (var file in ModArchives(dir))
            {
                ct.ThrowIfCancellationRequested();
                if (!times.TryGetValue(file.Name, out var changeTime))
                    changeTime = (DateTime.UtcNow.Ticks, 0);
                var stamp = new ArchiveStamp(file.FullName, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc, changeTime.Change, changeTime.Id);
                if (previous is null || !previous.Files.TryGetValue(stamp.Path, out var item) || item.Stamp != stamp || item.NeedsRetry)
                {
                    item = null;
                    changed.Add(files.Count);
                }
                files.Add((stamp, file.Name, item));
            }
        }
        ct.ThrowIfCancellationRequested();
        if (changed.Count == 0 && previous != null && previous.Game == instance.GameVersion && previous.Files.Count == files.Count)
        {
            _modSnapshot = previous;
            _recentMods.Remove(old!);
            _recentMods.AddFirst(old!);
            return previous.Entries;
        }

        var fromDisk = previous == null && files.Count >= MinCachedMods ? CachedHeaders(root, loader, ct) : null;
        if (fromDisk != null)
        {
            changed.Clear();
            for (var i = 0; i < files.Count; ++i)
            {
                var (stamp, name, _) = files[i];
                if (fromDisk.TryGetValue(stamp.Path, out var cached) && stamp == cached.Stamp && !cached.NeedsRetry)
                    files[i] = (stamp, name, cached);
                else changed.Add(i);
            }
        }

        // Enabling or disabling a mod only changes the file suffix. Reuse a
        // header when file identity, length and write time survive the rename.
        // The resolved dependencies still have to be recomputed for the group.
        var oldFiles = previous?.Files ?? fromDisk;
        var dirty = changed.Count > 0 || files.Count != oldFiles?.Count;
        if (oldFiles != null && changed.Count != 0)
        {
            var paths = files.Select(f => f.Stamp.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var removed = oldFiles.Values.Where(f => f.Metadata.Error == null && !paths.Contains(f.Stamp.Path))
                .ToLookup(f => EnabledModName(f.Stamp.Path), StringComparer.OrdinalIgnoreCase);
            var reusedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            changed.RemoveAll(i =>
            {
                var (stamp, name, _) = files[i];
                var normal = EnabledModName(stamp.Path);
                if (oldFiles.ContainsKey(stamp.Path) || !reusedNames.Add(normal)) return false;
                var matches = removed[normal];
                if (matches.FirstOrDefault() is not { } prior || matches.Skip(1).Any() ||
                    stamp.FileId == 0 || prior.Stamp with { Path = stamp.Path, ChangeTime = stamp.ChangeTime } != stamp) return false;
                files[i] = (stamp, name, new(stamp, prior.Metadata));
                return true;
            });
        }

        // Parse on a bounded number of workers, then resolve dependencies once in
        // directory order. A cancelled scan never replaces the previous snapshot.
        var budget = new ModArchiveReader.ScanBudget();
        var parsedFiles = new ScannedMod?[files.Count];
        var report = changed.Count >= 96 ? progress : null;
        int done = files.Count - changed.Count;
        long reportedAt = Environment.TickCount64;
        // File names are ready before any jar is opened. Show a read-only, virtualized
        // list while the cold scan is running. Only publish dependencies as a complete set.
        report?.Report(new(files.Select(f => f.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray(), done, files.Count));
        void Inspect(int index)
        {
            var (stamp, name, _) = files[index];
            var meta = ModArchiveReader.Inspect(stamp.Path, Path.GetFileNameWithoutExtension(EnabledModName(name)), loader, budget, ct);
            parsedFiles[index] = new(stamp, meta, meta.Error == null ? default : DateTime.UtcNow.AddSeconds(20));
            if (report == null) return;
            int n = Interlocked.Increment(ref done);
            long last = Volatile.Read(ref reportedAt), now = Environment.TickCount64;
            if (n == files.Count || now - last >= 105 && Interlocked.CompareExchange(ref reportedAt, now, last) == last)
                report.Report(new(null, n, files.Count));
        }
        if (changed.Count < 24 || root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            foreach (var i in changed) Inspect(i);
        }
        else Parallel.ForEach(changed, new ParallelOptions
        {
            MaxDegreeOfParallelism = ScanWorkers(changed.Count, lowLoad), CancellationToken = ct
        }, Inspect);

        if (previous != null && previous.Game == instance.GameVersion && previous.Files.Count == files.Count &&
            changed.Count > 0 && changed.All(i => previous.Files.TryGetValue(files[i].Stamp.Path, out var oldFile) &&
                oldFile.Stamp == files[i].Stamp && oldFile.Metadata.Error != null && oldFile.Metadata.Error == parsedFiles[i]!.Metadata.Error))
        {
            foreach (var i in changed) previous.Files[files[i].Stamp.Path] = parsedFiles[i]!;
            _modSnapshot = previous;
            return previous.Entries;
        }

        var cache = new Dictionary<string, ScannedMod>(files.Count, StringComparer.OrdinalIgnoreCase);
        var mods = new List<(ModEntry File, InspectedMod Root)>(files.Count);
        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (stamp, name, reused) = files[i];
            var item = reused ?? parsedFiles[i]!;
            cache[stamp.Path] = item;
            var parsed = item.Metadata;
            mods.Add((new ModEntry(parsed.Id, parsed.DisplayName, name, stamp.Path, parsed.Version, EnabledModName(name) == name)
                { ModifiedUtc = stamp.WriteUtc, SizeBytes = stamp.Size }, parsed));
        }
        var entries = ModDependencyIndex.Build(mods, instance.GameVersion, ct);
        if (dirty)
            RememberHeaders(root, loader, cache, ct);
        ct.ThrowIfCancellationRequested();
        if (old != null) _recentMods.Remove(old);
        _modSnapshot = new(instance.GameVersion, loader, cache, entries);
        _recentMods.AddFirst((root, _modSnapshot));
        while (_recentMods.Count > 1 && (_recentMods.Count > 3 || _recentMods.Sum(x => x.Data.Files.Count) > 1800))
            _recentMods.RemoveLast();
        return entries;
    }

    internal async Task RefreshModIndexAsync(Guid id, CancellationToken ct)
    {
        var game = await RequireInstanceAsync(id, ct).ConfigureAwait(false);
        await _modScanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var root = Path.Combine(game.GameDirectory, "mods");
            var node = _recentMods.First;
            while (node != null && !FileNames.Equals(node.Value.Root, root)) node = node.Next;
            if (node != null) _recentMods.Remove(node);
            Storage.LauncherStore.Delete(CacheDocument(ModCacheKey(root, ModLoader(game))));
            _modSnapshot = null;
            _companionSnapshot = null;
        }
        finally { _modScanGate.Release(); }
    }

    private static int ScanWorkers(int changed, bool lowLoad)
    {
        int cores = Environment.ProcessorCount;
        if (lowLoad) return Math.Clamp(cores / 2, 1, 2);
        // Opening newly copied archives is often I/O bound. Use more workers only
        // for a large cold scan on a machine with headroom for their JAR buffers.
        if (changed >= 2 * MinCachedMods && cores >= 12 && GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >= 8L << 30)
            return Math.Min(16, cores * 2 / 3);
        return Math.Clamp(cores / 2, 1, 8);
    }

    public Task<ImmutableArray<EmbeddedModInfo>> GetEmbeddedModsAsync(string modFilePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(modFilePath) || !File.Exists(modFilePath))
            return Task.FromResult(ImmutableArray<EmbeddedModInfo>.Empty);
        var file = new FileInfo(modFilePath);
        var snapshot = _modSnapshot;
        if (snapshot != null && snapshot.Files.TryGetValue(file.FullName, out var cached)
            && !cached.NeedsRetry && ChangeTimes(file.DirectoryName!, ct).GetValueOrDefault(file.Name) == (cached.Stamp.ChangeTime, cached.Stamp.FileId)
            && file.LastWriteTimeUtc == cached.Stamp.WriteUtc && file.CreationTimeUtc == cached.Stamp.CreatedUtc && file.Length == cached.Stamp.Size
            && snapshot.Entries.FirstOrDefault(e => e.FilePath.Equals(file.FullName, StringComparison.OrdinalIgnoreCase)) is { } mod)
            return Task.FromResult(mod.EmbeddedMods);
        return Task.Run(() =>
        {
            var metadata = ModArchiveReader.Inspect(file.FullName, Path.GetFileNameWithoutExtension(file.Name), "", new(), ct);
            return ModDependencyIndex.Describe(metadata);
        }, ct);
    }
}
