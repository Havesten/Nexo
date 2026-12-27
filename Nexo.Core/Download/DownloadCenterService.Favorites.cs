using System.Collections.Immutable;
using System.Text.Json;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Storage;

namespace Nexo.Core.Download;

public sealed partial class DownloadCenterService
{
    private sealed record StoredFavorites(ImmutableArray<FavoriteFolder> Folders);
    private static string FavoritesPath => Path.Combine(NexoPaths.DataRoot, "download-favorites.json");

    public async Task<ImmutableArray<ResourceSearchItem>> GetFavoritesAsync(CancellationToken ct = default) =>
        [.. (await GetFavoriteFoldersAsync(ct).ConfigureAwait(false)).SelectMany(f => f.Items).DistinctBy(ProjectKey)];

    private static (string, string) ProjectKey(ResourceSearchItem item) => (item.Source, item.Id);

    // Older launchers saved only project identifiers. Resolve them on opening Favorites,
    // outside the write lock, retaining notes and any changes made while requests were pending.
    public async Task ResolveImportedFavoritesAsync(CancellationToken ct = default)
    {
        var saved = await GetFavoriteFoldersAsync(ct).ConfigureAwait(false);
        var links = saved.SelectMany(f => f.Items).Where(i => i.Loader == "project")
            .Select(i => new ResourceProjectLink(i.Source, "project", i.Id)).Distinct().ToArray();
        if (links.Length == 0) return;
        var resolved = (await ResolveProjectsAsync(links, ct).ConfigureAwait(false)).ToDictionary(ProjectKey);
        if (resolved.Count == 0) return;
        await ModifyFavoritesAsync(folders =>
        {
            var changed = false;
            for (var i = 0; i < folders.Count; i++)
            {
                var folder = folders[i];
                var items = folder.Items.ToBuilder();
                for (var j = 0; j < items.Count; j++)
                {
                    if (items[j].Loader != "project" || !resolved.TryGetValue(ProjectKey(items[j]), out var item)) continue;
                    items[j] = NormalizeFavorite(item with { FavoriteNote = items[j].FavoriteNote });
                    changed = true;
                }
                folders[i] = folder with { Items = items.ToImmutable() };
            }
            return changed;
        }, ct).ConfigureAwait(false);
    }

    public async Task<ImmutableArray<FavoriteFolder>> GetFavoriteFoldersAsync(CancellationToken ct = default)
    {
        await _favLock.WaitAsync(ct).ConfigureAwait(false);
        try { return await ReadFavoritesAsync(ct).ConfigureAwait(false); }
        finally { _favLock.Release(); }
    }

    private async Task<ImmutableArray<FavoriteFolder>> ReadFavoritesAsync(CancellationToken ct)
    {
        if (!_favoriteFolders.IsDefault) return _favoriteFolders;
        var first = new FavoriteFolder("default", "默认收藏夹", []);
        if (!LauncherStore.Exists(FavoritesPath)) return _favoriteFolders = [first];
        try
        {
            using var json = JsonDocument.Parse(await LauncherStore.ReadAsync(FavoritesPath, ct).ConfigureAwait(false));
            var root = json.RootElement;
            ImmutableArray<FavoriteFolder> folders = root.ValueKind == JsonValueKind.Array
                ? [first with { Items = root.Deserialize<ImmutableArray<ResourceSearchItem>>() }]
                : root.Deserialize<StoredFavorites>()?.Folders ?? [];
            if (folders.IsDefaultOrEmpty || folders.Any(f => f is null || string.IsNullOrWhiteSpace(f.Id)
                || string.IsNullOrWhiteSpace(f.Name) || f.Items.IsDefault || f.Items.Any(i => i is null || string.IsNullOrWhiteSpace(i.Id)))
                || folders.DistinctBy(f => f.Id).Count() != folders.Length) throw new JsonException();
            return _favoriteFolders = [.. folders.Select(f => f with { Items = [.. f.Items.Select(NormalizeFavorite).DistinctBy(ProjectKey)] })];
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("收藏文件无法读取，原文件已保留。", ex);
        }
    }

    private async Task ModifyFavoritesAsync(Func<List<FavoriteFolder>, bool> change, CancellationToken ct)
    {
        await _favLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var folders = (await ReadFavoritesAsync(ct).ConfigureAwait(false)).ToList();
            if (!change(folders)) return;
            var data = new StoredFavorites([.. folders]);
            NexoPaths.EnsureAll();
            await LauncherStore.WriteAsync(FavoritesPath, JsonSerializer.Serialize(data), ct).ConfigureAwait(false);
            _favoriteFolders = data.Folders;
        }
        finally { _favLock.Release(); }
    }

    private static int FolderIndex(List<FavoriteFolder> folders, string id)
    {
        var index = folders.FindIndex(x => x.Id == id);
        return index >= 0 ? index : throw new InvalidOperationException("该收藏夹已被移除，请重新选择。");
    }

    public async Task<string> SaveFavoriteFolderAsync(string? id, string name, CancellationToken ct = default)
    {
        name = name.Trim();
        if (name.Length is 0 or > 80 || name.Any(char.IsControl))
            throw new ArgumentException("请输入 1 至 80 个字符的收藏夹名称。");
        var key = id ?? Guid.NewGuid().ToString("N");
        await ModifyFavoritesAsync(folders =>
        {
            if (folders.Any(f => f.Id != key && f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("已有同名收藏夹。");
            if (id is null) folders.Add(new(key, name, []));
            else
            {
                var index = FolderIndex(folders, id);
                folders[index] = folders[index] with { Name = name };
            }
            return true;
        }, ct).ConfigureAwait(false);
        return key;
    }

    public Task DeleteFavoriteFolderAsync(string id, CancellationToken ct = default) => ModifyFavoritesAsync(folders =>
    {
        if (folders.Count <= 1) throw new InvalidOperationException("请至少保留一个收藏夹。");
        folders.RemoveAt(FolderIndex(folders, id));
        return true;
    }, ct);

    public async Task<bool> ToggleFavoriteAsync(ResourceSearchItem item, CancellationToken ct = default)
    {
        var folders = await GetFavoriteFoldersAsync(ct).ConfigureAwait(false);
        return await ToggleFavoriteInFolderAsync(folders[0].Id, item, ct).ConfigureAwait(false);
    }

    public async Task<bool> ToggleFavoriteInFolderAsync(string folderId, ResourceSearchItem item, CancellationToken ct = default)
    {
        var added = false;
        await ModifyFavoritesAsync(folders =>
        {
            var index = FolderIndex(folders, folderId);
            var folder = folders[index];
            var existing = folder.Items.FirstOrDefault(i => ProjectKey(i) == ProjectKey(item));
            added = existing is null;
            folders[index] = folder with
            {
                Items = existing is null ? folder.Items.Insert(0, NormalizeFavorite(item with { FavoriteNote = null })) : folder.Items.Remove(existing)
            };
            return true;
        }, ct).ConfigureAwait(false);
        return added;
    }

    public async Task<int> ChangeFavoritesAsync(string folderId, IEnumerable<ResourceSearchItem> items, bool add, CancellationToken ct = default)
    {
        var selected = items.DistinctBy(ProjectKey).ToArray();
        var count = 0;
        await ModifyFavoritesAsync(folders =>
        {
            var index = FolderIndex(folders, folderId);
            var folder = folders[index];
            var keys = (add ? folder.Items.AsEnumerable() : selected).Select(ProjectKey).ToHashSet();
            var output = add
                ? selected.Where(x => !keys.Contains(ProjectKey(x))).Select(x => NormalizeFavorite(x with { FavoriteNote = null })).Concat(folder.Items)
                : folder.Items.Where(x => !keys.Contains(ProjectKey(x)));
            var next = output.ToImmutableArray();
            count = Math.Abs(next.Length - folder.Items.Length);
            folders[index] = folder with { Items = next };
            return count != 0;
        }, ct).ConfigureAwait(false);
        return count;
    }

    public Task SetFavoriteNoteAsync(string folderId, ResourceSearchItem item, string note, CancellationToken ct = default) =>
        ModifyFavoritesAsync(folders =>
        {
            var index = FolderIndex(folders, folderId);
            var folder = folders[index];
            var existing = folder.Items.FirstOrDefault(i => ProjectKey(i) == ProjectKey(item))
                ?? throw new InvalidOperationException("请先将此项目添加到当前收藏夹。");
            var normalized = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
            folders[index] = folder with { Items = folder.Items.Replace(existing, existing with { FavoriteNote = normalized }) };
            return true;
        }, ct);

    public static string GetShareCode(IEnumerable<ResourceSearchItem> items) =>
        JsonSerializer.Serialize(items.Select(i => i.Id).Where(ResourceProjectLink.ValidIdentifier).Distinct().ToArray());

    public static ImmutableArray<ResourceProjectLink> ParseShareCode(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1_048_576) return [];
        try
        {
            var ids = JsonSerializer.Deserialize<string[]>(text);
            if (ids is null || ids.Any(id => id is null || !ResourceProjectLink.ValidIdentifier(id))) return [];
            return [.. ids.Distinct().Select(id =>
                new ResourceProjectLink(id.All(char.IsAsciiDigit) ? "CurseForge" : "Modrinth", "project", id))];
        }
        catch (JsonException) { return []; }
    }
}
