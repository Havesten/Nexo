using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CmlLib.Core;
using CmlLib.Core.Files;
using CmlLib.Core.Rules;
using CmlLib.Core.Version;
using Nexo.Core.Configuration;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    [Theory]
    [InlineData("bmclapi2.bangbang93.com/assets/af/hash", "resources.download.minecraft.net/af/hash")]
    [InlineData("bmclapi2.bangbang93.com/v1/packages/hash/1.json", "piston-meta.mojang.com/v1/packages/hash/1.json")]
    [InlineData("bmclapi2.bangbang93.com/v1/objects/hash/client.jar", "piston-data.mojang.com/v1/objects/hash/client.jar")]
    [InlineData("bmclapi2.bangbang93.com/maven/com/mojang/authlib/lib.jar", "libraries.minecraft.net/com/mojang/authlib/lib.jar")]
    [InlineData("bmclapi2.bangbang93.com/libraries/org/lwjgl/lib.jar", "libraries.minecraft.net/org/lwjgl/lib.jar")]
    [InlineData("bmclapi2.bangbang93.com/maven/net/fabricmc/loader.jar", "maven.fabricmc.net/net/fabricmc/loader.jar")]
    [InlineData("bmclapi2.bangbang93.com/maven/net/minecraftforge/forge.jar", "maven.minecraftforge.net/net/minecraftforge/forge.jar")]
    [InlineData("bmclapi2.bangbang93.com/maven/net/neoforged/loader.jar", "maven.neoforged.net/releases/net/neoforged/loader.jar")]
    [InlineData("mod.mcimirror.top/data/mod/file", "cdn.modrinth.com/data/mod/file")]
    [InlineData("mod.mcimirror.top/files/project/mod.jar", "edge.forgecdn.net/files/project/mod.jar")]
    [InlineData("alist.8mi.tech/d/mirror/unlisted-versions-of-minecraft/Auto/files/id/id.json", "zkitefly.github.io/unlisted-versions-of-minecraft/files/id/id.json")]
    public void ManifestMirrorsCanReturnToOriginalFileOrigin(string mirrored, string official)
    {
        var url = "https://" + mirrored + "?probe=abc";
        var expected = "https://" + official + "?probe=abc";
        var only = new DownloadSettings(FileSource: 3, CommunitySource: 3);
        Assert.Equal(expected, Assert.Single(DownloadNetworkPolicy.ExpandFileUrls([url], only)));
        var preferred = DownloadNetworkPolicy.ExpandFileUrls([url, expected], new(FileSource: 0));
        Assert.Equal(url, preferred[0]);
        Assert.Equal(expected, preferred.Last());
        Assert.Equal(preferred.Length, preferred.Distinct().Count());
    }

    [Fact]
    public async Task ArchivedVersionsMergeOnceAndNeverOverrideOrdinaryReleasesOrOfficialOnlyMode()
    {
        var settings = new GlobalSettingsService();
        var original = await settings.GetAsync();
        const string main = """
            {"versions":[{"id":"base","type":"release","url":"https://piston-meta.mojang.com/example.json"}]}
            """;
        const string extra = """
            {"versions":[
                {"id":"base","type":"snapshot","url":"https://zkitefly.github.io/unlisted-versions-of-minecraft/files/base.json","releaseTime":"2011-01-01"},
                {"id":"test","type":"pending","url":"https://zkitefly.github.io/unlisted-versions-of-minecraft/files/test.json","releaseTime":"2012-01-01"},
                {"id":"../x","type":"old_beta","url":"https://zkitefly.github.io/unlisted-versions-of-minecraft/files/test.json","releaseTime":"2012-01-01"},
                {"id":"untrusted","type":"snapshot","url":"https://example.test/unlisted-versions-of-minecraft/files/test.json","releaseTime":"2013-01-01"}
            ]}
            """;
        int mainRequests = 0, archiveRequests = 0;
        using var http = new HttpClient(new GameTransport((r, _) =>
        {
            var isArchive = r.RequestUri!.AbsolutePath.EndsWith("/version_manifest.json");
            if (isArchive) ++archiveRequests; else ++mainRequests;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(isArchive ? extra : main) });
        }));
        var center = new DownloadCenterService(http, settings, null!, null!);
        Assert.Equal("base", Assert.Single(await center.GetGameVersionsAsync()).Id);
        Assert.Equal(0, archiveRequests);
        var merged = await center.GetGameVersionsAsync(true);
        Assert.Equal(["base", "test"], merged.Select(v => v.Id));
        Assert.True(merged[1].IsPreview && merged[1].IsUnlisted);
        Assert.False(merged[0].IsUnlisted);
        Assert.Equal(merged, await center.GetGameVersionsAsync(true));
        Assert.Equal(1, archiveRequests);
        await settings.SaveAsync(original with { Download = original.Download with { VersionListSource = 3 } });
        Assert.Equal("base", Assert.Single(await center.GetGameVersionsAsync(true)).Id);
        Assert.Equal(1, archiveRequests);
        Assert.Equal(2, mainRequests);
    }

    [Fact]
    public async Task GameProfileMergesHmclPatchesForListingLaunchAndJavaWithoutChangingSource()
    {
        const string data = """
          {"id":"old","patches":[
            {"id":"fabric","priority":"20","inheritsFrom":"unused","mainClass":"test.Loader",
             "libraries":[{"name":"net.fabricmc:fabric-loader:0.16.0"}],"arguments":{"game":["--extra"]}},
            {"id":"game","priority":0,"version":"1.20.1","mainClass":"test.Vanilla","javaVersion":{"majorVersion":21},
             "libraries":[{"name":"com.mojang:authlib:4.0.43"}],"arguments":{"game":["--base"],"jvm":["-Xss1M"]}}
          ]}
          """;
        var file = WriteTestProfile("HMCL", data, _tempRoot);
        var metadata = VersionProfile.Read(file);
        Assert.Equal("1.20.1", metadata.GameVersion);
        Assert.Contains(new LoaderInfo(LoaderType.Fabric, "0.16.0"), metadata.Loaders);
        Assert.Null(metadata.InheritsFrom);
        var java = await Nexo.Core.Java.JavaLaunchRequirements.ReadAsync(_tempRoot, "HMCL", metadata.GameVersion, metadata.Loaders, default);
        Assert.Equal(21, java.Min);
        var path = new MinecraftPath(_tempRoot);
        var parameters = MinecraftLauncherParameters.CreateDefault(path);
        using var http = new HttpClient(new GameTransport((_, _) => throw new InvalidOperationException("Unexpected network access")));
        parameters.GameInstaller = new VerifiedGameInstaller(http, path, new(), new(), new());
        var profile = await GameVersionCatalog.ResolveAsync(new MinecraftLauncher(parameters), "HMCL", default);
        Assert.Equal("HMCL", profile.Id);
        Assert.Equal("HMCL", profile.MainJarId);
        Assert.Equal("test.Loader", profile.MainClass);
        Assert.Equal(["com.mojang:authlib:4.0.43", "net.fabricmc:fabric-loader:0.16.0"], profile.Libraries.Select(l => l.Name));
        Assert.Equal(["--base", "--extra"], profile.ConcatInheritedGameArguments().SelectMany(a => a.Values));
        Assert.Equal("-Xss1M", Assert.Single(profile.ConcatInheritedJvmArguments().SelectMany(a => a.Values)));
        Assert.Equal(data, File.ReadAllText(file));
        await File.WriteAllTextAsync(file, """{"patches":[]}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => GameVersionCatalog.ResolveAsync(new MinecraftLauncher(parameters), "HMCL", default));
    }

    [Fact]
    public void VersionProfileUsesExplicitMetadataAndLocalJarBeforeGuessingUnknownVersions()
    {
        var file = WriteTestProfile("renamed", """{"id":"local","mainClass":"net.minecraft.client.main.Main"}""");
        File.WriteAllBytes(Path.ChangeExtension(file, ".jar"), ModArchive("version.json", """{"name":"1.19.4"}"""));
        Assert.Equal("1.19.4", VersionProfile.Read(file).GameVersion);
        Assert.Equal("1.8.9", VersionProfile.Read(WriteTestProfile("vanilla",
            """{"downloads":{"client":{"url":"https://launcher.mojang.com/mc/game/1.8.9/client.jar"}}}""")).GameVersion);
        Assert.Equal("1.20.4", VersionProfile.Read(WriteTestProfile("Laby",
            """{"arguments":{"jvm":["-Dnet.labymod.running-version=1.20.4"]}}""")).GameVersion);
        Assert.Equal("1.20.6", VersionProfile.Read(WriteTestProfile("loader",
            """{"inheritsFrom":"renamed","arguments":{"game":["--fml.mcVersion","1.20.6"]}}""")).GameVersion);
        Assert.Equal("1.20.1", VersionProfile.Read(WriteTestProfile("My 1.20.1 Pack", "{}")).GameVersion);
    }

    [Fact]
    public async Task GameProfileResolvesOfflineInheritanceAndKeepsLocalVanillaIdsIntact()
    {
        var path = new MinecraftPath(_tempRoot);
        var parameters = MinecraftLauncherParameters.CreateDefault(path);
        using var http = new HttpClient(new GameTransport((_, _) => throw new InvalidOperationException("Unexpected network access")));
        parameters.GameInstaller = new VerifiedGameInstaller(http, path, new(), new(), new());
        var launcher = new MinecraftLauncher(parameters);
        void Write(string id, string data)
        {
            var dir = Directory.CreateDirectory(Path.Combine(path.Versions, id));
            File.WriteAllText(Path.Combine(dir.FullName, id + ".json"), data);
        }
        const string modified = """{"id":"1.16.5","mainClass":"test.Modified","libraries":[{"name":"com.mojang:authlib:2.3.31"}]}""";
        Write("1.16.5", modified);
        Write("custom", """{"id":"custom","inheritsFrom":"1.16.5","jar":"1.16.5"}""");
        var child = await GameVersionCatalog.ResolveAsync(launcher, "custom", default);
        Assert.Equal("test.Modified", child.ParentVersion?.MainClass);
        Assert.Equal("com.mojang:authlib:2.3.31", Assert.Single(child.ParentVersion!.Libraries).Name);
        Assert.Equal(modified, File.ReadAllText(Path.Combine(path.Versions, "1.16.5", "1.16.5.json")));
        Write("1.16.5", """{"id":"1.16.5","inheritsFrom":"custom"}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => GameVersionCatalog.ResolveAsync(launcher, "custom", default));
        Write("custom", """{"id":"custom","inheritsFrom":"../file"}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => GameVersionCatalog.ResolveAsync(launcher, "custom", default));
    }

    [Fact]
    public async Task GameCatalogChecksProfileBeforePublishingAndHandlesAncientStringFileSizes()
    {
        const string body = """
            {"id":"13w10a","mainClass":"test.Main","downloads":{"client":{"size":"500","sha1":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","url":"https://launcher.mojang.com/client.jar"}}}
            """;
        var entry = new GameVersionManifestItem("13w10a", "snapshot", DateTimeOffset.UtcNow,
            GameVersionCatalog.Archive + "files/id/id.json", new string('0', 40)) { IsUnlisted = true };
        var file = Path.Combine(_tempRoot, "13w10a.json");
        using var http = new HttpClient(new GameTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body)
        })));
        await Assert.ThrowsAsync<IOException>(() => GameVersionCatalog.DownloadProfileAsync(http, new(), entry, file, default));
        Assert.False(File.Exists(file));
        var correct = entry with { Sha1 = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(body))) };
        var version = await GameVersionCatalog.DownloadProfileAsync(http, new(), correct, file, default);
        Assert.Equal(500, version.Client?.Size);
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        Assert.Equal(500, doc.RootElement.GetProperty("downloads").GetProperty("client").GetProperty("size").GetInt32());
        await Assert.ThrowsAsync<IOException>(() => GameVersionCatalog.DownloadProfileAsync(http, new(), correct with { Id = "other" },
            file, default));
    }

    [Theory]
    [InlineData("1.16.5", "net.minecraftforge:forge:1.16.5-36.2.0", "1.16.5")]
    [InlineData("1.17.1", "net.minecraftforge:forge:1.17.1-37.0.0", "modded")]
    [InlineData("1.21.1", "net.neoforged:neoforge:21.1.172", "modded")]
    [InlineData("1.21.1", "net.fabricmc:fabric-loader:0.18.4", "1.21.1")]
    [InlineData("1.20.1", "org.quiltmc:quilt-loader:0.25.0", "1.20.1")]
    public async Task GameProfileResolvesRealClientJarFromInheritedAndRenamedProfiles(string game, string coordinate, string jar)
    {
        var path = new MinecraftPath(_tempRoot);
        var parameters = MinecraftLauncherParameters.CreateDefault(path);
        using var http = new HttpClient(new GameTransport((_, _) => throw new InvalidOperationException("Unexpected network access")));
        parameters.GameInstaller = new VerifiedGameInstaller(http, path, new(), new(), new());
        var launcher = new MinecraftLauncher(parameters);
        void Write(string id, object data)
        {
            var dir = Directory.CreateDirectory(Path.Combine(path.Versions, id));
            File.WriteAllText(Path.Combine(dir.FullName, id + ".json"), JsonSerializer.Serialize(data));
        }
        Write(game, new { id = game, mainClass = "demo.Standard" });
        Write("parent", new { id = "parent", inheritsFrom = game });
        Write("modded", new { id = "oldname", inheritsFrom = "parent", libraries = new[] { new { name = coordinate } } });
        var inherited = await GameVersionCatalog.ResolveAsync(launcher, "modded", default);
        Assert.Equal(jar, inherited.MainJarId);
        Assert.Equal(game, inherited.ParentVersion?.ParentVersion?.Id);
        Assert.Equal(coordinate, Assert.Single(inherited.Libraries).Name);
        Write("modded", new { id = "modded", inheritsFrom = game, jar = "direct", libraries = new[] { new { name = coordinate } } });
        Write("direct", new { id = "oldname" });
        Assert.Equal("direct", (await GameVersionCatalog.ResolveAsync(launcher, "modded", default)).MainJarId);
        Assert.Equal("direct", (await GameVersionCatalog.ResolveAsync(launcher, "direct", default)).MainJarId);
    }

    [Fact]
    public async Task GameCatalogRefreshesFreshButOutdatedCacheOnlyOnceForMissingNewId()
    {
        var settings = new DownloadSettings(VersionListSource: 3);
        var cache = GameVersionCatalog.CacheFile(3);
        await GameVersionCatalog.SaveAsync(cache, """{"versions":[{"id":"older","url":"https://piston-meta.mojang.com/old.json"}]}""", default);
        var requests = 0;
        using var client = new HttpClient(new GameTransport((request, _) =>
        {
            Assert.Equal("piston-meta.mojang.com", request.RequestUri!.Host);
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"versions":[{"id":"new","url":"https://piston-meta.mojang.com/new.json"}]}""")
            });
        }));
        Assert.Equal("new", (await GameVersionCatalog.FindVersionAsync(client, settings, "new", default)).Id);
        Assert.Equal("new", (await GameVersionCatalog.FindVersionAsync(client, settings, "new", default)).Id);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task GameCatalogCancellationDoesNotWaitForTransportThatIgnoresCancellation()
    {
        var never = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new GameTransport((_, _) => never.Task));
        using var canceled = new CancellationTokenSource();
        var loading = GameVersionCatalog.LoadAsync(http, new(VersionListSource: 3), false, true, canceled.Token);
        canceled.Cancel();
        try { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading.WaitAsync(TimeSpan.FromSeconds(1))); }
        finally { never.TrySetResult(new HttpResponseMessage(HttpStatusCode.BadRequest)); }
        Assert.False(File.Exists(GameVersionCatalog.CacheFile(3)));
    }

    [Fact]
    public async Task SourceProbesRejectMissingOrBlockedSourcesAndFallbackWhenHeadUnsupported()
    {
        using var http = new HttpClient(new GameTransport((request, _) =>
        {
            var code = request.RequestUri!.Host switch
            {
                "api.modrinth.com" => HttpStatusCode.Forbidden,
                "piston-meta.mojang.com" => HttpStatusCode.NotFound,
                _ => request.Method == HttpMethod.Head ? HttpStatusCode.MethodNotAllowed : HttpStatusCode.OK
            };
            return Task.FromResult(new HttpResponseMessage(code));
        }));
        var center = new DownloadCenterService(http, new GlobalSettingsService(), null!, null!);
        Assert.All(await center.GetSourcesAsync(), source => Assert.Equal("未测速", source.Measurement));
        var list = await center.GetSourcesAsync(true);
        var good = Assert.Single(list, x => x.IsHealthy);
        Assert.Equal("bmclapi", good.Id);
        Assert.NotNull(good.LatencyMs);
        Assert.All(list.Where(x => !x.IsHealthy), x =>
        {
            Assert.Null(x.LatencyMs);
            Assert.Equal(x.Id == "nexo" ? "登录后测速" : "连接失败", x.Measurement);
        });
    }

    [Fact]
    public async Task ManualDownloadResolvesMissingUrlViaOfficialManifestAndHandlesArchivedFileSizes()
    {
        var bytes = TestInstaller();
        var hash = Convert.ToHexString(SHA1.HashData(bytes));
        var manifest = JsonSerializer.Serialize(new { id = "13w10a", downloads = new
        {
            client = new { url = "https://launcher.mojang.com/client.jar", sha1 = hash, size = bytes.Length.ToString() },
            server = new { url = "https://launcher.mojang.com/server.jar", sha1 = hash, size = bytes.Length.ToString() }
        } });
        var handler = new RecordingHttpHandler((request, _) =>
        {
            var url = request.RequestUri!;
            Assert.False(DownloadNetworkPolicy.IsMirror(url));
            HttpContent data = url.AbsolutePath switch
            {
                "/mc/game/version_manifest_v2.json" => new StringContent("""{"versions":[{"id":"13w10a","url":"https://piston-meta.mojang.com/file.json"}]}"""),
                _ when url.AbsolutePath.EndsWith(".json") => new StringContent(manifest),
                _ => new ByteArrayContent(bytes)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = data });
        });
        using var http = new HttpClient(handler);
        var settings = new GlobalSettingsService();
        var original = await settings.GetAsync();
        await settings.SaveAsync(original with { Download = original.Download with { FileSource = 3, VersionListSource = 3 } });
        var content = new Nexo.Core.Content.InstanceContentService(null!, settings, http);
        var downloads = new DownloadCenterService(http, settings, null!, content);
        var server = new ManualDownloadItem(LoaderType.Vanilla, "13w10a", "13w10a", "Minecraft", "快照", "server.jar", IsServer: true);
        var serverFile = Path.Combine(_tempRoot, "server.jar");
        var done = await WaitForDownloadAsync(downloads, await downloads.EnqueueManualDownloadAsync(server, serverFile));
        Assert.True(done.IsCompleted, done.ErrorMessage);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(serverFile));
        var client = server with { IsServer = false, DownloadUrl = GameVersionCatalog.Archive + "files/id/id.json" };
        done = await WaitForDownloadAsync(downloads, await downloads.EnqueueManualDownloadAsync(client, _tempRoot));
        Assert.True(done.IsCompleted, done.ErrorMessage);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_tempRoot, "13w10a", "13w10a.json")));
        Assert.Equal(bytes.Length, json.RootElement.GetProperty("downloads").GetProperty("client").GetProperty("size").GetInt32());
    }

    [Fact]
    public async Task GameAssetIndexRejectsWrongMirrorHashAndSharesVerifiedCache()
    {
        const string data = """{"objects":{"x":{"hash":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","size":9}}}""";
        var path = new MinecraftPath(_tempRoot);
        var calls = 0;
        using var http = new HttpClient(new GameTransport((request, _) =>
        {
            ++calls;
            var text = DownloadNetworkPolicy.IsMirror(request.RequestUri!) ? data.Replace("9", "8") : data;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
        }));
        var installer = new VerifiedGameInstaller(http, path, new(FileSource: 0), new(), new());
        var extractor = new VerifiedAssetExtractor(installer);
        var profile = new MinecraftVersion("example")
        {
            AssetIndex = new AssetMetadata
            {
                Id = "123", Url = "https://piston-meta.mojang.com/v1/packages/hash/123.json",
                Sha1 = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(data))), Size = data.Length
            }
        };
        var rules = new RulesEvaluatorContext(LauncherOSRule.Current);
        var obj = Assert.Single(await extractor.Extract(path, profile, rules, default));
        Assert.Equal(9, obj.Size);
        Assert.Equal(2, calls);
        Assert.Equal(data, File.ReadAllText(path.GetIndexFilePath("123")));
        Assert.Single(await extractor.Extract(path, profile, rules, default));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task SourceProbesRunTogetherPreserveOrderAndRespectCancellation()
    {
        var seen = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new GameTransport(async (request, ct) =>
        {
            if (Interlocked.Increment(ref seen) == 3) gate.TrySetResult();
            await gate.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var center = new DownloadCenterService(http, new GlobalSettingsService(), null!, null!);
        var list = await center.GetSourcesAsync();
        Assert.Equal(0, seen);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var measured = await center.GetSourcesAsync(true, deadline.Token);
        Assert.Equal(list.Select(x => x.Id), measured.Select(x => x.Id));
        Assert.Equal(3, seen);
        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => center.GetSourcesAsync(true, cancel.Token));
    }
}
