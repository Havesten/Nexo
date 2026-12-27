using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    internal static LoaderInfo? ServerLoader(GameInstance game)
    {
        var loaders = game.Loaders.Where(l => l.Type is LoaderType.Forge or LoaderType.NeoForge or LoaderType.Cleanroom
            or LoaderType.Fabric or LoaderType.Quilt or LoaderType.LegacyFabric).Distinct().ToArray();
        if (game.GameVersion != "1.12.2" && loaders.Any(l => l.Type == LoaderType.Cleanroom))
            throw new NotSupportedException("Cleanroom 仅支持 Minecraft 1.12.2。");
        if (loaders.Length > 1) throw new InvalidDataException("此版本包含多个服务端加载器。");
        if (loaders.FirstOrDefault() is not { } loader) return null;
        if (!IsServerVersion(loader.Version)) throw new InvalidDataException("无法确定加载器版本。");
        return loader;
    }

    private static bool IsServerVersion(string value) => value.Length is > 0 and <= 128 &&
        value.Any(char.IsAsciiDigit) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');

    internal static string ServerProperties(ServerBuildOptions options)
    {
        if (options.Port is < 1 or > 65535 || options.Players is < 1 or > 100000 || options.MemoryMb is < 512 or > 1048576)
            throw new ArgumentException("请检查端口、玩家上限和内存设置。");
        if (options.Description.Length > 160 || options.Description.Any(char.IsControl))
            throw new ArgumentException("服务器描述请使用单行文本，最多 160 个字符。");
        var text = new StringBuilder();
        foreach (var c in options.Description)
            if (c > 126) text.Append("\\u").Append(((int)c).ToString("x4"));
            else text.Append(c == '\\' ? "\\\\" : c.ToString());
        return $"online-mode=true\nserver-port={options.Port}\nmax-players={options.Players}\nlevel-name=world\nmotd={text}\n";
    }

    public async Task<ServerBuildResult> BuildServerAsync(Guid instanceId, ServerBuildOptions options,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var lease = _instances.UseForDownload(instanceId);
        var properties = ServerProperties(options);
        _ = ServerArguments(options, false);
        var game = await RequireInstanceAsync(instanceId, ct).ConfigureAwait(false);
        var loader = ServerLoader(game);
        var mc = game.GameVersion;
        if (!IsServerVersion(mc)) throw new InvalidDataException("无法确定游戏版本。");
        string? save = null;
        if (options.SaveFolder is { } folder)
        {
            save = Path.Combine(game.GameDirectory, "saves", VersionProfile.RequireName(folder));
            GameTransfer.RequireRegularPath(save);
            if (new FileInfo(Path.Combine(save, "level.dat")) is not { Exists: true, LinkTarget: null })
                throw new IOException("存档不存在或已移动。");
        }
        var notes = ImmutableArray.CreateBuilder<string>();
        foreach (var client in game.Loaders.Where(l => l.Type is LoaderType.OptiFine or LoaderType.LiteLoader or LoaderType.LabyMod))
            notes.Add($"已跳过客户端组件 {client.Type}。");
        int copied = 0, excluded = 0;
        var root = game.MinecraftRoot(game.GameDirectory);
        GameTransfer.NewDestination(root, options.Destination);
        progress?.Report(new("检查 Java", 0, 100));
        var java = await ServerJavaAsync(game, options, ct).ConfigureAwait(false);
        if (loader != null && options.IncludeMods) progress?.Report(new("识别客户端模组", 0, 100));
        var files = await ServerFilesAsync(game, options.IncludeMods, options.IncludeConfigs, ct, options.DetectClientMods).ConfigureAwait(false);
        var result = await GameTransfer.StageAsync(root, options.Destination, async stage =>
        {
            progress?.Report(new("获取服务端清单", 0, 100));
            var policy = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
            var version = await GameVersionCatalog.FindVersionAsync(_http, policy, mc, ct).ConfigureAwait(false);
            var path = Path.Combine(stage, "version.json");
            var profile = await GameVersionCatalog.DownloadProfileAsync(_http, policy, version, path, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false));
            File.Delete(path);
            var downloads = doc.RootElement.GetProperty("downloads");
            if (!downloads.TryGetProperty("server", out var server) ||
                !Uri.TryCreate(server.GetProperty("url").GetString(), UriKind.Absolute, out var url) ||
                !GameVersionCatalog.IsGameBinaryUrl(url) || server.GetProperty("sha1").GetString() is not { Length: 40 } sha ||
                !sha.All(char.IsAsciiHexDigit) || !server.GetProperty("size").TryGetInt64(out var size) || size is <= 0 or > 536870912)
                throw new InvalidDataException($"Minecraft {mc} 没有可用的服务端。");

            bool forge = loader?.Type is LoaderType.Forge or LoaderType.NeoForge or LoaderType.Cleanroom;
            var jar = forge ? loader?.Type == LoaderType.Cleanroom || MinecraftVersionHelper.IsAtLeast(mc, "1.13")
                ? ResolveLibraryFile(stage, $"net/minecraft/server/{mc}/server-{mc}.jar")
                : Path.Combine(stage, $"minecraft_server.{mc}.jar") : Path.Combine(stage, "server.jar");
            Directory.CreateDirectory(Path.GetDirectoryName(jar)!);
            var cache = Path.Combine(NexoPaths.CacheDirectory, "servers", sha + ".jar");
            if (policy.SkipFileReuse || !await GameFileReuse.TryCopyAsync(NexoPaths.DataRoot, cache, jar, size, sha,
                    InstallTransferScope.WaitAsync, ct).ConfigureAwait(false))
            {
                if (!await DownloadFileWithVerificationAsync([url.AbsoluteUri], jar, sha, size, ct, true,
                        (bytes, _) => progress?.Report(new("下载服务端", 5 + 50 * bytes / size, 100,
                            $"{bytes / 1048576d:F1} / {size / 1048576d:F1} MB"))).ConfigureAwait(false))
                    throw new IOException("服务端下载或校验失败。");
                if (!policy.SkipFileReuse)
                    try
                    {
                        GameTransfer.RequireRegularPath(Path.GetDirectoryName(cache)!);
                        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                        await CopyFileAtomicAsync(jar, cache, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
            }
            progress?.Report(new("准备运行库", 58, 100));
            var entry = loader is null ? new ServerLaunchCommand("-jar server.jar") : forge
                ? await InstallForgeServerAsync(stage, mc, loader, progress, ct).ConfigureAwait(false)
                : await InstallFabricServerAsync(stage, mc, loader, ct).ConfigureAwait(false);
            var protection = GameFixes.NeedsLoggingProtection(mc, profile);
            if (protection)
            {
                var agent = await LaunchAssets.EnsureAsync(LaunchAssets.GameFix, ct).ConfigureAwait(false);
                await GameTransfer.CopyFileAsync(new(agent), Path.Combine(stage, "nexo-fix.jar"), ct).ConfigureAwait(false);
                var license = Path.Combine(Path.GetDirectoryName(agent)!, "asm-LICENSE.txt");
                await GameTransfer.CopyFileAsync(new(license), Path.Combine(stage, "asm-LICENSE.txt"), ct).ConfigureAwait(false);
            }
            progress?.Report(new("复制游戏文件", 96, 100));
            (copied, excluded) = await CopyServerFilesAsync(game, stage, options, files, ct).ConfigureAwait(false);
            if (copied > 0) notes.Add("请检查未标明运行环境的模组是否支持服务端。");
            if (save != null) await GameTransfer.CopyTreeAsync(save, Path.Combine(stage, "world"), ct, progress: progress).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(stage, "server.properties"), properties, ct).ConfigureAwait(false);
            await WriteServerScriptsAsync(stage, entry, java, ServerArguments(options, protection), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return new(result, copied, excluded, notes.ToImmutable());
    }

    internal sealed record ServerLaunchCommand(string Windows, string? Unix = null);

    private async Task<ServerLaunchCommand> InstallFabricServerAsync(string stage, string mc, LoaderInfo loader, CancellationToken ct)
    {
        var raw = await FetchLoaderProfileAsync(loader.Type.ToString(), mc, loader.Version, true, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (root.GetProperty("mainClass").GetString() is not { Length: > 0 and < 250 } launch ||
            !launch.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' or '.'))
            throw new InvalidDataException("服务端入口无效。");
        var quilt = loader.Type == LoaderType.Quilt;
        var prefix = quilt ? "quilt" : "fabric";
        var paths = new List<string>();
        string? archive = null;
        // Older profiles also advertise native client libraries with platform-only classifiers.
        var libraries = root.GetProperty("libraries").EnumerateArray()
            .Where(l => LibraryAppliesToCurrentSystem(l) && !l.TryGetProperty("natives", out _) &&
                !l.GetProperty("name").GetString()!.StartsWith("org.lwjgl", StringComparison.Ordinal)).ToArray();
        await DownloadProfileLibrariesAsync(JsonSerializer.SerializeToElement(new { libraries }), stage, ct).ConfigureAwait(false);
        foreach (var lib in libraries)
        {
            var coordinate = lib.GetProperty("name").GetString()!;
            var path = BuildMavenRelativePath(coordinate) ?? throw new InvalidDataException("服务端依赖无效。");
            var full = ResolveLibraryFile(stage, path);
            if (!IsJarArchive(full)) throw new InvalidDataException($"服务端依赖不完整：{coordinate}");
            if (coordinate.EndsWith($":{prefix}-loader:{loader.Version}", StringComparison.Ordinal)) archive = full;
            paths.Add("libraries/" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString)));
        }
        if (archive is null) throw new InvalidDataException("服务端加载器与所选版本不符。");
        var main = quilt ? "org.quiltmc.loader.impl.launch.server.QuiltServerLauncher" :
            "net.fabricmc.loader.impl.launch.server.FabricServerLauncher";
        using (var zip = ZipFile.OpenRead(archive))
        {
            if (!quilt && zip.GetEntry(main.Replace('.', '/') + ".class") is null) main = "net.fabricmc.loader.launch.server.FabricServerLauncher";
            if (zip.GetEntry(main.Replace('.', '/') + ".class") is null) throw new InvalidDataException("未找到服务端启动类。");
        }
        var name = prefix + "-server-launch.jar";
        using (var jar = ZipFile.Open(Path.Combine(stage, name), ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(jar.CreateEntry("META-INF/MANIFEST.MF").Open()))
                writer.Write(LaunchManifest(main, paths));
            using (var writer = new StreamWriter(jar.CreateEntry(prefix + "-server-launch.properties").Open()))
                writer.Write("launch.mainClass=" + launch + "\n");
        }
        await File.WriteAllTextAsync(Path.Combine(stage, prefix + "-server-launcher.properties"), "serverJar=server.jar\n", ct).ConfigureAwait(false);
        return new("-jar " + name);
    }

    internal static string LaunchManifest(string main, IEnumerable<string> paths)
    {
        var output = new StringBuilder("Manifest-Version: 1.0\r\n");
        foreach (var line in new[] { "Main-Class: " + main, "Class-Path: " + string.Join(" ", paths) })
        {
            int pos = 0;
            while (pos < line.Length)
            {
                if (pos != 0) output.Append(' ');
                int length = Math.Min(pos == 0 ? 72 : 71, line.Length - pos);
                output.Append(line, pos, length).Append("\r\n");
                pos += length;
            }
        }
        return output.Append("\r\n").ToString();
    }

    private async Task<ServerLaunchCommand> InstallForgeServerAsync(string stage, string mc, LoaderInfo loader,
        IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        var policy = settings.Download;
        var mode = DownloadNetworkPolicy.GameMode(policy);
        var sources = BuildLoaderInstallerUrls(loader.Type, mc, loader.Version, mode is 2 or 3).ToArray();
        var installer = Path.Combine(stage, "installer.jar");
        Exception? failure = null;
        var hashes = new Dictionary<string, string?>(StringComparer.Ordinal);
        var cleanroom = loader.Type == LoaderType.Cleanroom;
        // Cleanroom publishes its installer on its own release page. Do not accept an
        // installer from a third-party mirror without a digest from the publisher.
        if (cleanroom)
        {
            await StageInstallerAsync(sources.Single(), installer, null, policy, ct).ConfigureAwait(false);
            CheckCleanroomInstaller(installer, loader.Version);
        }
        else foreach (var url in DownloadNetworkPolicy.GameUrls(sources, policy, mode))
        {
            if (InstallerOrigin(url, sources) is not { } origin) continue;
            if (!hashes.TryGetValue(origin, out var digest))
                hashes[origin] = digest = await InstallerDigestAsync(origin, policy, ct).ConfigureAwait(false);
            if (digest is null && url != origin) continue;
            try
            {
                await StageInstallerAsync(url, installer, digest, policy, ct).ConfigureAwait(false);
                failure = null;
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            { failure = ex; }
        }
        ct.ThrowIfCancellationRequested();
        if (failure != null || !File.Exists(installer)) throw new IOException($"无法下载 {loader.Type} 安装器。", failure);
        var java = await ResolveLoaderInstallerJavaAsync(loader.Type, mc, loader.Version, progress, ct).ConfigureAwait(false);
        await PrepareForgeLibrariesAsync(installer, mc, stage, loader.Type, java, progress, ct, server: true).ConfigureAwait(false);
        var info = LoaderInstallerProcess.Create(java, stage, settings.Network);
        var arguments = cleanroom
            ? new[] { "-jar", installer, "server", "--version", loader.Version, "--dir", stage,
                "--no-gui", "--no-scripts", "--no-provision-java" }
            : ["-jar", installer, "--installServer"];
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        progress?.Report(new("安装服务端", 66, 100));
        await new LoaderInstallerProcess(loader.Type, progress, server: true).RunAsync(info, false, ct).ConfigureAwait(false);
        File.Delete(installer);
        File.Delete(installer + ".log");
        var entry = FindForgeServerEntry(stage);
        if (cleanroom)
        {
            var path = $"libraries/com/cleanroommc/cleanroom/{loader.Version}/";
            if (!entry.Windows.EndsWith("@" + path + "win_args.txt", StringComparison.Ordinal) ||
                entry.Unix?.EndsWith("@" + path + "unix_args.txt", StringComparison.Ordinal) != true ||
                !IsJarArchive(Path.Combine(stage, path, $"cleanroom-{loader.Version}-universal.jar")) ||
                !CleanroomClasspath(Path.Combine(stage, path, "win_args.txt")) ||
                !CleanroomClasspath(Path.Combine(stage, path, "unix_args.txt")))
                throw new InvalidDataException("Cleanroom 服务端版本不符。");
        }
        return entry;
    }

    internal static bool CleanroomClasspath(string path)
    {
        if (new FileInfo(path) is not { Exists: true, LinkTarget: null, Length: > 0 and <= 1024 * 1024 }) return false;
        return File.ReadLines(path).Take(6).Any(line => line.Replace('\\', '/').Split(';', ':')
            .Contains("libraries/net/minecraft/server/1.12.2/server-1.12.2.jar", StringComparer.Ordinal));
    }

    internal static void CheckCleanroomInstaller(string installer, string version)
    {
        using var zip = ZipFile.OpenRead(installer);
        if (zip.GetEntry("install_profile.json") is not { Length: > 0 and <= 4 * 1024 * 1024 } profile ||
            zip.GetEntry("com/cleanroommc/installer/target/server/ServerTarget.class") == null)
            throw new NotSupportedException("此 Cleanroom 安装器不支持服务端。");
        using var stream = profile.Open();
        using var doc = JsonDocument.Parse(stream);
        var data = doc.RootElement;
        if (!data.TryGetProperty("minecraft", out var game) || game.GetString() != "1.12.2" ||
            !data.TryGetProperty("cleanroomVersion", out var release) || release.GetString() != version ||
            !data.TryGetProperty("serverMainClass", out var main) || string.IsNullOrEmpty(main.GetString()))
            throw new InvalidDataException("Cleanroom 安装器与所选版本不符。");
    }

    internal static ServerLaunchCommand FindForgeServerEntry(string stage)
    {
        var library = Path.Combine(stage, "libraries");
        if (Directory.Exists(library))
        {
            foreach (var file in Directory.EnumerateFiles(library, "win_args.txt",
                         new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 6, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                var win = Path.GetRelativePath(stage, file).Replace('\\', '/');
                var unix = win[..^12] + "unix_args.txt";
                if (!win.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '/' or '+') ||
                    new FileInfo(file).Length == 0 || new FileInfo(Path.Combine(stage, unix)) is not { Exists: true, Length: > 0, LinkTarget: null }) continue;
                var extra = File.Exists(Path.Combine(stage, "user_jvm_args.txt")) ? "@user_jvm_args.txt " : "";
                return new(extra + "@" + win, extra + "@" + unix);
            }
        }
        foreach (var file in Directory.EnumerateFiles(stage, "forge-*.jar"))
        {
            var name = Path.GetFileName(file);
            if (IsServerVersion(name) && !name.Contains("installer") && IsJarArchive(file)) return new("-jar " + name);
        }
        throw new InvalidDataException("安装器未生成有效的服务端启动文件。");
    }
}
