using System.Security.Cryptography;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

public sealed partial class InstanceService
{
    internal static string? ResolveRenderer(VersionSetup setup, GlobalLaunchSettings global) =>
        (string.IsNullOrWhiteSpace(setup.Renderer) ? global.Renderer : setup.Renderer)?.Trim().ToLowerInvariant() switch
        {
            "vulkan" or "zink" => "zink",
            "software" or "llvmpipe" => "llvmpipe",
            "d3d12" => "d3d12",
            "angle" => "angle",
            _ => null
        };

    internal Task<string> EnsureMesaLoaderAsync(string architecture, GlobalSettings settings, CancellationToken ct)
    {
        const string version = "26.0.4";
        var (arch, sha256) = architecture.ToLowerInvariant() switch
        {
            "x86" or "i386" or "i686" => ("x86", "caa42195957ef7d1e3be9d089f3e4e0eeae458fb249292290a64a99da5822e4b"),
            "aarch64" or "arm64" => ("arm64", "4acb6fe3dcf4680c28ec8ac0cca31e3fdf590672ff6956061ab2c083442ff20c"),
            "x64" or "x86_64" or "amd64" => ("x64", "02cfd013a78196582792e24bb07e6779544c458476ceb026087a3db3bf1bb728"),
            _ => throw new NotSupportedException($"不支持此 Java 架构的渲染器：{architecture}")
        };
        var file = $"mesa-loader-windows-{version}-{arch}.jar";
        var relative = $"org/glavo/mesa-loader-windows/{version}/{file}";
        var mirror = "https://mirrors.cloud.tencent.com/nexus/repository/maven-public/" + relative;
        var official = "https://repo.maven.apache.org/maven2/" + relative;
        var target = Path.Combine(NexoPaths.DataRoot, "launch-libraries", file);
        return EnsureLaunchLibraryAsync(target, sha256, [official, mirror], settings, ct);
    }

    internal async Task<string> EnsureLaunchLibraryAsync(string file, string expected, string[] urls, GlobalSettings settings,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (expected.Length != 64 || !expected.All(char.IsAsciiHexDigit)) throw new InvalidDataException("依赖库缺少有效的校验值。");
        async Task<bool> VerifyAsync(string path)
        {
            if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return false;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            return expected.Equals(actual, StringComparison.OrdinalIgnoreCase);
        }
        if (await VerifyAsync(file).ConfigureAwait(false)) return file;
        using var owned = _http is null ? new HttpClient(MinecraftLauncherFactory.CreateHandler(settings.Network)) : null;
        var client = _http ?? owned!;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".part-" + Guid.NewGuid().ToString("N");
        Exception? error = null;
        try
        {
            foreach (var url in DownloadNetworkPolicy.GameUrls(urls, settings.Download, DownloadNetworkPolicy.GameMode(settings.Download)))
            {
                ct.ThrowIfCancellationRequested();
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https") continue;
                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromMinutes(3));
                    using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    DownloadNetworkPolicy.ApplyHttpVersion(request, settings.Download.HttpMode, smallOrBatch: false);
                    request.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    await using (var source = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false))
                    await using (var destination = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                    {
                        using var transfer = new InstallTransferScope(_ => Task.CompletedTask, _libraryLimiter, settings.Download.BandwidthLimitKbps);
                        await InstallTransferScope.CopyResponseAsync(source, destination, budget.Token).ConfigureAwait(false);
                    }
                    if (!await VerifyAsync(temp).ConfigureAwait(false)) throw new InvalidDataException("文件校验失败。");
                    ct.ThrowIfCancellationRequested();
                    if (!await VerifyAsync(file).ConfigureAwait(false)) File.Move(temp, file, true);
                    return file;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
                {
                    error = ex;
                }
            }
            throw new IOException($"启动依赖 {Path.GetFileName(file)} 下载或校验失败，请检查下载源和网络设置。", error);
        }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }

}
