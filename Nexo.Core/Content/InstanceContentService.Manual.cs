using System.Collections.Immutable;
using System.IO.Compression;
using System.Text.Json;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    public async Task<ImmutableArray<ManualDownloadItem>> GetManualInstallersAsync(LoaderType type, string gameVersion,
        bool refresh = false, CancellationToken ct = default)
    {
        var game = VersionProfile.RequireName(gameVersion);
        if (type is LoaderType.Fabric or LoaderType.LegacyFabric)
        {
            var legacy = type == LoaderType.LegacyFabric;
            var preferOfficial = await PreferOfficialMirrorAsync(ct, catalogue: true).ConfigureAwait(false);
            const string official = "https://meta.fabricmc.net/v2/versions";
            const string mirror = "https://bmclapi2.bangbang93.com/fabric-meta/v2/versions";
            string[] urls = legacy ? ["https://meta.legacyfabric.net/v2/versions"]
                : preferOfficial ? [official, mirror] : [mirror, official];
            var json = await FetchHedgedStringAsync(urls, ct, static s => s.Contains("\"installer\"", StringComparison.Ordinal))
                .ConfigureAwait(false) ?? throw new IOException("无法读取 Fabric 安装器列表。");
            using var doc = JsonDocument.Parse(json);
            var list = ImmutableArray.CreateBuilder<ManualDownloadItem>();
            foreach (var row in doc.RootElement.GetProperty("installer").EnumerateArray())
            {
                var version = row.GetProperty("version").ToString();
                if (!row.TryGetProperty("url", out var link) || !Uri.TryCreate(link.GetString(), UriKind.Absolute, out var url)
                    || url.Scheme != Uri.UriSchemeHttps) continue;
                var file = Path.GetFileName(url.AbsolutePath);
                if (!file.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
                var stable = !row.TryGetProperty("stable", out var status) || status.ValueKind == JsonValueKind.True;
                list.Add(new(type, game, version, $"{(legacy ? "Legacy Fabric" : "Fabric")} 安装器 {version}",
                    stable ? "正式版" : "测试版", VersionProfile.RequireName(file), url.AbsoluteUri));
            }
            return list.ToImmutable();
        }
        var versions = await GetDetailedLoaderVersionsAsync(type, game, refresh, ct).ConfigureAwait(false);
        return versions.Select(option =>
        {
            var version = VersionProfile.RequireName(option.Version.Replace('/', '_'));
            var name = type switch
            {
                LoaderType.LiteLoader => LiteInstaller(game).FileName,
                LoaderType.OptiFine => (version.Contains("pre", StringComparison.OrdinalIgnoreCase) ? "preview_" : "")
                    + $"OptiFine_{game}_{version}.jar",
                LoaderType.LabyMod => option.FileName!,
                LoaderType.Forge when option.FileName is { } installer => installer,
                _ => Path.GetFileName(new Uri(BuildLoaderInstallerUrls(type, game, version, true).First()).AbsolutePath)
            };
            return new ManualDownloadItem(type, game, option.Version, $"{type} {option.DisplayVersion}",
                option.ChannelBadge, VersionProfile.RequireName(name), option.DownloadUrl, option.DownloadSha1);
        }).ToImmutableArray();
    }

    private static (string FileName, string Url) LiteInstaller(string game)
    {
        var build = game switch
        {
            "1.7.10" or "1.7.2" or "1.6.2" => "04", "1.6.4" or "1.5.2" => "01", _ => null
        };
        var suffix = game is "1.8" or "1.9" ? ".0" : "";
        var filename = $"liteloader-installer-{game}{suffix}-{build ?? "00-SNAPSHOT"}.jar";
        var folder = game == "1.8" ? "ant/dist" : "build/libs";
        return (filename, build is null
            ? $"https://jenkins.liteloader.com/job/LiteLoaderInstaller%20{game}/lastSuccessfulBuild/artifact/{folder}/{filename}"
            : $"https://dl.liteloader.com/redist/{game}/{filename}");
    }

    async Task IInstanceContentService.SaveManualDownloadAsync(ManualDownloadItem item, string destination,
        IProgress<OperationProgress> progress, CancellationToken ct)
    {
        var game = VersionProfile.RequireName(item.GameVersion);
        var target = item.IsClient ? Path.Combine(destination, game) : destination;
        var parent = Directory.GetParent(target)?.FullName ?? throw new InvalidDataException("无效的保存路径。");
        Directory.CreateDirectory(parent);
        if (item.IsClient && (Directory.Exists(target) || File.Exists(target)))
            throw new IOException($"目标目录中已经存在 {game}，请另选保存位置。");
        var folder = Directory.CreateDirectory(Path.Combine(parent, ".nexo-download-" + Guid.NewGuid().ToString("N"))).FullName;
        var jar = Path.Combine(folder, game + ".jar");
        try
        {
            var preferOfficial = await PreferOfficialMirrorAsync(ct).ConfigureAwait(false);
            string[] Candidates(string? link)
            {
                if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri is not { Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 })
                    throw new InvalidDataException("下载地址无效，请刷新版本列表。");
                return [uri.AbsoluteUri];
            }

            string[] links;
            long? expectedSize = null;
            string? sha1 = null;
            if (item.Type == LoaderType.Vanilla)
            {
                progress.Report(new("读取清单", 0, null, $"正在获取 Minecraft {game} 清单…"));
                var json = Path.Combine(folder, game + ".json");
                var url = item.DownloadUrl;
                var profileHash = item.Sha1;
                if (string.IsNullOrWhiteSpace(url))
                {
                    var config = await _settings.GetAsync(ct).ConfigureAwait(false);
                    var entry = await GameVersionCatalog.FindVersionAsync(_http, config.Download, game, ct).ConfigureAwait(false);
                    url = entry.ManifestUrl;
                    profileHash = entry.Sha1;
                }
                if (!await DownloadFileWithVerificationAsync(Candidates(url), json, profileHash, null, ct,
                        maxBytes: GameVersionCatalog.MaxManifestSize).ConfigureAwait(false))
                    throw new IOException("原版清单下载或校验失败。");
                var original = await File.ReadAllBytesAsync(json, ct).ConfigureAwait(false);
                var archived = GameVersionCatalog.IsArchivedProfile(url);
                if (archived)
                {
                    original = GameVersionCatalog.NormalizeArchiveProfile(original);
                    await File.WriteAllBytesAsync(json, original, ct).ConfigureAwait(false);
                }
                using var manifest = JsonDocument.Parse(original);
                if (manifest.RootElement.GetProperty("id").GetString() != game)
                    throw new InvalidDataException("清单与所选游戏版本不符。");
                if (!manifest.RootElement.GetProperty("downloads").TryGetProperty(item.IsServer ? "server" : "client", out var file))
                    throw new InvalidDataException(item.IsServer ? "此版本没有独立服务端。" : "此版本没有独立客户端。");
                links = Candidates(file.GetProperty("url").GetString());
                sha1 = file.TryGetProperty("sha1", out var hash) ? hash.GetString() : null;
                if (file.TryGetProperty("size", out var size))
                {
                    if (!long.TryParse(size.ToString(), System.Globalization.NumberStyles.None,
                            System.Globalization.CultureInfo.InvariantCulture, out var declared) || declared <= 0)
                        throw new InvalidDataException("清单中的游戏文件长度无效。");
                    expectedSize = declared;
                }
                if (sha1 is not { Length: 40 } || !sha1.All(char.IsAsciiHexDigit) ||
                    archived && !GameVersionCatalog.IsGameBinaryUrl(new Uri(links[0])))
                    throw new InvalidDataException("清单中的游戏文件下载地址或校验值无效。");
            }
            else
            {
                sha1 = item.Sha1;
                links = item.Type switch
                {
                    LoaderType.LiteLoader => [LiteInstaller(game).Url],
                    LoaderType.Forge when item.DownloadUrl is not null => Candidates(item.DownloadUrl),
                    LoaderType.Fabric or LoaderType.LegacyFabric or LoaderType.LabyMod => Candidates(item.DownloadUrl),
                    LoaderType.OptiFine => await BuildOptiFineDownloadUrlsAsync(game, item.Version, preferOfficial, ct).ConfigureAwait(false),
                    _ => BuildLoaderInstallerUrls(item.Type, game, item.Version, preferOfficial).ToArray()
                };
            }
            var downloading = $"正在下载 {item.FileName}…";
            progress.Report(new("下载文件", 0, expectedSize, downloading));
            void Report(long done, long? total) => progress.Report(new("下载文件", done, total, downloading));
            if (!await DownloadFileWithVerificationAsync(links, jar, sha1, expectedSize, ct,
                    verifyJar: true, reportBytes: Report).ConfigureAwait(false))
                throw new IOException($"{item.Title} 下载或校验失败。");
            await InstallTransferScope.BeginCommitAsync(ct).ConfigureAwait(false);
            var length = new FileInfo(jar).Length;
            progress.Report(new("保存文件", length, length, $"正在保存 {item.Title}…"));
            if (item.IsClient) Directory.Move(folder, target);
            else File.Move(jar, target, overwrite: true);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    private static bool IsJarArchive(string path)
    {
        try
        {
            using var jar = ZipFile.OpenRead(path);
            return jar.Entries.Any(x => x.FullName.EndsWith(".class", StringComparison.OrdinalIgnoreCase)
                || x.FullName.Equals("META-INF/MANIFEST.MF", StringComparison.OrdinalIgnoreCase)
                || x.FullName is "fabric.mod.json" or "quilt.mod.json" or "META-INF/mods.toml" or "META-INF/neoforge.mods.toml");
        }
        catch (InvalidDataException) { return false; }
    }
}
