using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;

namespace Nexo.Core.Minecraft;

/// <summary>Read-only sources for verified assets, client jars and Maven artifacts.</summary>
internal sealed class GameFileReuse
{
    private readonly string[] _roots;
    private static readonly EnumerationOptions ClientFolders = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    internal GameFileReuse(DownloadSettings settings, string? activeRoot)
    {
        // Resolve the game root from the actual target. It can change in the
        // settings while a queued installation is still using the old one.
        _roots = settings.SkipFileReuse ? [] : (settings.AlternateMinecraftDirectories ?? [])
            .Prepend(settings.DefaultMinecraftDirectory)
            .Where(root => !string.IsNullOrWhiteSpace(root) && Path.IsPathFullyQualified(root)
                && !root.StartsWith(@"\\", StringComparison.Ordinal))
            .Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))
            .Where(root => !string.Equals(root, activeRoot, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal bool Enabled => _roots.Length > 0;

    internal async Task<bool> TryRestoreAsync(string target, string folder, string relative, long? size,
        string? sha1, Func<CancellationToken, Task>? pause, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Enabled || sha1 is not { Length: 40 } || !sha1.All(char.IsAsciiHexDigit)
            || folder is not ("assets" or "libraries" or "versions")
            || Path.IsPathRooted(relative) || relative.Contains(':')) return false;
        var client = folder == "versions";
        if (client && !relative.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) return false;
        var destination = Path.GetFullPath(target);
        foreach (var root in _roots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var basePath = Path.Combine(root, folder);
                var direct = Path.GetFullPath(Path.Combine(basePath, relative));
                if (!direct.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || destination.Equals(direct, StringComparison.OrdinalIgnoreCase)) continue;
                if (await TryCopyAsync(root, direct, destination, size, sha1, pause, ct).ConfigureAwait(false)) return true;
                if (!client || size is not > 0 || !Directory.Exists(basePath)) continue;
                // Instance folder names are editable. A renamed jar is usable only
                // if it matches the vanilla client's manifest size and digest.
                foreach (var dir in new DirectoryInfo(basePath).EnumerateDirectories("*", ClientFolders))
                {
                    ct.ThrowIfCancellationRequested();
                    var path = Path.Combine(dir.FullName, dir.Name + ".jar");
                    if (!path.Equals(direct, StringComparison.OrdinalIgnoreCase)
                        && await TryCopyAsync(root, path, destination, size, sha1, pause, ct).ConfigureAwait(false)) return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
        }
        return false;
    }

    internal static async Task<bool> TryCopyAsync(string root, string source, string target, long? size, string sha1,
        Func<CancellationToken, Task>? pause, CancellationToken ct)
    {
        string? temp = null;
        try
        {
            var file = new FileInfo(source);
            if (!file.Exists || file.Length == 0 || size > 0 && file.Length != size
                || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            for (var dir = file.Directory; dir is not null && dir.FullName.Length >= root.Length; dir = dir.Parent)
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            if (pause is not null) await pause(ct).ConfigureAwait(false);
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            temp = target + "." + Guid.NewGuid().ToString("N") + ".part";
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                await VerifiedTransfer.CopyAsync(input, output, size, sha1, ct, pause: pause).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, target, overwrite: true);
            temp = null;
            Nexo.Core.Download.InstallTransferScope.Current?.Metrics?.Reuse(file.Length);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
        finally
        {
            if (temp is not null)
                try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
