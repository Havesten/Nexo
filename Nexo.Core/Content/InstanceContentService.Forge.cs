using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    internal sealed record ForgeMappings(string RelativePath, string? OutputSha1, string? Tool, string Format);

    // Mirrored and official candidates with the same filename identify one Maven
    // artifact. A legacy branch with a different filename needs its own digest.
    internal static string? InstallerOrigin(string candidate, IReadOnlyList<string> sources)
    {
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var from)) return null;
        var name = Path.GetFileName(from.AbsolutePath);
        if (!name.EndsWith("-installer.jar", StringComparison.Ordinal)) return null;
        return sources.FirstOrDefault(source => Uri.TryCreate(source, UriKind.Absolute, out var url)
            && url is { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0,
                        Host: "maven.neoforged.net" or "maven.minecraftforge.net" }
            && Path.GetFileName(url.AbsolutePath) == name);
    }

    // Keep the repository checksum separate from downloaded jars. If the repository is
    // unavailable, never infer the expected digest from a file name or the mirror itself.
    internal async Task<string?> InstallerDigestAsync(string origin, DownloadSettings policy, CancellationToken ct)
    {
        if (InstallerOrigin(origin, [origin]) != origin) return null;
        ct.ThrowIfCancellationRequested();
        var current = await TryReadMavenDigestAsync(origin, policy, ct).ConfigureAwait(false);
        if (policy.SkipFileReuse) return current;
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(origin)));
        var directory = new DirectoryInfo(Path.Combine(NexoPaths.CacheDirectory, "installer-checksums"));
        var path = Path.Combine(directory.FullName, key + ".sha1");
        try
        {
            if (current == null)
            {
                if (LauncherCleanup.SafePath(directory, NexoPaths.DataRoot) &&
                    new FileInfo(path) is { Exists: true, Length: 40, LinkTarget: null })
                {
                    var digest = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
                    if (digest.Length == 40 && digest.All(char.IsAsciiHexDigit)) return digest;
                }
                return null;
            }
            directory.Create();
            if (!LauncherCleanup.SafePath(directory, NexoPaths.DataRoot)) return current;
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                await File.WriteAllTextAsync(temp, current, ct).ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return current;
    }

    // Only reuse an installer if the current catalogue or its original repository
    // gives us a checksum. The Java process always opens a private, verified copy.
    internal async Task<bool> StageInstallerAsync(string url, string installer, string? digest,
        DownloadSettings policy, CancellationToken ct)
    {
        if (digest is not null && (digest.Length != 40 || !digest.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("安装器校验信息格式无效。");
        var cache = digest is null || policy.SkipFileReuse ? null :
            Path.Combine(NexoPaths.CacheDirectory, "installers", digest.ToLowerInvariant() + ".jar");
        if (cache is not null && await GameFileReuse.TryCopyAsync(NexoPaths.DataRoot, cache, installer, null,
                digest!, InstallTransferScope.WaitAsync, ct).ConfigureAwait(false))
            return true;

        using (var slot = await TransferSlot.AcquireAsync(_launcherFactory.Connections(policy),
                   InstallTransferScope.WaitAsync, ct).ConfigureAwait(false))
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
            DownloadNetworkPolicy.ApplyHttpVersion(req, policy.HttpMode, smallOrBatch: false);
            using var header = CancellationTokenSource.CreateLinkedTokenSource(ct);
            header.CancelAfter(TimeSpan.FromSeconds(DownloadNetworkPolicy.IsMirror(req.RequestUri!) ? 10 : 25));
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, header.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var transfer = InstallTransferScope.Current;
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var controlled = new TaskControlledHttpHandler.TaskControlledReadStream(src, ct,
                slot.WaitAsync, transfer?.BytesReceived, transfer?.Limiter ?? _contentLimiter,
                transfer?.LimitKbps ?? policy.BandwidthLimitKbps);
            await using var dst = new FileStream(installer, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
            await VerifiedTransfer.CopyAsync(controlled, dst, resp.Content.Headers.ContentLength, digest, ct,
                maxBytes: 256L * 1024 * 1024).ConfigureAwait(false);
        }

        if (new FileInfo(installer).Length < 64 * 1024 || !IsJarArchive(installer))
            throw new InvalidDataException("安装器文件不完整或格式异常。");
        if (cache is not null)
        {
            try
            {
                var directory = Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                if (LauncherCleanup.SafePath(directory, NexoPaths.DataRoot))
                    await CopyFileAtomicAsync(installer, cache, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    internal static ForgeMappings? ReadForgeMappings(JsonElement profile)
    {
        if (!profile.TryGetProperty("data", out var data) || !data.TryGetProperty("MOJMAPS", out var maps)
            || !maps.TryGetProperty("client", out var client) || client.GetString() is not { Length: > 2 } coordinate) return null;
        var path = BuildMavenRelativePath(coordinate.Trim('[', ']'))
            ?? throw new InvalidDataException("加载器的客户端映射坐标无效。");
        _ = ResolveLibraryFile("", path);
        string? hash = null;
        if (data.TryGetProperty("MOJMAPS_SHA", out var hashes) && hashes.TryGetProperty("client", out var value))
        {
            hash = value.GetString()?.Trim('\'');
            if (hash is not { Length: 40 } || !hash.All(char.IsAsciiHexDigit)) hash = null;
        }

        if (profile.TryGetProperty("processors", out var steps))
        {
            foreach (var step in steps.EnumerateArray())
            {
                if (!step.TryGetProperty("args", out var args)) continue;
                var list = args.EnumerateArray().Select(x => x.GetString()).ToArray();
                if (!list.Contains("DOWNLOAD_MOJMAPS") || !list.Contains("{MOJMAPS}")) continue;
                if (!list.Contains("--sanitize")) break;
                var index = Array.IndexOf(list, "--format");
                var format = index >= 0 && index + 1 < list.Length ? list[index + 1] ?? "TSRG" : "TSRG";
                if (step.TryGetProperty("classpath", out var cp))
                {
                    foreach (var entry in cp.EnumerateArray())
                    {
                        var tool = entry.GetString();
                        if (tool is null || !tool.StartsWith("net.minecraftforge:srgutils:", StringComparison.Ordinal)
                            && !tool.StartsWith("net.neoforged:srgutils:", StringComparison.Ordinal)) continue;
                        return new(path, hash, tool, format);
                    }
                }
                // An unknown processor must run unmodified. Raw Mojang mappings are not a TSRG file.
                return null;
            }
        }
        return new(path, hash, null, "");
    }

    private async Task<bool> PrepareForgeLibrariesAsync(string installer, string mcVersion, string root, LoaderType type,
        JavaRuntimeInfo java, IProgress<OperationProgress>? progress, CancellationToken ct, bool server = false)
    {
        using var zip = ZipFile.OpenRead(installer);
        if (zip.GetEntry("install_profile.json") is not { } profileEntry)
            throw new InvalidDataException("安装器缺少安装清单。");
        using var input = profileEntry.Open();
        using var profile = await JsonDocument.ParseAsync(input, cancellationToken: ct).ConfigureAwait(false);
        var json = profile.RootElement;
        if (json.TryGetProperty("minecraft", out var mc) && mc.GetString() is { Length: > 0 } version && version != mcVersion)
            throw new InvalidDataException($"安装器仅适用于 Minecraft {version}。");
        var name = json.TryGetProperty("json", out var versionName) ? versionName.GetString()?.TrimStart('/') : null;
        await DownloadProfileLibrariesAsync(json, root, ct, "net.minecraftforge:forge:", prefetchOnly: true).ConfigureAwait(false);
        if (zip.GetEntry(name ?? "version.json") is { } versionEntry)
        {
            using var stream = versionEntry.Open();
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            await DownloadProfileLibrariesAsync(doc.RootElement, root, ct, "net.minecraftforge:forge:", prefetchOnly: true)
                .ConfigureAwait(false);
        }
        if (server || ReadForgeMappings(json) is not { } maps) return false;
        progress?.Report(new("准备映射", 935, 1000, $"正在校验 {type} 客户端映射…"));
        return await PrepareForgeMappingsAsync(maps, mcVersion, root, type, java, progress, ct).ConfigureAwait(false);
    }

    internal async Task<bool> PrepareForgeMappingsAsync(ForgeMappings maps, string mcVersion, string root, LoaderType type,
        JavaRuntimeInfo java, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
        var vanilla = Path.Combine(root, "versions", VersionProfile.RequireName(mcVersion), mcVersion + ".json");
        if (!File.Exists(vanilla)) return false;
        await using var source = File.OpenRead(vanilla);
        using var doc = await JsonDocument.ParseAsync(source, cancellationToken: ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("downloads", out var downloads)
            || !downloads.TryGetProperty("client_mappings", out var raw)) return false;
        var sha = raw.TryGetProperty("sha1", out var hash) ? hash.GetString() : null;
        if (sha is not { Length: 40 } || !sha.All(char.IsAsciiHexDigit)
            || !raw.TryGetProperty("url", out var uri) || !Uri.TryCreate(uri.GetString(), UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https")) return false;
        var size = raw.TryGetProperty("size", out var length) && length.TryGetInt64(out var bytes) ? bytes : (long?)null;
        var target = ResolveLibraryFile(root, maps.RelativePath);
        var expected = maps.Tool == null ? sha : maps.OutputSha1;
        var outputSize = maps.Tool == null ? size : null;
        if (maps.Tool == null && maps.OutputSha1 != null && !string.Equals(maps.OutputSha1, sha, StringComparison.OrdinalIgnoreCase))
            return false;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (expected != null)
        {
            if (await IsValidLibraryAsync(target, outputSize, expected, ct).ConfigureAwait(false)) return true;
            if (GameInstallWorkspace.GetSharedLibraryPath(root, maps.RelativePath) is { } shared &&
                await IsValidLibraryAsync(shared, outputSize, expected, ct).ConfigureAwait(false))
            {
                await CopyFileAtomicAsync(shared, target, ct).ConfigureAwait(false);
                return true;
            }
        }

        if (maps.Tool == null)
        {
            if (!await DownloadFileWithVerificationAsync([url.AbsoluteUri], target, sha, size, ct).ConfigureAwait(false))
                throw new IOException("客户端映射下载或校验失败。");
            return true;
        }
        var tool = ResolveLibraryFile(root, BuildMavenRelativePath(maps.Tool)
            ?? throw new InvalidDataException("映射转换工具坐标无效。"));
        if (!File.Exists(tool)) return false;
        var temp = target + "." + Guid.NewGuid().ToString("N");
        var input = temp + ".input";
        try
        {
            if (!await DownloadFileWithVerificationAsync([url.AbsoluteUri], input, sha, size, ct).ConfigureAwait(false))
                throw new IOException("客户端映射下载或校验失败。");
            await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
            var bridge = await LaunchAssets.EnsureAsync(LaunchAssets.LoaderBridge, ct).ConfigureAwait(false);
            var info = LoaderInstallerProcess.Create(java, root);
            LoaderInstallerProcess.AddBridge(info, bridge, tool);
            foreach (var arg in new[] { "convert", input, temp, maps.Tool.Split(':')[0], maps.Format })
                info.ArgumentList.Add(arg);
            if (!await new LoaderInstallerProcess(type, progress).RunAsync(info, true, ct).ConfigureAwait(false))
                return false;
            if (!await IsValidLibraryAsync(temp, null, expected, ct).ConfigureAwait(false))
                throw new InvalidDataException("转换后的客户端映射与加载器清单不匹配。");
            ct.ThrowIfCancellationRequested();
            File.Move(temp, target, true);
            return true;
        }
        finally
        {
            File.Delete(input);
            File.Delete(temp);
        }
    }

    private static async Task RunForgeInstallerAsync(string installer, string root, LoaderType type, JavaRuntimeInfo java,
        GlobalSettings settings, bool mapped, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var bridge = await LaunchAssets.EnsureAsync(LaunchAssets.LoaderBridge, ct).ConfigureAwait(false);
        var wrapperRetry = false;
        while (true)
        {
            await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
            var info = LoaderInstallerProcess.Create(java, root, settings.Network);
            var wrapper = wrapperRetry ? await LaunchAssets.EnsureAsync(LaunchAssets.JavaWrapper, ct).ConfigureAwait(false) : null;
            LoaderInstallerProcess.AddBridge(info, bridge, installer);
            foreach (var arg in new[] { "install", root, installer, mapped ? "true" : "false" })
                info.ArgumentList.Add(arg);
            if (wrapper is not null) JavaLaunchBootstrap.EncodeInstallerProcess(info, wrapper, java.MajorVersion);
            try
            {
                if (await new LoaderInstallerProcess(type, progress).RunAsync(info, true, ct).ConfigureAwait(false)) return;
                break;
            }
            catch (InvalidOperationException) when (!wrapperRetry && !settings.Launch.DisableJavaWrapper && !ct.IsCancellationRequested)
            {
                wrapperRetry = true;
                progress?.Report(new("执行安装器", 94, 100, $"正在用兼容模式重试 {type} 安装…"));
            }
        }

        await InstallTransferScope.WaitAsync(ct).ConfigureAwait(false);
        progress?.Report(new("执行安装器", 94, 100, $"正在使用 {type} 的标准安装入口…"));
        var fallback = LoaderInstallerProcess.Create(java, root, settings.Network);
        foreach (var arg in new[] { "-jar", installer, "--installClient", root }) fallback.ArgumentList.Add(arg);
        await new LoaderInstallerProcess(type, progress).RunAsync(fallback, false, ct).ConfigureAwait(false);
    }

    private static async Task RunOptiFineInstallerAsync(string installer, string root, JavaRuntimeInfo java, CancellationToken ct)
    {
        var home = Directory.GetParent(root)!.FullName;
        var info = LoaderInstallerProcess.Create(java, root);
        info.Environment["APPDATA"] = home;
        foreach (var arg in new[] { "-Duser.home=" + home, "-cp", installer, "optifine.Installer" })
            info.ArgumentList.Add(arg);
        await new LoaderInstallerProcess(LoaderType.OptiFine, null).RunAsync(info, false, ct).ConfigureAwait(false);
    }
}
