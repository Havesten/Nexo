using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

public sealed partial class InstanceService
{
    // Existing local version settings live outside .minecraft. Allocate new identities and
    // copy them as part of the transfer, while external folders still use normal discovery.
    public async Task<string> MigrateMinecraftDirectoryAsync(string source, string destination,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        source = NexoPaths.NormalizeMinecraftRoot(source);
        var target = GameTransfer.NewDestination(source, destination);
        using var sourceLease = GameInstallWorkspace.ReserveRootRemoval(source);
        using var targetLease = GameInstallWorkspace.ReserveRootRemoval(target);
        bool At(GameInstance item, string path) => MinecraftFolders.Comparer.Equals(item.MinecraftRoot(""), path);
        Guid[] ids;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
            if (_instances!.Any(i => At(i, target))) throw new IOException("目标位置已有关联版本。");
            ids = _instances!.Where(i => At(i, source)).Select(i => i.Id).ToArray();
            lock (_instanceUsers)
            {
                foreach (var id in ids) RequireIdle(id);
                _transferringIds.UnionWith(ids);
            }
        }
        finally { _lock.Release(); }

        // Copying assets can take minutes. Keep unrelated queries and settings changes responsive.
        // Lock the index again only while publishing the new identities and renaming the stage.
        List<GameInstance>? previous = null;
        var copies = new List<GameInstance>();
        var reserved = ids.ToHashSet();
        var saved = false;
        try
        {
            return await GameTransfer.MigrateAsync(source, target, progress, ct, async stage =>
            {
                await _lock.WaitAsync(ct).ConfigureAwait(false);
                previous = _instances!;
                if (previous.Any(i => At(i, target))) throw new IOException("目标位置已有关联版本。");
                foreach (var original in previous.Where(i => At(i, source)))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!reserved.Contains(original.Id)) throw new IOException("版本列表已变化，请重新迁移。");
                    var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(original.Directory));
                    if (!Directory.Exists(Path.Combine(stage, "versions", folder))) continue;
                    var copy = original with { Id = Guid.NewGuid(), Directory = Path.Combine(target, "versions", folder),
                        SharedDirectory = null };
                    copies.Add(copy);
                    var setup = await _setups.GetAsync(original.Id, ct).ConfigureAwait(false);
                    if (setup != new VersionSetup())
                        await _setups.SaveAsync(copy.Id, setup, ct).ConfigureAwait(false);
                }
                if (copies.Count == 0) return;
                _instances = [..previous, ..copies];
                await SaveUnlockedAsync(ct).ConfigureAwait(false);
                saved = true;
            }).ConfigureAwait(false);
        }
        catch
        {
            if (previous is not null) _instances = previous;
            if (saved) await SaveUnlockedAsync(CancellationToken.None).ConfigureAwait(false);
            foreach (var copy in copies) await _setups.ResetAsync(copy.Id, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            lock (_instanceUsers) _transferringIds.ExceptWith(ids);
            if (previous is not null) _lock.Release();
        }
    }
}
