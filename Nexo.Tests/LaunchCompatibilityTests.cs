using System.Runtime.InteropServices;
using System.Text.Json;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.Files;
using CmlLib.Core.ProcessBuilder;
using CmlLib.Core.Version;
using Nexo.Core.Configuration;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    private static JavaRuntimeInfo CompatibilityJava => new("java.exe", "21.0.10", 21, "test", "x64", true);

    [Theory]
    [InlineData(2000, 12, 31, false, false)]
    [InlineData(2011, 5, 24, true, true)]
    [InlineData(2011, 5, 25, true, false)]
    [InlineData(2013, 6, 24, true, false)]
    [InlineData(2013, 6, 25, false, false)]
    public void LaunchCompatibilityUsesBaseReleaseAndBothOptOuts(int year, int month, int day, bool legacy, bool mergeSort)
    {
        var parent = new MinecraftVersion("vanilla") { ReleaseTime = new(year, month, day, 3, 0, 0, TimeSpan.Zero) };
        var version = new MinecraftVersion("loader") { ParentVersion = parent, ReleaseTime = DateTimeOffset.UtcNow };
        var policy = LaunchCompatibility.Resolve(version, new(), new(), CompatibilityJava, _ => true);
        Assert.Equal(legacy, policy.LegacyFix);
        Assert.Equal(mergeSort, policy.LegacyMergeSort);
        Assert.False(policy.JavaWrapper);
        if (legacy)
            Assert.False(LaunchCompatibility.Resolve(version, new(), new(DisableJavaWrapper: false), CompatibilityJava, _ => true).JavaWrapper);
        Assert.False(LaunchCompatibility.Resolve(version, new(DisableLegacyFix: true), new(), CompatibilityJava, _ => true).LegacyFix);
        Assert.False(LaunchCompatibility.Resolve(version, new(), new(DisableLegacyFix: true), CompatibilityJava, _ => true).LegacyFix);
        Assert.False(LaunchCompatibility.Resolve(version, new(), new(DisableJavaWrapper: false),
            CompatibilityJava with { Architecture = "arm64" }, _ => true).JavaWrapper);
        parent.ParentVersion = version;
        Assert.Throws<InvalidDataException>(() => LaunchCompatibility.Resolve(version, new(), new(), CompatibilityJava, _ => true));
    }

    [Fact]
    public void LaunchCompatibilitySelectsOnlyTheEffectiveClientLwjglArtifact()
    {
        var child = new MinecraftVersion("child") { ParentVersion = new MinecraftVersion("base")
        {
            LibraryList = [new MLibrary("org.lwjgl:lwjgl:3.4.1")]
        } };
        child.LibraryList.AddRange([new MLibrary("org.lwjgl:lwjgl-glfw:3.4.0"), new MLibrary("org.lwjgl:lwjgl:3.3.2")]);
        Assert.False(LaunchCompatibility.Resolve(child, new(), new(), CompatibilityJava, _ => true).LwjglAgent);
        Assert.True(LaunchCompatibility.Resolve(child, new(), new(), CompatibilityJava, lib => lib.Name.EndsWith("3.4.1")).LwjglAgent);
        child.LibraryList.Clear();
        Assert.False(LaunchCompatibility.Resolve(child, new(DisableLwjglUnsafeAgent: true), new(), CompatibilityJava, _ => true).LwjglAgent);
        Assert.False(LaunchCompatibility.Resolve(child, new(), new(DisableLwjglUnsafeAgent: true), CompatibilityJava, _ => true).LwjglAgent);
    }

    [Fact]
    public async Task LaunchHelperRepairsCorruptCacheAndDoesNotExtractUnusedAgents()
    {
        var folder = Path.Combine(_tempRoot, "launch-libraries");
        Assert.False(Directory.Exists(folder));
        var paths = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => LaunchAssets.EnsureAsync(LaunchAssets.LegacyFix, default)));
        var path = Assert.Single(paths.Distinct());
        var original = File.ReadAllBytes(path);
        var wrong = original.ToArray();
        wrong[0] ^= 1;
        File.WriteAllBytes(path, wrong);
        await LaunchAssets.EnsureAsync(LaunchAssets.LegacyFix, default);
        Assert.Equal(original, File.ReadAllBytes(path));
        var when = File.GetLastWriteTimeUtc(path);
        await LaunchAssets.EnsureAsync(LaunchAssets.LegacyFix, default);
        Assert.Equal(when, File.GetLastWriteTimeUtc(path));
        Assert.Single(Directory.GetFiles(folder, "*.jar"));
        Assert.Empty(Directory.GetFiles(folder, "*.part"));
        Assert.True(File.Exists(Path.Combine(folder, "legacyfix-LICENSE.txt")));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => LaunchAssets.EnsureAsync("../test", default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LaunchAssets.EnsureAsync(LaunchAssets.JavaWrapper, new CancellationToken(true)));
    }

    [Fact]
    public async Task LaunchProfileUsesGameClasspathAndWrapperAfterAllJvmArguments()
    {
        var useWrapper = OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture != Architecture.Arm64;
        NexoPaths.DataRoot = Path.Combine(_tempRoot, "测试 with spaces");
        var path = new MinecraftPath(Path.Combine(NexoPaths.DataRoot, ".minecraft"));
        using var owner = new MinecraftLauncherFactory().Create(path, GlobalSettings.CreateDefault());
        var parent = new MinecraftVersion("vanilla")
        {
            MainClass = "game.Main",
            ReleaseTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            GameArgumentsForBaseVersion = [new MArgument("--parent")],
            Logging = new MLogFileMetadata { Argument = "-Dlog4j.configurationFile=vanilla.xml" },
            LibraryList = [new MLibrary("org.lwjgl:lwjgl:3.4.1") { Artifact = new MFileMetadata { Path = "lwjgl.jar" } }]
        };
        var profile = new MinecraftVersion("child")
        {
            ParentVersion = parent,
            GameArguments = [new MArgument("--child")]
        };
        var game = new GameInstance(Guid.NewGuid(), "child", "26.1", path.BasePath, null, false, null, default, []);
        var setup = new VersionSetup(ExtraClasspath: @"a b.jar;lib2.jar", UseDebugLog4j: true);
        var global = GlobalSettings.CreateDefault() with { Launch = new(DisableJavaWrapper: false) };
        using var process = await InstanceService.BuildLaunchProcessAsync(owner.Launcher, profile, game, setup, global,
            CompatibilityJava, MSession.CreateOfflineSession("Test"), 4096, 1024, [], null, default);
        var args = useWrapper ? process.StartInfo.ArgumentList.ToList() : InstanceService.SplitCommandLineArgs(process.StartInfo.Arguments);
        var index = args.IndexOf("-jar");
        var classpath = useWrapper ? DecodeLaunchArgument(args[index + 2]) : args[args.IndexOf("-cp") + 1];
        var cp = classpath.Split(';');
        Assert.EndsWith("lib2.jar", cp[0]);
        Assert.EndsWith("a b.jar", cp[1]);
        Assert.EndsWith("lwjgl.jar", cp[2]);
        Assert.Contains(args, arg => arg.StartsWith("-javaagent:") && arg.EndsWith(LaunchAssets.GameFix + "=lwjgl"));
        Assert.DoesNotContain(args, x => x.StartsWith("-Xbootclasspath"));
        Assert.EndsWith(LaunchAssets.DebugConfig, Assert.Single(args, x => x.StartsWith("-Dlog4j.configurationFile=")));
        if (useWrapper)
        {
            Assert.True(index > args.IndexOf("-Xms1024m") && args.IndexOf("-Xms1024m") >= 0);
            Assert.EndsWith(LaunchAssets.JavaWrapper, args[index + 1]);
            Assert.DoesNotContain("-cp", args.Take(index));
            Assert.Equal(["game.Main", "--parent", "--child"], args.Skip(index + 3).Take(3).Select(DecodeLaunchArgument));
        }
        Assert.Null(profile.MainClass);
        Assert.Empty(profile.Libraries);
        Assert.Single(parent.GameArgumentsForBaseVersion);
        Assert.Equal("-Dlog4j.configurationFile=vanilla.xml", parent.Logging.Argument);
    }

    private static string DecodeLaunchArgument(string value) =>
        System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/')));

    [Fact]
    public void JavaBootstrapKeepsLargeClasspathsOffTheWindowsCommandLine()
    {
        if (!OperatingSystem.IsWindows()) return;
        var info = new System.Diagnostics.ProcessStartInfo("java.exe");
        var classpath = string.Join(';', Enumerable.Range(0, 320).Select(i =>
            Path.Combine(_tempRoot, "模组 with spaces", new string('x', 72), $"{i}.jar")));
        foreach (var arg in new[] { "-cp", classpath, "game.Main", "", "带引号的 \"参数\"" })
            info.ArgumentList.Add(arg);

        JavaLaunchBootstrap.EncodeInstallerProcess(info, "nexo-java-launch.jar", 21);

        Assert.Equal(JavaLaunchBootstrap.OpenLoader, info.ArgumentList[0]);
        Assert.Equal("-jar", info.ArgumentList[1]);
        var marker = info.ArgumentList[3];
        Assert.StartsWith("!", marker);
        var count = int.Parse(marker.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(count > 1);
        var encoded = string.Concat(Enumerable.Range(0, count).Select(i =>
            info.Environment["NEXO_JAVA_CLASSPATH_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)]));
        Assert.Equal(classpath, DecodeLaunchArgument(encoded));
        Assert.Equal(new[] { "game.Main", "", "带引号的 \"参数\"" }, info.ArgumentList.Skip(4).Select(DecodeLaunchArgument));
    }

    [Fact]
    public void LaunchSizeRespectsInheritanceAndOnlyCompensatesAffectedJava8Updates()
    {
        var inst = new GameInstance(Guid.NewGuid(), "test", "1.12.2", _tempRoot, null, false, null, default, []);
        var window = new LauncherWindowMetrics(1350, 900, 1.5);
        var global = GlobalSettings.CreateDefault() with { Launch = new(DefaultWindowMode: WindowResolutionMode.Custom,
            DefaultWindowWidth: 1500, DefaultWindowHeight: 900) };
        var setup = new VersionSetup(WindowWidth: 1200, WindowHeight: 600);
        var legacyJava = CompatibilityJava with { MajorVersion = 8, Version = "1.8.0_321-b01" };
        Assert.Equal((1500, 900), InstanceService.ResolveGameWindowSize(inst, setup, global, CompatibilityJava, window));
        Assert.Equal((1000, 600), InstanceService.ResolveGameWindowSize(inst, setup, global, legacyJava, window));
        Assert.Equal((1500, 900), InstanceService.ResolveGameWindowSize(inst, setup, global, legacyJava with { Version = "8u322" }, window));
        Assert.Equal((1500, 900), InstanceService.ResolveGameWindowSize(inst with { Loaders = [new(LoaderType.Forge, "1")] },
            setup, global, legacyJava, window));
        Assert.Equal((1200, 600), InstanceService.ResolveGameWindowSize(inst, setup with { WindowMode = WindowResolutionMode.Custom },
            global, CompatibilityJava, window));
        Assert.Equal((1350, 900), InstanceService.ResolveGameWindowSize(inst, setup with { WindowMode = WindowResolutionMode.Launcher },
            global, CompatibilityJava, window));
        Assert.Equal((854, 480), InstanceService.ResolveGameWindowSize(inst, setup with { WindowMode = WindowResolutionMode.Fullscreen },
            global, CompatibilityJava, window));
    }

    [Fact]
    public void GpuPreferenceLeavesManualOverridesAndUnrelatedValuesAlone()
    {
        const string other = "AutoHDREnable=1;";
        Assert.Equal("GpuPreference=2;", InstanceService.DesiredGpuPreference(null, true, null));
        Assert.Equal("GpuPreference=1;", InstanceService.DesiredGpuPreference("GpuPreference=1;", true, null));
        Assert.Equal("GpuPreference=2;", InstanceService.DesiredGpuPreference("GpuPreference=2;", false, null));
        Assert.Equal(other + "GpuPreference=2;", InstanceService.DesiredGpuPreference(other + "GpuPreference=0;", true, null));
        Assert.Equal(other, InstanceService.DesiredGpuPreference(other + "GpuPreference=2;", false, other));
        Assert.Equal(other + "GpuPreference=1;", InstanceService.DesiredGpuPreference(other + "GpuPreference=1;", false, other));
    }

    [Fact]
    public async Task LegacyIniAndSavedSetupRetainPortsAndPerVersionCompatibilityChoices()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_tempRoot, "PCL")).FullName;
        File.WriteAllLines(Path.Combine(folder, "Setup.ini"), [
            "VersionServerEnter=example.test:25571", "VersionArgumentInfo:Play=foo", "VersionAdvanceDisableLF:True",
            "VersionAdvanceDisableJLW=True", "VersionAdvanceDisableLwjglUnsafeAgent=1", "VersionAdvanceRenderer=4",
            "VersionAdvanceRun=unsafe", "VersionAdvanceJvm=unsafe"
        ]);
        var setup = VersionSetupService.ReadExistingSetup(_tempRoot);
        Assert.Equal("example.test:25571", setup.AutoJoinServer);
        Assert.Equal("Play=foo", setup.CustomVersionInfo);
        Assert.Equal("zink", setup.Renderer);
        Assert.True(setup.DisableLegacyFix && setup.DisableJavaWrapper && setup.DisableLwjglUnsafeAgent);
        Assert.Null(setup.JvmPrefixArgs);
        Assert.Null(setup.PreLaunchCommand);
        var service = new VersionSetupService();
        var id = Guid.NewGuid();
        await service.SaveAsync(id, setup);
        Assert.Equal(setup, await service.GetAsync(id));
        LauncherStore.Write(NexoPaths.SettingsFile, """{"Launch":{},"Download":{},"Appearance":{},"Language":"zh-CN","Network":{},"Compatibility":{}}""");
        var loaded = await new GlobalSettingsService().GetAsync();
        Assert.True(loaded.Download.FixAuthlib && loaded.Launch.DisableJavaWrapper && loaded.Launch.SetGpuPreference);
        Assert.False(loaded.Launch.DisableLegacyFix || loaded.Launch.DisableLwjglUnsafeAgent);
    }

    [Fact]
    public async Task AuthlibCorrectionIsLimitedToStagedVanilla1165AndPreservesUnrelatedMetadata()
    {
        using var workspace = GameInstallWorkspace.Create(_tempRoot, "Test", "1.16.5");
        var dir = Directory.CreateDirectory(Path.Combine(workspace.RuntimeDirectory, "versions", "1.16.5")).FullName;
        const string json = """
            {"id":"1.16.5","mainClass":"test.Main","unrelated":76328,"libraries":[
            {"name":"com.mojang:authlib:2.1.28","downloads":{"artifact":{"size":76328,"path":"old.jar","url":"https://example.test/old.jar"}}},
            {"name":"other:authlib:2.1.28","downloads":{"artifact":{"size":76328}}}]}
            """;
        var file = Path.Combine(dir, "1.16.5.json");
        File.WriteAllText(file, json);
        File.WriteAllBytes(Path.ChangeExtension(file, ".jar"), [3, 5]);
        using var profile = new JsonVersion(JsonDocument.Parse(json), new());
        Assert.Same(profile, await workspace.ApplyInstallFixesAsync(profile, false, default));
        Assert.Equal(json, File.ReadAllText(file));
        var effective = await workspace.ApplyInstallFixesAsync(profile, true, default);
        var updated = effective.Libraries.First();
        Assert.Equal("com.mojang:authlib:2.3.31", updated.Name);
        Assert.Equal(87662, updated.Artifact!.Size);
        Assert.Equal("bbd00ca33b052f73a6312254780fc580d2da3535", updated.Artifact.Sha1);
        Assert.Equal("https://libraries.minecraft.net/" + updated.Artifact.Path, updated.Artifact.Url);
        Assert.Equal(76328, effective.Libraries.Last().Artifact!.Size);
        Assert.Same(effective, await workspace.ApplyInstallFixesAsync(effective, true, default));
        await InstanceContentService.WriteVersionProfileAsync(workspace.RuntimeDirectory, workspace.Instance, true, default);
        using var written = JsonDocument.Parse(File.ReadAllText(Path.Combine(workspace.Instance.Directory, "Test.json")));
        Assert.Equal(76328, written.RootElement.GetProperty("unrelated").GetInt32());
        Assert.Equal(updated.Name, written.RootElement.GetProperty("libraries")[0].GetProperty("name").GetString());
        Assert.Equal("com.mojang:authlib:2.1.28", profile.Libraries.First().Name);
    }
}
