using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Nexo.Core.Configuration;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Accounts;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;
using Nexo.Core.Java;
using Nexo.Core.Minecraft;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    private static byte[] TestInstaller()
    {
        using var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create, true))
        using (var entry = zip.CreateEntry("META-INF/MANIFEST.MF").Open()) entry.Write("Manifest-Version: 1.0"u8);
        return data.ToArray();
    }

    private static async Task<DownloadTaskProgress> WaitForDownloadAsync(IDownloadCenterService downloads, Guid id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await foreach (var update in downloads.WatchQueueAsync(timeout.Token))
            if (update.TaskId == id && !update.IsActive) return update;
        throw new InvalidOperationException();
    }

    [Fact]
    public async Task ManualClientAndServerSaveSeparatelyWithoutCreatingInstancesOrOverwritingFolders()
    {
        var bytes = TestInstaller();
        var hash = Convert.ToHexString(SHA1.HashData(bytes));
        var manifest = JsonSerializer.Serialize(new { id = "1.21.1", downloads = new
        {
            client = new { url = "https://test.invalid/client.jar", sha1 = hash, size = bytes.Length },
            server = new { url = "https://test.invalid/server.jar", sha1 = hash, size = bytes.Length }
        } });
        using var http = new HttpClient(new RecordingHttpHandler((req, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = req.RequestUri!.AbsolutePath.EndsWith(".json")
                ? new StringContent(manifest) : new ByteArrayContent(bytes) })));
        var settings = new GlobalSettingsService();
        var instances = CreateTestInstanceService(settings, http);
        var downloads = new DownloadCenterService(http, settings, instances, new InstanceContentService(instances, settings, http));
        var item = new ManualDownloadItem(LoaderType.Vanilla, "1.21.1", "1.21.1", "Minecraft", "正式版", "1.21.1.jar", "https://test.invalid/file.json");
        var folder = Path.Combine(_tempRoot, "saved");
        var client = await WaitForDownloadAsync(downloads, await downloads.EnqueueManualDownloadAsync(item, folder));
        Assert.True(client.IsCompleted, client.ErrorMessage);
        Assert.Equal(bytes.Length, client.CompletedBytes);
        Assert.Equal(bytes.Length, client.TotalBytes);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(folder, "1.21.1", "1.21.1.jar")));
        Assert.Equal(manifest, File.ReadAllText(Path.Combine(folder, "1.21.1", "1.21.1.json")));
        var existing = await WaitForDownloadAsync(downloads, await downloads.EnqueueManualDownloadAsync(item, folder));
        Assert.True(existing.IsFailed);
        var serverPath = Path.Combine(folder, "server.jar");
        var server = await WaitForDownloadAsync(downloads, await downloads.EnqueueManualDownloadAsync(item with { IsServer = true }, serverPath));
        Assert.True(server.IsCompleted, server.ErrorMessage);
        Assert.Equal(bytes.Length, server.TotalBytes);
        Assert.Equal(bytes, File.ReadAllBytes(serverPath));
        Assert.Empty(await instances.QueryAsync(new()));
        Assert.Empty(Directory.EnumerateDirectories(folder, ".nexo-*"));
    }

    [Fact]
    public async Task ManualInstallerRejectsHtmlAndRetainsOriginalUntilSuccessfulRetry()
    {
        var ok = false;
        var bytes = TestInstaller();
        using var http = new HttpClient(new RecordingHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = ok ? new ByteArrayContent(bytes) : new StringContent("<html>not a jar</html>") })));
        var settings = new GlobalSettingsService();
        var downloads = new DownloadCenterService(http, settings, null!, new InstanceContentService(null!, settings, http));
        var item = new ManualDownloadItem(LoaderType.Fabric, "1.21.1", "1.0", "Fabric", "正式版", "installer.jar", "https://example.test/test.jar");
        var path = Path.Combine(_tempRoot, "old.jar");
        File.WriteAllText(path, "old file");
        var fail = await WaitForDownloadAsync(downloads, await downloads.EnqueueManualDownloadAsync(item, path));
        Assert.True(fail.IsFailed);
        Assert.Equal("old file", File.ReadAllText(path));
        ok = true;
        var retry = await downloads.RetryTaskAsync(fail.TaskId);
        Assert.True(retry.HasValue);
        Assert.True((await WaitForDownloadAsync(downloads, retry.Value)).IsCompleted);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Empty(Directory.EnumerateDirectories(_tempRoot, ".nexo-*"));
    }

    [Fact]
    public async Task LabyModManifestRequiresAccountAndRetainsChannelAndAssetIntegrity()
    {
        var bytes = TestInstaller();
        var sha1 = Convert.ToHexString(SHA1.HashData(bytes));
        var latest = JsonSerializer.Serialize(new { labyModVersion = "51.6", commitReference = "ed4c3af4",
            size = bytes.Length - 14, sha1, minecraftVersions = new[] { new { version = "1.21.1" } }, assets = new { shader = sha1 } });
        using var http = new HttpClient(new RecordingHttpHandler((req, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = req.RequestUri!.AbsolutePath switch
            {
                var link when link.EndsWith("latest.json") => new StringContent(latest),
                var link when link.EndsWith("production.json") => new StringContent("""{"libraries":[],"isolated_libraries":[]}"""),
                var link when link.EndsWith(".json") => new StringContent("""{"mainClass":"net.minecraft.launchwrapper.Launch","libraries":[],"_minecraftVersion":"1.21.1"}"""),
                _ => new ByteArrayContent(bytes)
            } })));
        var content = new InstanceContentService(null!, new GlobalSettingsService(), http);
        Assert.Empty(await content.GetDetailedLoaderVersionsAsync(LoaderType.LabyMod, "1.20.1"));
        var versions = await content.GetDetailedLoaderVersionsAsync(LoaderType.LabyMod, "1.21.1");
        Assert.Equal(["production-51.6", "snapshot-51.6"], versions.Select(x => x.Version));
        var loader = await content.InstallLoaderInDirectoryAsync(_tempRoot, "1.21.1", LoaderType.LabyMod, versions[0].Version);
        var id = VersionProfile.FindLoader(Path.Combine(_tempRoot, "versions"), "1.21.1", loader);
        Assert.Equal("labymod-ed4c3af4-1.21.1", id);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(_tempRoot, "labymod-neo", "assets", "shader.jar")));
        var game = new GameInstance(Guid.NewGuid(), "Laby", "1.21.1", _tempRoot, null, false, null, TimeSpan.Zero, [loader]);
        var user = new GameAccount(Guid.NewGuid(), "Player", Guid.NewGuid().ToString("N"), GameAccountKind.Offline, true);
        Assert.Throws<InvalidOperationException>(() => InstanceService.ValidateLoaderAccount(game, user));
        InstanceService.ValidateLoaderAccount(game, user with { Kind = GameAccountKind.Microsoft });
        Assert.Equal(21, JavaManagerService.ResolveJavaVersionRange("1.8.9", [loader]).MinMajor);
    }
}
