using Nexo.Core.Contracts.Settings;

namespace Nexo.Core.Storage;

public sealed class CleanupPlan
{
    internal sealed record Entry(string Path, string Root, long Length, DateTime WriteTime);
    private readonly List<Entry> _entries = [];
    public int Count => _entries.Count;
    public long Bytes { get; private set; }

    internal void Include(FileInfo file, string root)
    {
        var entry = new Entry(file.FullName, root, file.Length, file.LastWriteTimeUtc);
        _entries.Add(entry);
        Bytes += entry.Length;
    }

    public Task<int> ExecuteAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        var deleted = 0;
        foreach (var item in _entries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var file = new FileInfo(item.Path);
                if (!file.Exists || file.Length != item.Length || file.LastWriteTimeUtc != item.WriteTime ||
                    file.Attributes.HasFlag(FileAttributes.ReparsePoint) || !LauncherCleanup.SafePath(file.Directory, item.Root))
                    continue;
                File.Delete(file.FullName);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return deleted;
    }, ct);
}

public static class LauncherCleanup
{
    private static readonly EnumerationOptions Local = new()
    {
        IgnoreInaccessible = true, RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint
    };

    internal static bool SafePath(DirectoryInfo? current, string root)
    {
        while (current is not null)
        {
            if (!current.Exists || current.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            if (string.Equals(current.FullName, root, StringComparison.OrdinalIgnoreCase)) return true;
            current = current.Parent;
        }
        return false;
    }

    public static Task<CleanupPlan> InspectCacheAsync(DownloadSettings? games, CancellationToken ct = default) => Task.Run(() =>
    {
        var plan = new CleanupPlan();
        var roots = (games?.AlternateMinecraftDirectories ?? []).Prepend(games?.DefaultMinecraftDirectory ?? "")
            .Where(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p))
            .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cache = new DirectoryInfo(NexoPaths.CacheDirectory);
        Walk(cache);
        return plan;

        void Walk(DirectoryInfo directory)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
                // A portable installation can sit inside the cache tree, even if it is not currently registered.
                if (roots.Contains(directory.FullName)
                    || Directory.Exists(Path.Combine(directory.FullName, "versions"))
                    || Directory.Exists(Path.Combine(directory.FullName, "saves"))
                    || File.Exists(Path.Combine(directory.FullName, "level.dat"))
                    || File.Exists(Path.Combine(directory.FullName, directory.Name + ".json"))) return;
                foreach (var file in directory.EnumerateFiles("*", Local))
                {
                    ct.ThrowIfCancellationRequested();
                    try { plan.Include(file, cache.FullName); }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
                }
                foreach (var child in directory.EnumerateDirectories("*", Local)) Walk(child);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        }
    }, ct);
}
