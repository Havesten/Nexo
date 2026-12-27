using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private sealed record ResourceMetadata(long Size, DateTime LastWrite, string? Description, string? Issue);
    private readonly ConcurrentDictionary<string, ResourceMetadata> _resourceMetadata = new(StringComparer.OrdinalIgnoreCase);

    private static async Task ImportLocalFileAsync(string path, string destination, CancellationToken ct, string? targetName = null)
    {
        var name = VersionProfile.RequireName(targetName ?? Path.GetFileName(path));
        var target = DirectChild(destination, Path.Combine(destination, name), "导入文件路径无效。");
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException($"「{name}」已存在，请重命名后再导入。");
        var tmp = Path.Combine(destination, ".nexo-import-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
            await using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(tmp, target);
        }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
    }

    private static string? DescribePack(Stream stream)
    {
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 48
        });
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("pack", out var pack)
            || pack.ValueKind != JsonValueKind.Object) throw new InvalidDataException("缺少有效的 pack.mcmeta 配置。");
        if (!pack.TryGetProperty("description", out var description)) return null;
        static string ReadText(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? "",
            JsonValueKind.Array => string.Concat(element.EnumerateArray().Select(ReadText)),
            JsonValueKind.Object => (element.TryGetProperty("text", out var text) ? text.ToString()
                : element.TryGetProperty("translate", out var key) ? key.ToString() : "")
                + (element.TryGetProperty("extra", out var extra) ? ReadText(extra) : ""),
            _ => ""
        };
        var label = Regex.Replace(ReadText(description), "§[0-9A-FK-ORa-fk-or]", "")
            .Replace('\n', ' ').Replace('\r', ' ').Trim();
        return label.Length > 300 ? label[..300] + "…" : label;
    }

    private static string? InspectPack(string path, InstanceResourceKind kind)
    {
        const int max = 512 * 1024;
        if (kind == InstanceResourceKind.Schematic)
        {
            if (new FileInfo(path).Length == 0) throw new InvalidDataException("投影文件为空。");
            return null;
        }
        if (Directory.Exists(path))
        {
            if (kind == InstanceResourceKind.ShaderPack)
            {
                if (!Directory.Exists(Path.Combine(path, "shaders"))) throw new InvalidDataException("未找到 shaders 目录。");
                return null;
            }
            var manifest = new FileInfo(Path.Combine(path, "pack.mcmeta"));
            if (!manifest.Exists || manifest.Length > max || manifest.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("找不到有效的 pack.mcmeta 文件。");
            using var input = manifest.OpenRead();
            return DescribePack(input);
        }
        using var archive = ZipFile.OpenRead(path);
        if (kind == InstanceResourceKind.ShaderPack)
        {
            if (!archive.Entries.Any(e => e.FullName.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase)
                && e.Name.Length > 0)) throw new InvalidDataException("未找到光影文件。");
            return null;
        }
        var entry = archive.GetEntry("pack.mcmeta") ?? throw new InvalidDataException("压缩包根目录中缺少 pack.mcmeta。");
        if (entry.Length > max) throw new InvalidDataException("pack.mcmeta 文件过大。");
        if (kind == InstanceResourceKind.DataPack && !archive.Entries.Any(e => e.FullName.StartsWith("data/", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("未找到数据包的 data 目录。");
        using var stream = entry.Open();
        return DescribePack(stream);
    }

    private InstanceResourceEntry DescribeResource(InstanceResourceEntry item)
    {
        if (item.Kind == InstanceResourceKind.Screenshot || item.CanEnterFolder) return item;
        var date = item.ModifiedAt.UtcDateTime;
        if (!item.IsDirectory && _resourceMetadata.TryGetValue(item.FilePath, out var meta)
            && meta.Size == item.SizeBytes && meta.LastWrite == date)
            return item with { Description = meta.Description, Issue = meta.Issue };

        string? issue = null, description = null;
        try { description = InspectPack(item.FilePath, item.Kind); }
        catch (InvalidDataException ex) { issue = ex.Message; }
        catch (JsonException) { issue = "无法解析 pack.mcmeta。"; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { issue = "暂时无法读取文件。"; }
        if (!item.IsDirectory)
        {
            if (_resourceMetadata.Count > 4096)
                foreach (var old in _resourceMetadata.Keys.Take(1024)) _resourceMetadata.TryRemove(old, out _);
            _resourceMetadata[item.FilePath] = new(item.SizeBytes, date, description, issue);
        }
        return item with { Description = description, Issue = issue };
    }

    public async Task<ImmutableArray<InstanceResourceEntry>> GetDatapackResourcesAsync(Guid instanceId, string savePath,
        CancellationToken ct = default)
    {
        var all = await GetSaveDatapacksAsync(instanceId, savePath, ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var result = ImmutableArray.CreateBuilder<InstanceResourceEntry>(all.Length);
            foreach (var row in all)
            {
                ct.ThrowIfCancellationRequested();
                if (File.GetAttributes(row.FilePath).HasFlag(FileAttributes.ReparsePoint)) continue;
                result.Add(DescribeResource(new(row.Name, row.FilePath, InstanceResourceKind.DataPack, row.SizeBytes,
                    File.GetLastWriteTimeUtc(row.FilePath), row.IsEnabled) { IsDirectory = Directory.Exists(row.FilePath) }));
            }
            return result.ToImmutable();
        }, ct).ConfigureAwait(false);
    }

    public async Task<int> ImportDatapacksAsync(Guid instanceId, string savePath, IEnumerable<string> files, CancellationToken ct = default)
    {
        var game = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var world = ValidateSavePath(game, savePath);
        var folder = DirectChild(world, Path.Combine(world, "datapacks"), "无效的数据包目录。");
        Directory.CreateDirectory(folder);
        var imports = files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in imports)
        {
            ct.ThrowIfCancellationRequested();
            var name = VersionProfile.RequireName(Path.GetFileName(path));
            var enabled = name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? name[..^9] : name;
            if (!enabled.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("请选择 ZIP 数据包。");
            if (!targets.Add(enabled) || File.Exists(Path.Combine(folder, enabled)) || File.Exists(Path.Combine(folder, enabled + ".disabled")))
                throw new IOException($"数据包「{enabled}」已存在，请重命名后再导入。");
            await Task.Run(() => InspectPack(path, InstanceResourceKind.DataPack), ct).ConfigureAwait(false);
        }
        foreach (var path in imports) await ImportLocalFileAsync(path, folder, ct).ConfigureAwait(false);
        return imports.Count;
    }

    public async Task<ImmutableArray<InstanceResourceEntry>> CheckResourceUpdatesAsync(Guid instanceId, InstanceResourceKind kind,
        string? savePath = null, CancellationToken ct = default, string? schematicFolder = null)
    {
        if (kind == InstanceResourceKind.Screenshot) throw new InvalidOperationException("截图不支持检查更新。");
        var game = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var resources = kind == InstanceResourceKind.DataPack
            ? await GetDatapackResourcesAsync(instanceId, savePath ?? throw new InvalidDataException("请选择存档。"), ct).ConfigureAwait(false)
            : await GetResourcesAsync(instanceId, kind, ct, schematicFolder).ConfigureAwait(false);
        var files = resources.Where(entry => !entry.IsDirectory).Select(entry => new ModEntry(entry.Name, entry.Name,
            entry.Name, entry.FilePath, "", entry.IsActive) { SizeBytes = entry.SizeBytes, ModifiedUtc = entry.ModifiedAt.UtcDateTime });
        var checkedFiles = await CheckLocalUpdatesAsync(game, [.. files], kind, ct).ConfigureAwait(false);
        var byPath = checkedFiles.ToDictionary(m => m.FilePath, StringComparer.OrdinalIgnoreCase);
        return resources.Select(row =>
        {
            if (!byPath.TryGetValue(row.FilePath, out var update)) return row;
            if (update.HasUpdate && (!AllowedResourceFile(kind, update.UpdateFileName ?? "")
                || update.UpdateSha1 is null && update.UpdateFingerprint is null))
                update = update with { UpdateDownloadUrl = null, AvailableUpdateVersion = null };
            return row with { Update = update };
        }).ToImmutableArray();
    }

    private static bool AllowedResourceFile(InstanceResourceKind kind, string name) => kind switch
    {
        InstanceResourceKind.ShaderPack or InstanceResourceKind.ResourcePack or InstanceResourceKind.DataPack
            => name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
        InstanceResourceKind.Schematic => Path.GetExtension(name).ToLowerInvariant() is ".litematic" or ".schem" or ".schematic" or ".nbt",
        _ => false
    };

    public async Task UpdateResourceAsync(Guid instanceId, InstanceResourceEntry resource, CancellationToken ct = default)
    {
        if (resource.Update is not { HasUpdate: true, CurrentSha1: not null } update || resource.IsDirectory
            || !AllowedResourceFile(resource.Kind, update.UpdateFileName ?? "") || !AllowedResourceFile(resource.Kind, resource.Name)
            || update.UpdateSha1 is null && update.UpdateFingerprint is null)
            throw new InvalidDataException("请先检查资源更新。");
        var game = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        await RequireUpdatesEnabledAsync(instanceId, ct).ConfigureAwait(false);
        var path = resource.Kind == InstanceResourceKind.DataPack
            ? ValidDatapackPath(game, resource.FilePath) : ValidResourcePath(game, resource);
        if (!path.Equals(update.FilePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新目标与本地文件不匹配。");
        // Settings and world data refer to packs by exact filename. Keep that reference intact.
        await ReplaceAssetAsync(path, path, update, ct, resource.Kind).ConfigureAwait(false);
        _resourceMetadata.TryRemove(path, out _);
    }
}
