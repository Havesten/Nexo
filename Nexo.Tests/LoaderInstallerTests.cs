using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Nexo.Core.Configuration;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Minecraft;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    [Fact]
    public async Task InstallerCacheRevalidatesBeforeReuseAndRespectsSkipFileReuse()
    {
        const string url = "https://maven.neoforged.net/releases/net/neoforged/neoforge/21.1.172/neoforge-21.1.172-installer.jar";
        const string mirror = "https://bmclapi2.bangbang93.com/maven/net/neoforged/neoforge/21.1.172/neoforge-21.1.172-installer.jar";
        Assert.Equal(url, InstanceContentService.InstallerOrigin(mirror, [mirror, url]));
        Assert.Null(InstanceContentService.InstallerOrigin(mirror, [mirror, url.Replace("172", "171")]));
        Assert.Null(InstanceContentService.InstallerOrigin(mirror, [url.Replace("maven.neoforged.net", "other.invalid")]));
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var data = zip.CreateEntry("META-INF/MANIFEST.MF", CompressionLevel.NoCompression).Open())
            data.Write(new byte[70000]);
        var jar = buffer.ToArray();
        var digest = Convert.ToHexStringLower(SHA1.HashData(jar));
        var target = Path.Combine(_tempRoot, "runtime", "installer.jar");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var calls = 0;
        using var http = new HttpClient(new RecordingHttpHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jar) });
        }));
        var service = new InstanceContentService(null!, new GlobalSettingsService(), http);
        var settings = new DownloadSettings();
        Assert.False(await service.StageInstallerAsync(mirror, target, digest, settings, default));
        var cache = Assert.Single(Directory.EnumerateFiles(Path.Combine(_tempRoot, "cache", "installers")));
        File.Delete(target);
        Assert.True(await service.StageInstallerAsync(url, target, digest, settings, default));
        Assert.Equal(1, calls);
        Assert.Equal(jar, await File.ReadAllBytesAsync(target));
        await File.WriteAllBytesAsync(cache, new byte[jar.Length]);
        Assert.False(await service.StageInstallerAsync(url, target, digest, settings, default));
        Assert.Equal(2, calls);
        Assert.Equal(jar, await File.ReadAllBytesAsync(cache));
        Assert.False(await service.StageInstallerAsync(url, target, digest, settings with { SkipFileReuse = true }, default));
        Assert.False(await service.StageInstallerAsync(url, target, null, settings, default));
        Assert.Equal(4, calls);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.StageInstallerAsync(url, target, new string('0', 40), settings, default));
        Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(cache)!));
    }

    [Fact]
    public async Task InstallerChecksumsSurviveOutageButStayBoundToTheExactRepositoryUrl()
    {
        const string origin = "https://maven.neoforged.net/releases/net/neoforged/neoforge/21.1.172/neoforge-21.1.172-installer.jar";
        var available = true;
        var requests = 0;
        using var http = new HttpClient(new RecordingHttpHandler((request, _) =>
        {
            requests++;
            Assert.True(request.Options.TryGetValue(SettingsAwareHttpMessageHandler.NoRedirect, out var direct) && direct);
            if (!available) throw new HttpRequestException();
            Assert.Equal(origin + ".sha1", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('b', 40)) });
        }));
        var settings = new DownloadSettings();
        var service = new InstanceContentService(null!, new GlobalSettingsService(), http);
        var digest = await service.InstallerDigestAsync(origin, settings, default);
        Assert.Equal(new string('b', 40), digest);
        available = false;
        var restarted = new InstanceContentService(null!, new GlobalSettingsService(), http);
        Assert.Equal(digest, await restarted.InstallerDigestAsync(origin, settings, default));
        Assert.Null(await restarted.InstallerDigestAsync(origin, settings with { SkipFileReuse = true }, default));
        Assert.Null(await restarted.InstallerDigestAsync(origin.Replace("172", "171"), settings, default));
        Assert.Null(await restarted.InstallerDigestAsync(origin.Replace("maven.neoforged.net", "other.invalid"), settings, default));
        Assert.Equal(4, requests);
        var receipt = Assert.Single(Directory.GetFiles(Path.Combine(_tempRoot, "cache", "installer-checksums")));
        await File.WriteAllTextAsync(receipt, new string('!', 40));
        Assert.Null(await restarted.InstallerDigestAsync(origin, settings, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            restarted.InstallerDigestAsync(origin, settings, new CancellationToken(true)));
    }

    [Fact]
    public async Task InstallerBridgeIsEmbeddedJava8AndRestoresItsOwnFile()
    {
        var path = await LaunchAssets.EnsureAsync(LaunchAssets.LoaderBridge, default);
        await File.WriteAllTextAsync(path, "damaged");
        Assert.Equal(path, await LaunchAssets.EnsureAsync(LaunchAssets.LoaderBridge, default));
        using var jar = ZipFile.OpenRead(path);
        var entry = Assert.Single(jar.Entries);
        Assert.Equal("nexo/install/LoaderBridge.class", entry.FullName);
        await using var stream = entry.Open();
        var header = new byte[8];
        await stream.ReadExactlyAsync(header);
        Assert.Equal("CAFEBABE00000034", Convert.ToHexString(header));
    }

    [Fact]
    public async Task InstallerOutputReportsOrderedStagesAndBoundsDiagnostics()
    {
        var progress = new CaptureOperationProgress();
        var installer = new LoaderInstallerProcess(LoaderType.Forge, progress);
        await installer.DrainAsync(new StringReader("Extracting json\r\nDownloading libraries\n" +
            string.Concat(Enumerable.Repeat("  File exists: Checksum validated.\n", 130)) +
            "Building Processors\nTask: MERGE_MAPPING\nSplitting: client.jar\nSorting\n" +
            "Processing Complete\nRemapping final jar\nRemapping jar... 50%\nInjecting profile\n" +
            new string('x', 2_000_000) + "\naccess_token=credential-value\nerror at end"), default);
        var items = progress.Items;
        Assert.StartsWith("Forge 正在提取", items[0].Message);
        Assert.Contains(items, row => row.Message!.Contains("合并映射"));
        Assert.Contains(items, row => row.Message!.Contains("拆分客户端"));
        Assert.Contains("写入启动配置", items[^1].Message);
        Assert.All(items, row => Assert.InRange(row.Ratio!.Value, 0.94, 0.96));
        Assert.True(items.Zip(items.Skip(1)).All(pair => pair.First.Ratio < pair.Second.Ratio));
        Assert.True(items.Count < 48);
        Assert.Contains("error at end", installer.LastLines());
        Assert.DoesNotContain("credential-value", installer.LastLines());
        Assert.DoesNotContain("Extracting", installer.LastLines());
        Assert.True(installer.LastLines().Length <= 800);
    }

    [Theory]
    [InlineData("127.0.0.1:8081", "-Dhttps.proxyPort=8081")]
    [InlineData("socks5://localhost:1080", "-DsocksProxyPort=1080")]
    public void InstallerArgumentsKeepPathsTogetherAndDoNotExposeProxyCredentials(string proxy, string expected)
    {
        var info = LoaderInstallerProcess.Create(new JavaRuntimeInfo("java.exe", "", 8, "", "", false),
            _tempRoot, new NetworkSettings(ProxyMode.Custom, proxy, ProxyUsername: "private-user", ProxyPassword: "private-password"));
        LoaderInstallerProcess.AddBridge(info, "helper path.jar", "installer path.jar", "wrapper.jar");
        Assert.Contains(expected, info.ArgumentList);
        Assert.Contains("helper path.jar" + Path.PathSeparator + "installer path.jar", info.ArgumentList);
        Assert.DoesNotContain(info.ArgumentList, arg => arg.Contains("private-"));
        Assert.True(info.CreateNoWindow && info.RedirectStandardOutput && info.RedirectStandardError);
        Assert.False(info.UseShellExecute);
    }

    [Fact]
    public void ForgeMappingPlanDistinguishesConvertedAndPlainArtifacts()
    {
        using var forge = JsonDocument.Parse("""
        {"data":{"MOJMAPS":{"client":"[net.minecraft:client:1.21.1:mappings@tsrg]"},
         "MOJMAPS_SHA":{"client":"'2a8064cf9359dd03125bc6f4aa99715dbbf50492'"}},
         "processors":[{"args":["--task","DOWNLOAD_MOJMAPS","--sanitize","--output","{MOJMAPS}"],
         "classpath":["net.minecraftforge:srgutils:0.5.10"]}]}
        """);
        var plan = InstanceContentService.ReadForgeMappings(forge.RootElement)!;
        Assert.Equal("net/minecraft/client/1.21.1/client-1.21.1-mappings.tsrg", plan.RelativePath);
        Assert.Equal("2a8064cf9359dd03125bc6f4aa99715dbbf50492", plan.OutputSha1);
        Assert.Equal("net.minecraftforge:srgutils:0.5.10", plan.Tool);
        Assert.Equal("TSRG", plan.Format);

        using var neo = JsonDocument.Parse("""
        {"data":{"MOJMAPS":{"client":"[net.minecraft:client:1.21.1-20240808.144430:mappings@txt]"}},
         "processors":[{"args":["--task","DOWNLOAD_MOJMAPS","--output","{MOJMAPS}"]}]}
        """);
        var raw = InstanceContentService.ReadForgeMappings(neo.RootElement)!;
        Assert.Null(raw.Tool);
        Assert.EndsWith("-mappings.txt", raw.RelativePath);
        using var invalid = JsonDocument.Parse("""{"data":{"MOJMAPS":{"client":"[net.minecraft:..:1.21.1:mappings@txt]"}}}""");
        Assert.Throws<InvalidDataException>(() => InstanceContentService.ReadForgeMappings(invalid.RootElement));
    }

    [Fact]
    public async Task ForgeMappingsReplaceSameSizeCorruptionAndReuseVerifiedSharedCopy()
    {
        const string relative = "net/minecraft/client/1.21.1/client-1.21.1-mappings.txt";
        var data = "client mappings"u8.ToArray();
        var hash = Convert.ToHexString(SHA1.HashData(data));
        var calls = 0;
        using var http = new HttpClient(new RecordingHttpHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }));
        var service = new InstanceContentService(null!, new GlobalSettingsService(), http);
        using var work = GameInstallWorkspace.Create(_tempRoot, "fresh", "1.21.1");
        var version = Directory.CreateDirectory(Path.Combine(work.RuntimeDirectory, "versions", "1.21.1")).FullName;
        await File.WriteAllTextAsync(Path.Combine(version, "1.21.1.json"), JsonSerializer.Serialize(new
        {
            downloads = new { client_mappings = new { url = "https://example.invalid/client.txt", sha1 = hash, size = data.Length } }
        }));
        var target = Path.Combine(work.RuntimeDirectory, "libraries", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllBytesAsync(target, new byte[data.Length]);
        Task<bool> Prepare(CancellationToken ct = default) => service.PrepareForgeMappingsAsync(
            new(relative, null, null, ""), "1.21.1", work.RuntimeDirectory, LoaderType.NeoForge, null!, null, ct);
        Assert.True(await Prepare());
        Assert.Equal(data, await File.ReadAllBytesAsync(target));
        Assert.Equal(1, calls);
        work.PublishLibraries(default);
        Assert.False(File.Exists(target));
        Assert.True(await Prepare());
        Assert.Equal(data, await File.ReadAllBytesAsync(target));
        Assert.Equal(1, calls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Prepare(new CancellationToken(true)));
    }

    [Fact]
    public async Task InstallerCancellationEndsJavaHelperWithoutAnUnboundedWait()
    {
        if (!OperatingSystem.IsWindows()) return;
        var installer = new LoaderInstallerProcess(LoaderType.Forge, null);
        var info = new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-Command");
        info.ArgumentList.Add("Start-Sleep -Seconds 30");
        using var lifetime = new CancellationTokenSource(250);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            installer.RunAsync(info, false, lifetime.Token).WaitAsync(TimeSpan.FromSeconds(8)));
    }

    [Fact]
    public async Task InstallerUsesVerifiedFabricLibrariesAndPreservesMavenDigestsForRepairs()
    {
        const string repository = "https://maven.fabricmc.net/";
        var bytes = "expected jar bytes"u8.ToArray();
        var digest = Convert.ToHexStringLower(SHA1.HashData(bytes));
        var profile = JsonSerializer.Serialize(new
        {
            id = "fabric-1.20.1", inheritsFrom = "1.20.1",
            libraries = new object[]
            {
                new { name = "test:example:1", url = repository, sha1 = digest, size = bytes.Length },
                new { name = "net.fabricmc:intermediary:1.20.1", url = repository }
            }
        });
        var calls = 0;
        using var http = new HttpClient(new RecordingHttpHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("profile/json"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(profile) });
            Assert.Equal(repository + "net/fabricmc/intermediary/1.20.1/intermediary-1.20.1.jar.sha1", uri.AbsoluteUri);
            Assert.True(request.Options.TryGetValue(SettingsAwareHttpMessageHandler.NoRedirect, out var direct) && direct);
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(digest + "  intermediary.jar\n") });
        }));
        var settings = new GlobalSettingsService();
        var service = new InstanceContentService(null!, settings, http);
        using var work = GameInstallWorkspace.Create(_tempRoot, "fabric", "1.20.1");
        foreach (var lib in new[] { "test:example:1", "net.fabricmc:intermediary:1.20.1" })
        {
            var file = Path.Combine(_tempRoot, "libraries", InstanceContentService.BuildMavenRelativePath(lib)!);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllBytesAsync(file, bytes);
        }
        await service.InstallLoaderInDirectoryAsync(work.RuntimeDirectory, "1.20.1", LoaderType.Fabric, "0.18.4");
        Assert.Equal(1, calls);
        var path = Path.Combine(work.RuntimeDirectory, "versions", "fabric-1.20.1", "fabric-1.20.1.json");
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        foreach (var item in manifest.RootElement.GetProperty("libraries").EnumerateArray())
        {
            var artifact = item.GetProperty("downloads").GetProperty("artifact");
            Assert.Equal(digest, artifact.GetProperty("sha1").GetString());
            var relative = artifact.GetProperty("path").GetString()!;
            Assert.Equal(repository + relative, artifact.GetProperty("url").GetString());
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(work.RuntimeDirectory, "libraries", relative)));
        }
    }

    [Fact]
    public async Task InstallerHonorsTopLevelChecksumsRejectsConflictsAndDoesNotTrustCorruptFiles()
    {
        var bytes = "good"u8.ToArray();
        var digest = Convert.ToHexStringLower(SHA1.HashData(bytes));
        const string relative = "test/mod/1/mod-1.jar";
        var file = Path.Combine(_tempRoot, "libraries", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "evil");
        var calls = 0;
        using var http = new HttpClient(new RecordingHttpHandler((request, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }));
        var service = new InstanceContentService(null!, new GlobalSettingsService(), http);
        object conflict = new { name = "test:mod:1", sha1 = digest, downloads = new { artifact = new
            { path = relative, url = "https://example.test/mod.jar", sha1 = new string('0', 40) } } };
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadProfileLibrariesAsync(
            JsonSerializer.SerializeToElement(new { libraries = new[] { conflict } }), _tempRoot, default));
        Assert.Equal(0, calls);
        var manifest = JsonSerializer.SerializeToElement(new { libraries = new[]
            { new { name = "test:mod:1", url = "https://example.test", size = 4, sha1 = digest } } });
        await service.DownloadProfileLibrariesAsync(manifest, _tempRoot, default);
        await service.DownloadProfileLibrariesAsync(manifest, _tempRoot, default);
        Assert.Equal(1, calls);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(file));
    }

    [Fact]
    public async Task InstallerCombinesIncompleteLibraryMetadataBeforeTrustingAnExistingFile()
    {
        var data = "expected"u8.ToArray();
        var calls = 0;
        using var http = new HttpClient(new RecordingHttpHandler((request, ct) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(request.RequestUri!.Host == "second.invalid"
                ? HttpStatusCode.OK : HttpStatusCode.NotFound) { Content = new ByteArrayContent(data) });
        }));
        var service = new InstanceContentService(null!, new GlobalSettingsService(), http);
        const string relative = "mod/lib/1/lib-1.jar";
        var file = Path.Combine(_tempRoot, "libraries", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllBytesAsync(file, "bad file"u8.ToArray());
        var first = new { name = "mod:lib:1", downloads = new { artifact = new { path = relative, url = "https://first.invalid/lib.jar" } } };
        object WithHash(string hash) => new { name = "mod:lib:1", downloads = new
            { artifact = new { path = relative, url = "https://second.invalid/lib.jar", size = 8, sha1 = hash } } };
        var checksum = WithHash(Convert.ToHexString(SHA1.HashData(data)));
        var conflict = JsonSerializer.SerializeToElement(new { libraries = new[] { first, checksum, WithHash(new string('f', 40)) } });
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadProfileLibrariesAsync(conflict, _tempRoot, default));
        Assert.Equal(0, calls);
        var metadata = JsonSerializer.SerializeToElement(new { libraries = new[] { first, checksum } });
        await service.DownloadProfileLibrariesAsync(metadata, _tempRoot, default);
        Assert.Equal(2, calls);
        Assert.Equal(data, await File.ReadAllBytesAsync(file));
        await service.DownloadProfileLibrariesAsync(metadata, _tempRoot, default);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task InstallerDeduplicatesLibraryWritesAndRejectsConflictingHashes()
    {
        var data = "one library"u8.ToArray();
        var hash = Convert.ToHexString(SHA1.HashData(data));
        var calls = 0;
        using var http = new HttpClient(new RecordingHttpHandler(async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(30, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        }));
        var service = new InstanceContentService(null!, new GlobalSettingsService(), http);
        object Library(string sha) => new { name = "mod:lib:1", downloads = new { artifact = new
            { url = "https://example.invalid/lib.jar", path = "mod/lib/1/lib-1.jar", sha1 = sha, size = data.Length } } };
        var duplicate = JsonSerializer.SerializeToElement(new { libraries = Enumerable.Repeat(Library(hash), 12) });
        await service.DownloadProfileLibrariesAsync(duplicate, _tempRoot, default);
        Assert.Equal(1, calls);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(_tempRoot, "libraries", "mod/lib/1/lib-1.jar")));
        var conflict = JsonSerializer.SerializeToElement(new { libraries = new[] { Library(hash), Library(new string('0', 40)) } });
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadProfileLibrariesAsync(conflict, _tempRoot, default));
    }
}
