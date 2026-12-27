using System.Text.Json;
using fNbt;
using Nexo.Core.Configuration;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    private static void CreateBackupWorld(string directory, string metadata = "level.dat")
    {
        Directory.CreateDirectory(directory);
        var data = new NbtCompound("Data") { new NbtString("LevelName", Path.GetFileName(directory)) };
        new NbtFile(new NbtCompound("") { data }).SaveToFile(Path.Combine(directory, metadata), NbtCompression.GZip);
    }

    [Fact]
    public async Task AutoBackupTracksSameSizeChangesEvenWhenWriteTimeIsRestored()
    {
        using var http = new HttpClient();
        var (content, id, mods) = await ModTestGame(http);
        var world = Path.Combine(Path.GetDirectoryName(mods)!, "saves", "Home");
        CreateBackupWorld(world);
        var region = Path.Combine(Directory.CreateDirectory(Path.Combine(world, "region")).FullName, "r.0.0.mca");
        File.WriteAllText(region, "first");
        var written = File.GetLastWriteTimeUtc(region);
        InstanceContentService.WritePolicy(id, new(1, 1, 1));
        Assert.Equal(1, await content.BackupChangedWorldsAsync(id, default));
        File.WriteAllText(region, "later");
        File.SetLastWriteTimeUtc(region, written);
        Assert.Equal(1, await content.BackupChangedWorldsAsync(id, default));
        Assert.Equal(0, await content.BackupChangedWorldsAsync(id, default));
        var backup = Assert.Single(await content.GetSaveBackupsAsync(id));
        await content.RestoreSaveAsync(id, backup.FilePath);
        Assert.Equal("later", File.ReadAllText(region));
    }

    [Fact]
    public async Task DamagedDailyBackupCannotSuppressAReplacement()
    {
        using var http = new HttpClient();
        var (content, id, mods) = await ModTestGame(http);
        var world = Path.Combine(Path.GetDirectoryName(mods)!, "saves", "Home");
        CreateBackupWorld(world);
        InstanceContentService.WritePolicy(id, new(2, 1, 1));
        Assert.Equal(1, await content.BackupChangedWorldsAsync(id, default));
        var first = Assert.Single(await content.GetSaveBackupsAsync(id));
        var written = File.GetLastWriteTimeUtc(first.FilePath);
        File.WriteAllBytes(first.FilePath, new byte[first.SizeBytes]);
        File.SetLastWriteTimeUtc(first.FilePath, written);
        Assert.Equal(1, await content.BackupChangedWorldsAsync(id, default));
        var valid = Assert.Single(await content.GetSaveBackupsAsync(id), b => b.Name != first.Name);
        await content.VerifyBackupAsync(id, valid.FilePath, default);
        Assert.Equal(0, await content.BackupChangedWorldsAsync(id, default));
    }

    [Fact]
    public async Task BackupVerificationRejectsAdditionalTopLevelFolderLikeRestore()
    {
        using var http = new HttpClient();
        var (content, id, mods) = await ModTestGame(http);
        var world = Path.Combine(Path.GetDirectoryName(mods)!, "saves", "Home");
        CreateBackupWorld(world);
        var backup = await content.BackupSaveAsync(id, world);
        using (var zip = System.IO.Compression.ZipFile.Open(backup, System.IO.Compression.ZipArchiveMode.Update))
            zip.CreateEntry("Other/readme.txt");
        await Assert.ThrowsAsync<InvalidDataException>(() => content.VerifyBackupAsync(id, backup, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => content.RestoreSaveAsync(id, backup));
        Assert.True(File.Exists(Path.Combine(world, "level.dat")));
    }

    [Fact]
    public async Task FailedBackupKeepsLastCopyAndRetriesOnlyTheRepairedWorld()
    {
        using var http = new HttpClient();
        var (content, id, mods) = await ModTestGame(http);
        var saves = Path.Combine(Path.GetDirectoryName(mods)!, "saves");
        var home = Path.Combine(saves, "Home");
        CreateBackupWorld(home);
        InstanceContentService.WritePolicy(id, new(1, 1, 1));
        Assert.Equal(1, await content.BackupChangedWorldsAsync(id, default));
        var original = Assert.Single(await content.GetSaveBackupsAsync(id));
        File.WriteAllText(Path.Combine(home, "level.dat"), "broken");
        CreateBackupWorld(Path.Combine(saves, "Other"));
        var failed = new List<string>();
        Assert.Equal(1, await content.BackupChangedWorldsAsync(id, default, failed: failed));
        Assert.Equal("Home", Assert.Single(failed));
        await content.VerifyBackupAsync(id, original.FilePath, default);
        CreateBackupWorld(home, "level.dat_old");
        File.WriteAllText(Path.Combine(saves, "Other", "file.txt"), "pending");
        Assert.Equal(1, await content.BackupChangedWorldsAsync(id, default, retryWorld: "Home"));
        Assert.False(File.Exists(original.FilePath));
        var repaired = Assert.Single(await content.GetSaveBackupsAsync(id), b => b.Name.StartsWith("Nexo-Auto-Home-"));
        await content.RestoreSaveAsync(id, repaired.FilePath);
        Assert.Equal(File.ReadAllBytes(Path.Combine(home, "level.dat_old")), File.ReadAllBytes(Path.Combine(home, "level.dat")));
    }

    private static string WriteProfileForMove(string name, string json)
    {
        var directory = Directory.CreateDirectory(Path.Combine(NexoPaths.DefaultMinecraftDirectory, "versions", name));
        File.WriteAllText(Path.Combine(directory.FullName, name + ".json"), json);
        return directory.FullName;
    }

    [Fact]
    public async Task RenameMovesOnlyProfileFilesAndPreservesIdentityAndInheritedGames()
    {
        var old = WriteProfileForMove("1.12.2", """{"id":"1.12.2","jar":"1.12.2","type":"release","custom":{"v":2}}""");
        var child = WriteProfileForMove("loader", """{"id":"loader","inheritsFrom":"1.12.2","jar":"1.12.2"}""");
        File.WriteAllText(Path.Combine(old, "1.12.2.jar"), "jar");
        File.WriteAllText(Path.Combine(old, "1.12.2-user.json"), "unrelated");
        Directory.CreateDirectory(Path.Combine(old, "1.12.2-natives"));
        var saves = Directory.CreateDirectory(Path.Combine(old, "saves", "world"));
        File.WriteAllText(Path.Combine(saves.FullName, "level.dat"), "saved");
        using var http = new HttpClient();
        var settings = new GlobalSettingsService();
        var service = CreateTestInstanceService(settings, http);
        var version = Assert.Single(await service.QueryAsync(new()), v => v.Name == "1.12.2");
        var setups = new VersionSetupService();
        await setups.SaveAsync(version.Id, new(WindowTitle: "Keep"));
        await service.SetFavoriteAsync(version.Id, true);
        await service.RenameAsync(version.Id, "中文 Space");
        var changed = (await service.GetAsync(version.Id))!;
        var folder = changed.Directory;
        Assert.False(Directory.Exists(old));
        Assert.Equal("中文 Space", Path.GetFileName(folder));
        Assert.True(Directory.Exists(Path.Combine(folder, "中文 Space-natives")));
        Assert.Equal("jar", File.ReadAllText(Path.Combine(folder, "中文 Space.jar")));
        Assert.Equal("unrelated", File.ReadAllText(Path.Combine(folder, "1.12.2-user.json")));
        Assert.Equal("saved", File.ReadAllText(Path.Combine(folder, "saves", "world", "level.dat")));
        using var parentDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "中文 Space.json")));
        Assert.Equal("中文 Space", parentDoc.RootElement.GetProperty("id").GetString());
        Assert.Equal("中文 Space", parentDoc.RootElement.GetProperty("jar").GetString());
        Assert.Equal(2, parentDoc.RootElement.GetProperty("custom").GetProperty("v").GetInt32());
        Assert.Equal("1.12.2", parentDoc.RootElement.GetProperty("clientVersion").GetString());
        await service.RenameAsync(version.Id, "中文 SPACE");
        var versions = Directory.GetParent(old)!;
        var actual = Assert.Single(versions.EnumerateDirectories(), dir => dir.Name.StartsWith("中文"));
        Assert.Equal("中文 SPACE", actual.Name);
        Assert.Contains("中文 SPACE.json", actual.GetFiles().Select(f => f.Name));
        Assert.Contains("中文 SPACE.jar", actual.GetFiles().Select(f => f.Name));
        Assert.Contains("中文 SPACE-natives", actual.GetDirectories().Select(f => f.Name));
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(child, "loader.json")));
        Assert.Equal("中文 SPACE", doc.RootElement.GetProperty("inheritsFrom").GetString());
        Assert.Equal("中文 SPACE", doc.RootElement.GetProperty("jar").GetString());
        var reloaded = CreateTestInstanceService(settings, http);
        var all = await reloaded.QueryAsync(new());
        Assert.Equal(2, all.Length);
        Assert.All(all, item => Assert.Equal("1.12.2", item.GameVersion));
        Assert.True(Assert.Single(all, game => game.Id == version.Id).IsFavorite);
        Assert.Equal("Keep", (await setups.GetAsync(version.Id)).WindowTitle);
        await Assert.ThrowsAsync<IOException>(() => reloaded.DeleteAsync(version.Id, true));
        Assert.True(File.Exists(Path.Combine(actual.FullName, "中文 SPACE.jar")));
        Assert.Empty(versions.EnumerateDirectories(".nexo-*"));
    }

    [Fact]
    public async Task RenameRollsBackOnFileConflictLockedIndexAndInstallerReservation()
    {
        const string original = """{"id":"Original","clientVersion":"1.20.1"}""";
        const string inherited = """{"id":"loader","inheritsFrom":"Original"}""";
        var old = WriteProfileForMove("Original", original);
        var child = WriteProfileForMove("loader", inherited);
        File.WriteAllText(Path.Combine(old, "Original.jar"), "keep");
        using var http = new HttpClient();
        var settings = new GlobalSettingsService();
        var service = CreateTestInstanceService(settings, http);
        var game = Assert.Single(await service.QueryAsync(new()), v => v.Name == "Original");
        await Assert.ThrowsAsync<InvalidDataException>(() => service.RenameAsync(game.Id, "../out"));
        await Assert.ThrowsAsync<IOException>(() => service.RenameAsync(game.Id, "loader"));
        using (GameInstallWorkspace.ReservePath(old))
            await Assert.ThrowsAsync<IOException>(() => service.RenameAsync(game.Id, "Busy"));
        File.WriteAllText(Path.Combine(old, "Conflict.jar"), "another");
        await Assert.ThrowsAsync<IOException>(() => service.RenameAsync(game.Id, "Conflict"));
        Assert.Equal("another", File.ReadAllText(Path.Combine(old, "Conflict.jar")));
        using (new BlockRecordWrites(NexoPaths.InstancesFile))
        {
            var failure = await Record.ExceptionAsync(() => service.RenameAsync(game.Id, "Blocked"));
            Assert.True(failure is UnauthorizedAccessException or IOException, failure?.ToString());
        }
        Assert.Equal(original, File.ReadAllText(Path.Combine(old, "Original.json")));
        Assert.Equal(inherited, File.ReadAllText(Path.Combine(child, "loader.json")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(old, "Original.jar")));
        Assert.Equal(old, (await service.GetAsync(game.Id))!.Directory);
        Assert.Empty(Directory.GetParent(old)!.EnumerateDirectories(".nexo-*"));
        Assert.Empty(Directory.GetFiles(_tempRoot, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task InstanceCategoryAndHideSurviveRescanAndRestartWithoutRemovingGameFiles()
    {
        var path = WriteProfileForMove("v1", """{"id":"v1","clientVersion":"1.20.1","releaseTime":"2023-06-12T00:00:00Z"}""");
        WriteProfileForMove("v2", """{"id":"v2","clientVersion":"1.20.2","releaseTime":"2023-09-21T00:00:00Z"}""");
        WriteProfileForMove("fool", """{"id":"24w14potato","type":"snapshot"}""");
        using var http = new HttpClient();
        var settings = new GlobalSettingsService();
        var service = CreateTestInstanceService(settings, http);
        var all = await service.QueryAsync(new());
        Assert.Equal(["v2", "v1", "fool"], all.Select(x => x.Name));
        var game = Assert.Single(all, x => x.EffectiveCategory == InstanceCategory.LessUsed);
        await service.SetCategoryAsync(game.Id, InstanceCategory.Modded);
        await service.SetSummaryNoteAsync(game.Id, "FindMe");
        await service.SetFavoriteAsync(game.Id, true);
        Assert.True(Assert.Single(await service.QueryAsync(new(Search: "findme", Category: InstanceCategory.Modded))).SupportsMods);
        await service.DeleteAsync(game.Id, false);
        Assert.Equal(2, (await service.QueryAsync(new())).Length);
        var restarted = CreateTestInstanceService(settings, http);
        Assert.Empty(await restarted.QueryAsync(new(FavoritesOnly: true)));
        var hidden = Assert.Single(await restarted.QueryAsync(new(HiddenOnly: true)));
        Assert.Equal(game.Id, hidden.Id);
        Assert.True(hidden.IsHidden);
        Assert.True(File.Exists(Path.Combine(path, "v1.json")));
        await restarted.SetCategoryAsync(hidden.Id, InstanceCategory.Automatic);
        Assert.Equal(game.Id, Assert.Single(await restarted.QueryAsync(new(FavoritesOnly: true))).Id);
        Assert.Empty(await restarted.QueryAsync(new(HiddenOnly: true)));
    }
}
