using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.Files;
using CmlLib.Core.ProcessBuilder;
using CmlLib.Core.Version;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Minecraft;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    [Theory]
    [InlineData("renamed", 2023, 4, 4, false)]
    [InlineData("23w13a", 2023, 4, 5, true)]
    [InlineData("renamed", 2023, 4, 5, true)]
    [InlineData("23w13a", 0, 0, 0, false)]
    [InlineData("23w14a", 0, 0, 0, true)]
    [InlineData("1.19.4", 0, 0, 0, false)]
    [InlineData("26.1", 0, 0, 0, true)]
    public void QuickPlayUsesBaseGameDateIncludingWeeklySnapshots(string game, int y, int m, int d, bool modern)
    {
        var date = y == 0 ? default : new DateTime(y, m, d);
        var args = new List<MArgument>();
        InstanceService.ApplyQuickPlayArguments(args, game, "[::1]:27404", null, out var ip, out var port, date);
        if (modern)
        {
            Assert.Null(ip);
            Assert.Equal(["--quickPlayMultiplayer", "[::1]:27404"], args.SelectMany(a => a.Values));
        }
        else
        {
            Assert.Equal("::1", ip);
            Assert.Equal(27404, port);
        }
        args.Clear();
        InstanceService.ApplyQuickPlayArguments(args, game, "example.org", "Test World", out ip, out _, date);
        Assert.Null(ip);
        if (modern) Assert.Equal(["--quickPlaySingleplayer", "Test World"], args.SelectMany(a => a.Values));
        else Assert.Empty(args);
    }

    [Theory]
    [InlineData(LoaderType.Forge)]
    [InlineData(LoaderType.LiteLoader)]
    public async Task LaunchCombinesOptiFineAndOtherTweakersWithoutEditingProfiles(LoaderType loader)
    {
        var path = new MinecraftPath(_tempRoot);
        var settings = GlobalSettings.CreateDefault();
        using var owner = new MinecraftLauncherFactory().Create(path, settings);
        var parent = new MinecraftVersion("1.12.2")
        {
            MainClass = "game.Main",
            ReleaseTime = new(2017, 9, 18, 0, 0, 0, TimeSpan.Zero),
            GameArgumentsForBaseVersion = [new MArgument(["--version", "foo", "--tweakClass", "optifine.OptiFineTweaker"])],
            LibraryList = [new MLibrary("a:one:1") { Artifact = new() { Path = "first.jar" } },
                new MLibrary("a:two:1") { Artifact = new() { Path = "last.jar" } }]
        };
        var profile = new MinecraftVersion("test")
        {
            ParentVersion = parent, ReleaseTime = DateTimeOffset.UtcNow,
            LibraryList = [new MLibrary("optifine:OptiFine:1.12.2_HD_U_G5") { Artifact = new MFileMetadata { Path = "optifine.jar" } }],
            JvmArguments = [new MArgument(["-XX:MaxDirectMemorySize=256M", "--add-opens", "a", "--add-opens", "a", "--add-opens", "b"])],
            GameArguments = [new MArgument(["--version", "foo", "--tweakClass", "optifine.OptiFineForgeTweaker", "--tweakClass", "loader.Main"])]
        };
        var instance = new GameInstance(Guid.NewGuid(), "test", "1.12.2", path.BasePath, null, false, null, default,
            [new(loader, "1"), new(LoaderType.OptiFine, "G5")]);
        using var process = await InstanceService.BuildLaunchProcessAsync(owner.Launcher, profile, instance, new(), settings,
            CompatibilityJava, MSession.CreateOfflineSession("Test"), 4096, 1024, [],
            new(instance.Id, Guid.NewGuid(), "test.invalid"), default);
        var args = InstanceService.SplitCommandLineArgs(process.StartInfo.Arguments);
        Assert.DoesNotContain("-XX:MaxDirectMemorySize=256M", args);
        Assert.Equal(2, args.Count(x => x == "--add-opens"));
        Assert.Single(args, x => x == "--version");
        Assert.DoesNotContain("optifine.OptiFineTweaker", args);
        Assert.Single(args, x => x == "optifine.OptiFineForgeTweaker");
        Assert.True(args.IndexOf("optifine.OptiFineForgeTweaker") > args.IndexOf("loader.Main"));
        Assert.Equal(["--server", "test.invalid", "--port", "25565"], args.Skip(args.IndexOf("--server")).Take(4));
        var cp = args[args.IndexOf("-cp") + 1].Split(';');
        Assert.Equal(["first.jar", "optifine.jar", "last.jar"], cp.Take(3).Select(s => Path.GetFileName(s)));
        Assert.Single(profile.Libraries);
        Assert.Contains("optifine.OptiFineTweaker", parent.GameArgumentsForBaseVersion[0].Values);
    }

    [Fact]
    public async Task LaunchUsesOnlyVerifiedPlayerFieldsAcrossInheritedAndCustomArguments()
    {
        var path = new MinecraftPath(_tempRoot);
        var settings = GlobalSettings.CreateDefault();
        using var owner = new MinecraftLauncherFactory().Create(path, settings);
        var parent = new MinecraftVersion("1.21.1")
        {
            MainClass = "game.Main",
            GameArgumentsForBaseVersion = [new MArgument(["--username", "OldPlayer", "--uuid", "old-id", "--accessToken", "old-value"])]
        };
        var profile = new MinecraftVersion("imported")
        {
            ParentVersion = parent,
            GameArguments = [new MArgument(["--username=OldPlayer", "--userType", "legacy", "--version", "demo"])]
        };
        var setup = new VersionSetup(GameSuffixArgs: "--uuid other --USERtype=mojang --username other --session ignored --accessToken ignored --custom hello");
        var player = new MSession("Current", "example-test-value", Guid.NewGuid().ToString("N")) { UserType = "msa" };
        var instance = new GameInstance(Guid.NewGuid(), "imported", "1.21.1", path.BasePath, null, false, null, default, []);
        using var proc = await InstanceService.BuildLaunchProcessAsync(owner.Launcher, profile, instance, setup, settings,
            CompatibilityJava, player, 4096, 1024, [], null, default);
        var args = InstanceService.SplitCommandLineArgs(proc.StartInfo.Arguments);
        foreach (var (field, value) in new[] { ("--username", player.Username), ("--uuid", player.UUID),
            ("--accessToken", player.AccessToken), ("--userType", "msa"), ("--custom", "hello") })
        {
            Assert.Single(args, arg => arg == field);
            Assert.Equal(value, args[args.IndexOf(field) + 1]);
        }
        Assert.DoesNotContain("--session", args);
        Assert.DoesNotContain(args, s => s.Contains("OldPlayer") || s is "other" or "ignored" or "old-value");
        Assert.Contains("OldPlayer", parent.GameArgumentsForBaseVersion[0].Values);
    }

    [Fact]
    public void LaunchQuotedValuesRoundTripThroughTheWindowsCommandLine()
    {
        string[] tokens = ["", "one", @"C:\Program Files\Java\", @"C:\Users\", "a\tb", "-Dnote=\"Hello World\"",
            @"\\files\java dir\\", "a\\\"b", "\\\"\\", "ends in \\", "path with \\\\\"quote", "中文 字符"];
        var escaped = string.Join(" ", tokens.Select(LaunchArgumentProfile.PrepareForBuilder)
            .Select(CmlLib.Core.CommandParser.KeyValueArgument.Escape));
        Assert.Equal(tokens, InstanceService.SplitCommandLineArgs(escaped));
        Assert.Equal(["-Dtitle=Test World", "", "a\"b", "c"], InstanceService.SplitCommandLineArgs(
            "-Dtitle=\"Test World\"  \"\"  \"a\"\"b\"\tc"));
        Assert.Throws<InvalidDataException>(() => LaunchArgumentProfile.PrepareForBuilder("a\0b"));
    }

    [Theory]
    [InlineData("", "  ", "")]
    [InlineData("My global info", "  ", "My global info")]
    [InlineData("Global", " Local ", "Local")]
    public async Task GameLaunchPreservesQuotedSuffixAndSuppressesOnlyAnEmptyVersionLabel(string global, string local, string expected)
    {
        var path = new MinecraftPath(_tempRoot);
        var settings = GlobalSettings.CreateDefault() with { Launch = new(DefaultCustomInfo: global) };
        using var owner = new MinecraftLauncherFactory().Create(path, settings);
        var profile = new MinecraftVersion("test")
        {
            MainClass = "game.Main",
            GameArguments = [new MArgument(["--versionType", "${version_type}", "--label", "${version_type}", "--demo"])],
            JvmArguments = [new MArgument(["-Dbuild=${version_type}"])]
        };
        var setup = new VersionSetup(CustomVersionInfo: local, JvmPrefixArgs: "-Dpath=\"C:\\Test Dir\\\\\" -Dnote=\\\"quoted\\\"",
            GameSuffixArgs: "--demo --message \"a b\" --empty \"\" --end \"C:\\Test Dir\\\\\"");
        var instance = new GameInstance(Guid.NewGuid(), "test", "1.21.1", path.BasePath, null, false, null, default, []);
        using var process = await InstanceService.BuildLaunchProcessAsync(owner.Launcher, profile, instance, setup, settings,
            CompatibilityJava, MSession.CreateOfflineSession("Test"), 4096, 1024, [], null, default);
        var args = InstanceService.SplitCommandLineArgs(process.StartInfo.Arguments);
        Assert.Contains("-Dbuild=" + expected, args);
        Assert.Contains(@"-Dpath=C:\Test Dir\", args);
        Assert.Contains("-Dnote=\"quoted\"", args);
        Assert.Single(args, x => x == "--demo");
        Assert.Equal(expected, args[args.IndexOf("--label") + 1]);
        if (expected.Length == 0) Assert.DoesNotContain("--versionType", args);
        else Assert.Equal(expected, args[args.IndexOf("--versionType") + 1]);
        Assert.Equal(["--message", "a b", "--empty", "", "--end", @"C:\Test Dir\"], args.Skip(args.IndexOf("--message")).Take(6));
        Assert.Contains("--versionType", profile.GameArguments[0].Values);
    }

    [Fact]
    public void LaunchDistinguishesGameDefaultTitleFromGlobalTitle()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_tempRoot, "PCL"));
        var file = Path.Combine(folder.FullName, "config.v1.yml");
        var global = new GlobalLaunchSettings(DefaultWindowTitle: "Global");
        File.WriteAllText(file, "VersionArgumentTitleEmpty: false");
        Assert.Equal("Global", InstanceService.ResolveWindowTitle(VersionSetupService.ReadExistingSetup(_tempRoot), global));
        File.WriteAllText(file, "VersionArgumentTitleEmpty: true");
        Assert.Empty(InstanceService.ResolveWindowTitle(VersionSetupService.ReadExistingSetup(_tempRoot), global));
        File.WriteAllText(file, "VersionArgumentTitleEmpty: true\nVersionArgumentTitle: Custom");
        Assert.Equal("Custom", InstanceService.ResolveWindowTitle(VersionSetupService.ReadExistingSetup(_tempRoot), global));
    }

    [Fact]
    public async Task LaunchAvoidsResolutionForOldGamesAndUnneededCleanroomLibraries()
    {
        var path = new MinecraftPath(_tempRoot);
        var settings = GlobalSettings.CreateDefault();
        using var owner = new MinecraftLauncherFactory().Create(path, settings);
        var profile = new MinecraftVersion("test")
        {
            MainClass = "game.Main",
            ReleaseTime = new(2013, 6, 16, 0, 0, 0, TimeSpan.Zero),
            LibraryList = [new MLibrary("net.java.dev.jna:platform:3.4.0") { Artifact = new() { Path = "remove.jar" } },
                new MLibrary("com.ibm.icu:icu4j-core-mojang:51.2") { Artifact = new() { Path = "obsolete.jar" } },
                new MLibrary("net.java.dev.jna:platform:5.4.0") { Artifact = new() { Path = "keep.jar" } }]
        };
        var instance = new GameInstance(Guid.NewGuid(), "test", "test", path.BasePath, null, false, null, default,
            [new(LoaderType.Cleanroom, "test")]);
        using var process = await InstanceService.BuildLaunchProcessAsync(owner.Launcher, profile, instance, new(), settings,
            CompatibilityJava, MSession.CreateOfflineSession("Test"), 4096, 1024, [], null, default);
        var args = InstanceService.SplitCommandLineArgs(process.StartInfo.Arguments);
        Assert.DoesNotContain("--width", args);
        Assert.DoesNotContain("--height", args);
        var cp = args[args.IndexOf("-cp") + 1];
        Assert.Contains("keep.jar", cp);
        Assert.DoesNotContain("remove.jar", cp);
        Assert.DoesNotContain("obsolete.jar", cp);
        Assert.Equal(3, profile.Libraries.Count);
    }

    [Theory]
    [InlineData("IPv4", "4")]
    [InlineData("IPv6", "6")]
    public void NetworkStackPreservesExplicitJvmProperties(string stack, string version)
    {
        var settings = GlobalSettings.CreateDefault() with { Launch = new(PreferredIpStack: stack) };
        var args = new List<MArgument>();
        InstanceService.AppendPclJvmArguments(args, new(JvmPrefixArgs: $"-Djava.net.preferIPv{version}Addresses=false"), settings, CompatibilityJava, 2048);
        var all = args.SelectMany(a => a.Values).ToList();
        Assert.Contains($"-Djava.net.preferIPv{version}Stack=true", all);
        Assert.Contains($"-Djava.net.preferIPv{version}Addresses=false", all);
        Assert.DoesNotContain($"-Djava.net.preferIPv{version}Addresses=true", all);
    }
}
