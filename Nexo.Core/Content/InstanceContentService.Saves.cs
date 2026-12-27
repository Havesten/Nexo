using System.IO.Compression;
using Microsoft.VisualBasic.FileIO;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private static IEnumerable<FileInfo> WorldFiles(string folder, bool ignoreInaccessible = false) =>
        new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = ignoreInaccessible,
            AttributesToSkip = FileAttributes.ReparsePoint
        });

    private static void PrepareRestoredWorld(string folder)
    {
        var primary = Path.Combine(folder, "level.dat");
        var fallback = Path.Combine(folder, "level.dat_old");
        if (File.Exists(primary))
        {
            try { _ = ReadSaveDetails(folder, primary); return; }
            catch (Exception ex) when (ex is not OutOfMemoryException && File.Exists(fallback)) { }
        }
        if (!File.Exists(fallback)) throw new InvalidDataException("缺少有效的 level.dat 或 level.dat_old。");
        _ = ReadSaveDetails(folder, fallback);
        if (File.Exists(primary)) File.Move(primary, primary + ".damaged-" + Guid.NewGuid().ToString("N"));
        File.Copy(fallback, primary);
    }

    internal async Task VerifyBackupAsync(Guid id, string path, CancellationToken ct)
    {
        var game = await RequireInstanceAsync(id, ct).ConfigureAwait(false);
        await VerifyWorldArchiveAsync(CheckBackupPath(game, path), ct).ConfigureAwait(false);
    }

    private static async Task VerifyWorldArchiveAsync(string path, CancellationToken ct)
    {
        var stage = Directory.CreateTempSubdirectory("nexo-verify-").FullName;
        try
        {
            await ExtractWorldArchiveSafelyAsync(path, stage, ct, verifyOnly: true).ConfigureAwait(false);
            var folder = FindImportedSaveRoot(stage);
            if (folder == null || folder == stage) throw new InvalidDataException("备份需要包含一个存档目录。");
            PrepareRestoredWorld(folder);
        }
        finally { Directory.Delete(stage, true); }
    }

    private static string WorldFolder(GameInstance game) =>
        DirectChild(game.GameDirectory, Path.Combine(game.GameDirectory, "saves"), "存档目录无效。");

    private static string BackupFolder(GameInstance game) =>
        DirectChild(game.GameDirectory, Path.Combine(game.GameDirectory, "backups"), "备份目录无效。");

    private static string CheckBackupPath(GameInstance game, string path)
    {
        var full = DirectChild(BackupFolder(game), path, "备份文件路径无效。");
        if (!full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            throw new InvalidDataException("未找到指定的存档备份。");
        return full;
    }

    private static async Task CopyWorldFileAsync(FileInfo file, Stream destination, CancellationToken ct)
    {
        await using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await input.CopyToAsync(destination, ct).ConfigureAwait(false);
        if (input.Position != file.Length) throw new IOException($"「{file.Name}」已更改，请退出世界后重试。");
    }

    // Update mode buffers rewritten entries in memory. Stream larger changes directly to a new archive.
    private const long MaxZipUpdateBytes = 64L * 1024 * 1024;

    private static async Task WriteWorldArchiveAsync(string world, string outputZipPath, bool overwrite, CancellationToken ct,
        WorldSource[]? files = null, string? prior = null, IProgress<string>? progress = null)
    {
        var output = Path.GetFullPath(outputZipPath);
        if (!output.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            || output.StartsWith(Path.TrimEndingDirectorySeparator(world) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请将 ZIP 保存到存档目录以外的位置。");
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var tmp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await Task.Run(async () =>
            {
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(world));
                var retained = new HashSet<string>(StringComparer.Ordinal);
                long totalBytes = files?.Sum(f => f.File.Length) ?? 0;
                if (prior != null)
                {
                    await using var input = File.OpenRead(prior);
                    using var previous = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
                    foreach (var source in files!)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (previous.GetEntry(source.EntryName)?.Comment == source.Stamp) retained.Add(source.EntryName);
                    }
                    var changedBytes = files!.Where(f => !retained.Contains(f.EntryName)).Sum(f => f.File.Length);
                    if (retained.Count > 0 && changedBytes <= MaxZipUpdateBytes)
                    {
                        totalBytes = changedBytes;
                        input.Position = 0;
                        await using var copy = File.Create(tmp);
                        await input.CopyToAsync(copy, ct).ConfigureAwait(false);
                    }
                    else retained.Clear();
                }
                using var zip = ZipFile.Open(tmp, retained.Count == 0 ? ZipArchiveMode.Create : ZipArchiveMode.Update);
                if (retained.Count > 0)
                {
                    foreach (var old in zip.Entries.ToArray())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!retained.Contains(old.FullName)) old.Delete();
                    }
                }
                int done = 0;
                long processed = 0;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                long last = -200;
                var sources = files ?? WorldFiles(world).Select(file => new WorldSource(file,
                    name + "/" + Path.GetRelativePath(world, file.FullName).Replace('\\', '/'), ""));
                foreach (var (file, entryName, stamp) in sources)
                {
                    ct.ThrowIfCancellationRequested();
                    if (FileNames.Equals(entryName, name + "/session.lock")) continue;
                    done++;
                    if (files != null && progress != null && (clock.ElapsedMilliseconds - last >= 200 || done == files.Length))
                    {
                        last = clock.ElapsedMilliseconds;
                        var rate = processed / Math.Max(0.001, clock.Elapsed.TotalSeconds);
                        var seconds = rate <= 0 ? double.PositiveInfinity : (totalBytes - processed) / rate;
                        var estimate = seconds < 8640000 ? $" · {rate / 1048576d:0.0} MB/s · 预计剩余 {TimeSpan.FromSeconds(Math.Ceiling(seconds)):g}" : "";
                        progress.Report($"备份 {name}  {done}/{files.Length}{estimate}");
                    }
                    if (retained.Contains(entryName)) continue;
                    var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
                    entry.Comment = stamp;
                    if (file.LastWriteTime.Year is >= 1980 and <= 2107) entry.LastWriteTime = file.LastWriteTime;
                    await using var stream = entry.Open();
                    await CopyWorldFileAsync(file, stream, ct).ConfigureAwait(false);
                    processed += file.Length;
                    if (files != null && File.GetLastWriteTimeUtc(file.FullName) != file.LastWriteTimeUtc)
                        throw new IOException($"{entryName} 在备份时已修改");
                }
            }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(tmp, output, overwrite);
        }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
    }

    public async Task<string> ImportSaveFolderAsync(Guid instanceId, string folder, CancellationToken ct = default)
    {
        var game = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var world = new DirectoryInfo(source);
        if (!world.Exists || world.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("请选择有效的世界存档文件夹。");
        var name = VersionProfile.RequireName(world.Name);
        var root = WorldFolder(game);
        var target = DirectChild(root, Path.Combine(root, name), "存档名称无效。");
        if (Directory.Exists(target) || File.Exists(target))
            throw new IOException($"存档「{name}」已存在，未覆盖原存档。");
        if (target.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("无法将存档复制到自身目录中。");
        var tmp = Path.Combine(root, ".nexo-import-" + Guid.NewGuid().ToString("N"));
        try
        {
            await Task.Run(async () =>
            {
                Directory.CreateDirectory(tmp);
                foreach (var file in WorldFiles(source))
                {
                    ct.ThrowIfCancellationRequested();
                    var relative = Path.GetRelativePath(source, file.FullName);
                    if (relative.Equals("session.lock", StringComparison.OrdinalIgnoreCase)) continue;
                    var dest = Path.Combine(tmp, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    await using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
                    await CopyWorldFileAsync(file, output, ct).ConfigureAwait(false);
                }
                PrepareRestoredWorld(tmp);
            }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Directory.Move(tmp, target);
            return target;
        }
        finally { try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch (IOException) { } }
    }

    internal static Task RecycleLocalItemAsync(string path, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        if (File.Exists(path))
            FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
        else if (Directory.Exists(path))
            FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
    }, ct);
}
