using Nexo.Core.Configuration;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    [Fact]
    public async Task MinecraftFoldersPersistCustomOrderAndAliasesAcrossSwitchAndReset()
    {
        var settings = new GlobalSettingsService();
        var a = Path.Combine(_tempRoot, "First", ".minecraft");
        var b = Path.Combine(_tempRoot, "Other");
        var c = Path.Combine(_tempRoot, "More");
        var folders = new List<MinecraftFolder> { new(a), new(b, "我的整合包"), new(c) };
        await settings.UpdateAsync(s => s with { Download = MinecraftFolders.Apply(s.Download, folders, b) });
        var loaded = new GlobalSettingsService();
        var download = (await loaded.GetAsync()).Download;
        Assert.Equal(b, download.DefaultMinecraftDirectory);
        Assert.Equal([a, c], download.AlternateMinecraftDirectories ?? []);
        Assert.Equal(folders, MinecraftFolders.Read(download));
        Assert.Equal("First", folders[0].Name);
        Assert.Equal("我的整合包", folders[1].Name);
        Assert.Equal(folders, MinecraftFolders.Read((await loaded.ResetCategoryAsync("g_manage")).Download));
        var switched = MinecraftFolders.Apply(download, folders, c);
        Assert.Equal(2, switched.ActiveFolderIndex);
        Assert.Equal(folders, MinecraftFolders.Read(switched));
        folders.RemoveAt(1);
        var without = MinecraftFolders.Apply(switched, folders, a);
        Assert.Null(without.FolderAliases);
        Assert.Equal([c], without.AlternateMinecraftDirectories ?? []);
        Assert.False(MinecraftFolders.ValidName("测试|目录"));
        Assert.False(MinecraftFolders.ValidName("测试>目录"));
        Assert.False(MinecraftFolders.ValidName(new string('A', 31)));
        Assert.False(MinecraftFolders.ValidName(" "));
    }

    [Fact]
    public void MinecraftFolderDetectionDoesNotCreateGuessedOrAmbiguousDirectories()
    {
        var parent = Path.Combine(_tempRoot, "Launcher");
        var root = Path.Combine(parent, "MyGame");
        Assert.Throws<IOException>(() => MinecraftFolders.Resolve(parent, true));
        Assert.False(Directory.Exists(parent));
        NexoPaths.EnsureMinecraftStructure(root);
        Assert.Equal(root, MinecraftFolders.Resolve(parent));
        Assert.Equal(root, MinecraftFolders.Resolve(Path.Combine(root, "versions")));
        var other = Path.Combine(parent, "AnotherGame");
        NexoPaths.EnsureMinecraftStructure(other);
        Assert.Throws<IOException>(() => MinecraftFolders.Resolve(parent));
        Assert.False(Directory.Exists(Path.Combine(parent, "versions")));
        var portable = Path.Combine(parent, ".minecraft");
        NexoPaths.EnsureMinecraftStructure(portable);
        Assert.Equal(portable, MinecraftFolders.Resolve(parent));
        Assert.Throws<ArgumentException>(() => MinecraftFolders.Resolve(Path.Combine(parent, "game;folder")));
        Assert.Throws<ArgumentException>(() => MinecraftFolders.Resolve(Path.Combine(parent, "game!folder")));
        Assert.Throws<ArgumentException>(() => MinecraftFolders.Resolve(Path.GetPathRoot(parent)!));
        var ambiguous = Path.Combine(_tempRoot, "nested");
        NexoPaths.EnsureMinecraftStructure(Path.Combine(ambiguous, "game;unsafe"));
        Assert.Throws<ArgumentException>(() => MinecraftFolders.Resolve(ambiguous));
    }

    [Fact]
    public async Task MinecraftFolderRemovalChecksRegistrationBoundariesAndRunningOperations()
    {
        var settings = new GlobalSettingsService();
        var download = (await settings.GetAsync()).Download;
        var root = download.DefaultMinecraftDirectory;
        NexoPaths.EnsureMinecraftStructure(root);
        MinecraftFolders.CheckRemoval(root, download);
        var version = Path.Combine(root, "versions", "sample");
        var nested = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
        Assert.Throws<IOException>(() => MinecraftFolders.CheckRemoval(nested, download));
        Assert.Throws<IOException>(() => MinecraftFolders.CheckRemoval(root, download with { AlternateMinecraftDirectories = [nested] }));
        Assert.Throws<IOException>(() => MinecraftFolders.CheckRemoval(_tempRoot, download with { DefaultMinecraftDirectory = _tempRoot }));
        using var http = new HttpClient();
        var instances = CreateTestInstanceService(settings, http);
        using (GameInstallWorkspace.ReservePath(version))
            await Assert.ThrowsAsync<IOException>(() => instances.RecycleMinecraftDirectoryAsync(root));
        using (GameInstallWorkspace.ReserveRootRemoval(root))
        {
            Assert.Throws<IOException>(() => GameInstallWorkspace.ReservePath(version));
            Assert.Throws<IOException>(() => GameInstallWorkspace.Create(root, "new", "1.20.1", []));
            using var unrelated = GameInstallWorkspace.ReservePath(root + "-different");
        }
        Directory.CreateDirectory(version);
        await File.WriteAllTextAsync(Path.Combine(version, ".pclignore"), "");
        await Assert.ThrowsAsync<IOException>(() => instances.RecycleMinecraftDirectoryAsync(root));
        Assert.True(Directory.Exists(nested));
    }

    [Theory]
    [InlineData(2, 1, "", IsolationMode.FollowGlobal)]
    [InlineData(3, 1, "", IsolationMode.Disabled)]
    [InlineData(3, 3, "", IsolationMode.Disabled)]
    [InlineData(3, 4, "", IsolationMode.FollowGlobal)]
    [InlineData(3, 1, "version-mod", IsolationMode.Enabled)]
    [InlineData(3, 1, "explicit", IsolationMode.Enabled)]
    public async Task SharedModpackDetectionRespectsPerVersionContentAndSettings(int modCount, int versions,
        string local, IsolationMode expected)
    {
        var root = NexoPaths.DefaultMinecraftDirectory;
        var mods = Directory.CreateDirectory(Path.Combine(root, "mods"));
        for (var i = 0; i < modCount; i++) File.WriteAllText(Path.Combine(mods.FullName, $"a{i}.jar"), "test");
        var profile = WriteTestProfile("Pack", """{"clientVersion":"1.20.1","libraries":[{"name":"net.fabricmc:fabric-loader:0.16.0"}]}""");
        for (var i = 1; i < versions; i++) WriteTestProfile($"other{i}", """{"clientVersion":"1.20.1"}""");
        var folder = Path.GetDirectoryName(profile)!;
        if (local == "explicit")
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "PCL")).FullName, "Setup.ini"), "VersionArgumentIndieV2:true");
        if (local == "version-mod")
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "mods")).FullName, "a.jar"), "test");
        using var http = new HttpClient();
        var instances = CreateTestInstanceService(new GlobalSettingsService(), http);
        var game = Assert.Single(await instances.QueryAsync(new()), g => g.Name == "Pack");
        Assert.Equal(expected, (await new VersionSetupService().GetAsync(game.Id)).Isolation);
        Assert.Equal(expected == IsolationMode.Disabled ? root : folder, game.GameDirectory);
    }
}
