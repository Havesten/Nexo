using System.Collections.Immutable;
using System.Net;
using Nexo.Core.Contracts.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Nexo.Core.Configuration;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Java;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    [Fact]
    public async Task InstallerJava_UsesOneConfirmedDownloadAcrossConcurrentInstallers()
    {
        using var http = new HttpClient();
        var java = new InstallerJava(_tempRoot);
        var prompts = 0;
        var content = new InstanceContentService(null!, null!, http, java: java, confirmInstallerJava: async (requirement, token) =>
        {
            Assert.Equal(21, requirement.MajorVersion);
            Assert.Contains("NeoForge", requirement.Message);
            Interlocked.Increment(ref prompts);
            await Task.Delay(40, token);
            return true;
        });
        var selected = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            content.ResolveLoaderInstallerJavaAsync(LoaderType.NeoForge, "1.21.1", "21.1.172", null, default)));
        Assert.Equal(1, prompts);
        Assert.Equal(1, java.Downloads);
        Assert.All(selected, j => Assert.Equal(Path.Combine(_tempRoot, "java.exe"), j.ExecutablePath));
    }

    [Fact]
    public async Task InstallerJava_DeclineAndCancellationNeverStartRuntimeDownload()
    {
        using var http = new HttpClient();
        var java = new InstallerJava(_tempRoot);
        Task<JavaRuntimeInfo> Run(JavaInstallerPrompt? prompt = null, CancellationToken ct = default) =>
            new InstanceContentService(null!, null!, http, java: java, confirmInstallerJava: prompt)
                .ResolveLoaderInstallerJavaAsync(LoaderType.Forge, "1.20.1", "47.0.0", null, ct);
        var missing = await Assert.ThrowsAsync<JavaRuntimeRequiredException>(() => Run());
        Assert.Equal(17, missing.MajorVersion);
        await Assert.ThrowsAsync<JavaInstallDeclinedException>(() => Run((_, _) => Task.FromResult(false)));
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Run((_, _) => { stop.Cancel(); return Task.FromResult(true); }, stop.Token));
        Assert.Equal(0, java.Downloads);
    }

    private sealed class InstallerJava(string folder) : IJavaManagerService
    {
        internal int Downloads;
        internal ImmutableArray<JavaRuntimeInfo> Runtimes = [];
        public ImmutableArray<JavaInstallOption> GetInstallOptions() =>
            [new(21, "Java 21", "", ""), new(17, "Java 17", "", "")];
        public Task<ImmutableArray<JavaRuntimeInfo>> ScanAsync(bool forceRescan = false, CancellationToken ct = default) =>
            Task.FromResult(Runtimes);
        public Task<JavaRuntimeInfo> InstallManagedAsync(int majorVersion, IProgress<OperationProgress>? progress = null,
            CancellationToken ct = default)
        {
            ++Downloads;
            File.WriteAllText(Path.Combine(folder, "java.exe"), "fixture");
            File.WriteAllText(Path.Combine(folder, "javaw.exe"), "fixture");
            var runtime = new JavaRuntimeInfo(Path.Combine(folder, "javaw.exe"), majorVersion.ToString(), majorVersion, "test", "x64", false);
            Runtimes = [runtime];
            return Task.FromResult(runtime);
        }
        public Task SetEnabledAsync(string executablePath, bool enabled, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetPreferredAsync(string executablePath, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<JavaRuntimeInfo> ImportAsync(string executablePath, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveAsync(string executablePath, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<JavaRuntimeInfo?> ResolveBestForMinecraftAsync(string mcVersion, string? overridePath = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private void WriteJavaProfile(string name, string json)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_tempRoot, "versions", name)).FullName;
        File.WriteAllText(Path.Combine(dir, name + ".json"), json);
    }

    [Theory]
    [InlineData(LoaderType.OptiFine, "1.20.1", "1.8.0_51", 8)]
    [InlineData(LoaderType.OptiFine, "26.1.1", "1.8.0_51", 8)]
    [InlineData(LoaderType.OptiFine, "26.1.2", "1.8.0_51", 21)]
    [InlineData(LoaderType.Forge, "1.16.5", "1.8.0_51", 17)]
    [InlineData(LoaderType.Forge, "1.16.5", "1.8.0_60", 8)]
    [InlineData(LoaderType.Forge, "1.16.5", "8.0.51.16", 17)]
    [InlineData(LoaderType.NeoForge, "1.21.1", "1.8.0_321", 21)]
    [InlineData(LoaderType.Cleanroom, "1.12.2", "1.8.0_321", 25)]
    public async Task InstallerJava_UsesTheInstallerMinimumWithoutChangingGameRequirements(LoaderType type, string game, string eight, int expected)
    {
        using var http = new HttpClient();
        var java = new InstallerJava(_tempRoot);
        var path = Path.Combine(_tempRoot, "java.exe");
        await File.WriteAllTextAsync(path, "metadata only");
        java.Runtimes = [.. new[] { 8, 17, 21, 25 }.Select(major =>
            new JavaRuntimeInfo(path, major == 8 ? eight : major.ToString(), major, "JDK", "x64", false))];
        var content = new InstanceContentService(null!, null!, http, java: java);
        var runtime = await content.ResolveLoaderInstallerJavaAsync(type, game, "0.5.1", null, default);
        Assert.Equal(expected, runtime.MajorVersion);
        Assert.Equal(0, java.Downloads);
    }

    [Fact]
    public async Task JavaScanIncludesRegisteredRootsDeepRuntimePathsAndLateEntries()
    {
        using var http = new HttpClient();
        var settings = new GlobalSettingsService();
        var manager = new JavaManagerService(http, settings);
        await manager.ScanAsync();
        var root = Path.Combine(_tempRoot, "OtherGame");
        var runtime = Directory.CreateDirectory(Path.Combine(root, "runtime"));
        for (var n = 0; n < 40; ++n) Directory.CreateDirectory(Path.Combine(runtime.FullName, "jdk-" + n));
        var bin = Directory.CreateDirectory(Path.Combine(runtime.FullName, "zz-jdk-41", "windows-x64", "java-runtime-gamma", "21.0.8", "bin"));
        var path = Path.Combine(bin.FullName, "java.exe");
        File.WriteAllText(path, "metadata only");
        File.WriteAllText(Path.Combine(bin.Parent!.FullName, "release"), "JAVA_VERSION=\"21.0.8\"\nOS_ARCH=\"amd64\"");
        var scratch = Directory.CreateDirectory(Path.Combine(runtime.FullName, ".install-partial", "bin"));
        File.WriteAllText(Path.Combine(scratch.FullName, "java.exe"), "not active");
        var found = new HashSet<string>();
        JavaManagerService.ScanRuntimeFolders(found, runtime.FullName, [], default);
        Assert.Equal(path, Assert.Single(found));
        Assert.Null(JavaManagerService.TryReadJavaExecutable(path));
        Assert.ThrowsAny<OperationCanceledException>(() => JavaManagerService.ScanRuntimeFolders(found, runtime.FullName, [], new(true)));
        await settings.UpdateAsync(s => s with { Download = s.Download with { AlternateMinecraftDirectories = [root] } });
        var scan = await manager.ScanAsync();
        Assert.Equal("21.0.8", Assert.Single(scan, entry => entry.ExecutablePath == path).Version);
    }

    [Fact]
    public async Task JavaRuntimeEnablementSurvivesFreshManagerAndCoversBothExecutables()
    {
        var bin = Directory.CreateDirectory(Path.Combine(_tempRoot, "Manual JDK", "bin"));
        File.WriteAllText(Path.Combine(bin.Parent!.FullName, "release"),
            "JAVA_VERSION=\"21.0.10\"\nOS_ARCH=\"amd64\"\nIMPLEMENTOR=\"Eclipse Adoptium\"");
        var java = Path.Combine(bin.FullName, "java.exe");
        var javaw = Path.Combine(bin.FullName, "javaw.exe");
        foreach (var file in new[] { java, javaw, Path.Combine(bin.FullName, "javac.exe") }) File.WriteAllText(file, "metadata only");
        using var http = new HttpClient();
        var manager = new JavaManagerService(http);
        var item = await manager.ImportAsync(javaw);
        Assert.True(item.IsJdk);
        Assert.True(item.IsEnabled);
        await manager.SetPreferredAsync(java);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.SetEnabledAsync(javaw, false));
        await manager.SetPreferredAsync("");
        await manager.SetEnabledAsync(java, false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.SetPreferredAsync(javaw));
        var restarted = new JavaManagerService(http);
        var all = await restarted.ScanAsync(true);
        var disabled = Assert.Single(all, x => x.ExecutablePath.StartsWith(bin.FullName, StringComparison.OrdinalIgnoreCase));
        Assert.False(disabled.IsEnabled);
        var reimported = await restarted.ImportAsync(java);
        Assert.False(reimported.IsEnabled);
        Assert.False(reimported.IsPreferred);
        Assert.Single(await restarted.ScanAsync(), x => x.ExecutablePath.StartsWith(bin.FullName, StringComparison.OrdinalIgnoreCase));
        Assert.Null(await restarted.ResolveBestForMinecraftAsync("1.21.1", javaw));
        Assert.Null(await restarted.ResolveBestForMinecraftAsync("1.21.1", java));
        Assert.Null(JavaManagerService.SelectBestJavaFromPool([disabled], 21, null));
        await restarted.SetEnabledAsync(javaw, true);
        Assert.Equal("21.0.10", (await restarted.ResolveBestForMinecraftAsync("1.21.1", java))?.Version);
        await restarted.RemoveAsync(java);
        Assert.DoesNotContain(await restarted.ScanAsync(), x => x.ExecutablePath.StartsWith(bin.FullName, StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(javaw));
        await Assert.ThrowsAsync<ArgumentException>(() => restarted.ImportAsync(Path.Combine(bin.FullName, "javac.exe")));
    }

    [Fact]
    public async Task JavaRegistryFailureLeavesInMemoryDefaultsAndImportedPathsUnchanged()
    {
        var bin = Directory.CreateDirectory(Path.Combine(_tempRoot, "Imported JDK", "bin"));
        File.WriteAllText(Path.Combine(bin.Parent!.FullName, "release"), "JAVA_VERSION=\"21.0.10\"\nOS_ARCH=\"amd64\"");
        var java = Path.Combine(bin.FullName, "java.exe");
        var javaw = Path.Combine(bin.FullName, "javaw.exe");
        File.WriteAllText(java, "test");
        File.WriteAllText(javaw, "test");
        using var http = new HttpClient();
        var manager = new JavaManagerService(http);
        await manager.ImportAsync(javaw);
        var initial = await manager.ScanAsync();
        var saved = LauncherStore.Read(NexoPaths.JavaRegistryFile);
        using (new BlockRecordWrites(NexoPaths.JavaRegistryFile))
        {
            foreach (Func<Task> change in new Func<Task>[] {
                () => manager.SetPreferredAsync(java),
                () => manager.SetEnabledAsync(java, false),
                () => manager.ImportAsync(java),
                () => manager.RemoveAsync(java) })
            {
                var error = await Record.ExceptionAsync(change);
                Assert.True(error is IOException or UnauthorizedAccessException, error?.Message);
                Assert.Equal(initial.ToArray(), (await manager.ScanAsync()).ToArray());
            }
        }
        Assert.Equal(saved, LauncherStore.Read(NexoPaths.JavaRegistryFile));
        await manager.SetPreferredAsync(java);
        Assert.True((await manager.ImportAsync(java)).IsPreferred);
        File.Delete(java);
        await Assert.ThrowsAsync<FileNotFoundException>(() => manager.SetPreferredAsync(java));
        await manager.RemoveAsync(java);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ManagedJavaRestoresPreviousRuntimeIfRegistryWriteFails(bool existing)
    {
        NexoPaths.EnsureAll();
        var target = Path.Combine(NexoPaths.ManagedRuntimesDirectory, "java-runtime");
        if (existing) File.WriteAllText(Path.Combine(Directory.CreateDirectory(target).FullName, "release"), "previous");
        var staging = Directory.CreateDirectory(Path.Combine(NexoPaths.ManagedRuntimesDirectory, ".install-fixture")).FullName;
        File.WriteAllText(Path.Combine(staging, "release"), "new");
        File.WriteAllText(NexoPaths.JavaRegistryFile, "[]");
        using (new BlockRecordWrites(NexoPaths.JavaRegistryFile))
        {
            var error = Record.Exception(() => JavaManagerService.CommitManagedRuntime(staging, target, []));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.Message);
            Assert.Equal(existing, Directory.Exists(target));
            if (existing) Assert.Equal("previous", File.ReadAllText(Path.Combine(target, "release")));
            Assert.Equal("new", File.ReadAllText(Path.Combine(staging, "release")));
        }
        JavaManagerService.CommitManagedRuntime(staging, target, []);
        Assert.Equal("new", File.ReadAllText(Path.Combine(target, "release")));
        Assert.Empty(Directory.GetDirectories(NexoPaths.ManagedRuntimesDirectory, ".*"));
    }

    [Fact]
    public void JavaChoosesJdkVendorAndHighestUpdateWithinTheClosestSupportedMajor()
    {
        var first = new JavaRuntimeInfo("jdk", "21.0.9+5", 21, "Oracle", "x64", false) { IsJdk = true };
        var recent = first with { ExecutablePath = "new", Version = "21.0.10+5" };
        var preferredVendor = first with { Vendor = "Eclipse Temurin" };
        var jre = first with { IsJdk = false, Vendor = "Eclipse Temurin" };
        Assert.Equal(recent, JavaManagerService.SelectBestJavaFromPool([first, jre, recent], 21, null));
        Assert.Equal(preferredVendor, JavaManagerService.SelectBestJavaFromPool([recent, preferredVendor], 21, null));
        Assert.Equal(jre, JavaManagerService.SelectBestJavaFromPool([jre, first with { MajorVersion = 25 }], 21, null));
        Assert.Equal(first, JavaManagerService.SelectBestJavaFromPool([first, preferredVendor with { IsEnabled = false, IsPreferred = true }], 21, null));
        var old = first with { Version = "1.8.0_51", MajorVersion = 8 };
        var update = old with { Version = "1.8.0_312" };
        Assert.Equal(update, JavaManagerService.SelectBestJavaFromPool([old, update, first], 8, null));
    }

    [Fact]
    public async Task JavaReadsClientJarRequirementOnlyWithoutAProfileOverride()
    {
        WriteJavaProfile("base", """{"id":"base"}""");
        WriteJavaProfile("child", """{"inheritsFrom":"base"}""");
        var jar = Path.Combine(_tempRoot, "versions", "base", "base.jar");
        File.WriteAllBytes(jar, ModArchive("version.json", """{"name":"pending","java_version":25}"""));
        Assert.Equal(25, (await JavaLaunchRequirements.ReadAsync(_tempRoot, "child", "pending", [], default)).Min);
        File.WriteAllBytes(jar, ModArchive("version.json", """{"name":"pending","java_version":26,"test":1}"""));
        Assert.Equal(26, (await JavaLaunchRequirements.ReadAsync(_tempRoot, "child", "pending", [], default)).Min);
        WriteJavaProfile("child", """{"inheritsFrom":"base","javaVersion":{"majorVersion":21}}""");
        Assert.Equal(21, (await JavaLaunchRequirements.ReadAsync(_tempRoot, "child", "pending", [], default)).Min);
    }

    [Theory]
    [InlineData("13w10a", 8)]
    [InlineData("21w18a", 8)]
    [InlineData("21w19a", 16)]
    [InlineData("1.18-pre1", 16)]
    [InlineData("1.18-pre2", 17)]
    [InlineData("23w13a_or_b", 17)]
    [InlineData("24w14potato", 17)]
    [InlineData("24w14a", 21)]
    [InlineData("26.4-rc-3", 25)]
    public void JavaWeeklyVersionsWithoutMetadataUseTheirOriginalGeneration(string version, int expected)
        => Assert.Equal(expected, JavaManagerService.RequiredJavaMajor(version));

    [Fact]
    public async Task JavaProfileReadsInheritedRequirementsAndExcludesGaps()
    {
        WriteJavaProfile("game", """{"javaVersion":{"majorVersion":17},"compatibleJavaMajors":[17,18,19]}""");
        WriteJavaProfile("loader", """{"inheritsFrom":"game","compatibleJavaMajors":[8,17,17,"21",null,0,"bad",25]}""");
        WriteJavaProfile("custom", """{"inheritsFrom":"loader","javaVersion":{"component":"java-runtime-delta"}}""");
        var req = await JavaLaunchRequirements.ReadAsync(_tempRoot, "custom", "1.16.5", [], default);
        Assert.Equal([17, 21, 25], req.Allowed.ToArray());
        Assert.True(req.Allows(21));
        Assert.False(req.Allows(18));
        Assert.False(req.Allows(8));
        Assert.False(req.Allows(26));

        WriteJavaProfile("custom", """{"inheritsFrom":"loader","javaVersion":{"majorVersion":"25"}}""");
        req = await JavaLaunchRequirements.ReadAsync(_tempRoot, "custom", "1.16.5", [], default);
        Assert.Equal([25], req.Allowed.ToArray());
        WriteJavaProfile("custom", """{"inheritsFrom":"loader","javaVersion":{"majorVersion":"30"}}""");
        req = await JavaLaunchRequirements.ReadAsync(_tempRoot, "custom", "1.16.5", [], default);
        Assert.Equal([8, 17, 21, 25], req.Allowed.ToArray());
    }

    [Theory]
    [InlineData("2024-04-02", 21)]
    [InlineData("2024-04-01", 17)]
    [InlineData("2021-11-16", 17)]
    [InlineData("2021-11-15", 16)]
    [InlineData("2021-05-11", 16)]
    [InlineData("2021-05-10", 8)]
    public async Task JavaSnapshotUsesBaseReleaseDate(string date, int expected)
    {
        WriteJavaProfile("snapshot", $$"""{"releaseTime":"{{date}}T11:10:00+00:00"}""");
        WriteJavaProfile("custom", """{"inheritsFrom":"snapshot","releaseTime":"2026-12-01T00:00:00Z"}""");
        var req = await JavaLaunchRequirements.ReadAsync(_tempRoot, "custom", "24w14a", [], default);
        Assert.Equal(expected, req.Min);
    }

    [Fact]
    public async Task JavaInvalidParentCannotEscapeVersionsOrLoop()
    {
        WriteJavaProfile("v", """{"inheritsFrom":"../other"}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => JavaLaunchRequirements.ReadAsync(_tempRoot, "v", "1.20", [], default));
        WriteJavaProfile("v", """{"inheritsFrom":"V"}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => JavaLaunchRequirements.ReadAsync(_tempRoot, "v", "1.20", [], default));
    }

    [Fact]
    public async Task OldForgeRespectsPatchLevelAsWellAsMajor()
    {
        var req = await JavaLaunchRequirements.ReadAsync(_tempRoot, "v", "1.16.5", [new(LoaderType.Forge, "36.2.25")], default);
        var early = new JavaRuntimeInfo("", "1.8.0_321", 8, "", "x64", false);
        Assert.True(req.Matches(early));
        Assert.False(req.Matches(early with { Version = "1.8.0_322-b02" }));
        Assert.False(req.Matches(early with { Version = "8u352" }));
        Assert.False(req.Matches(early with { MajorVersion = 17 }));
        var later = await JavaLaunchRequirements.ReadAsync(_tempRoot, "v", "1.16.5", [new(LoaderType.Forge, "36.2.26")], default);
        Assert.True(later.Matches(early with { Version = "1.8.0_402" }));
        Assert.Null(JavaManagerService.SelectBestJavaFromPool([early], 17, 21));
        Assert.Equal((17, (int?)18), JavaManagerService.ResolveJavaVersionRange("1.18.2",
            [new(LoaderType.Forge, "40.0.0"), new(LoaderType.OptiFine, "HD_U")]));
    }

    [Fact]
    public void LegacyFabricPlatformArtifactUsesNativeClassifierWithoutDownloadsBlock()
    {
        using var profile = JsonDocument.Parse("""{"natives":{"windows":"natives-windows-${arch}","linux":"natives-linux-${arch}","osx":"natives-osx-${arch}"}}""");
        var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        var path = InstanceContentService.ResolveMavenLibraryPath(profile.RootElement, "org.lwjgl.lwjgl:lwjgl-platform:2.9.4+legacyfabric.18");
        Assert.EndsWith($"lwjgl-platform-2.9.4+legacyfabric.18-natives-{platform}-{(Environment.Is64BitProcess ? 64 : 32)}.jar", path);
        using var wrong = JsonDocument.Parse("""{"natives":{"other":"unknown"}}""");
        Assert.Null(InstanceContentService.ResolveMavenLibraryPath(wrong.RootElement, "org.lwjgl.lwjgl:lwjgl-platform:2"));
    }

    [Fact]
    public void GameStartupFollowsProgressAndKeepsRecentLogs()
    {
        var log = new InstanceService.GameStartupLog();
        Assert.Equal(0, log.Observe("[CHAT] OpenAL initialized Crash report saved to ..."));
        Assert.Equal(1, log.Observe("start"));
        Assert.Equal(2, log.Observe("Setting user: Tester"));
        Assert.Equal(3, log.Observe("LWJGL version 3"));
        Assert.Equal(0, log.Observe("Setting user: Tester"));
        Assert.Equal(4, log.Observe("OpenAL initialized"));
        Assert.Equal(5, log.Observe("Created 1024x1024 minecraft:textures/atlas/blocks.png"));
        for (int i = 0; i < 1000; ++i) log.Observe($"entry-{i}");
        Assert.DoesNotContain("entry-499", log.Tail);
        Assert.Contains("entry-999", log.Tail);
        Assert.Equal(GameProcessState.Exited, log.EndState(0, true, false));
        Assert.Equal(GameProcessState.Crashed, log.EndState(0, false, false));
        Assert.Equal(GameProcessState.Crashed, log.EndState(1, true, false));
        log.Observe("Restarting Minecraft with command");
        Assert.Equal(GameProcessState.Exited, log.EndState(1, true, false));
        log.Observe("This crash report has been saved to: crash-2026.txt");
        Assert.Equal(GameProcessState.Crashed, log.EndState(0, true, false));
        Assert.Equal(GameProcessState.Cancelled, log.EndState(-1, true, true));
    }

    private sealed class RuntimeFixture(string exeName = "bin/java.exe", bool blockFile = false) : HttpMessageHandler
    {
        private static readonly byte[] Release = "JAVA_VERSION=\"1.8.0_51\"\nOS_ARCH=\"amd64\""u8.ToArray();
        private static readonly byte[] Executable = "metadata only"u8.ToArray();
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly System.Collections.Concurrent.ConcurrentQueue<Uri> Requests = [];
        private static object Raw(string path, byte[] bytes) => new
        {
            url = "https://piston-data.mojang.com/" + path, size = bytes.Length, sha1 = Convert.ToHexString(SHA1.HashData(bytes))
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Requests.Enqueue(uri);
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                files = new Dictionary<string, object>
                {
                    ["release"] = new { type = "file", downloads = new { raw = Raw("release", Release) } },
                    [exeName] = new { type = "file", downloads = new { raw = Raw("java", Executable) } }
                }
            });
            var metadata = new Dictionary<string, object>
            {
                ["jre-legacy"] = new[] { new { manifest = Raw("manifest", manifest) } }
            };
            var index = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
            {
                ["windows-x64"] = metadata, ["windows-arm64"] = metadata
            });
            if (uri.AbsolutePath == "/java" && blockFile)
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            var bytes = uri.AbsolutePath switch
            {
                "/manifest" => uri.Host.StartsWith("bmclapi", StringComparison.Ordinal) ? [0] : manifest,
                "/java" => new byte[Executable.Length], // Same size, wrong digest on both routes. Never executed.
                "/release" => Release,
                _ => index
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("bin/../../escape")]
    [InlineData("RELEASE")]
    [InlineData("bin/./java.exe")]
    public async Task ManagedJavaRejectsInvalidFileNamesBeforeTransfers(string invalid)
    {
        using var handler = new RuntimeFixture(invalid);
        using var http = new HttpClient(handler);
        var service = new JavaManagerService(http);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.InstallManagedAsync(8));
        Assert.DoesNotContain(handler.Requests, u => u.AbsolutePath is "/release" or "/java");
        Assert.False(File.Exists(Path.Combine(NexoPaths.ManagedRuntimesDirectory, "escape")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedJavaCorruptionOrCancellationRetainsPreviousInstallation(bool cancel)
    {
        var installed = Directory.CreateDirectory(Path.Combine(NexoPaths.ManagedRuntimesDirectory, "jre-legacy")).FullName;
        await File.WriteAllTextAsync(Path.Combine(installed, "release"), "previous");
        using var handler = new RuntimeFixture(blockFile: cancel);
        using var http = new HttpClient(handler);
        var service = new JavaManagerService(http);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var task = service.InstallManagedAsync(8, ct: cts.Token);
        if (cancel)
        {
            await handler.Started.Task.WaitAsync(cts.Token);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => task);
            Assert.Equal(2, handler.Requests.Count(u => u.AbsolutePath == "/java"));
        }
        Assert.Equal(2, handler.Requests.Count(u => u.AbsolutePath == "/manifest"));
        Assert.Equal("previous", await File.ReadAllTextAsync(Path.Combine(installed, "release")));
        Assert.Empty(Directory.GetDirectories(NexoPaths.ManagedRuntimesDirectory, ".*"));
    }
}
