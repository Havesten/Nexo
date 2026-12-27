using System.Security.Cryptography;
using System.Text.Json;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    // Do not store download URLs, credentials or per-user paths in the portable file index.
    private const string PackIndex = ".nexo/pack.json";
    private const int PackIndexLimit = 32 * 1024 * 1024;
    private sealed record PackState(PackOrigin Origin, Dictionary<string, PackFingerprint> Files);

    private static readonly HashSet<string> PreservedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "saves", "screenshots", "logs", "crash-reports", "backups", "NexoInstallBackups", "NexoSnapshots", "PCLInstallBackups",
        "PCL", "Nexo", "Nexo.Open", "launcher", "libraries", "versions", "assets", "natives", "runtime", "runtimes", "webcache",
        "journeymap", "XaeroWaypoints", "XaeroWorldMap", "schematics", "local", "replay_recordings"
    };

    // Old indexes include graphics and key settings. Validate the entire record
    // before omitting these files from subsequent comparisons and restores.
    private static bool PlayerConfig(string path) =>
        path.StartsWith("config/", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(path).ToLowerInvariant() is
            "sodium-options.json" or "embeddium-options.json" or "rubidium-options.json" or "iris.properties" or
            "oculus.properties" or "keybindings.json" or "keybindings.txt";

    private static bool ManagedPackPath(string relative, bool legacyIndex = false)
    {
        var path = PackPath(relative);
        var slash = path.IndexOf('/');
        if (slash < 0 || path.StartsWith('.') || PreservedFolders.Contains(path[..slash])) return false;
        var name = Path.GetFileName(path);
        if (ModpackExportRules.IsPrivateFile(name) || path.Split('/').Any(part => ModpackExportRules.SkipFolder(part, false)) ||
            name.EndsWith(".nexo.bak", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".nexo", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!legacyIndex && PlayerConfig(path)) return false;
        return name.ToLowerInvariant() is not ("options.txt" or "optionsof.txt" or "optionsshaders.txt" or "servers.dat" or
            "accounts.json" or "launcher_accounts.json" or "launcher_profiles.json" or "session.lock" or "game-accounts.json" or "relay-session.json");
    }

    private static string? FileId(string? id) => id is not null && ResourceProjectLink.ValidIdentifier(id) ? id : null;

    private static async Task<PackLocal> InspectLocalAsync(string root, string relative, CancellationToken ct, PackReadSession? session = null)
    {
        ct.ThrowIfCancellationRequested();
        var file = new FileInfo(Path.Combine(root, PackPath(relative)));
        GameTransfer.RequireRegularPath(file.DirectoryName!);
        if (file.LinkTarget is not null || Directory.Exists(file.FullName) ||
            file.Exists && (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > MaxPackFile))
            throw new IOException($"无法更新此文件：{relative}");
        if (!file.Exists) return new(null, default);
        if (session != null)
        {
            lock (session.Files)
                if (session.Files.TryGetValue(file.FullName, out var cached) &&
                    cached.Fingerprint?.Size == file.Length && cached.Written == file.LastWriteTimeUtc) return cached;
        }
        await using var stream = file.Open(new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 65536
        });
        var hash = await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false);
        var result = new PackLocal(new(stream.Length, Convert.ToHexString(hash)), file.LastWriteTimeUtc);
        if (session is not null)
        {
            lock (session.Files)
                if (session.Files.Count < MaxPackEntries) session.Files[file.FullName] = result;
        }
        return result;
    }

    // Limit simultaneous readers independently of download concurrency. The callback
    // is serialized, so a scan never mutates the plan on multiple threads at once.
    private async Task InspectPackFilesAsync(string root, IEnumerable<string> names, int count,
        Action<string, PackLocal> accept, CancellationToken ct, PackReadSession? session = null)
    {
        var parallel = count >= 96 && !root.StartsWith(@"\\", StringComparison.Ordinal) &&
            !(await _settings.GetAsync(ct).ConfigureAwait(false)).Appearance.LowLoadMode;
        if (!parallel)
        {
            foreach (var name in names)
            {
                await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
                accept(name, await InspectLocalAsync(root, name, ct, session).ConfigureAwait(false));
            }
            return;
        }
        var gate = new object();
        await Parallel.ForEachAsync(names, new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4), CancellationToken = ct
        }, async (name, token) =>
        {
            await InstallTransferScope.WaitAsync(token).ConfigureAwait(false);
            var local = await InspectLocalAsync(root, name, token, session).ConfigureAwait(false);
            lock (gate) accept(name, local);
        }).ConfigureAwait(false);
    }

    private static async Task WritePackIndexAsync(string directory, PackState state, CancellationToken ct)
    {
        var path = Path.Combine(directory, PackIndex);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        await JsonSerializer.SerializeAsync(file, state, cancellationToken: ct).ConfigureAwait(false);
        if (file.Length > PackIndexLimit) throw new InvalidDataException("整合包文件索引过大。");
    }

    private static async Task<string> ArchiveDigestAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    private static async Task<PackOrigin> ReadPackOriginAsync(string path, string name, string? version,
        string? fileId, string format, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                sha256.AppendData(buffer, 0, n);
                sha1.AppendData(buffer, 0, n);
            }
            return new(ModpackProject.Label(name) ?? "", ModpackProject.Label(version), FileId(fileId), format,
                Convert.ToHexString(sha256.GetHashAndReset()), Convert.ToHexString(sha1.GetHashAndReset()), stream.Length);
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async Task RecordPackAsync(string directory, PackPlan plan, string path, string? sourceFileId, CancellationToken ct)
    {
        var origin = await ReadPackOriginAsync(path, plan.Name, plan.Version, sourceFileId, plan.Format, ct).ConfigureAwait(false);
        var owned = new Dictionary<string, PackFingerprint>(StringComparer.OrdinalIgnoreCase);
        var client = plan.Downloads.Where(d => d.Server == "unsupported" && d.Client != "unsupported")
            .Select(d => d.RelPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Called before installing the game runtime. Everything under this fresh directory
        // belongs to the archive, including resolved CurseForge files and client overrides.
        var names = new List<string>();
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            if (relative.StartsWith(".nexo/", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith("NexoInstallBackups/", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith("NexoSnapshots/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("整合包包含启动器保留目录。");
            if (!ManagedPackPath(relative)) continue;
            names.Add(relative);
        }
        await InspectPackFilesAsync(directory, names, names.Count, (relative, local) =>
        {
            if (local.Fingerprint is { } data) owned[relative] = data with { ClientOnly = client.Contains(relative) };
        }, ct).ConfigureAwait(false);
        await WritePackIndexAsync(directory, new(origin, owned), ct).ConfigureAwait(false);
    }

    private static async Task<PackState?> ReadPackIndexAsync(string directory, CancellationToken ct)
    {
        var path = Path.Combine(directory, PackIndex);
        var file = new FileInfo(path);
        GameTransfer.RequireRegularPath(file.DirectoryName!);
        if (file.LinkTarget is not null || file.Exists && file.Length > PackIndexLimit)
            throw new InvalidDataException("整合包索引无效。");
        if (!file.Exists) return null;
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        var state = await JsonSerializer.DeserializeAsync<PackState>(input, cancellationToken: ct).ConfigureAwait(false);
        if (state?.Origin is null || state.Files is null || state.Files.Count > MaxPackEntries ||
            state.Origin.Format is not ("Modrinth" or "CurseForge") ||
            state.Origin.ArchiveSha256 is { } hash && (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)) ||
            state.Origin.ArchiveSha1 is { } sha && (sha.Length != 40 || !sha.All(char.IsAsciiHexDigit)) ||
            state.Origin.ArchiveSize is <= 0 or > MaxPackFile)
            throw new InvalidDataException("整合包索引格式无效。");
        var files = new Dictionary<string, PackFingerprint>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relative, info) in state.Files)
        {
            ct.ThrowIfCancellationRequested();
            var name = PackPath(relative);
            if (info is null || info.Size is < 0 or > MaxPackFile || info.Sha1 is not { Length: 40 } ||
                !info.Sha1.All(char.IsAsciiHexDigit) || !ManagedPackPath(name, legacyIndex: true) || !files.TryAdd(name, info))
                throw new InvalidDataException("整合包文件记录无效。");
        }
        foreach (var name in files.Keys.Where(PlayerConfig).ToArray()) files.Remove(name);
        return new(state.Origin with { FileId = FileId(state.Origin.FileId) }, files);
    }

    async Task<PackOrigin?> IInstanceContentService.GetPackOriginAsync(Guid id, CancellationToken ct)
    {
        var instance = await RequireInstanceAsync(id, ct).ConfigureAwait(false);
        return (await ReadPackIndexAsync(instance.Directory, ct).ConfigureAwait(false))?.Origin;
    }
}
