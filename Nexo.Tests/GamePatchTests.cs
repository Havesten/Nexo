using System.IO.Compression;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.Version;
using Nexo.Core.Configuration;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Minecraft;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    [Fact]
    public async Task GamePatchKeepsClientAndSetupAndIsScopedToOneVersion()
    {
        using var http = new HttpClient();
        var instances = CreateTestInstanceService(new GlobalSettingsService(), http);
        var game = await instances.CreateAsync(new("patch", "1.20.1", null, []));
        var client = Path.Combine(game.Directory, "patch.jar");
        var original = TestInstaller();
        await File.WriteAllBytesAsync(client, original);
        var setups = new VersionSetupService();
        var before = new VersionSetup(WindowTitle: "Test", ExtraClasspath: "existing.jar");
        await setups.SaveAsync(game.Id, before);
        var source = Path.Combine(_tempRoot, "自选补丁 1.zip");
        await File.WriteAllBytesAsync(source, ModArchive("ignore.txt", "ignored",
            ("Patches/MINECRAFT-JAR/test.txt", "Test"u8.ToArray()), ("other.jar", original)));
        var patch = Assert.IsType<GamePatch>(await instances.SetGamePatchAsync(game, source));
        File.Delete(source);
        Assert.Equal("自选补丁 1.zip", patch.Name);
        Assert.Equal(before with { CorePatch = patch }, await setups.GetAsync(game.Id));
        var path = Assert.IsType<string>(await LocalGamePatch.ResolveAsync(patch, game.GameVersion, default));
        using (var zip = ZipFile.OpenRead(path))
        {
            Assert.Equal("test.txt", Assert.Single(zip.Entries).FullName);
            using var reader = new StreamReader(zip.Entries[0].Open());
            Assert.Equal("Test", await reader.ReadToEndAsync());
        }
        Assert.Null(await LocalGamePatch.ResolveAsync(patch, "1.20.2", default));
        await File.AppendAllTextAsync(path, "corrupt");
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalGamePatch.ResolveAsync(patch, game.GameVersion, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalGamePatch.ResolveAsync(patch with { Sha256 = "../x" }, game.GameVersion, default));
        await Assert.ThrowsAsync<IOException>(() => instances.SetGamePatchAsync(game with { GameVersion = "1.20.2" }, null));
        using (GameInstallWorkspace.ReservePath(game.Directory))
            await Assert.ThrowsAsync<IOException>(() => instances.SetGamePatchAsync(game, null));
        await File.WriteAllTextAsync(Path.Combine(game.Directory, ".pclignore"), "");
        await Assert.ThrowsAsync<IOException>(() => instances.SetGamePatchAsync(game, null));
        File.Delete(Path.Combine(game.Directory, ".pclignore"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => instances.SetGamePatchAsync(game, null, new(true)));
        Assert.Equal(patch, (await setups.GetAsync(game.Id)).CorePatch);
        Assert.Null(await instances.SetGamePatchAsync(game, null));
        Assert.Equal(before, await setups.GetAsync(game.Id));
        Assert.Equal(original, await File.ReadAllBytesAsync(client));
    }

    [Fact]
    public async Task GamePatchPreservesJarBytesAndPrecedesTheExistingClasspath()
    {
        var path = new MinecraftPath(Path.Combine(_tempRoot, ".minecraft"));
        var game = new GameInstance(Guid.NewGuid(), "demo", "1.21.1", path.BasePath, null, false, null, default, []);
        var source = Path.Combine(_tempRoot, "patch.jar");
        var content = ModArchive("sample.txt", "ok", ("META-INF/MANIFEST.MF", "Manifest-Version: 1.0"u8.ToArray()));
        await File.WriteAllBytesAsync(source, content);
        var patch = await LocalGamePatch.StageAsync(source, game.GameVersion, default);
        var staged = Assert.IsType<string>(await LocalGamePatch.ResolveAsync(patch, game.GameVersion, default));
        Assert.Equal(content, await File.ReadAllBytesAsync(staged));
        using (File.OpenRead(staged))
            Assert.Equal(patch, await LocalGamePatch.StageAsync(source, game.GameVersion, default));
        var profile = new MinecraftVersion("demo") { MainClass = "main.Game", ReleaseTime = DateTimeOffset.UtcNow };
        var global = GlobalSettings.CreateDefault();
        using var owner = new MinecraftLauncherFactory().Create(path, global);
        var setup = new VersionSetup(ExtraClasspath: "existing.jar", CorePatch: patch);
        using var process = await InstanceService.BuildLaunchProcessAsync(owner.Launcher, profile, game, setup, global,
            CompatibilityJava, MSession.CreateOfflineSession("Test"), 3072, 1024, [], null, default);
        var args = InstanceService.SplitCommandLineArgs(process.StartInfo.Arguments);
        var cp = args[args.IndexOf("-cp") + 1].Split(';');
        Assert.Equal(staged, cp[0]);
        Assert.EndsWith("existing.jar", cp[1]);
        Assert.Equal("existing.jar", setup.ExtraClasspath);
        Assert.False(setup.DisableFileVerification);
    }

    [Theory]
    [InlineData("MINECRAFT-JAR/../other", "ignored")]
    [InlineData("../MINECRAFT-JAR/other", "ignored")]
    [InlineData("MINECRAFT-JAR/other", "nested/MINECRAFT-JAR/other")]
    [InlineData("MINECRAFT-JAR/C:/drive", "ignored")]
    [InlineData("MINECRAFT-JAR//root", "ignored")]
    [InlineData("missing", "ignored")]
    public async Task GamePatchRefusesInvalidOrAmbiguousZip(string first, string second)
    {
        var source = Path.Combine(_tempRoot, "patch.zip");
        await File.WriteAllBytesAsync(source, ModArchive(first, "value", (second, [1, 2, 3])));
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalGamePatch.StageAsync(source, "1.21", default));
        Assert.Empty(Directory.GetFiles(Path.Combine(_tempRoot, "game-patches")));
    }
}
