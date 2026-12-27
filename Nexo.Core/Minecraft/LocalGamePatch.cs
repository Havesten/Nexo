using System.IO.Compression;
using System.Security.Cryptography;
using ICSharpCode.SharpZipLib.Checksum;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

// A patch is a separate, user-selected classpath entry. Never edit the client
// archive, its signatures, or the file verification policy of this instance.
internal static class LocalGamePatch
{
    private const int MaxBytes = 128 * 1024 * 1024;
    private const int MaxExpanded = 256 * 1024 * 1024;
    private static string Folder => Path.Combine(NexoPaths.DataRoot, "game-patches");

    private static async Task<string> DigestAsync(string file, CancellationToken ct)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length is <= 0 or > MaxBytes || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("核心补丁丢失或大小无效，请重新添加或移除。");
        await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false));
    }

    internal static async Task<GamePatch> StageAsync(string source, string gameVersion, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new FileInfo(source);
        var extension = info.Extension.ToLowerInvariant();
        if (!info.Exists || extension is not (".jar" or ".zip") || info.Length is <= 0 or > MaxBytes ||
            info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("请选择有效的本地 JAR 或 ZIP 补丁。");
        var directory = Directory.CreateDirectory(Folder);
        if (directory.FullName.Contains(';') || !LauncherCleanup.SafePath(directory, NexoPaths.DataRoot))
            throw new InvalidDataException("补丁目录无效。");
        var temp = Path.Combine(directory.FullName, $".import-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                if (input.Length > MaxBytes) throw new InvalidDataException("补丁文件过大。");
                if (extension == ".jar")
                {
                    using (var archive = new ZipArchive(input, ZipArchiveMode.Read, true))
                        await CheckEntriesAsync(archive, null, ct).ConfigureAwait(false);
                    input.Position = 0;
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                }
                else
                {
                    using var archive = new ZipArchive(input, ZipArchiveMode.Read);
                    using var jar = new ZipArchive(output, ZipArchiveMode.Create, true);
                    await CheckEntriesAsync(archive, jar, ct).ConfigureAwait(false);
                }
            }
            var hash = await DigestAsync(temp, ct).ConfigureAwait(false);
            var target = Path.Combine(directory.FullName, hash + ".jar");
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(target) || await DigestAsync(target, ct).ConfigureAwait(false) != hash)
            {
                ct.ThrowIfCancellationRequested();
                File.Move(temp, target, true);
            }
            return new(info.Name, gameVersion, hash);
        }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }

    private static async Task CheckEntriesAsync(ZipArchive zip, ZipArchive? output, CancellationToken ct)
    {
        if (zip.Entries.Count > 32768) throw new InvalidDataException("补丁条目过多。");
        var remaining = MaxExpanded;
        var names = new HashSet<string>(StringComparer.Ordinal);
        const string marker = "MINECRAFT-JAR/";
        var buffer = new byte[81920];
        foreach (var item in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = item.FullName.Replace('\\', '/');
            if (name.EndsWith('/')) continue;
            if (name.StartsWith('/') || name.Contains(':') || name.Any(char.IsControl) ||
                name.Split('/').Any(part => part is "." or ".." or ""))
                throw new InvalidDataException("补丁中存在无效路径。");
            if (output is not null)
            {
                var index = name.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (index < 0 || index > 0 && name[index - 1] != '/') continue;
                name = name[(index + marker.Length)..];
            }
            if (name.Length is 0 or > 1024 || !names.Add(name))
                throw new InvalidDataException("补丁内存在重复或无效的文件。");
            if (item.Length > remaining) throw new InvalidDataException("补丁内容过大。");
            await using var stream = item.Open();
            var copy = output?.CreateEntry(name, CompressionLevel.Fastest);
            if (copy is not null) copy.LastWriteTime = item.LastWriteTime;
            await using var target = copy?.Open() ?? Stream.Null;
            int count;
            long actual = 0;
            var crc = new Crc32();
            while ((count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if ((remaining -= count) < 0) throw new InvalidDataException("补丁内容过大。");
                actual += count;
                crc.Update(new ArraySegment<byte>(buffer, 0, count));
                await target.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            }
            if (actual != item.Length || (uint)crc.Value != item.Crc32) throw new InvalidDataException("补丁文件不完整。");
        }
        if (names.Count == 0) throw new InvalidDataException(output is null ? "补丁内容为空。" : "未找到 MINECRAFT-JAR 目录。");
    }

    internal static async Task<string?> ResolveAsync(GamePatch? patch, string gameVersion, CancellationToken ct)
    {
        if (patch is null || patch.GameVersion != gameVersion) return null;
        if (patch.Sha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
            !LauncherCleanup.SafePath(new DirectoryInfo(Folder), NexoPaths.DataRoot))
            throw new InvalidDataException("核心补丁不可用，请重新添加或移除。");
        var path = Path.Combine(Folder, hash + ".jar");
        if (await DigestAsync(path, ct).ConfigureAwait(false) != hash)
            throw new InvalidDataException("核心补丁已被修改，请重新添加或移除。");
        return path;
    }
}

public sealed partial class InstanceService
{
    public async Task<GamePatch?> SetGamePatchAsync(GameInstance instance, string? source, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var lease = GameInstallWorkspace.ReservePath(instance.Directory);
        RequireIdle(instance.Id);
        EnsureInstallationAvailable(instance);
        var patch = source is null ? null : await Task.Run(() =>
            LocalGamePatch.StageAsync(source, instance.GameVersion, ct), ct).ConfigureAwait(false);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            var current = _instances!.FirstOrDefault(x => x.Id == instance.Id);
            if (current is null || !string.Equals(current.Directory, instance.Directory, StringComparison.OrdinalIgnoreCase)
                || current.GameVersion != instance.GameVersion || !current.Loaders.SequenceEqual(instance.Loaders))
                throw new IOException("版本信息已变更，请刷新后重试。");
            RequireIdle(current.Id);
            EnsureInstallationAvailable(current);
            await _setups.UpdateAsync(current.Id, setup => setup with { CorePatch = patch }, ct).ConfigureAwait(false);
            return patch;
        }
        finally { _lock.Release(); }
    }
}
