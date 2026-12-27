using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CmlLib.Core.Version;
using CmlLib.Core;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

/// <summary>
/// Keep installers, their temporary versions and partially extracted packs outside
/// versions/. The final directory is published by a single same-volume rename.
/// </summary>
internal sealed partial class GameInstallWorkspace : IDisposable
{
    private static readonly ConcurrentDictionary<string, GamePathGuard> Reservations = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object ReservationSync = new();
    private static readonly HashSet<string> RemovingRoots = new(StringComparer.OrdinalIgnoreCase);

    private static bool TryReserve(string path, GameInstance? resourceOwner = null)
    {
        lock (ReservationSync)
        {
            if (RemovingRoots.Any(root => path.StartsWith(root, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("该游戏目录正在移除。");
            if (Reservations.ContainsKey(path)) return false;
            var guard = resourceOwner == null ? GamePathGuard.Acquire(path) : GamePathGuard.ForContent(resourceOwner);
            if (Reservations.TryAdd(path, guard)) return true;
            guard.Dispose();
            return false;
        }
    }

    internal static IDisposable ReserveRootRemoval(string path)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
        lock (ReservationSync)
        {
            if (Reservations.Keys.Any(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
                RemovingRoots.Any(r => r.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    prefix.StartsWith(r, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("游戏目录正在使用，请等待启动、安装或文件操作结束。");
            var guard = GamePathGuard.Acquire(path, removing: true);
            RemovingRoots.Add(prefix);
            return new RootRemoval(prefix, guard);
        }
    }

    private sealed class RootRemoval(string path, GamePathGuard guard) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (ReservationSync)
            {
                RemovingRoots.Remove(path);
                guard.Dispose();
            }
        }
    }

    internal static bool IsReserved(string path) =>
        Reservations.ContainsKey(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));

    internal static PathLease ReservePath(string path, GameInstance? resourceOwner = null)
    {
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        // An explicit game directory may not have a versions/ parent. Use the
        // same cross-process lock as the game, but still reserve each file
        // separately within this process so duplicate downloads are rejected.
        if (resourceOwner != null)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resourceOwner.GameDirectory));
            if (!key.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("目标文件不在游戏目录内。");
        }
        if (!TryReserve(key, resourceOwner)) throw new IOException("此版本正在安装或修改，请稍后重试。");
        return new PathLease(key);
    }

    internal sealed class PathLease(string key) : IDisposable
    {
        private string? _key = key;
        internal bool Owns(string path) => string.Equals(_key, path, StringComparison.OrdinalIgnoreCase);
        internal PathLease Transfer() => new(Interlocked.Exchange(ref _key, null)
            ?? throw new ObjectDisposedException(nameof(PathLease)));
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _key, null) is { } path &&
                Reservations.TryRemove(path, out var guard)) guard.Dispose();
        }
    }

    private readonly PathLease _lease;
    private readonly string _workingDirectory;
    private bool _disposed;
    public string MinecraftDirectory { get; }
    public string RuntimeDirectory { get; }
    public string TargetDirectory { get; }
    public GameInstance Instance { get; }
    public string VersionName => Path.GetFileName(TargetDirectory);

    private GameInstallWorkspace(string root, string name, string gameVersion, ImmutableArray<LoaderInfo> loaders,
        bool autoRename, GameInstance? existing, PathLease? reserved = null)
    {
        MinecraftDirectory = Path.GetFullPath(root);
        VersionProfile.RequireName(gameVersion);
        var versions = Path.Combine(MinecraftDirectory, "versions");
        var original = VersionProfile.RequireName(name.Trim());
        LaunchCompatibility.ValidatePath(Path.Combine(versions, original));
        for (var suffix = 1; ; suffix++)
        {
            name = suffix == 1 ? original : $"{original} ({suffix})";
            TargetDirectory = Path.Combine(versions, name);
            if (existing is not null || (!Directory.Exists(TargetDirectory) && !File.Exists(TargetDirectory)))
            {
                if (reserved is not null)
                {
                    if (!reserved.Owns(TargetDirectory))
                        throw new InvalidOperationException("安装目录与预留的版本路径不一致。");
                    _lease = reserved.Transfer();
                    break;
                }
                if (TryReserve(TargetDirectory))
                {
                    _lease = new PathLease(TargetDirectory);
                    break;
                }
            }
            if (!autoRename || suffix >= 10000)
                throw new IOException($"版本「{name}」已存在或正在安装，请换一个名称。");
        }
        _workingDirectory = Path.Combine(MinecraftDirectory, ".nexo-install-" + Guid.NewGuid().ToString("N"));
        RuntimeDirectory = Path.Combine(_workingDirectory, "runtime");
        var output = Path.Combine(_workingDirectory, "output", name);
        try
        {
            if (existing is not null) _originalCore = CoreStamp();
            NexoPaths.EnsureMinecraftStructure(MinecraftDirectory);
            NexoPaths.EnsureMinecraftStructure(RuntimeDirectory, output);
            Instance = (existing ?? new GameInstance(Guid.NewGuid(), name, gameVersion, output, "常用实例",
                false, null, TimeSpan.Zero, loaders)) with { Directory = output, SharedDirectory = null };
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static GameInstallWorkspace Create(string root, string name, string gameVersion,
        ImmutableArray<LoaderInfo> loaders = default, bool autoRename = false)
        => new(root, name, gameVersion, loaders.IsDefault ? [] : loaders, autoRename, null);

    internal static GameInstallWorkspace CreateReserved(string root, string name, string gameVersion, PathLease reserved) =>
        new(root, name, gameVersion, [], false, null, reserved);

    public static GameInstallWorkspace Edit(string root, GameInstance instance, PathLease? reserved = null) =>
        new(root, Path.GetFileName(Path.TrimEndingDirectorySeparator(instance.Directory)),
            instance.GameVersion, instance.Loaders, false, instance, reserved);

    // Only a staged runtime has this parent layout. Callers validate the relative
    // Maven path and compare its checksum before reusing anything from the shared cache.
    internal static string? GetSharedLibraryPath(string runtime, string path)
    {
        var directory = new DirectoryInfo(runtime);
        if (directory.Name != "runtime" || directory.Parent is not { Parent: { } root } temp
            || !temp.Name.StartsWith(".nexo-install-", StringComparison.Ordinal)
            || !Guid.TryParseExact(temp.Name[".nexo-install-".Length..], "N", out _)) return null;
        return Path.Combine(root.FullName, "libraries", path.Replace('/', Path.DirectorySeparatorChar));
    }

    public MinecraftPath CreateGamePath() => new(RuntimeDirectory)
    {
        Assets = Path.Combine(MinecraftDirectory, "assets"),
        Library = Path.Combine(MinecraftDirectory, "libraries"),
        Runtime = Path.Combine(MinecraftDirectory, "runtime")
    };

    // The Forge installer also reads the staged vanilla file. Only touch this private copy,
    // before dependency resolution, so a failed install or a repair never edits an existing profile.
    internal async Task<IVersion> ApplyInstallFixesAsync(IVersion version, bool fixAuthlib, CancellationToken ct)
    {
        if (!fixAuthlib || Instance.GameVersion != "1.16.5" || version.Id != "1.16.5"
            || !version.Libraries.Any(l => l.Name == "com.mojang:authlib:2.1.28")) return version;
        var path = Path.Combine(RuntimeDirectory, "versions", "1.16.5", "1.16.5.json");
        var node = JsonNode.Parse(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false)) as JsonObject
            ?? throw new InvalidDataException("Minecraft 1.16.5 版本清单无效。");
        if (node["libraries"] is not JsonArray libraries) return version;
        const string relative = "com/mojang/authlib/2.3.31/authlib-2.3.31.jar";
        foreach (var lib in libraries.OfType<JsonObject>())
        {
            if (lib["name"]?.ToString() != "com.mojang:authlib:2.1.28") continue;
            lib["name"] = "com.mojang:authlib:2.3.31";
            var downloads = lib["downloads"] as JsonObject;
            if (downloads is null) lib["downloads"] = downloads = new JsonObject();
            downloads["artifact"] = new JsonObject
            {
                ["path"] = relative,
                ["url"] = "https://libraries.minecraft.net/" + relative,
                ["size"] = 87662,
                ["sha1"] = "bbd00ca33b052f73a6312254780fc580d2da3535"
            };
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(node);
        await File.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false);
        return new JsonVersion(JsonDocument.Parse(bytes), new JsonVersionParserOptions { SkipError = false })
        {
            ParentVersion = version.ParentVersion
        };
    }

    // Reuse an existing client only against the freshly fetched version metadata.
    // Copy into the staged runtime so edits or a later failed installation cannot modify the original.
    internal async Task<bool> TryReuseClientAsync(string id, long size, string? sha1, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (size <= 0 || sha1 is not { Length: 40 } || !sha1.All(char.IsAsciiHexDigit) ||
            !string.Equals(id, Instance.GameVersion, StringComparison.Ordinal)) return false;
        var versions = new DirectoryInfo(Path.Combine(MinecraftDirectory, "versions"));
        var dest = Path.Combine(RuntimeDirectory, "versions", id, id + ".jar");
        if (File.Exists(dest)) return false;
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var temp = dest + ".reuse-" + Guid.NewGuid().ToString("N");
        try
        {
            foreach (var dir in versions.EnumerateDirectories("*", options))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var jar = new FileInfo(Path.Combine(dir.FullName, dir.Name + ".jar"));
                    if (!jar.Exists || jar.Length != size || jar.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    await using var input = new FileStream(jar.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                        81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    if (input.Length != size || !Convert.ToHexString(await SHA1.HashDataAsync(input, ct).ConfigureAwait(false))
                        .Equals(sha1, StringComparison.OrdinalIgnoreCase)) continue;
                    input.Position = 0;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                        await input.CopyToAsync(output, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    File.Move(temp, dest);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (File.Exists(temp)) break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    // The base game uses shared assets/libraries. External installers write to their
    // own runtime root. Publish each completed Maven file atomically, never a partial.
    public void PublishLibraries(CancellationToken ct)
    {
        var source = Path.Combine(RuntimeDirectory, "libraries");
        var target = Path.Combine(MinecraftDirectory, "libraries");
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
        };
        foreach (var file in Directory.EnumerateFiles(source, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            var dest = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (File.Exists(dest) && new FileInfo(dest).Length == new FileInfo(file).Length
                && FilesEqual(file, dest)) continue;
            File.Move(file, dest, overwrite: true);
        }
    }

    private static bool FilesEqual(string x, string y)
    {
        using var a = File.OpenRead(x);
        using var b = File.OpenRead(y);
        Span<byte> first = stackalloc byte[8192], second = stackalloc byte[8192];
        int n;
        while ((n = a.Read(first)) != 0)
        {
            if (b.ReadAtLeast(second, n, false) != n || !first[..n].SequenceEqual(second[..n])) return false;
        }
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lease.Dispose();
        try
        {
            if (!_keepForRecovery && Directory.Exists(_workingDirectory)) Directory.Delete(_workingDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
