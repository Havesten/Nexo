using System.Collections.Immutable;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;
using Nexo.Core.Contracts.Settings;

namespace Nexo.Core.Download;

public sealed partial class DownloadCenterService
{
    private static bool IsRegisteredRoot(DownloadSettings directories, string root) =>
        MinecraftFolders.Comparer.Equals(directories.DefaultMinecraftDirectory, root) ||
        (directories.AlternateMinecraftDirectories ?? []).Contains(root, MinecraftFolders.Comparer);

    private static void CheckRegisteredRoot(DownloadRequest request, DownloadSettings directories)
    {
        if (request.RequiresRegisteredRoot && request.MinecraftRoot is { } root && !IsRegisteredRoot(directories, root))
            throw new InvalidOperationException("原游戏下载目录已移除，请重新选择目录后安装。");
    }

    // A queued file belongs to this game, even if the user switches the launcher's
    // selected version or its active .minecraft directory before the transfer ends.
    private async Task<GameInstance> CheckDownloadTargetAsync(Guid id, GameInstance? expected, string? world,
        CancellationToken ct)
    {
        var current = await _instances.GetDownloadTargetAsync(id, ct).ConfigureAwait(false);
        var same = MinecraftFolders.Comparer;
        if (!Directory.Exists(current.Directory) || expected is not null &&
            (!same.Equals(expected.Directory, current.Directory) || !same.Equals(expected.GameDirectory, current.GameDirectory) ||
             !same.Equals(expected.GameVersion, current.GameVersion) || !expected.Loaders.SequenceEqual(current.Loaders)))
            throw new InvalidOperationException("目标版本或隔离设置已变更，请重新选择安装位置。");

        if (world is not null)
        {
            var directory = new DirectoryInfo(world);
            var saves = Path.Combine(current.GameDirectory, "saves");
            if (!same.Equals(directory.Parent?.FullName, saves) || !LauncherCleanup.SafePath(directory, current.GameDirectory)
                || new FileInfo(Path.Combine(world, "level.dat")) is not { Exists: true, LinkTarget: null })
                throw new InvalidOperationException("目标存档已移动或删除，请重新选择世界。");
        }
        return current;
    }

    private static string ResourceDirectory(GameInstance game, string type, string? world) => type.ToLowerInvariant() switch
    {
        "shader" => Path.Combine(game.GameDirectory, "shaderpacks"),
        "resourcepack" => Path.Combine(game.GameDirectory, "resourcepacks"),
        "datapack" => Path.Combine(world ?? throw new InvalidOperationException("请先选择一个世界存档。"), "datapacks"),
        "world" => Path.Combine(game.GameDirectory, "saves"),
        _ => Path.Combine(game.GameDirectory, "mods")
    };

    // Resolve all targets and reserve all filenames before publishing the first task.
    // Only setup is shared. Each transfer still has its own progress, cancellation and retry.
    public async Task<ImmutableArray<Guid>> EnqueueResourcesAsync(
        ImmutableArray<(ResourceSearchItem Item, GameInstance Target)> entries, CancellationToken ct, string? world = null)
    {
        ct.ThrowIfCancellationRequested();
        if (entries.IsDefaultOrEmpty) return [];
        var settings = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        var targets = new Dictionary<GameInstance, GameInstance>();
        var batch = new List<(DownloadRequest Request, GameInstallWorkspace.PathLease? Lease)>(entries.Length);
        try
        {
            foreach (var (item, selected) in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (item.Loader is not ("mod" or "resourcepack" or "shader" or "datapack" or "world") ||
                    (item.Loader == "datapack") != (world is not null) ||
                    string.IsNullOrWhiteSpace(item.SelectedFileName) ||
                    !Uri.TryCreate(item.DownloadUrl, UriKind.Absolute, out var url) || url is not { Scheme: "https", UserInfo.Length: 0 })
                    throw new InvalidDataException("请重新选择要安装的资源文件。");
                if (!targets.TryGetValue(selected, out var target))
                {
                    target = await CheckDownloadTargetAsync(selected.Id, selected, world, ct).ConfigureAwait(false);
                    if (item.Loader == "mod") Content.InstanceContentService.RequireNoModTrial(target);
                    targets.Add(selected, target);
                }
                if (!item.Files.IsDefaultOrEmpty && item.Files is [var file] && (item.SelectedFileId != file.Id ||
                    !ResourceDownloadPolicy.MatchesType(item.Loader, file) ||
                    item.Loader is "mod" or "datapack" && !file.SupportsMinecraftVersion(target.GameVersion) ||
                    !ResourceDownloadPolicy.MatchesLoader(target, file, item)))
                    throw new InvalidOperationException($"「{item.DisplayTitle}」与目标版本不兼容。");

                var root = target.MinecraftRoot("");
                var request = new DownloadRequest(item, target.Id, world)
                {
                    Target = target, MinecraftRoot = root, RequiresRegisteredRoot = root.Length > 0
                };
                CheckRegisteredRoot(request, settings);
                var directory = ResourceDirectory(target, item.Loader, world);
                CheckResourceDirectory(target, directory);
                if (item.Loader == "world")
                {
                    batch.Add((request, null));
                    continue;
                }
                var name = ResourceDownloadPolicy.FormatName(item, item.SelectedFileName, settings.FileNameFormat);
                if (name.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("请使用整合包安装入口。");
                var path = Path.Combine(directory, name);
                if (item.RequireNewFile && File.Exists(path)) throw new IOException($"已存在 {name}，请先检查。");
                request = request with { ResourcePath = path, OriginalFile = TargetStamp(path) };
                batch.Add((request, GameInstallWorkspace.ReservePath(path, target)));
            }
            ct.ThrowIfCancellationRequested();
            return await ScheduleAsync(batch, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var pair in batch) pair.Lease?.Dispose();
        }
    }

    private static void CheckResourceDirectory(GameInstance game, string directory)
    {
        var folder = new DirectoryInfo(directory);
        if (folder.LinkTarget is not null || !LauncherCleanup.SafePath(folder.Exists ? folder : folder.Parent,
            Path.TrimEndingDirectorySeparator(game.GameDirectory)))
            throw new IOException("资源目录不存在或指向其他位置，请检查版本文件夹。");
    }

    private static (long Length, DateTime WriteTime)? TargetStamp(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null || Directory.Exists(path))
            throw new IOException("资源安装位置已被文件夹或链接占用，请检查目标文件。");
        return file.Exists ? (file.Length, file.LastWriteTimeUtc) : null;
    }
}
