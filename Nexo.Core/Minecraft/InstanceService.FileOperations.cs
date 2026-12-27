using System.Text.Json;
using System.Text.Json.Nodes;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

public sealed partial class InstanceService
{
    private readonly Dictionary<Guid, int> _instanceUsers = [];
    private readonly HashSet<Guid> _transferringIds = [];

    private sealed class InstanceUse(Dictionary<Guid, int> users, Guid id) : IDisposable
    {
        public void Dispose()
        {
            lock (users)
            {
                if (--users[id] == 0) users.Remove(id);
            }
        }
    }

    // Register before GetAsync. Rename and delete hold the index lock through their last filesystem change.
    private IDisposable OpenInstance(Guid id)
    {
        lock (_instanceUsers)
        {
            if (_transferringIds.Contains(id)) throw new IOException("版本正在维护，请稍后重试。");
            _instanceUsers[id] = _instanceUsers.GetValueOrDefault(id) + 1;
        }
        return new InstanceUse(_instanceUsers, id);
    }

    IDisposable IInstanceService.UseForDownload(Guid id) => OpenInstance(id);

    Task<GameInstance> IInstanceService.GetDownloadTargetAsync(Guid id, CancellationToken ct) =>
        ReadCurrentInstanceAsync(id, forLaunch: false, ct);

    private sealed class Maintenance(InstanceService owner, Guid[] ids, IDisposable ownership) : IDisposable
    {
        private int _closed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            lock (owner._instanceUsers) owner._transferringIds.ExceptWith(ids);
            ownership.Dispose();
        }
    }

    async Task<IDisposable> IInstanceService.BeginMaintenanceAsync(GameInstance game, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            var original = _instances!.FirstOrDefault(i => i.Id == game.Id) ?? throw new IOException("版本已移除。");
            var current = await HydrateAsync(original, await _globalSettings.GetAsync(ct).ConfigureAwait(false), ct, countFiles: false).ConfigureAwait(false);
            if (current.Directory != game.Directory || current.GameDirectory != game.GameDirectory ||
                current.GameVersion != game.GameVersion || !current.Loaders.SequenceEqual(game.Loaders))
                throw new IOException("版本信息已变更，请刷新。");
            EnsureInstallationAvailable(current);
            _ = VersionDirectory(current);
            // A shared instance can also be in use under another version name.
            Guid[] ids = current.SharedDirectory == null ? [current.Id] :
                [.. _instances!.Where(i => MinecraftFolders.Comparer.Equals(i.MinecraftRoot(""), current.MinecraftRoot(""))).Select(i => i.Id)];
            lock (_instanceUsers)
            {
                foreach (var id in ids) RequireIdle(id);
                var ownership = GamePathGuard.ForContent(current);
                _transferringIds.UnionWith(ids);
                return new Maintenance(this, ids, ownership);
            }
        }
        finally { _lock.Release(); }
    }

    private void RequireIdle(Guid id)
    {
        lock (_instanceUsers)
            if (_transferringIds.Contains(id) || _instanceUsers.ContainsKey(id) || _running.Values.Any(game => game.Info.InstanceId == id))
                throw new IOException("此版本正在使用中，请先关闭游戏或等待操作完成。");
    }

    private static DirectoryInfo VersionDirectory(GameInstance instance)
    {
        var folder = new DirectoryInfo(instance.Directory);
        if (folder.Parent is not { Parent: { } root } versions ||
            !versions.Name.Equals("versions", StringComparison.OrdinalIgnoreCase) ||
            folder.Name.StartsWith(".nexo-", StringComparison.OrdinalIgnoreCase) ||
            !LauncherCleanup.SafePath(folder, root.FullName))
            throw new IOException("只能操作游戏目录中实际存在且未链接到其他位置的版本文件夹。");
        return folder;
    }

    private static JsonObject? ReadManifest(FileInfo file)
    {
        if (!file.Exists) return null;
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > 32L * 1024 * 1024)
            throw new InvalidDataException($"无法安全读取版本文件 {file.Name}。");
        using var stream = file.OpenRead();
        return JsonNode.Parse(stream, documentOptions: new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })
            as JsonObject ?? throw new InvalidDataException($"版本配置 {file.Name} 无效。");
    }

    private static bool RefersTo(JsonObject profile, string key, string name) =>
        profile[key] is JsonValue field && field.TryGetValue<string>(out var value) &&
        string.Equals(value, name, StringComparison.OrdinalIgnoreCase);

    private IEnumerable<(FileInfo File, JsonObject Content)> Dependents(DirectoryInfo folder, CancellationToken ct)
    {
        foreach (var sibling in folder.Parent!.EnumerateDirectories())
        {
            ct.ThrowIfCancellationRequested();
            if (sibling.Name.Equals(folder.Name, StringComparison.OrdinalIgnoreCase) ||
                sibling.Name.StartsWith(".nexo-", StringComparison.OrdinalIgnoreCase) ||
                sibling.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            var file = new FileInfo(Path.Combine(sibling.FullName, sibling.Name + ".json"));
            if (!file.Exists) continue;
            if (_profileCache.TryGetValue(sibling.FullName, out var cached)
                && cached.Timestamp == file.LastWriteTimeUtc && cached.Length == file.Length
                && !string.Equals(cached.Profile.InheritsFrom, folder.Name, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(cached.Profile.Jar, folder.Name, StringComparison.OrdinalIgnoreCase)) continue;
            JsonObject? content;
            try { content = ReadManifest(file); }
            catch (JsonException) { continue; }
            if (content is not null && (RefersTo(content, "inheritsFrom", folder.Name) || RefersTo(content, "jar", folder.Name)))
                yield return (file, content);
        }
    }

    public async Task RenameAsync(Guid id, string name, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = VersionProfile.RequireName(name.Trim());
        if (name.StartsWith(".nexo-", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("此名称由安装器保留。");
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            var index = _instances!.FindIndex(x => x.Id == id);
            if (index == -1) throw new KeyNotFoundException("找不到这个版本。");
            var original = _instances[index];
            RequireIdle(id);
            InstanceContentService.RequireNoModTrial(original);
            var source = VersionDirectory(original);
            var destination = Path.Combine(source.Parent!.FullName, name);
            LaunchCompatibility.ValidatePath(destination);
            var samePath = destination.Equals(source.FullName, StringComparison.OrdinalIgnoreCase);
            using var sourceLease = GameInstallWorkspace.ReservePath(source.FullName);
            using var targetLease = samePath ? null : GameInstallWorkspace.ReservePath(destination);
            if (!samePath && (File.Exists(destination) || Directory.Exists(destination) ||
                _instances.Any(x => x.Directory.Equals(destination, StringComparison.OrdinalIgnoreCase))))
                throw new IOException($"已存在同名版本「{name}」。");

            var next = original with { Name = name, Directory = destination };
            async Task SaveIndex()
            {
                _instances[index] = next;
                try { await SaveUnlockedAsync(ct).ConfigureAwait(false); }
                catch { _instances[index] = original; throw; }
            }
            if (source.Name == name) { await SaveIndex().ConfigureAwait(false); return; }
            await Task.Run(async () =>
            {
                var profile = ReadManifest(new FileInfo(Path.Combine(source.FullName, source.Name + ".json")));
                if (profile is not null)
                {
                    profile["id"] = name;
                    profile["clientVersion"] ??= original.GameVersion;
                    if (RefersTo(profile, "jar", source.Name)) profile["jar"] = name;
                }
                using var change = new VersionMove(source.Parent.FullName);
                foreach (var (file, child) in Dependents(source, ct))
                {
                    var dependent = _instances.FirstOrDefault(item => item.Directory.Equals(file.DirectoryName, StringComparison.OrdinalIgnoreCase));
                    if (dependent is not null) RequireIdle(dependent.Id);
                    change.Reserve(file.DirectoryName!);
                    if (RefersTo(child, "inheritsFrom", source.Name)) child["inheritsFrom"] = name;
                    if (RefersTo(child, "jar", source.Name)) child["jar"] = name;
                    child["clientVersion"] ??= original.GameVersion;
                    change.Rewrite(file.FullName, file.FullName, child);
                }
                ct.ThrowIfCancellationRequested();
                var temp = change.StageFolder(source.FullName);
                if (profile is not null)
                    change.Rewrite(Path.Combine(temp, source.Name + ".json"), Path.Combine(temp, name + ".json"), profile);
                change.RenameEntry(temp, source.Name + ".jar", name + ".jar", false);
                change.RenameEntry(temp, source.Name + "-natives", name + "-natives", true);
                change.Publish(temp, destination);
                await SaveIndex().ConfigureAwait(false);
                change.Commit();
                _profileCache.Remove(source.FullName);
            }, ct).ConfigureAwait(false);
        }
        finally { _lock.Release(); }
    }

    public async Task DeleteAsync(Guid id, bool deleteFiles, CancellationToken ct = default)
    {
        if (!deleteFiles)
        {
            // Scans would immediately rediscover a removed entry. Hiding preserves its identity and setup.
            await SetCategoryAsync(id, InstanceCategory.Hidden, ct).ConfigureAwait(false);
            return;
        }
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            var index = _instances!.FindIndex(x => x.Id == id);
            if (index < 0) return;
            var original = _instances[index];
            RequireIdle(id);
            InstanceContentService.RequireNoModTrial(original);
            using var lease = GameInstallWorkspace.ReservePath(original.Directory);
            var folder = Directory.Exists(original.Directory) ? VersionDirectory(original) : null;
            if (folder is not null)
            {
                var child = await Task.Run(() => Dependents(folder, ct).FirstOrDefault().File, ct).ConfigureAwait(false);
                if (child is not null) throw new IOException($"「{child.Directory!.Name}」还依赖此版本，无法移除。");
            }
            _instances.RemoveAt(index);
            var saved = false;
            try
            {
                await SaveUnlockedAsync(ct).ConfigureAwait(false);
                saved = true;
                if (folder is not null)
                    await InstanceContentService.RecycleLocalItemAsync(folder.FullName, ct).ConfigureAwait(false);
                _profileCache.Remove(original.Directory);
            }
            catch
            {
                _instances.Insert(index, original);
                if (saved) await SaveUnlockedAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally { _lock.Release(); }
    }

    public async Task RecycleMinecraftDirectoryAsync(string path, CancellationToken ct = default)
    {
        path = NexoPaths.NormalizeMinecraftRoot(path);
        using var lease = GameInstallWorkspace.ReserveRootRemoval(path);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            var settings = await _globalSettings.GetAsync(ct).ConfigureAwait(false);
            var affected = _instances!.Where(i => MinecraftFolders.Comparer.Equals(i.MinecraftRoot(""), path)).ToArray();
            foreach (var item in affected) RequireIdle(item.Id);
            await Task.Run(() => MinecraftFolders.CheckRemoval(path, settings.Download), ct).ConfigureAwait(false);
            var previous = _instances;
            _instances = previous!.ExceptBy(affected.Select(x => x.Id), x => x.Id).ToList();
            var saved = false;
            try
            {
                await SaveUnlockedAsync(ct).ConfigureAwait(false);
                saved = true;
                await InstanceContentService.RecycleLocalItemAsync(path, ct).ConfigureAwait(false);
                foreach (var item in affected)
                {
                    _profileCache.Remove(item.Directory);
                    _brokenProfiles.Remove(item.Directory);
                    _installingVersions.Remove(item.Id);
                }
                _scannedRoots.Remove(path);
            }
            catch
            {
                _instances = previous;
                if (saved) await SaveUnlockedAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally { _lock.Release(); }
    }

    // Stage on the same volume. A stack of inverse moves handles case-only renames, conflicts and index failures.
    private sealed class VersionMove(string versions) : IDisposable
    {
        private readonly string _root = Directory.CreateDirectory(Path.Combine(versions, ".nexo-rename-" + Guid.NewGuid().ToString("N"))).FullName;
        private readonly Stack<Action> _undo = new();
        private readonly List<string> _temporaryFiles = [];
        private readonly List<IDisposable> _leases = [];
        private string Unique() => Path.Combine(_root, Guid.NewGuid().ToString("N"));
        public void Reserve(string path) => _leases.Add(GameInstallWorkspace.ReservePath(path));
        public void Commit() => _undo.Clear();

        public string StageFolder(string path)
        {
            var temp = Unique();
            Publish(path, temp);
            return temp;
        }

        public void Publish(string from, string to)
        {
            Directory.Move(from, to);
            _undo.Push(() => Directory.Move(to, from));
        }

        private void MoveFile(string from, string to)
        {
            File.Move(from, to);
            _undo.Push(() => File.Move(to, from));
        }

        public void RenameEntry(string directory, string previous, string next, bool folder)
        {
            var from = Path.Combine(directory, previous);
            var to = Path.Combine(directory, next);
            FileSystemInfo item = folder ? new DirectoryInfo(from) : new FileInfo(from);
            if (!item.Exists) return;
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("无法重命名链接文件。");
            var temp = Unique();
            if (folder) { Publish(from, temp); Publish(temp, to); }
            else { MoveFile(from, temp); MoveFile(temp, to); }
        }

        public void Rewrite(string from, string to, JsonObject profile)
        {
            var backup = Unique();
            var updated = Unique();
            _temporaryFiles.Add(backup);
            _temporaryFiles.Add(updated);
            using (var stream = new FileStream(updated, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, profile, JsonOptions);
            MoveFile(from, backup);
            MoveFile(updated, to);
        }

        public void Dispose()
        {
            try
            {
                while (_undo.TryPop(out var revert)) revert();
                foreach (var file in _temporaryFiles)
                    try { File.Delete(file); } catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
                try { Directory.Delete(_root); } catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
            }
            finally { foreach (var lease in _leases) lease.Dispose(); }
        }
    }
}
