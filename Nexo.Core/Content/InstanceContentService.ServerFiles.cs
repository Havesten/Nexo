using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using Nexo.Core.Download;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private static readonly string[] ServerFolders = ["config", "defaultconfigs", "kubejs", "scripts", "global_packs"];

    private static readonly HashSet<string> ClientModIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "sodium", "iris", "oculus", "embeddium", "rubidium", "modmenu", "entityculling", "lambdynlights",
        "continuity", "indium", "sodium-extra", "reeses-sodium-options", "zoomify", "ok_zoomer", "betterf3",
        "notenoughanimations", "cullleaves", "controlling", "mousetweaks", "fpsreducer", "chat_heads", "optifine"
    };
    private readonly ConcurrentDictionary<string, bool> _serverModSides = new(StringComparer.OrdinalIgnoreCase);

    async Task<ImmutableArray<ServerFile>> IInstanceContentService.ServerFilesAsync(Guid id, CancellationToken ct, bool detectClientMods)
    {
        var game = await RequireInstanceAsync(id, ct).ConfigureAwait(false);
        return await ServerFilesAsync(game, true, true, ct, detectClientMods).ConfigureAwait(false);
    }

    private async Task<ImmutableArray<ServerFile>> ServerFilesAsync(GameInstance game, bool mods, bool configs, CancellationToken ct, bool detectClientMods)
    {
        if (ServerLoader(game) is null) return [];
        var result = ImmutableArray.CreateBuilder<ServerFile>();
        GameTransfer.RequireRegularPath(game.GameDirectory);
        if (mods)
        {
            GameTransfer.RequireRegularPath(Path.Combine(game.GameDirectory, "mods"));
            var items = await GetModsAsync(game.Id, ct).ConfigureAwait(false);
            foreach (var mod in items.Where(m => m.IsEnabled))
            {
                ct.ThrowIfCancellationRequested();
                var path = PackPath(Path.GetRelativePath(game.GameDirectory, mod.FilePath));
                if (!path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)) throw new IOException("模组目录已变化。");
                var client = mod.ClientOnly || mod.FileName.EndsWith(".litemod", StringComparison.OrdinalIgnoreCase) ||
                    ClientModIds.Contains(mod.Id) ||
                    mod.FileName.StartsWith("OptiFine_", StringComparison.OrdinalIgnoreCase);
                result.Add(new(path, mod.DisplayName, mod.SizeBytes, mod.ModifiedUtc, true, client));
            }
            await DetectClientModsAsync(game, result, detectClientMods, ct).ConfigureAwait(false);
        }
        if (configs)
        {
            await Task.Run(() =>
            {
                var folders = new Stack<DirectoryInfo>();
                foreach (var name in ServerFolders)
                {
                    var folder = new DirectoryInfo(Path.Combine(game.GameDirectory, name));
                    if (folder.Exists && folder.LinkTarget is null) folders.Push(folder);
                }
                while (folders.TryPop(out var folder))
                {
                    ct.ThrowIfCancellationRequested();
                    GameTransfer.RequireRegularPath(folder.FullName);
                    foreach (var part in folder.EnumerateFileSystemInfos("*", ModpackExportRules.SafeEnumeration))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (ModpackExportRules.IsPrivateFile(part.Name) || part.Name.StartsWith(".nexo", StringComparison.OrdinalIgnoreCase)) continue;
                        if (part is DirectoryInfo sub)
                        {
                            if (!ModpackExportRules.SkipFolder(part.Name, false) && part.Name is not ("logs" or "crash-reports")) folders.Push(sub);
                            continue;
                        }
                        var file = (FileInfo)part;
                        var path = PackPath(Path.GetRelativePath(game.GameDirectory, part.FullName));
                        if (file.Extension.ToLowerInvariant() is ".log" or ".tmp" or ".bak" or ".exe" or ".dll" or ".bat" or ".cmd") continue;
                        result.Add(new(path, file.Name, file.Length, file.LastWriteTimeUtc, false, false));
                        if (result.Count > MaxPackEntries) throw new IOException("配置文件过多。");
                    }
                }
            }, ct).ConfigureAwait(false);
        }
        return [..result.DistinctBy(m => m.RelativePath, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(m => m.IsMod).ThenBy(m => m.RelativePath, StringComparer.OrdinalIgnoreCase)];
    }

    private async Task DetectClientModsAsync(GameInstance game, ImmutableArray<ServerFile>.Builder files,
        bool online, CancellationToken ct)
    {
        if (files.Count == 0) return;
        PackState? state = null;
        if (game.SharedDirectory == null)
        {
            try { state = await ReadPackIndexAsync(game.Directory, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { }
        }
        // Trust an archive's client flag only while the matching file is still installed.
        var hashes = new string?[files.Count];
        var candidates = files.ToArray();
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Count), new ParallelOptions
        {
            CancellationToken = ct, MaxDegreeOfParallelism = 3
        }, async (i, token) =>
        {
            var item = candidates[i];
            if (item.ClientOnly) return;
            var archived = state?.Files.GetValueOrDefault(item.RelativePath);
            if (!online && archived?.ClientOnly != true) return;
            var local = await InspectLocalAsync(game.GameDirectory, item.RelativePath, token).ConfigureAwait(false);
            if (local.Fingerprint?.Size != item.Size || local.Written != item.WriteUtc)
                throw new IOException($"文件已变化，请刷新后重试：{item.RelativePath}");
            if (archived?.ClientOnly == true && archived.Matches(local.Fingerprint))
                candidates[i] = item with { ClientOnly = true };
            else if (online) hashes[i] = local.Fingerprint.Sha1?.ToLowerInvariant();
        }).ConfigureAwait(false);

        // Only send file digests. A missing project or failed request leaves the user's choices intact.
        var known = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (online)
        {
            if (_serverModSides.Count > 8192) _serverModSides.Clear();
            foreach (var group in hashes.OfType<string>().Distinct().Chunk(250))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var hash in group)
                    if (_serverModSides.TryGetValue(hash, out bool client)) known[hash] = client;
                var query = group.Where(hash => !known.ContainsKey(hash)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (query.Count == 0) continue;
                using var doc = await QueryHostedAsync("https://api.modrinth.com/v2/version_files",
                    new { hashes = query, algorithm = "sha1" }, ct).ConfigureAwait(false);
                if (doc?.RootElement.ValueKind != JsonValueKind.Object) continue;
                var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in doc.RootElement.EnumerateObject())
                {
                    if (!query.Contains(row.Name) || row.Value.ValueKind != JsonValueKind.Object ||
                        PackText(row.Value, "project_id") is not { } id || !ResourceProjectLink.ValidIdentifier(id) ||
                        !row.Value.TryGetProperty("files", out var matches) || matches.ValueKind != JsonValueKind.Array) continue;
                    if (matches.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.Object &&
                        f.TryGetProperty("hashes", out var values) && values.ValueKind == JsonValueKind.Object &&
                        string.Equals(PackText(values, "sha1"), row.Name, StringComparison.OrdinalIgnoreCase))) owners[row.Name] = id;
                }
                var projects = await DownloadCenterService.ResolveProjectsAsync(_http,
                    owners.Values.Select(id => new ResourceProjectLink("Modrinth", "mod", id)), false, ct).ConfigureAwait(false);
                var index = projects.Where(p => p.Loader == "mod").ToDictionary(p => p.Id);
                foreach (var (hash, id) in owners)
                    if (index.TryGetValue(id, out var item) && !string.IsNullOrEmpty(item.ServerSide))
                        known[hash] = _serverModSides[hash] = item.ServerSide == "unsupported" && item.ClientSide != "unsupported";
            }
        }
        for (int i = 0; i < files.Count; ++i)
            files[i] = hashes[i] is { } hash && known.GetValueOrDefault(hash) ? candidates[i] with { ClientOnly = true } : candidates[i];
    }

    internal static async Task<(int Copied, int Excluded)> CopyServerFilesAsync(GameInstance game, string stage,
        ServerBuildOptions options, ImmutableArray<ServerFile> files, CancellationToken ct)
    {
        int copied = 0, excluded = 0;
        var skip = (options.ExcludedFiles ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in files)
        {
            ct.ThrowIfCancellationRequested();
            if (item.IsMod ? !options.IncludeMods : !options.IncludeConfigs) continue;
            if (item.ClientOnly || skip.Contains(item.RelativePath))
            {
                if (item.IsMod) ++excluded;
                continue;
            }
            var relative = PackPath(item.RelativePath);
            var file = new FileInfo(Path.Combine(game.GameDirectory, relative));
            GameTransfer.RequireRegularPath(file.DirectoryName!);
            if (!file.Exists || file.Length != item.Size || file.LastWriteTimeUtc != item.WriteUtc)
                throw new IOException($"文件已变化，请刷新后重试：{item.RelativePath}");
            var target = Path.Combine(stage, relative);
            GameTransfer.RequireRegularPath(Path.GetDirectoryName(target)!);
            await GameTransfer.CopyFileAsync(file, target, ct).ConfigureAwait(false);
            if (item.IsMod) ++copied;
        }
        return (copied, excluded);
    }
}
