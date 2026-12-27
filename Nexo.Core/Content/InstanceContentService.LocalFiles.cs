using System.Security.Cryptography;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private readonly GlobalBandwidthLimiter _contentLimiter;

    private static string DirectChild(string root, string path, string message)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!string.Equals(Path.GetDirectoryName(full), Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(message);
        if ((File.Exists(full) || Directory.Exists(full)) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("无法直接更改链接文件，请在资源管理器中操作。");
        return full;
    }

    private static string EnabledModName(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".disabled" => path[..^9],
        ".old" => path[..^4],
        _ => path
    };

    internal static string SchematicDirectory(GameInstance instance, string? relative)
    {
        var dir = DirectChild(instance.GameDirectory, Path.Combine(instance.GameDirectory, "schematics"), "投影目录无效。");
        if (string.IsNullOrEmpty(relative)) return dir;
        if (Path.IsPathRooted(relative)) throw new InvalidDataException("投影目录无效。");
        foreach (var segment in relative.Split(['/', '\\']))
        {
            dir = DirectChild(dir, Path.Combine(dir, VersionProfile.RequireName(segment)), "投影目录无效。");
            if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("投影目录已移动或删除，请返回上一级。");
        }
        return dir;
    }

    private static string ValidModPath(GameInstance instance, string path)
    {
        var mods = Path.GetFullPath(Path.Combine(instance.GameDirectory, "mods"));
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        if (parent is not null && !MinecraftVersionHelper.IsAtLeast(instance.GameVersion, "1.13")
            && Path.GetFileName(parent).Equals(instance.GameVersion, StringComparison.OrdinalIgnoreCase))
            mods = DirectChild(mods, parent, "该模组目录不属于当前实例。");
        var full = DirectChild(mods, path, "该模组不属于当前实例。");
        var enabled = EnabledModName(full);
        if (!enabled.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
            && !enabled.EndsWith(".litemod", StringComparison.OrdinalIgnoreCase)
            && !enabled.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择有效的模组文件。");
        return full;
    }

    private static string ValidDatapackPath(GameInstance instance, string path)
    {
        var container = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new InvalidDataException("数据包路径无效。");
        if (!Path.GetFileName(container).Equals("datapacks", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择世界内的数据包。");
        var world = ValidateSavePath(instance, Path.GetDirectoryName(container) ?? "");
        DirectChild(world, container, "数据包路径无效。");
        return DirectChild(container, path, "数据包路径无效。");
    }

    private static string ResourceFolder(InstanceResourceKind kind) => kind switch
    {
        InstanceResourceKind.ResourcePack => "resourcepacks",
        InstanceResourceKind.ShaderPack => "shaderpacks",
        InstanceResourceKind.Schematic => "schematics",
        InstanceResourceKind.Screenshot => "screenshots",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static string ValidResourcePath(GameInstance instance, InstanceResourceEntry item)
    {
        var root = DirectChild(instance.GameDirectory, Path.Combine(instance.GameDirectory, ResourceFolder(item.Kind)), "资源目录无效。");
        if (item.Kind == InstanceResourceKind.Schematic)
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(item.FilePath)) ?? throw new InvalidDataException("投影目录无效。");
            var relative = Path.GetRelativePath(root, parent);
            if (relative != ".") root = SchematicDirectory(instance, relative);
        }
        var full = DirectChild(root, item.FilePath, "资源文件不属于当前实例。");
        if (!Path.GetFileName(full).Equals(item.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("资源名称与文件不一致。");
        return full;
    }

    private static void SwitchFileState(string path, bool enabled)
    {
        var normal = EnabledModName(path);
        if (enabled == (path == normal)) return;
        var target = enabled ? normal : path + ".disabled";
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException($"「{Path.GetFileName(target)}」已存在，已保留两个文件。");
        if (File.Exists(path)) File.Move(path, target);
        else if (Directory.Exists(path)) Directory.Move(path, target);
    }

    public async Task SetModEnabledAsync(Guid instanceId, string filePath, bool enabled, CancellationToken ct = default)
    {
        using var usage = _instances.UseForDownload(instanceId);
        var instance = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        using var ownership = GamePathGuard.ForContent(instance);
        RequireNoModTrial(instance);
        var path = ValidModPath(instance, filePath);
        ct.ThrowIfCancellationRequested();
        if (File.Exists(path)) SwitchFileState(path, enabled);
    }

    public async Task DeleteModAsync(Guid instanceId, string filePath, CancellationToken ct = default)
    {
        using var usage = _instances.UseForDownload(instanceId);
        var instance = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        using var ownership = GamePathGuard.ForContent(instance);
        RequireNoModTrial(instance);
        var path = ValidModPath(instance, filePath);
        ct.ThrowIfCancellationRequested();
        if (File.Exists(path)) await RecycleLocalItemAsync(path, ct).ConfigureAwait(false);
    }

    public async Task UpdateModAsync(Guid instanceId, ModEntry mod, CancellationToken ct = default)
    {
        if (!mod.HasUpdate || string.IsNullOrWhiteSpace(mod.UpdateDownloadUrl) || string.IsNullOrWhiteSpace(mod.UpdateFileName)) return;
        using var usage = _instances.UseForDownload(instanceId);
        var inst = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        using var ownership = GamePathGuard.ForContent(inst);
        RequireNoModTrial(inst);
        await RequireUpdatesEnabledAsync(instanceId, ct).ConfigureAwait(false);
        if (ReadPlans(inst).Locked.Contains(mod.Id)) throw new InvalidOperationException($"{mod.DisplayName} 已锁定版本。");
        var original = ValidModPath(inst, mod.FilePath);
        var filename = VersionProfile.RequireName(mod.UpdateFileName);
        if (filename != EnabledModName(filename) || mod.IsEnabled != (original == EnabledModName(original)))
            throw new InvalidDataException("模组状态已改变，请重新检查更新。");
        var folder = Path.GetDirectoryName(original)!;
        var target = ValidModPath(inst, Path.Combine(folder, mod.IsEnabled ? filename : filename + Path.GetExtension(original)));
        await ReplaceAssetAsync(original, target, mod, ct).ConfigureAwait(false);
    }

    private async Task ReplaceAssetAsync(string original, string target, ModEntry update, CancellationToken ct,
        InstanceResourceKind? kind = null, string? stage = null)
    {
        if (!Uri.TryCreate(update.UpdateDownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("无效的资源下载地址。");
        var samePath = original.Equals(target, StringComparison.OrdinalIgnoreCase);
        if (!samePath && (File.Exists(target) || Directory.Exists(target)))
            throw new IOException($"目标文件「{Path.GetFileName(target)}」已存在，已保留原文件。");
        var originalInfo = new FileInfo(original);
        if (!originalInfo.Exists) throw new FileNotFoundException("原文件已移除，请重新检查更新。", original);
        var originalStamp = new ExportSource(original, originalInfo.Name, originalInfo.Length, originalInfo.LastWriteTimeUtc);
        var tmp = Path.Combine(originalInfo.DirectoryName!, ".nexo-update-" + Guid.NewGuid().ToString("N") + ".tmp");
        var config = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        using var scope = InstallTransferScope.Current is null
            ? new InstallTransferScope(_ => Task.CompletedTask, _contentLimiter, config.BandwidthLimitKbps) : null;
        try
        {
            if (!await DownloadFileWithVerificationAsync([uri.AbsoluteUri], tmp, update.UpdateSha1, update.UpdateSize, ct,
                    verifyJar: kind is null).ConfigureAwait(false))
                throw new InvalidDataException("更新文件下载或校验失败，已保留原文件。");
            if (kind is { } resourceKind)
                await Task.Run(() => InspectPack(tmp, resourceKind), ct).ConfigureAwait(false);
            if (update.UpdateFingerprint is { } expected)
            {
                var info = new FileInfo(tmp);
                var asset = await HashAssetAsync(new ExportSource(tmp, info.Name, info.Length, info.LastWriteTimeUtc),
                    true, false, ct).ConfigureAwait(false);
                if (asset.Fingerprint != expected) throw new InvalidDataException("更新文件指纹不匹配，已保留原文件。");
            }
            originalStamp.CheckUnchanged();
            if (update.CurrentSha1 is { } digest)
            {
                await using var stream = File.OpenRead(original);
                var actual = Convert.ToHexString(await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false));
                if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("本地文件已改变，请重新检查更新。");
            }
            ct.ThrowIfCancellationRequested();
            originalStamp.CheckUnchanged();
            if (stage != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(stage)!);
                File.Move(tmp, stage);
            }
            else if (samePath) File.Replace(tmp, original, null);
            else
            {
                // Commit the verified file before retiring the original. Never overwrite a sibling.
                File.Move(tmp, target);
                try { originalStamp.CheckUnchanged(); File.Delete(original); }
                catch
                {
                    try { File.Delete(target); } catch (IOException) { }
                    throw;
                }
            }
        }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
    }

}
