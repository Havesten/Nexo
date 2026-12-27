using System.Collections.Immutable;
using System.Text.Json;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

public sealed partial class InstanceService
{
    // Suppress incomplete installs without discarding their identity, settings and play history.
    private readonly HashSet<Guid> _installingVersions = [];
    private const string DiscoveryNote = "自动从本地游戏目录发现";
    private static bool IsAutoDiscovered(GameInstance instance) =>
        instance.Discovered || (instance.Group == "已发现实例" && instance.SummaryNote == DiscoveryNote);

    private readonly Dictionary<string, (DateTime Timestamp, long Length, string Message)> _brokenProfiles =
        new(StringComparer.OrdinalIgnoreCase);

    // All reads run on a worker under _lock. An unchanged version never needs reparsing,
    // including corrupt profiles that would otherwise throw on every refresh.
    private void ReadVersionFile(string dir, FileInfo file)
    {
        if (_profileCache.TryGetValue(dir, out var cached)
            && cached.Timestamp == file.LastWriteTimeUtc && cached.Length == file.Length &&
            cached.Profile.IsClientCurrent(file.FullName)) return;
        if (_brokenProfiles.TryGetValue(dir, out var error)
            && error.Timestamp == file.LastWriteTimeUtc && error.Length == file.Length) return;
        _brokenProfiles.Remove(dir);
        _profileCache.Remove(dir);
        try
        {
            _profileCache[dir] = (file.LastWriteTimeUtc, file.Length, VersionProfile.Read(file.FullName));
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            _brokenProfiles[dir] = (file.LastWriteTimeUtc, file.Length, ex is JsonException
                ? $"无法解析 {file.Name}" : ex.Message);
            _diag.Record("WARN", "Instance", $"读取 {file.Name} 失败：{ex.Message}");
        }
    }

    private VersionProfile ResolveLocalParent(string root, string directory, VersionProfile child,
        Dictionary<string, VersionProfile> resolved, Dictionary<string, string> unavailable,
        HashSet<string>? visiting = null)
    {
        if (resolved.TryGetValue(directory, out var existing)) return existing;
        var parentName = child.InheritsFrom ?? (child.InheritsGameVersion ? child.Jar : null);
        if (parentName is null || child.InheritsFrom is null && string.Equals(parentName, Path.GetFileName(directory),
            StringComparison.OrdinalIgnoreCase)) return resolved[directory] = child;
        var path = Path.Combine(root, VersionProfile.RequireName(parentName));
        // Only a missing parent may be fetched by the installer. Do not mask a broken local parent.
        if (unavailable.TryGetValue(path, out var problem))
            throw new InvalidDataException($"依赖版本「{parentName}」不可用，{problem}");
        if (!_profileCache.TryGetValue(path, out var parent)) return resolved[directory] = child;
        visiting ??= new(StringComparer.OrdinalIgnoreCase);
        if (!visiting.Add(directory) || visiting.Count > VersionProfile.MaxInheritance)
            throw new InvalidDataException("版本配置存在循环继承或继承层数过多。");
        var source = ResolveLocalParent(root, path, parent.Profile, resolved, unavailable, visiting);
        var version = child.InheritsGameVersion ? source.GameVersion : child.GameVersion;
        var loaders = new List<LoaderInfo> { new(LoaderType.Vanilla, version) };
        loaders.AddRange(child.Loaders.Concat(source.Loaders)
            .Where(x => x.Type != LoaderType.Vanilla).DistinctBy(x => x.Type));
        return resolved[directory] = child with
        {
            GameVersion = version,
            Loaders = loaders.ToImmutableArray(),
            Kind = child.Kind ?? source.Kind,
            ReleasedAt = child.ReleasedAt != default ? child.ReleasedAt : source.ReleasedAt
        };
    }

    // A shortcut, repair job or details page can bypass the visible version list. Check only
    // the target and its cached parent chain before relying on the current launch metadata.
    internal Task<GameInstance> ReadLaunchInstanceAsync(Guid id, CancellationToken ct) =>
        ReadCurrentInstanceAsync(id, forLaunch: true, ct);

    private async Task<GameInstance> ReadCurrentInstanceAsync(Guid id, bool forLaunch, CancellationToken ct)
    {
        GameInstance item;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            item = await GetStoredInstanceUnlockedAsync(id, ct).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("未找到指定的游戏实例。");
            if (forLaunch) LaunchCompatibility.ValidatePath(item.Directory);
            var root = item.MinecraftRoot("");
            if (root.Length > 0)
            {
                var versions = Path.Combine(root, "versions");
                if (await Task.Run(() => Changed(versions, item), ct).ConfigureAwait(false))
                {
                    await EnsureLoadedUnlockedAsync(ct, scan: true, scanDirectory: root).ConfigureAwait(false);
                    item = _instances!.FirstOrDefault(x => x.Id == id)
                        ?? throw new KeyNotFoundException("版本文件夹已移动或删除，请刷新版本列表。");
                }
            }
        }
        finally { _lock.Release(); }

        EnsureInstallationAvailable(item);
        if (item.ProfileError is { Length: > 0 } problem) throw new InvalidDataException($"版本「{item.Name}」{(forLaunch ? "无法启动" : "配置无效")}，{problem}");
        var settings = await _globalSettings.GetAsync(ct).ConfigureAwait(false);
        item = await HydrateAsync(item, settings, ct, countFiles: false).ConfigureAwait(false);
        if (forLaunch) LaunchCompatibility.ValidatePath(item.GameDirectory);
        return item;

        bool Changed(string versions, GameInstance game)
        {
            var current = Path.TrimEndingDirectorySeparator(game.Directory);
            for (var i = 0; i < VersionProfile.MaxInheritance; i++)
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(current);
                var dir = new DirectoryInfo(current);
                if (!dir.Exists)
                {
                    if (i == 0 && (game.HasVersionFile || game.Discovered))
                        throw new DirectoryNotFoundException("版本文件夹已移动或删除，请刷新版本列表。");
                    return _profileCache.ContainsKey(current);
                }
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("版本文件夹指向了链接目录。");
                if (File.Exists(Path.Combine(current, ".pclignore")))
                    throw new IOException($"版本「{name}」正在安装或维护，请稍后再试。");
                var file = new FileInfo(Path.Combine(current, name + ".json"));
                if (!file.Exists)
                {
                    if (i == 0 && game.HasVersionFile) throw new InvalidDataException($"缺少版本配置 {name}.json，请检查版本文件。");
                    return _profileCache.ContainsKey(current) || i == 0 && game.ProfileError != null;
                }
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"版本配置 {file.Name} 指向了链接文件。");
                if (!_profileCache.TryGetValue(current, out var entry) || entry.Timestamp != file.LastWriteTimeUtc ||
                    entry.Length != file.Length || !entry.Profile.IsClientCurrent(file.FullName) ||
                    i == 0 && game.ProfileError != null) return true;
                var parent = entry.Profile.InheritsFrom ?? (entry.Profile.InheritsGameVersion ? entry.Profile.Jar : null);
                if (parent == null || string.Equals(parent, name, StringComparison.OrdinalIgnoreCase)) return false;
                current = Path.Combine(versions, VersionProfile.RequireName(parent));
            }
            throw new InvalidDataException("版本配置存在循环继承或继承层数过多。");
        }
    }

    private async Task<bool> RefreshDiscoveredVersionsUnlockedAsync(string root, CancellationToken ct)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var items = _instances!.ToList();
        var known = items.Select((item, index) => (Path: Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.Directory)), index))
            .ToDictionary(x => x.Path, x => x.index, comparer);
        var entries = new Dictionary<string, string?>(comparer);
        var unavailable = new Dictionary<string, string>(comparer);
        var dependencies = new HashSet<string>(comparer);
        var present = new HashSet<string>(comparer);
        var installing = new HashSet<Guid>();
        var changed = false;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(dir);
            if (name.StartsWith(".nexo-", StringComparison.OrdinalIgnoreCase)) continue;
            present.Add(dir);
            try
            {
                if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                {
                    unavailable[dir] = "版本文件夹指向了链接目录。";
                    if (known.TryGetValue(dir, out var linked)) installing.Add(items[linked].Id);
                    continue;
                }
                if (File.Exists(Path.Combine(dir, ".nexo-dependency")))
                {
                    dependencies.Add(dir);
                    if (known.TryGetValue(dir, out var hidden)) installing.Add(items[hidden].Id);
                }
                if (File.Exists(Path.Combine(dir, ".pclignore")))
                {
                    unavailable[dir] = "该版本正在安装或维护中。";
                    if (known.TryGetValue(dir, out var knownIndex)) installing.Add(items[knownIndex].Id);
                    continue;
                }
                var file = new FileInfo(Path.Combine(dir, name + ".json"));
                if (!file.Exists)
                {
                    _profileCache.Remove(dir);
                    _brokenProfiles.Remove(dir);
                    if (known.TryGetValue(dir, out var index) && !IsAutoDiscovered(items[index]))
                    {
                        // Explicitly created blank instances can use a separate launch profile.
                        if (!items[index].HasVersionFile) continue;
                    }
                    else if (name is "cache" or "BLClient" or "PCL" || !Directory.EnumerateFiles(dir).Any()) continue;
                    entries[dir] = $"缺少版本配置 {name}.json";
                    continue;
                }
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    entries[dir] = "版本配置指向了链接文件。";
                    _profileCache.Remove(dir);
                    continue;
                }
                ReadVersionFile(dir, file);
                entries[dir] = _brokenProfiles.TryGetValue(dir, out var error) ? error.Message : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _profileCache.Remove(dir);
                entries[dir] = "暂时无法读取版本目录。";
                _diag.Record("WARN", "Instance", $"读取 {name} 的版本信息失败：{ex.Message}");
            }
        }

        bool InRoot(string path) => comparer.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)), root);
        bool Missing(string path) => InRoot(path) && !entries.ContainsKey(Path.TrimEndingDirectorySeparator(path));
        foreach (var key in _profileCache.Keys.Where(Missing).ToArray()) _profileCache.Remove(key);
        foreach (var key in _brokenProfiles.Keys.Where(Missing).ToArray()) _brokenProfiles.Remove(key);

        foreach (var (dir, problem) in entries)
            if (problem is not null)
                unavailable[dir] = problem;
        bool? sharedModpack = null;
        var resolved = new Dictionary<string, VersionProfile>(comparer);
        foreach (var (dir, readError) in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (dependencies.Contains(dir)) continue;
            var name = Path.GetFileName(dir);
            var exists = known.TryGetValue(dir, out var index);
            var previous = exists ? items[index] : null;
            var problem = readError;
            VersionProfile? profile = null;
            if (problem is null && _profileCache.TryGetValue(dir, out var entry))
            {
                try { profile = ResolveLocalParent(root, dir, entry.Profile, resolved, unavailable); }
                catch (InvalidDataException ex) { problem = ex.Message; }
            }

            var item = previous ?? new GameInstance(Guid.NewGuid(), name, profile?.GameVersion ?? name, dir, "已发现实例",
                false, null, TimeSpan.Zero, profile?.Loaders ?? [], SummaryNote: DiscoveryNote);
            var discovered = previous is null || IsAutoDiscovered(item);
            if (discovered && !item.Discovered)
            {
                try
                {
                    if (!LauncherStore.Exists(Path.Combine(NexoPaths.SetupsDirectory, $"{item.Id:N}.json")))
                    {
                        var setup = VersionSetupService.ReadExistingSetup(dir, out var display);
                        if (previous is null && setup.Isolation == IsolationMode.FollowGlobal && item.HasModLoader &&
                            (sharedModpack ??= MinecraftFolders.IsSharedModpack(root)))
                            setup = setup with { Isolation = IsolationMode.Disabled };
                        if (previous is null)
                            item = item with
                            {
                                IsFavorite = display.Favorite, Category = display.Category,
                                SummaryNote = display.Note ?? DiscoveryNote, Icon = display.Icon,
                                LaunchCount = display.LaunchCount, ModpackVersion = display.PackVersion, Modpack = display.Modpack
                            };
                        if (setup != new VersionSetup()) await _setups.SaveAsync(item.Id, setup, ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    _diag.Record("WARN", "Instance", $"读取 {name} 设置失败：{ex.Message}");
                }
                item = item with { Discovered = true };
                changed = true;
            }
            if (profile is not null)
            {
                var loaders = profile.Loaders;
                if (!discovered && item.GameVersion == profile.GameVersion)
                {
                    // Some installers expose only their custom entry class with no loader coordinates.
                    // Keep the installed component until a recognized loader or vanilla entry point replaces it.
                    if (loaders.Length == 1 && !profile.HasVanillaEntryPoint && !item.Loaders.IsDefaultOrEmpty)
                        loaders = item.Loaders;
                    // In a combined install OptiFine can live only in mods, outside the merged manifest.
                    if (item.Loaders.FirstOrDefault(l => l.Type == LoaderType.OptiFine) is { } mod &&
                        loaders.Any(l => l.Type is LoaderType.Forge or LoaderType.LiteLoader) &&
                        !loaders.Any(l => l.Type == LoaderType.OptiFine)) loaders = loaders.Add(mod);
                    // Preserve the installed spelling/order of equivalent versions (HD_U/I6 vs HD_U_I6).
                    if (item.Loaders.Length == loaders.Length && loaders.All(l => item.Loaders.Any(old =>
                            old.Type == l.Type && old.Version.Replace('/', '_') == l.Version.Replace('/', '_'))))
                        loaders = item.Loaders;
                }
                if (item.GameVersion != profile.GameVersion || !item.Loaders.SequenceEqual(loaders))
                {
                    item = item with { GameVersion = profile.GameVersion, Loaders = loaders };
                    changed = true;
                }
                if (!item.HasVersionFile)
                {
                    item = item with { HasVersionFile = true };
                    changed = true;
                }
            }

            item = item with { ProfileError = problem, ReleasedAt = profile?.ReleasedAt ?? default, VersionKind = profile?.Kind };
            if (exists) items[index] = item;
            else items.Add(item);
        }

        foreach (var item in items)
            if (InRoot(item.Directory)) _installingVersions.Remove(item.Id);
        _installingVersions.UnionWith(installing);
        changed |= items.RemoveAll(item => !installing.Contains(item.Id) && Missing(item.Directory) && (IsAutoDiscovered(item)
            || item.HasVersionFile && !present.Contains(Path.TrimEndingDirectorySeparator(item.Directory)))) > 0;
        var classified = InstanceCatalog.Classify(items.Where(i => InRoot(i.Directory) && !installing.Contains(i.Id)))
            .ToDictionary(v => v.Id);
        for (var i = 0; i < items.Count; i++)
            if (classified.TryGetValue(items[i].Id, out var version)) items[i] = version;
        _instances = items;
        return changed;
    }
}
