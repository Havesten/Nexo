using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    public async Task ApplyComponentsAsync(Guid instanceId, ImmutableArray<LoaderInfo> selection,
        ImmutableArray<CompanionModDownload> companions, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var current = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var declared = current.Loaders.ToList();
        if (selection.Any(x => x.Type == LoaderType.Vanilla)) declared.Clear();
        foreach (var item in selection)
        {
            if (Primary(item)) declared.RemoveAll(Primary);
            declared.RemoveAll(x => x.Type == item.Type);
            declared.Add(item);
        }
        await EditInstanceAsync(current, current.GameVersion, declared.ToImmutableArray(), companions,
            !selection.IsDefaultOrEmpty, progress, ct).ConfigureAwait(false);
    }

    // A complete selection, including an empty one, replaces the old component list.
    public async Task ModifyInstanceAsync(Guid instanceId, string gameVersion, ImmutableArray<LoaderInfo> loaders,
        ImmutableArray<CompanionModDownload> companions, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var current = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        await EditInstanceAsync(current, VersionProfile.RequireName(gameVersion), loaders, companions,
            true, progress, ct).ConfigureAwait(false);
    }

    Task IInstanceContentService.ModifyReservedAsync(InstanceModification change, GameInstallWorkspace.PathLease reservation,
        IProgress<OperationProgress> progress, CancellationToken ct) =>
        EditInstanceAsync(change.Original, change.GameVersion, change.Loaders, change.Companions, true, progress, ct, reservation);

    private static bool Primary(LoaderInfo item) =>
        item.Type is not (LoaderType.OptiFine or LoaderType.LiteLoader or LoaderType.Vanilla);

    private async Task EditInstanceAsync(GameInstance current, string gameVersion, ImmutableArray<LoaderInfo> selection,
        ImmutableArray<CompanionModDownload> companions, bool installCore, IProgress<OperationProgress>? progress, CancellationToken ct,
        GameInstallWorkspace.PathLease? reservation = null)
    {
        var loaders = selection.Where(x => x.Type != LoaderType.Vanilla).ToImmutableArray();
        if (loaders.Any(x => !Enum.IsDefined(x.Type)) || loaders.Count(Primary) > 1 ||
            loaders.DistinctBy(x => x.Type).Count() != loaders.Length)
            throw new InvalidDataException("请选择一组兼容的加载器。");
        var cfg = await _settings.GetAsync(ct).ConfigureAwait(false);
        var root = current.MinecraftRoot(cfg.Download.DefaultMinecraftDirectory);
        if (reservation is null) await _instances.ValidateEditAsync(current, ct).ConfigureAwait(false);
        var target = current with { GameVersion = gameVersion, Loaders = loaders };
        using var workspace = GameInstallWorkspace.Edit(root, target, reservation);
        RequireNoModTrial(current);
        var prepared = current;
        if (installCore)
        {
            GameInstance staged;
            if (_prepareImportedRuntime is not null)
            {
                staged = workspace.Instance with { Loaders = loaders.Insert(0, new(LoaderType.Vanilla, gameVersion)) };
                await _prepareImportedRuntime(staged, staged.Loaders, progress, ct).ConfigureAwait(false);
            }
            else staged = await PrepareRuntimeAsync(workspace, loaders, progress, ct, coreStart: 2).ConfigureAwait(false);
            var path = Path.Combine(staged.Directory, workspace.VersionName);
            var profile = VersionProfile.Read(path + ".json");
            if (profile.GameVersion != gameVersion || new FileInfo(path + ".jar").Length <= 0)
                throw new InvalidDataException("安装器生成的游戏版本或客户端文件无效。");
            prepared = target with
            {
                Loaders = staged.Loaders, HasVersionFile = true, ProfileError = null,
                VersionKind = profile.Kind, ReleasedAt = profile.ReleasedAt
            };
            var setup = await _versionSettings.GetAsync(current.Id, ct).ConfigureAwait(false);
            prepared = prepared with { SharedDirectory = InstanceService.ResolveEffectiveIsolation(prepared, setup, cfg) ? null : root };
            TrackOptiFineReplacement(current, prepared, workspace);
        }
        var installed = companions.IsDefaultOrEmpty ? [] :
            await ReadCompanionsAsync(prepared.GameDirectory, ct).ConfigureAwait(false);
        using var files = InstallTransferScope.TrackFiles(companions.Length);
        foreach (var mod in companions)
        {
            await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
            var previous = installed.Where(x => x.Kind == mod.Kind).ToArray();
            if (mod.Sha1 is { Length: 40 } && previous.Any(x =>
                    x.Sha1.Equals(mod.Sha1, StringComparison.OrdinalIgnoreCase)))
            {
                files?.Completed();
                continue;
            }
            if (previous.Length > 1)
                throw new IOException($"发现多个 {mod.DisplayName} 文件，请先在模组管理中处理重复模组。");
            if (previous.Length == 1) workspace.ReplaceMod(previous[0].FileName, prepared.GameDirectory,
                expectedSize: previous[0].Size, expectedWrite: previous[0].WriteUtc);
            progress?.Report(new("安装附加模组", 96, 100, $"正在安装 {mod.DisplayName}…"));
            await DownloadModFileToInstanceAsync(workspace.Instance.Directory, mod.DownloadUrl, mod.FileName, ct, mod.Sha1, mod.Size)
                .ConfigureAwait(false);
            if (mod.Kind is not null && ReadCompanion(Path.Combine(workspace.Instance.Directory, "mods", mod.FileName), out _).Kind != mod.Kind)
                throw new InvalidDataException($"下载的模组与所选 {mod.DisplayName} 不匹配。");
            files?.Completed();
        }
        await InstallTransferScope.BeginCommitAsync(ct).ConfigureAwait(false);
        progress?.Report(new("应用更改", 98, 100, "正在备份原核心并应用更改…"));
        await _instances.CommitEditAsync(current, prepared, workspace, ct).ConfigureAwait(false);
        progress?.Report(new("安装完成", 100, 100, $"已更新 {current.Name} 的组件与启动配置"));
    }

    private static string OptiFineModName(string game, string patch)
    {
        var clean = patch.Replace('/', '_').Replace('\\', '_').Replace(' ', '_');
        return $"{(clean.Contains("pre", StringComparison.OrdinalIgnoreCase) ? "preview_" : "")}OptiFine_{game}_{clean}.jar";
    }

    private static void TrackOptiFineReplacement(GameInstance current, GameInstance target, GameInstallWorkspace workspace)
    {
        if (!current.HasModLoader || !string.Equals(current.GameDirectory, target.GameDirectory, StringComparison.OrdinalIgnoreCase)
            || current.Loaders.FirstOrDefault(l => l.Type == LoaderType.OptiFine) is not { } opti) return;
        var file = OptiFineModName(current.GameVersion, opti.Version);
        var folder = current.Loaders.Any(l => l.Type == LoaderType.LiteLoader) ? current.GameVersion : null;
        if (current.SharedDirectory is not null && !target.Loaders.Any(l => l.Type == LoaderType.OptiFine)) return;
        var path = Path.Combine(current.GameDirectory, "mods", folder ?? "", file);
        if (!File.Exists(path) || !LauncherCleanup.SafePath(new FileInfo(path).Directory, current.GameDirectory)) return;
        using var zip = ZipFile.OpenRead(path);
        if (zip.GetEntry("optifine/Installer.class") is not null || zip.GetEntry("optifine/OptiFineClassTransformer.class") is not null)
            workspace.ReplaceMod(file, target.GameDirectory, folder);
    }

    public async Task<ImmutableArray<InstalledCompanion>> GetInstalledCompanionsAsync(Guid instanceId, CancellationToken ct = default)
    {
        var current = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        return await ReadCompanionsAsync(current.GameDirectory, ct, preview: true).ConfigureAwait(false);
    }

    // Only the install tab reuses a snapshot. File replacement must always verify
    // top-level metadata and hash again, even if a timestamp was preserved.
    private volatile Dictionary<ArchiveStamp, InstalledCompanion?>? _companionSnapshot;

    private Task<ImmutableArray<InstalledCompanion>> ReadCompanionsAsync(string directory, CancellationToken ct, bool preview = false) =>
        Task.Run(async () =>
        {
            var result = ImmutableArray.CreateBuilder<InstalledCompanion>();
            var mods = new DirectoryInfo(Path.Combine(directory, "mods"));
            if (!LauncherCleanup.SafePath(mods, directory)) return result.ToImmutable();
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            var previous = preview ? _companionSnapshot : null;
            var times = preview ? ChangeTimes(mods.FullName, ct) : null;
            var cache = preview ? new Dictionary<ArchiveStamp, InstalledCompanion?>() : null;
            foreach (var file in mods.EnumerateFiles("*.jar", options))
            {
                ct.ThrowIfCancellationRequested();
                var identity = times?.GetValueOrDefault(file.Name) ?? default;
                var stamp = new ArchiveStamp(file.FullName, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc, identity.Change, identity.Id);
                if (previous is null || !previous.TryGetValue(stamp, out var companion))
                {
                    var (kind, version) = ReadCompanion(file.FullName, out var read);
                    if (!read) continue;
                    companion = null;
                    if (kind is not null)
                    {
                        await using var stream = file.OpenRead();
                        var hash = Convert.ToHexStringLower(await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false));
                        companion = new(kind, version ?? file.Name, file.Name, hash, file.Length) { WriteUtc = stamp.WriteUtc };
                    }
                }
                if (cache is not null) cache[stamp] = companion;
                if (companion is not null) result.Add(companion);
            }
            ct.ThrowIfCancellationRequested();
            if (cache is not null) _companionSnapshot = cache;
            return result.ToImmutable();
        }, ct);

    // Only inspect the top-level metadata. Embedded modules are not upgrade targets.
    private static (string? Kind, string? Version) ReadCompanion(string path, out bool read)
    {
        read = true;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            if (zip.GetEntry("fabric.mod.json") is not { Length: > 0 and <= 1048576 } entry) return default;
            using var stream = entry.Open();
            using var doc = JsonDocument.Parse(stream, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var id)) return default;
            var kind = id.GetString() switch
            {
                "fabric" or "fabric-api" => "fabric-api",
                "legacy-fabric" or "legacy-fabric-api" => "legacy-fabric-api",
                "optifabric" => "optifabric",
                _ => null
            };
            return (kind, root.TryGetProperty("version", out var version) ? version.GetString() : null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or NotSupportedException) { read = false; return default; }
    }
}
