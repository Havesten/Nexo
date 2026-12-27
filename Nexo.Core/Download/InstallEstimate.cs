using System.Collections.Immutable;
using System.Text.Json;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Java;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Core.Download;

internal sealed record InstallEstimate(long Total, long Reusable, long Temporary, long? Free, bool Incomplete)
{
    internal long Transfer => Math.Max(0, Total - Reusable);
    internal bool Fits => Free is null || Free >= Transfer;
    internal static long? Available(string root)
    {
        try
        {
            var path = Path.GetFullPath(root);
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            var drive = new DriveInfo(Path.GetPathRoot(path)!);
            return drive.IsReady && drive.DriveType is DriveType.Fixed or DriveType.Removable
                ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }

    internal static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.##} GB" :
        bytes >= 1L << 20 ? $"{bytes / 1048576d:0.#} MB" : bytes > 0 ? $"{Math.Ceiling(bytes / 1024d)} KB" : "0 B";

    internal static string Java(string game, ImmutableArray<LoaderInfo> loaders)
    {
        var (min, max) = JavaManagerService.ResolveJavaVersionRange(game, loaders);
        return "Java " + (max == null ? $"{min}+" : min == max ? min.ToString() : $"{min}–{max}");
    }

    internal static void Require(string destination, long bytes, Func<string, long?>? free = null)
    {
        if (bytes > 0 && (free ?? Available)(destination) is { } available && bytes > available)
            throw new IOException($"磁盘空间不足，还需 {Size(bytes - available)}。");
    }

    internal static void CheckFiles(IEnumerable<(string Path, long Size)> files, CancellationToken ct,
        Func<string, long?>? free = null)
    {
        // Only block on a known lower bound. Existing files might already be valid or
        // reusable. Atomic replacement space is checked separately when needed.
        var volumes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, size) in files)
        {
            ct.ThrowIfCancellationRequested();
            if (size <= 0 || File.Exists(path)) continue;
            var volume = Path.GetPathRoot(Path.GetFullPath(path))!;
            volumes[volume] = checked(volumes.GetValueOrDefault(volume) + size);
        }
        foreach (var (volume, required) in volumes) Require(volume, required, free);
    }

    internal static InstallEstimate ForPack(IEnumerable<PackFile> files, long? free)
    {
        long total = 0, bundled = 0;
        bool partial = false;
        foreach (var file in files)
        {
            if (file.Size is not { } size || size < 0) { partial = true; continue; }
            total = checked(total + size);
            if (file.Source == "随包") bundled += size;
        }
        // Overrides need no transfer but occupy space on the target drive.
        return new(total, bundled, total, free, partial);
    }

    internal static InstallEstimate Parse(string root, JsonElement profile, CancellationToken ct)
    {
        long total = 0, reusable = 0, staging = 0;
        bool incomplete = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static long Bytes(JsonElement node, string key = "size") =>
            node.TryGetProperty(key, out var value) && value.TryGetInt64(out long size) && size is >= 0 and <= 64L << 30 ? size : 0;
        void Add(long size, string relative, bool stage = false)
        {
            ct.ThrowIfCancellationRequested();
            if (size <= 0 || Path.IsPathRooted(relative) || relative.Contains(':') ||
                relative.Split('/', '\\').Any(s => s is "" or ".." or ".")) { incomplete = true; return; }
            if (!seen.Add(relative)) return;
            total = checked(total + size);
            if (stage) staging += size;
            var file = new FileInfo(Path.Combine(root, relative));
            if (file.Exists && file.Length == size && file.LinkTarget == null) reusable += size;
        }
        var version = VersionProfile.RequireName(profile.GetProperty("id").GetString()!);
        if (profile.TryGetProperty("downloads", out var downloads) && downloads.TryGetProperty("client", out var client))
            Add(Bytes(client), $"versions/{version}/{version}.jar", true);
        else incomplete = true;
        if (profile.TryGetProperty("libraries", out var libraries))
            foreach (var lib in libraries.EnumerateArray().Where(InstanceContentService.LibraryAppliesToCurrentSystem))
            {
                if (lib.TryGetProperty("downloads", out var dl) && dl.TryGetProperty("artifact", out var artifact) &&
                    artifact.TryGetProperty("path", out var path)) Add(Bytes(artifact), "libraries/" + path.GetString());
                else incomplete = true;
                if (lib.TryGetProperty("natives", out _)) incomplete = true;
            }
        if (profile.TryGetProperty("assetIndex", out var index) && index.TryGetProperty("id", out var id))
        {
            var name = VersionProfile.RequireName(id.GetString()!);
            var path = $"assets/indexes/{name}.json";
            Add(Bytes(index), path);
            var local = new FileInfo(Path.Combine(root, path));
            var read = false;
            if (local.Exists && local.Length is > 0 and <= 16 * 1024 * 1024 && local.LinkTarget == null &&
                index.TryGetProperty("sha1", out var digest))
            {
                GameTransfer.RequireRegularPath(local.DirectoryName!);
                using var file = local.OpenRead();
                if (Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(file)).Equals(digest.GetString(), StringComparison.OrdinalIgnoreCase))
                {
                    file.Position = 0;
                    using var doc = JsonDocument.Parse(file);
                    foreach (var data in doc.RootElement.GetProperty("objects").EnumerateObject())
                    {
                        var hash = data.Value.GetProperty("hash").GetString();
                        if (hash is { Length: 40 } && hash.All(char.IsAsciiHexDigit))
                            Add(Bytes(data.Value), $"assets/objects/{hash[..2]}/{hash}");
                    }
                    read = true;
                }
            }
            if (!read)
            {
                total = checked(total + Bytes(index, "totalSize"));
                incomplete = true;
            }
        }
        return new(total, reusable, staging, Available(root), incomplete);
    }
}

public sealed partial class DownloadCenterService
{
    internal async Task<InstallEstimate> EstimateAsync(string version, string? folder, CancellationToken ct)
    {
        var settings = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        var root = folder ?? settings.DefaultMinecraftDirectory;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(16));
        var token = timeout.Token;
        var item = await GameVersionCatalog.FindVersionAsync(_http, settings, version, token).ConfigureAwait(false);
        ReadOnlyMemory<byte> bytes = default;
        await GameVersionCatalog.DownloadProfileAsync(_http, settings, item, null, token, data => bytes = data).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            using var profile = JsonDocument.Parse(bytes);
            return InstallEstimate.Parse(root, profile.RootElement, token);
        }, token).ConfigureAwait(false);
    }

    internal async Task<long?> InstallFreeSpaceAsync(CancellationToken ct)
    {
        var root = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download.DefaultMinecraftDirectory;
        return await Task.Run(() => InstallEstimate.Available(root), ct).ConfigureAwait(false);
    }
}
