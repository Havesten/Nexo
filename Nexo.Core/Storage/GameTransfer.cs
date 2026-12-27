using System.Diagnostics;
using Nexo.Core.Contracts.Common;

namespace Nexo.Core.Storage;

internal sealed record GameLocation(string Path, bool Java, int Versions);

internal static class GameTransfer
{
    private static readonly EnumerationOptions Search = new()
    {
        IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, BufferSize = 16384
    };
    private static readonly EnumerationOptions Copy = new() { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
    private static readonly HashSet<string> Folders = new(StringComparer.OrdinalIgnoreCase)
    {
        "versions", "assets", "libraries", "mods", "resourcepacks", "shaderpacks", "saves", "screenshots",
        "config", "defaultconfigs", "kubejs", "scripts", "schematics", "journeymap", "XaeroWaypoints", "XaeroWorldMap",
        "texturepacks", "resources", "datapacks", "patches", "local", "global_packs", "backups"
    };
    private static readonly HashSet<string> Files = new(StringComparer.OrdinalIgnoreCase)
    {
        "options.txt", "optionsof.txt", "optionsshaders.txt", "servers.dat", "hotbar.nbt"
    };
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        "launcher_accounts.json", "launcher_msa_credentials.bin", "launcher_profiles.json", "accounts.json",
        "game-accounts.json", "relay-session.json", "authlib-injector.json", "session.lock", "logs", "crash-reports",
        "launcher_profiles_microsoft_store.json", "launcher_settings.json", "launcher_msa_credentials",
        "usercache.json", "usernamecache.json", "launcher_log.txt", "realms_persistence.json", "authlib-injector.log",
        "accounts.dat", "accounts.json.bak", "hmcl.json", "hmcl-dev.json", "quickPlay", "webcache", "webcache2"
    };

    internal static Task<List<GameLocation>> ScanAsync(IEnumerable<string> roots, IProgress<OperationProgress>? progress,
        CancellationToken ct, IProgress<GameLocation>? found = null)
        => Task.Run(async () =>
        {
            // Collapse overlapping roots before starting workers. Only keep pending directories
            // in memory. Scans on independent disks can proceed in parallel.
            var start = new List<string>();
            foreach (var root in roots.Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p.Length))
            {
                ct.ThrowIfCancellationRequested();
                if (start.Any(parent => root.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent :
                        parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) continue;
                try { RequireRegularPath(root); start.Add(root); }
                catch (Exception ex) when (Inaccessible(ex)) { }
            }

            var results = new List<GameLocation>();
            var count = 0L;
            var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 2 };
            await Parallel.ForEachAsync(start, options, (path, token) =>
            {
                var folders = new Stack<DirectoryInfo>();
                folders.Push(new(path));
                var watch = Stopwatch.StartNew();
                while (folders.TryPop(out var dir))
                {
                    token.ThrowIfCancellationRequested();
                    var scanned = Interlocked.Increment(ref count);
                    if (scanned == 1 || watch.ElapsedMilliseconds > 200)
                    {
                        progress?.Report(new("搜索", scanned, null, dir.FullName));
                        watch.Restart();
                    }
                    try
                    {
                        if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (dir.Name.Equals("bin", StringComparison.OrdinalIgnoreCase))
                        {
                            var java = new FileInfo(Path.Combine(dir.FullName, "java.exe"));
                            if (java.Exists && (java.Attributes & FileAttributes.ReparsePoint) == 0) Add(new(java.FullName, true, 0));
                        }
                        var children = folders.Count;
                        var foundGame = false;
                        foreach (var child in dir.EnumerateDirectories("*", Search))
                        {
                            token.ThrowIfCancellationRequested();
                            if (child.Name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                                child.Name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                                child.Name.StartsWith(".nexo-", StringComparison.OrdinalIgnoreCase)) continue;
                            if (!foundGame && child.Name.Equals("versions", StringComparison.OrdinalIgnoreCase))
                            {
                                int versions = VersionCount(child, token);
                                if (versions > 0 || versions == 0 && dir.Name.Equals(".minecraft", StringComparison.OrdinalIgnoreCase))
                                {
                                    Add(new(dir.FullName, false, versions));
                                    foundGame = true;
                                    continue;
                                }
                            }
                            if (!foundGame || !Folders.Contains(child.Name)) folders.Push(child);
                        }
                        if (!foundGame || children == folders.Count) continue;
                        // Do not descend into game caches, but keep sibling installs and bundled Java.
                        var more = new List<DirectoryInfo>();
                        while (folders.Count > children)
                        {
                            var child = folders.Pop();
                            if (!Folders.Contains(child.Name)) more.Add(child);
                        }
                        foreach (var child in more) folders.Push(child);
                    }
                    catch (Exception ex) when (Inaccessible(ex)) { }
                }
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);
            return results.OrderBy(r => r.Java).ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();

            void Add(GameLocation item)
            {
                lock (results) results.Add(item);
                found?.Report(item);
            }
        }, ct);

    private static bool Inaccessible(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private static int VersionCount(DirectoryInfo versions, CancellationToken ct)
    {
        var count = 0;
        try
        {
            foreach (var folder in versions.EnumerateDirectories("*", Search))
            {
                ct.ThrowIfCancellationRequested();
                var profile = new FileInfo(Path.Combine(folder.FullName, folder.Name + ".json"));
                if (profile.Exists && (profile.Attributes & FileAttributes.ReparsePoint) == 0) ++count;
            }
        }
        catch (Exception ex) when (Inaccessible(ex)) { return -1; }
        return count;
    }

    internal static void RequireRegularPath(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.LinkTarget is not null || (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new IOException($"不能使用链接目录：{dir.Name}");
    }

    internal static string NewDestination(string source, string destination)
    {
        var from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var to = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        RequireRegularPath(from);
        RequireRegularPath(to);
        if (!Directory.Exists(from) || new DirectoryInfo(to).Parent is not { Exists: true })
            throw new DirectoryNotFoundException("请选择有效的源目录和目标目录。");
        if ((to + Path.DirectorySeparatorChar).StartsWith(from + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || File.Exists(to) || Directory.Exists(to)) throw new IOException("请选择源目录以外的新目录。");
        return to;
    }

    // Only a fresh, sibling staging directory is owned by this operation. Never merge or overwrite.
    internal static async Task<string> StageAsync(string source, string destination, Func<string, Task> prepare, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var target = NewDestination(source, destination);
        var parent = Path.GetDirectoryName(target)!;
        var stage = Path.Combine(parent, ".nexo-stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        bool moved = false;
        try
        {
            await prepare(stage).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            NewDestination(source, target);
            Directory.Move(stage, target);
            moved = true;
            return target;
        }
        finally
        {
            if (!moved && Directory.Exists(stage) && new DirectoryInfo(stage).LinkTarget is null)
                try { Directory.Delete(stage, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static async Task CopyFileAsync(FileInfo file, string target, CancellationToken ct)
    {
        if (file.LinkTarget is not null || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("不能复制链接文件。");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await using (var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                         131072, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
        {
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
            if (input.Length != output.Length) throw new IOException("复制不完整。");
        }
        File.SetLastWriteTimeUtc(target, file.LastWriteTimeUtc);
    }

    internal static async Task<int> CopyTreeAsync(string source, string output, CancellationToken ct,
        bool gameRoot = false, IProgress<OperationProgress>? progress = null)
    {
        RequireRegularPath(source);
        var stack = new Stack<(DirectoryInfo Folder, string Target, bool Root)>();
        stack.Push((new(source), output, gameRoot));
        int count = 0;
        var timer = Stopwatch.StartNew();
        while (stack.TryPop(out var part))
        {
            ct.ThrowIfCancellationRequested();
            if (part.Folder.LinkTarget is not null) throw new IOException("复制期间目录已变化。");
            Directory.CreateDirectory(part.Target);
            if ((File.GetAttributes(part.Target) & FileAttributes.ReparsePoint) != 0) throw new IOException("目标目录已变化。");
            foreach (var child in part.Folder.EnumerateFileSystemInfos("*", Copy))
            {
                ct.ThrowIfCancellationRequested();
                if (Skip.Contains(child.Name) || Content.ModpackExportRules.IsPrivateFile(child.Name) ||
                    child is DirectoryInfo && Content.ModpackExportRules.SkipFolder(child.Name, false) || child.Name.StartsWith(".nexo-stage-", StringComparison.OrdinalIgnoreCase) ||
                    child.Name.StartsWith(".nexo-install-", StringComparison.OrdinalIgnoreCase)) continue;
                var target = Path.Combine(part.Target, child.Name);
                if (child is DirectoryInfo dir)
                {
                    if (!part.Root || Folders.Contains(dir.Name)) stack.Push((dir, target, false));
                    continue;
                }
                if (part.Root && !Files.Contains(child.Name)) continue;
                await CopyFileAsync((FileInfo)child, target, ct).ConfigureAwait(false);
                if (++count == 1 || timer.ElapsedMilliseconds > 140)
                {
                    progress?.Report(new("复制", count, null, $"已复制 {count:N0} 个文件\n{child.Name}"));
                    timer.Restart();
                }
            }
        }
        return count;
    }

    internal static Task<string> MigrateAsync(string source, string target, IProgress<OperationProgress>? progress, CancellationToken ct,
        Func<string, Task>? beforeCommit = null)
        => Task.Run(() => StageAsync(source, target, async stage =>
        {
            var versions = new DirectoryInfo(Path.Combine(source, "versions"));
            if (!versions.Exists || versions.LinkTarget is not null) throw new IOException("找不到版本目录。");
            await CopyTreeAsync(source, stage, ct, true, progress).ConfigureAwait(false);
            if (!Directory.Exists(Path.Combine(stage, "versions"))) throw new IOException("游戏目录复制失败。");
            if (beforeCommit is not null) await beforeCommit(stage).ConfigureAwait(false);
        }, ct), ct);
}
