using System.Net;
using System.Security.Cryptography;
using CmlLib.Core;
using CmlLib.Core.Files;
using CmlLib.Core.Tasks;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    private sealed class GameTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private static GameFile TestAsset(MinecraftPath path, string name, byte[] bytes) => new(name)
    {
        Path = Path.Combine(path.Assets, name),
        Url = "https://resources.download.minecraft.net/aa/" + name,
        Hash = Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant(),
        Size = bytes.Length
    };

    [Theory]
    [InlineData("assets", "objects/33/cache", false)]
    [InlineData("assets", "indexes/1.20.json", false)]
    [InlineData("libraries", "org/example/2.0/example-2.0.jar", false)]
    [InlineData("versions", "1.20.1/1.20.1.jar", true)]
    public async Task GameInstallerReusesVerifiedOtherRootsWithoutModifyingTheSource(string folder, string name, bool renamed)
    {
        var current = Path.Combine(_tempRoot, "current");
        var corrupt = Path.Combine(_tempRoot, "bad");
        var other = Path.Combine(_tempRoot, "verified");
        var data = "verified"u8.ToArray();
        var path = new MinecraftPath(current);
        var file = TestAsset(path, name, data) with { Path = Path.Combine(current, folder, name) };
        var valid = Path.Combine(other, folder, renamed ? "personal/personal.jar" : name);
        var invalid = Path.Combine(corrupt, folder, name);
        foreach (var candidate in new[] { valid, invalid, file.Path! })
            Directory.CreateDirectory(Path.GetDirectoryName(candidate)!);
        File.WriteAllBytes(valid, data);
        File.WriteAllText(invalid, "corrupt!");
        File.WriteAllText(file.Path!, "original");
        var requests = 0;
        using var http = new HttpClient(new GameTransport((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }));
        var settings = new DownloadSettings(DefaultMinecraftDirectory: current, AlternateMinecraftDirectories: [corrupt, other]);
        var installer = new VerifiedGameInstaller(http, path, settings, new(), new());
        await installer.Install([file], null, null, default);
        Assert.Equal(0, requests);
        Assert.Equal(data, File.ReadAllBytes(file.Path!));
        File.WriteAllText(file.Path!, "modified");
        Assert.Equal(data, File.ReadAllBytes(valid));
        Assert.Equal("corrupt!", File.ReadAllText(invalid));
        var forced = new VerifiedGameInstaller(http, path, settings with { SkipFileReuse = true }, new(), new());
        await forced.Install([file], null, null, default);
        Assert.Equal(1, requests);
        Assert.Equal(data, File.ReadAllBytes(file.Path!));
        Assert.Empty(Directory.GetFiles(current, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task GameInstallerDoesNotReuseUnverifiedFilesOrLeavePartialsOnCancel()
    {
        var root = Path.Combine(_tempRoot, "source");
        var target = Path.Combine(_tempRoot, "dest");
        var source = Path.Combine(root, "assets", "asset");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllBytes(source, new byte[500000]);
        File.WriteAllText(target, "old");
        var cache = new GameFileReuse(new DownloadSettings(DefaultMinecraftDirectory: root), null);
        var hash = Convert.ToHexString(SHA1.HashData(new byte[500000]));
        Assert.False(await cache.TryRestoreAsync(target, "assets", "../dest", 500000, hash, null, default));
        Assert.False(await cache.TryRestoreAsync(target, "assets", "asset", 500000, null, null, default));
        Assert.False(await cache.TryRestoreAsync(target, "assets", "asset", 500000, new string('0', 40), null, default));
        using var cancel = new CancellationTokenSource();
        var blocks = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cache.TryRestoreAsync(target, "assets", "asset", 500000, hash, token =>
            {
                if (++blocks == 3) cancel.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }, cancel.Token));
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(_tempRoot, "*.part"));
    }

    [Fact]
    public async Task GameInstallerRetriesCorruptMirrorWithoutReplacingValidFileOrLosingLegacyAliases()
    {
        var path = new MinecraftPath(_tempRoot);
        var settings = new DownloadSettings(FileSource: 0);
        var bytes = "expected"u8.ToArray();
        var primary = Path.Combine(path.Assets, "virtual", "old.ogg");
        var alias = Path.Combine(path.Assets, "virtual", "other.ogg");
        var file = TestAsset(path, "sample", bytes) with { UpdateTask = [new FileCopyTask(primary)] };
        var duplicate = file with { UpdateTask = [new FileCopyTask(alias)] };
        Directory.CreateDirectory(path.Assets);
        File.WriteAllText(file.Path!, "previous");
        var hosts = new List<string>();
        var handler = new GameTransport((request, _) =>
        {
            Assert.Equal("previous", File.ReadAllText(file.Path!));
            hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(DownloadNetworkPolicy.IsMirror(request.RequestUri) ? "bad-data"u8.ToArray() : bytes)
            });
        });
        using var http = new HttpClient(new MinecraftMirrorFallbackHandler(handler, null, policy: settings));
        var installer = new VerifiedGameInstaller(http, path, settings, new(), new());
        await installer.Install([file, duplicate], null, null, default);
        await File.WriteAllBytesAsync(primary, "damaged!"u8.ToArray());
        await installer.Install([file], null, null, default);
        Assert.Equal(["bmclapi2.bangbang93.com", "resources.download.minecraft.net"], hosts);
        Assert.Equal(bytes, File.ReadAllBytes(file.Path!));
        Assert.Equal(bytes, File.ReadAllBytes(primary));
        Assert.Equal(bytes, File.ReadAllBytes(alias));
        Assert.Empty(Directory.GetFiles(path.Assets, "*.part"));
    }

    [Fact]
    public async Task GameInstallerCombinesUrlsAndIntegrityForRepeatedFilesBeforeStartingTransfers()
    {
        var path = new MinecraftPath(_tempRoot);
        var bytes = "expected"u8.ToArray();
        var original = TestAsset(path, "component.jar", bytes);
        var calls = new List<string>();
        using var http = new HttpClient(new GameTransport((request, _) =>
        {
            calls.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(request.RequestUri.Host == "a.test" ? "bad-data"u8.ToArray() : bytes)
            });
        }));
        var installer = new VerifiedGameInstaller(http, path, new DownloadSettings(), new(), new());
        Directory.CreateDirectory(path.Assets);
        File.WriteAllText(original.Path!, "old-file");
        var first = original with { Url = "https://a.test/file", Hash = null, Size = 0 };
        var second = original with { Url = "https://b.test/file", Hash = null };
        await installer.Install([first, second, original with { Url = null }], null, null, default);
        Assert.Equal(["a.test", "b.test"], calls);
        Assert.Equal(bytes, File.ReadAllBytes(original.Path!));

        calls.Clear();
        var fresh = TestAsset(path, "new.jar", bytes);
        foreach (var conflict in new[] { original with { Size = 42 }, original with { Hash = new string('a', 40) },
                     original with { Hash = "broken" } })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                installer.Install([fresh, original, conflict], null, null, default).AsTask());
            Assert.Empty(calls);
            Assert.False(File.Exists(fresh.Path));
            Assert.Equal(bytes, File.ReadAllBytes(original.Path!));
        }
    }

    [Fact]
    public async Task GameInstallerFailedFirstFileTerminatesBoundedWorkAndPreservesOriginal()
    {
        var path = new MinecraftPath(_tempRoot);
        var settings = new DownloadSettings(MaxConcurrentThreads: 2, FileSource: 3);
        var bytes = "expected"u8.ToArray();
        var queue = Enumerable.Range(0, 1000).Select(i => TestAsset(path, i.ToString(), bytes)).ToArray();
        Directory.CreateDirectory(path.Assets);
        File.WriteAllText(queue[0].Path!, "previous");
        var calls = 0;
        var transport = new GameTransport(async (request, ct) =>
        {
            Interlocked.Increment(ref calls);
            if (!request.RequestUri!.AbsolutePath.EndsWith("/0")) await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        });
        using var http = new HttpClient(transport);
        var installer = new VerifiedGameInstaller(http, path, settings, new(), new());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var error = await Assert.ThrowsAsync<IOException>(() => installer.Install(queue, null, null, deadline.Token).AsTask());
        Assert.Contains("0", error.Message);
        Assert.InRange(calls, 3, 4);
        Assert.Equal("previous", File.ReadAllText(queue[0].Path!));
        Assert.Empty(Directory.GetFiles(path.Assets, "*.part"));
    }

    [Fact]
    public async Task GameInstallerCombinesConcurrentRepairsAndCountsOnlyActiveNetworkWorkers()
    {
        var path = new MinecraftPath(_tempRoot);
        var settings = new DownloadSettings(MaxConcurrentThreads: 3, FileSource: 3);
        var pool = new GameTransferPool();
        var bytes = "expected"u8.ToArray();
        int calls = 0, active = 0, max = 0;
        var gate = new object();
        using var http = new HttpClient(new GameTransport(async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            lock (gate) max = Math.Max(++active, max);
            try
            {
                await Task.Delay(30, ct);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }
            finally { lock (gate) active--; }
        }));
        var files = Enumerable.Range(0, 24).Select(i => TestAsset(path, i.ToString(), bytes)).ToArray();
        var first = new VerifiedGameInstaller(http, path, settings, pool, new());
        var second = new VerifiedGameInstaller(http, path, settings, pool, new());
        await Task.WhenAll(first.Install(files, null, null, default).AsTask(),
            second.Install(files.Reverse(), null, null, default).AsTask()).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(24, calls);
        Assert.InRange(max, 2, 3);
        Assert.Empty(Directory.GetFiles(path.Assets, "*.part"));
    }

    [Fact]
    public async Task GameInstallerHonorsPausedVerificationAndCancelsPendingRequests()
    {
        var path = new MinecraftPath(_tempRoot);
        var expected = "expected"u8.ToArray();
        var file = TestAsset(path, "test", expected);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new GameTransport(async (_, ct) =>
        {
            requested.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }));
        var installer = new VerifiedGameInstaller(http, path, new(), new(), new(), ct => pause.Task.WaitAsync(ct));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var task = installer.Install([file], null, null, timeout.Token).AsTask();
        Assert.False(requested.Task.IsCompleted);
        pause.SetResult();
        await requested.Task.WaitAsync(timeout.Token);
        timeout.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.False(File.Exists(file.Path));
        Assert.Empty(Directory.GetFiles(path.Assets, "*.part"));
        await Assert.ThrowsAsync<InvalidDataException>(() => installer.Install(
            [file with { Path = Path.Combine(_tempRoot, "outside.txt") }], null, null, default).AsTask());
    }
}
