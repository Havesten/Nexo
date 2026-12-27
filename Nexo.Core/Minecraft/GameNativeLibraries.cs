using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CmlLib.Core;
using CmlLib.Core.Version;
using ICSharpCode.SharpZipLib.Checksum;

namespace Nexo.Core.Minecraft;

/// <summary>Extract legacy Windows natives once per version, without clearing a live JVM's working directory.</summary>
internal static class GameNativeLibraries
{
    private const string Manifest = ".nexo-natives.json";
    private const int MaxDllSize = 256 * 1024 * 1024;
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal static async Task<string> PrepareAsync(MinecraftLauncher launcher, IVersion version,
        string instanceDirectory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var instance = new DirectoryInfo(instanceDirectory);
        var folder = Path.Combine(instance.FullName, VersionProfile.RequireName(instance.Name) + "-natives");
        var gate = Gates[StringComparer.OrdinalIgnoreCase.GetHashCode(folder) & (Gates.Length - 1)];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // ZipArchive and CRC checks are synchronous. Keep cached launches off the dispatcher too.
            return await Task.Run(() =>
            {
                CheckLink(instance);
                CheckLink(new DirectoryInfo(folder));
                Directory.CreateDirectory(folder);
                var current = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
                var context = launcher.RulesContext;
                var remaining = 512L * 1024 * 1024;
                foreach (var library in version.ConcatInheritedCollection(v => v.Libraries))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!library.IsClientRequired || !launcher.RulesEvaluator.Match(library.Rules, context) ||
                        library.GetNativeLibraryPath(context.OS) is not { Length: > 0 } relative) continue;
                    var source = Resolve(launcher.MinecraftPath.Library, relative);
                    try
                    {
                        using var archive = ZipFile.OpenRead(source);
                        foreach (var entry in archive.Entries)
                        {
                            ct.ThrowIfCancellationRequested();
                            var name = entry.FullName.Replace('\\', '/');
                            if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                                library.ExtractExcludes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;
                            if (entry.IsEncrypted || entry.Length is <= 0 or > MaxDllSize ||
                                (remaining -= entry.Length) < 0 || current.Count >= 4096)
                                throw new InvalidDataException("原生库条目不符合要求。");
                            var target = Resolve(folder, name);
                            WriteIfChanged(entry, target, ct);
                            current[name] = entry.Crc32;
                        }
                    }
                    catch (InvalidDataException ex)
                    {
                        throw new InvalidDataException($"无法解压原生库 {Path.GetFileName(source)}，请补全游戏文件。", ex);
                    }
                }
                UpdateManifest(folder, current, ct);
                return ShortPath(folder);
            }, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private static void CheckLink(FileSystemInfo entry)
    {
        if ((entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) || entry.LinkTarget is not null)
            throw new InvalidDataException("原生库路径中含有文件链接。");
    }

    private static string Resolve(string root, string relative)
    {
        var parts = relative.Replace('\\', '/').Split('/');
        if (parts.Length > 64) throw new InvalidDataException("原生库路径层级过多。");
        var path = root;
        CheckLink(new DirectoryInfo(path));
        for (var i = 0; i < parts.Length; i++)
        {
            path = Path.Combine(path, VersionProfile.RequireName(parts[i]));
            CheckLink(i == parts.Length - 1 ? new FileInfo(path) : new DirectoryInfo(path));
        }
        return path;
    }

    private static uint Checksum(Stream source, Stream? target, long length, CancellationToken ct)
    {
        var crc = new Crc32();
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var count = source.Read(buffer);
                if (count == 0) break;
                if ((length -= count) < 0) throw new InvalidDataException("原生库长度超出预期。");
                crc.Update(new ArraySegment<byte>(buffer, 0, count));
                target?.Write(buffer, 0, count);
            }
            if (length != 0) throw new InvalidDataException("原生库文件不完整。");
            return (uint)crc.Value;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool Matches(string file, uint crc, long? length, CancellationToken ct)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length > MaxDllSize || length.HasValue && info.Length != length) return false;
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return Checksum(stream, null, info.Length, ct) == crc;
    }

    private static void WriteIfChanged(ZipArchiveEntry entry, string path, CancellationToken ct)
    {
        if (Matches(path, entry.Crc32, entry.Length, ct)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var source = entry.Open())
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                if (Checksum(source, output, entry.Length, ct) != entry.Crc32)
                    throw new InvalidDataException("原生库校验失败。");
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    private static void UpdateManifest(string folder, Dictionary<string, uint> current, CancellationToken ct)
    {
        var manifest = Resolve(folder, Manifest);
        var info = new FileInfo(manifest);
        if (!info.Exists && current.Count == 0) return;
        if (info.Exists && info.Length <= 1024 * 1024)
        {
            try
            {
                var previous = JsonSerializer.Deserialize<Dictionary<string, uint>>(File.ReadAllBytes(manifest));
                if (previous is { Count: <= 4096 })
                {
                    if (current.Count == previous.Count && current.All(p => previous.TryGetValue(p.Key, out var crc) && crc == p.Value))
                        return;
                    foreach (var (name, crc) in previous)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (current.ContainsKey(name) || !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                        try
                        {
                            var path = Resolve(folder, name);
                            if (Matches(path, crc, null, ct)) File.Delete(path);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                        {
                            // Keep tracking files locked by another game and retry at the next launch.
                            current.TryAdd(name, crc);
                        }
                    }
                }
            }
            catch (JsonException) { /* An unreadable manifest does not give permission to remove any file. */ }
        }
        var temp = manifest + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            ct.ThrowIfCancellationRequested();
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(current));
            File.Move(temp, manifest, true);
        }
        finally { File.Delete(temp); }
    }

    private static string ShortPath(string path)
    {
        if (!OperatingSystem.IsWindows() || path.Length < 220 && path.All(char.IsAscii)) return path;
        var shortPath = new StringBuilder(32768);
        var length = GetShortPathNameW(path, shortPath, shortPath.Capacity);
        return length > 0 && length < shortPath.Capacity ? shortPath.ToString() : path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetShortPathNameW(string path, StringBuilder shortPath, int capacity);
}
