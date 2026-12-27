using Nexo.Core.Contracts.Instances;

namespace Nexo.Core.Minecraft;

public sealed partial class InstanceService
{
    private async Task<int> ValidateEditUnlockedAsync(GameInstance original, CancellationToken ct)
    {
        await EnsureLoadedUnlockedAsync(ct).ConfigureAwait(false);
        var index = _instances!.FindIndex(x => x.Id == original.Id);
        if (index < 0) throw new KeyNotFoundException("找不到这个版本。");
        var current = _instances[index];
        if (!string.Equals(current.Directory, original.Directory, StringComparison.OrdinalIgnoreCase)
            || current.GameVersion != original.GameVersion || !current.Loaders.SequenceEqual(original.Loaders))
            throw new IOException("版本信息已变更，请刷新后重试。");
        RequireIdle(current.Id);
        EnsureInstallationAvailable(current);
        var dir = VersionDirectory(current);
        var dependent = await Task.Run(() => Dependents(dir, ct).FirstOrDefault().File, ct).ConfigureAwait(false);
        if (dependent is not null)
            throw new IOException($"「{dependent.Directory!.Name}」依赖这个版本，请单独安装新版本。");
        return index;
    }

    async Task IInstanceService.ValidateEditAsync(GameInstance current, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try { await ValidateEditUnlockedAsync(current, ct).ConfigureAwait(false); }
        finally { _lock.Release(); }
    }

    // Keep the index lock only for validation and publication. Other operations can
    // refresh the list while the installer downloads files, never during a partial swap.
    async Task IInstanceService.CommitEditAsync(GameInstance current, GameInstance prepared,
        GameInstallWorkspace workspace, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var index = await ValidateEditUnlockedAsync(current, ct).ConfigureAwait(false);
            var original = _instances![index];
            var next = original with
            {
                GameVersion = prepared.GameVersion, Loaders = prepared.Loaders, Discovered = false,
                Modpack = prepared.Modpack, ModpackVersion = prepared.ModpackVersion,
                ReleasedAt = prepared.ReleasedAt, VersionKind = prepared.VersionKind, ProfileError = prepared.ProfileError,
                HasVersionFile = prepared.HasVersionFile,
                SummaryNote = original.SummaryNote == DiscoveryNote ? null : original.SummaryNote
            };
            var settings = await _globalSettings.GetAsync(ct).ConfigureAwait(false);
            var target = await HydrateAsync(next, settings, ct, countFiles: false).ConfigureAwait(false);
            if (!string.Equals(prepared.GameDirectory, target.GameDirectory, StringComparison.OrdinalIgnoreCase))
                throw new IOException("安装过程中版本隔离设置已变更，请刷新后重试。");
            RequireIdle(current.Id);
            await workspace.CommitEditAsync(target, async () =>
            {
                _instances[index] = next;
                try { await SaveUnlockedAsync(CancellationToken.None).ConfigureAwait(false); }
                catch { _instances[index] = original; throw; }
                _profileCache.Remove(next.Directory);
                _brokenProfiles.Remove(next.Directory);
            }, ct).ConfigureAwait(false);
        }
        finally { _lock.Release(); }
    }
}
