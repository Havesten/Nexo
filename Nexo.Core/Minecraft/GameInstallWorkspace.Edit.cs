using Nexo.Core.Contracts.Instances;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

internal sealed partial class GameInstallWorkspace
{
    private readonly record struct Stamp(long Length, DateTime Written)
    {
        internal static Stamp Read(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists) return new(-1, default);
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"无法替换链接文件 {file.Name}。");
            return new(file.Length, file.LastWriteTimeUtc);
        }
    }

    private (Stamp Manifest, Stamp Jar)? _originalCore;
    private bool _keepForRecovery;
    private readonly Dictionary<string, Stamp> _previousFiles = new(StringComparer.OrdinalIgnoreCase);
    private (Stamp, Stamp) CoreStamp() => (Stamp.Read(Path.Combine(TargetDirectory, VersionName + ".json")),
        Stamp.Read(Path.Combine(TargetDirectory, VersionName + ".jar")));

    // Only a recognised, installed companion can be retired. Record its stamp before
    // downloading so an intervening mod update cannot be moved into the backup.
    internal void ReplaceMod(string fileName, string gameDirectory, string? folder = null,
        long? expectedSize = null, DateTime? expectedWrite = null)
    {
        var path = Path.Combine(gameDirectory, "mods", folder is null ? "" : VersionProfile.RequireName(folder), VersionProfile.RequireName(fileName));
        var stamp = Stamp.Read(path);
        if (expectedSize.HasValue && expectedSize != stamp.Length || expectedWrite.HasValue && expectedWrite != stamp.Written)
            throw new IOException("模组在检查期间发生变化，请刷新后重试。");
        _previousFiles[path] = stamp;
    }

    private bool _contentOnly;

    internal void ExpectContent(GameInstance current, string relative, long size, DateTime written)
    {
        if (Path.IsPathRooted(relative) || relative.Split('/', '\\').Any(x => x is "" or "." or ".." || x.Contains(':')))
            throw new InvalidDataException("内容路径无效。");
        var path = Path.GetFullPath(Path.Combine(current.GameDirectory, relative));
        GameTransfer.RequireRegularPath(Path.GetDirectoryName(path)!);
        if (Directory.Exists(path) || new FileInfo(path).LinkTarget != null || Stamp.Read(path) != new Stamp(size, written))
            throw new IOException($"文件已变化：{relative}");
        _contentOnly = true;
        _previousFiles[path] = new(size, written);
    }

    // Pack edits use the same staged replacement and reversal journal as component edits.
    internal void ExpectPackFile(string relative, long size, DateTime written)
    {
        if (Instance.SharedDirectory is not null || Path.IsPathRooted(relative) ||
            relative.Split('/', '\\').Any(x => x is "" or "." or ".." || x.Contains(':')))
            throw new InvalidDataException("无效的整合包路径。");
        var path = Path.GetFullPath(Path.Combine(TargetDirectory, relative));
        GameTransfer.RequireRegularPath(Path.GetDirectoryName(path)!);
        if (Directory.Exists(path) || new FileInfo(path).LinkTarget is not null || Stamp.Read(path) != new Stamp(size, written))
            throw new IOException($"文件在预览后已变化：{relative}");
        _previousFiles[path] = new(size, written);
    }

    private static void EnsureDestination(string root, string path)
    {
        var parent = new DirectoryInfo(Path.GetDirectoryName(path)!);
        GameTransfer.RequireRegularPath(parent.FullName);
        var ancestor = parent;
        while (ancestor is not null && !ancestor.Exists) ancestor = ancestor.Parent;
        if (!LauncherCleanup.SafePath(ancestor, root))
            throw new IOException($"文件所在目录无效或已链接到其他位置：{Path.GetFileName(path)}。");
        parent.Create();
        if (!LauncherCleanup.SafePath(parent, root)) throw new IOException("目标文件夹已变更。");
        _ = Stamp.Read(path);
    }

    public async Task CommitEditAsync(GameInstance current, Func<Task> updateMetadata, CancellationToken ct)
    {
        if (_originalCore is null || !string.Equals(Path.TrimEndingDirectorySeparator(current.Directory),
            TargetDirectory, StringComparison.OrdinalIgnoreCase) || _originalCore != CoreStamp())
            throw new IOException("准备期间版本文件已变更，请刷新后重试。");
        var backup = Path.Combine(TargetDirectory, "NexoInstallBackups");
        var previous = Path.Combine(_workingDirectory, "previous");
        Directory.CreateDirectory(previous);
        var changes = new Stack<(string Path, string? Original)>();
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string ReserveBackup(string relative)
        {
            var path = Path.Combine(backup, relative);
            EnsureDestination(TargetDirectory, path);
            if (File.Exists(path))
            {
                var temp = Path.Combine(previous, Guid.NewGuid().ToString("N"));
                File.Move(path, temp);
                changes.Push((path, temp));
            }
            return path;
        }

        try
        {
            var files = Directory.EnumerateFiles(Instance.Directory, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
            }).OrderBy(x => x.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(Instance.Directory, file);
                var isMod = relative.StartsWith("mods" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                var inGameDir = _contentOnly || isMod || relative.StartsWith("labymod-neo" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                var target = Path.Combine(inGameDir ? current.GameDirectory : TargetDirectory, relative);
                if (_contentOnly && !_previousFiles.ContainsKey(target))
                    throw new InvalidDataException("发现未登记的内容文件。");
                EnsureDestination(inGameDir ? current.GameDirectory : TargetDirectory, target);
                if (_previousFiles.TryGetValue(target, out var expected) && expected != Stamp.Read(target))
                    throw new IOException("文件在安装期间发生变化，请刷新后重试。");
                string? original = null;
                if (File.Exists(target))
                {
                    if (isMod && !_previousFiles.ContainsKey(target))
                        throw new IOException($"已有同名模组 {Path.GetFileName(target)}，请先检查该文件。");
                    original = ReserveBackup(relative);
                    File.Replace(file, target, original);
                }
                else File.Move(file, target);
                changes.Push((target, original));
                replaced.Add(target);
            }
            foreach (var (mod, expected) in _previousFiles)
            {
                if (replaced.Contains(mod) || expected.Length < 0) continue;
                ct.ThrowIfCancellationRequested();
                EnsureDestination(current.GameDirectory, mod);
                if (expected != Stamp.Read(mod)) throw new IOException("文件在安装期间发生变化，请刷新后重试。");
                var original = ReserveBackup(Path.GetRelativePath(current.GameDirectory, mod));
                File.Move(mod, original);
                changes.Push((mod, original));
            }
            ct.ThrowIfCancellationRequested();
            await updateMetadata().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            List<Exception>? failures = null;
            var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (changes.TryPop(out var item))
            {
                if (protectedPaths.Contains(item.Path)) continue;
                try
                {
                    if (item.Original is null) File.Delete(item.Path);
                    else File.Move(item.Original, item.Path, overwrite: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (item.Original is not null) protectedPaths.Add(item.Original);
                    (failures ??= [error]).Add(e);
                }
            }
            if (failures is null) throw;
            _keepForRecovery = true;
            throw new IOException($"回退未完成，请保留 {backup} 及 {previous} 中的备份。", new AggregateException(failures));
        }
    }
}
