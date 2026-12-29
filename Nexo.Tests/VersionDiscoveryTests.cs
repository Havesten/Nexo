using Nexo.Core.Configuration;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    [Fact]
    public void EmbeddedAndLocalLaunchTipsAreReadAsPlainTextAndPreferShortLines()
    {
        foreach (var language in LauncherLanguage.Supported)
        {
            var tip = Desktop.ViewModels.MainWindowViewModel.GetLaunchTip(language.Code, _tempRoot);
            Assert.InRange(tip.Length, 1, 49);
            if (language.Code == "ko-KR") Assert.Matches("[가-힣]", tip);
            if (language.Code == "ja-JP") Assert.Matches("[ぁ-んァ-ン]", tip);
        }
        var path = Path.Combine(_tempRoot, "hints.txt");
        File.WriteAllLines(path, ["  ", new string('A', 50), "   <Tip> & 123   "]);
        Assert.Equal("<Tip> & 123", Desktop.ViewModels.MainWindowViewModel.GetLaunchTip("zh-CN", _tempRoot));
        File.WriteAllText(path, new string('b', 60));
        Assert.Equal(new string('b', 60), Desktop.ViewModels.MainWindowViewModel.GetLaunchTip("en-US", _tempRoot));
    }

    [Fact]
    public void EmbeddedCatalogContainsModTranslations()
    {
        var table = EmbeddedCatalog.Json<Dictionary<string, string>>(typeof(InstanceService).Assembly, "mod-translations.json");
        Assert.True(table.Count > 2000);
    }

    [Fact]
    public async Task DiscoveryInheritedTypesPreserveIsolationForLaunchContentAndList()
    {
        WriteTestProfile("A child", """{"inheritsFrom":"B inherited","libraries":[{"name":"net.fabricmc:fabric-loader:0.16.0"}]}""");
        WriteTestProfile("B inherited", """{"inheritsFrom":"Z custom"}""");
        WriteTestProfile("Z custom", """{"clientVersion":"1.21.1","type":"snapshot","releaseTime":"2024-01-03T00:00:00Z"}""");
        using var http = new HttpClient();
        var settings = new GlobalSettingsService();
        await settings.UpdateAsync(s => s with { Launch = s.Launch with { IsolationPolicy = "NonRelease" } });
        var instances = CreateTestInstanceService(settings, http);
        var game = Assert.Single(await instances.QueryAsync(new()), i => i.Name == "A child");
        Assert.Equal("1.21.1", game.GameVersion);
        Assert.Equal("snapshot", game.VersionKind);
        Assert.Equal(2024, game.ReleasedAt.Year);
        Assert.Null(game.SharedDirectory);
        Assert.Equal(InstanceCategory.Modded, game.EffectiveCategory);
        Assert.Equal(game, await instances.GetAsync(game.Id));
        Assert.Equal(game, await instances.GetForContentAsync(game.Id));
        WriteTestProfile("Z custom", """{"clientVersion":"1.21.2","type":"release"}""");
        var updated = Assert.Single(await instances.QueryAsync(new()), i => i.Id == game.Id);
        Assert.Equal("1.21.2", updated.GameVersion);
        Assert.Equal(NexoPaths.DefaultMinecraftDirectory, updated.SharedDirectory);
        Assert.Equal("release", (await instances.GetAsync(game.Id))?.VersionKind);
    }

    [Fact]
    public async Task BrokenVersionsRemainVisibleAndRecoverWithTheSameIdentity()
    {
        var path = WriteTestProfile("Game", """{"clientVersion":"1.20.1"}""");
        var settings = new GlobalSettingsService();
        using var http = new HttpClient();
        var service = CreateTestInstanceService(settings, http);
        var game = Assert.Single(await service.QueryAsync(new()));
        await service.SetFavoriteAsync(game.Id, true);
        File.WriteAllText(path, "{");
        WriteTestProfile("First", """{"inheritsFrom":"Second"}""");
        WriteTestProfile("Second", """{"inheritsFrom":"First"}""");
        WriteTestProfile("Lost", """{"jar":"../other"}""");
        var missing = Directory.CreateDirectory(Path.Combine(NexoPaths.DefaultMinecraftDirectory, "versions", "No json"));
        File.WriteAllText(Path.Combine(missing.FullName, "No json.jar"), "keep");
        var errors = await service.QueryAsync(new(Category: InstanceCategory.Error));
        Assert.Equal(5, errors.Length);
        Assert.All(errors, it =>
        {
            Assert.NotNull(it.ProfileError);
            Assert.Throws<InvalidDataException>(() => InstanceService.ResolveLaunchVersionId(NexoPaths.DefaultMinecraftDirectory, it));
        });
        Assert.Equal(game.Id, Assert.Single(errors, i => i.IsFavorite).Id);
        File.WriteAllText(path, """{"clientVersion":"1.20.6","type":"release"}""");
        WriteTestProfile("First", """{"inheritsFrom":"Game"}""");
        var recovered = await service.QueryAsync(new());
        Assert.Equal(2, recovered.Count(i => i.ProfileError != null));
        Assert.Equal("1.20.6", Assert.Single(recovered, i => i.Name == "Second").GameVersion);
        var selected = Assert.Single(recovered, i => i.IsFavorite);
        Assert.Equal(game.Id, selected.Id);
        Assert.Null(selected.ProfileError);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(missing.FullName, "No json.jar")));
    }

    [Theory]
    [InlineData("Setup.ini", "987654", "CurseForge")]
    [InlineData("config.v1.yml", "my-pack", "Modrinth")]
    public async Task ExistingInstanceImportsLaunchCountAndProjectOnceWithoutWritingBack(string file, string id, string source)
    {
        var metadata = WriteTestProfile("PackGame", """{"clientVersion":"1.20.1"}""");
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(metadata)!, "PCL"));
        var manifest = Path.Combine(directory.FullName, file);
        var text = $"VersionLaunchCount: 77\nVersionModpackVersion: 1.3.4\nVersionModpackId: {id}\nVersionModpackSource: {source}";
        await File.WriteAllTextAsync(manifest, text);
        using var http = new HttpClient();
        var settings = new GlobalSettingsService();
        var instances = CreateTestInstanceService(settings, http);
        var game = Assert.Single(await instances.QueryAsync(new()));
        Assert.Equal(77, game.LaunchCount);
        Assert.Equal(78, InstanceService.RecordLaunch(game, DateTimeOffset.Now).LaunchCount);
        Assert.Equal(long.MaxValue, InstanceService.RecordLaunch(game with { LaunchCount = long.MaxValue }, DateTimeOffset.Now).LaunchCount);
        Assert.Equal("1.3.4", game.ModpackVersion);
        Assert.Equal(new ModpackProject(source, id), game.Modpack);
        Assert.Null(ModpackProject.From(source, "../bad"));
        Assert.Equal(text, await File.ReadAllTextAsync(manifest));
        await File.WriteAllTextAsync(manifest, "VersionLaunchCount: 0");
        var loaded = Assert.Single(await CreateTestInstanceService(settings, http).QueryAsync(new()));
        Assert.Equal(game.Modpack, loaded.Modpack);
        Assert.Equal(77, loaded.LaunchCount);
        var copy = await instances.DuplicateAsync(game.Id);
        Assert.Equal(game.Modpack, copy.Modpack);
        Assert.Equal(0, copy.LaunchCount);
        Assert.Null(copy.LastPlayed);
    }

    [Fact]
    public async Task VersionSettingsMergeConcurrentChangesWithoutDroppingPatchesOrApprovingImports()
    {
        var setups = new VersionSetupService();
        var id = Guid.NewGuid();
        var options = new ImportedLaunchOptions("-Dpack=1", "--option", "pending");
        var patch = new GamePatch("core", "1.21", "test");
        await setups.SaveAsync(id, new(PendingImport: options));
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => setups.UpdateAsync(id, current => i == 0
            ? current with { CorePatch = patch }
            : current with { WindowWidth = current.WindowWidth + 1 })));
        Assert.Equal(new VersionSetup(WindowWidth: 893, CorePatch: patch, PendingImport: options), await setups.GetAsync(id));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setups.ResetAsync(id, cancel.Token));
        var file = Path.Combine(NexoPaths.SetupsDirectory, $"{id:N}.json");
        await LauncherStore.WriteAsync(file, "{broken");
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() =>
            setups.UpdateAsync(id, current => current with { WindowTitle = "new" }));
        Assert.Equal("{broken", await LauncherStore.ReadAsync(file));
        await setups.ResetAsync(id);
        Assert.Equal(new VersionSetup(), await setups.GetAsync(id));
    }

    [Fact]
    public async Task VersionScanRetainsIdentityAndSettingsAcrossExternalInstallerMarker()
    {
        using var http = new HttpClient();
        var settings = new GlobalSettingsService();
        var instances = CreateTestInstanceService(settings, http);
        var path = WriteTestProfile("InPlace", """{"clientVersion":"1.20.1"}""");
        var before = Assert.Single(await instances.QueryAsync(new()));
        var setups = new VersionSetupService();
        await setups.SaveAsync(before.Id, new(WindowTitle: "保留设置"));
        var marker = Path.Combine(before.Directory, ".pclignore");
        await File.WriteAllTextAsync(marker, "");
        Assert.Empty(await instances.QueryAsync(new(IncludeHidden: true)));
        WriteTestProfile("Another", """{"clientVersion":"1.19.3"}""");
        Assert.Equal("Another", Assert.Single(await instances.QueryAsync(new())).Name);
        var restarted = CreateTestInstanceService(settings, http);
        Assert.Equal("Another", Assert.Single(await restarted.QueryAsync(new())).Name);
        await File.WriteAllTextAsync(path, """{"clientVersion":"1.21.1"}""");
        File.Delete(marker);
        var restored = Assert.Single(await restarted.QueryAsync(new()), x => x.Name == "InPlace");
        Assert.Equal("1.21.1", restored.GameVersion);
        Assert.Equal(before.Id, restored.Id);
        Assert.Equal("保留设置", (await setups.GetAsync(restored.Id)).WindowTitle);
    }

    [Fact]
    public async Task VersionScanCountsAllLocalModFormatsAndOnlyMatchingLegacySubfolder()
    {
        using var http = new HttpClient();
        var settings = new GlobalSettingsService();
        var instances = CreateTestInstanceService(settings, http);
        var folder = NexoPaths.DefaultMinecraftDirectory;
        var mods = Directory.CreateDirectory(Path.Combine(folder, "mods"));
        foreach (var file in new[] { "A.jar", "B.jar.old", "C.litemod.disabled", "D.zip", "E.zip.old", "ignore.txt", "ignore.old" })
            File.WriteAllText(Path.Combine(mods.FullName, file), "test");
        foreach (var mc in new[] { "1.12.2", "1.8", "1.21.1" })
        {
            var path = WriteTestProfile(mc, "{\"clientVersion\":\"" + mc + "\"}");
            var original = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "PCL"));
            File.WriteAllText(Path.Combine(original.FullName, "Setup.ini"), "VersionArgumentIndieV2:false");
            var sub = mods.CreateSubdirectory(mc);
            File.WriteAllText(Path.Combine(sub.FullName, "extra.jar.old"), "test");
            if (mc == "1.12.2") File.WriteAllText(Path.Combine(sub.FullName, "other.jar"), "test");
        }
        var result = await instances.QueryAsync(new());
        Assert.Equal(7, result.Single(x => x.GameVersion == "1.12.2").ModCount);
        Assert.Equal(6, result.Single(x => x.GameVersion == "1.8").ModCount);
        Assert.Equal(5, result.Single(x => x.GameVersion == "1.21.1").ModCount);
    }

    [Fact]
    public async Task ManagedGameCannotSilentlyLaunchADifferentProfileAfterLosingItsVersionFile()
    {
        using var http = new HttpClient();
        var settings = new GlobalSettingsService();
        var service = CreateTestInstanceService(settings, http);
        var mine = await service.CreateAsync(new("Mine", "1.21.1", null, []));
        var empty = await service.CreateAsync(new("Blank", "1.21.1", null, []));
        var path = WriteTestProfile("Mine", """{"clientVersion":"1.21.1"}""");
        await service.QueryAsync(new());
        File.Delete(path);
        var restarted = CreateTestInstanceService(settings, http);
        var list = await restarted.QueryAsync(new());
        Assert.Null(Assert.Single(list, v => v.Id == empty.Id).ProfileError);
        var damaged = Assert.Single(list, v => v.Id == mine.Id);
        Assert.Contains("Mine.json", damaged.ProfileError);
        Assert.Throws<InvalidDataException>(() => InstanceService.ResolveLaunchVersionId(NexoPaths.DefaultMinecraftDirectory, damaged));
        Directory.Move(mine.Directory, Path.Combine(_tempRoot, "outside"));
        Assert.Equal(empty.Id, Assert.Single(await restarted.QueryAsync(new())).Id);
    }

    [Fact]
    public async Task DirectReadOfAnotherRootRestoresProfileErrorsAndSnapshotIsolationAfterRestart()
    {
        var other = Path.Combine(_tempRoot, "alternate");
        var bad = WriteTestProfile("Bad", """{"id":"Bad"}""", other);
        var good = WriteTestProfile("Good", """{"id":"Good","clientVersion":"1.21.1","type":"snapshot"}""", other);
        var config = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(good)!, "PCL"));
        File.WriteAllText(Path.Combine(config.FullName, "Setup.ini"), "DisplayType:6");
        using var http = new HttpClient();
        var settings = new GlobalSettingsService();
        await settings.UpdateAsync(s => s with
        {
            Launch = s.Launch with { IsolationPolicy = "NonRelease" },
            Download = s.Download with { AlternateMinecraftDirectories = [other] }
        });
        var service = CreateTestInstanceService(settings, http);
        var games = await service.QueryAsync(new(MinecraftDirectory: other));
        var snap = Assert.Single(games, item => item.Name == "Good");
        var invalid = Assert.Single(games, item => item.Name == "Bad");
        Assert.Equal(InstanceCategory.Automatic, snap.Category);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SetCategoryAsync(snap.Id, InstanceCategory.Error));
        File.WriteAllText(bad, "{");
        service = CreateTestInstanceService(settings, http);
        var direct = await service.GetForContentAsync(snap.Id);
        Assert.NotNull(direct);
        Assert.Equal("snapshot", direct.VersionKind);
        Assert.Null(direct.SharedDirectory);
        Assert.NotNull((await service.GetAsync(invalid.Id))?.ProfileError);
    }

    [Fact]
    public async Task VersionBrowserSortsAllLoaderFlagsAndNumericPatchReleases()
    {
        void Write(string name, params string[] coordinates) => WriteTestProfile(name,
            System.Text.Json.JsonSerializer.Serialize(new
            {
                clientVersion = "1.20.1", type = "release", releaseTime = "2023-06-12T00:00:00Z",
                libraries = coordinates.Select(coordinate => new { name = coordinate })
            }));
        Write("Z old", "net.minecraftforge:forge:1.20.1-47.9.9");
        Write("A new", "net.minecraftforge:forge:1.20.1-47.10.1");
        Write("Combined", "net.minecraftforge:forge:1.20.1-47.2.0", "optifine:OptiFine:1.20.1_HD_U_I5");
        Write("Plain");
        Write("Z beta", "optifine:OptiFine:1.20.1_HD_U_I9_beta3");
        Write("Z preview", "optifine:OptiFine:1.20.1_HD_U_I9_pre9");
        Write("A preview", "optifine:OptiFine:1.20.1_HD_U_I9_pre10");
        Write("Final", "optifine:OptiFine:1.20.1_HD_U_I9");
        using var http = new HttpClient();
        var service = CreateTestInstanceService(new GlobalSettingsService(), http);
        var result = await service.QueryAsync(new());
        Assert.Equal(["Combined", "A new", "Z old", "Final", "A preview", "Z preview", "Z beta", "Plain"],
            result.Select(i => i.Name));
        Assert.Equal("Final", Assert.Single(result, item => item.EffectiveCategory == InstanceCategory.Regular).Name);
    }

    [Theory]
    [InlineData("24w14potato")]
    [InlineData("23w13a_or_b")]
    [InlineData("20w14infinite")]
    [InlineData("3D Shareware v1.34")]
    [InlineData("1.RV-Pre1")]
    [InlineData("b1.7.3")]
    [InlineData("a1.2.3_04")]
    [InlineData("c0.30_01c")]
    [InlineData("rd-20090515")]
    [InlineData("1.14.2 Pre-Release 4")]
    [InlineData("26.4.1-rc-3")]
    [InlineData("26.1-pre-2")]
    [InlineData("26.1-snapshot-5")]
    public void DiscoveryPreservesFullReleaseIdentifiers(string id)
    {
        Assert.Equal(id, VersionProfile.Read(WriteTestProfile("local", $$"""{"id":"{{id}}"}""")).GameVersion);
        Assert.Equal(id, VersionProfile.Read(WriteTestProfile($"My {id} Pack", "{}")).GameVersion);
    }

    [Fact]
    public async Task LaunchPrecheckRefreshesTheClientJarVersionWithoutRewritingTheManifest()
    {
        using var http = new HttpClient();
        var service = CreateTestInstanceService(new GlobalSettingsService(), http);
        const string data = """{"id":"Renamed 1.18.2"}""";
        var file = WriteTestProfile("renamed", data);
        var jar = Path.ChangeExtension(file, ".jar");
        var game = Assert.Single(await service.QueryAsync(new()));
        Assert.Equal("1.18.2", game.GameVersion);
        File.WriteAllBytes(jar, ModArchive("version.json", """{"name":"1.21.1"}"""));
        Assert.Equal("1.21.1", (await service.ReadLaunchInstanceAsync(game.Id, default)).GameVersion);
        File.WriteAllBytes(jar, ModArchive("version.json", """{"name":"1.19.4","id":"1.19.4"}"""));
        Assert.Equal("1.19.4", Assert.Single(await service.QueryAsync(new())).GameVersion);
        File.Delete(jar);
        Assert.Equal("1.18.2", (await service.ReadLaunchInstanceAsync(game.Id, default)).GameVersion);
        Assert.Equal(data, File.ReadAllText(file));
    }

    [Fact]
    public async Task LaunchPrecheckDetectsExternallyReplacedLoadersInManagedVersions()
    {
        using var http = new HttpClient();
        var service = CreateTestInstanceService(new GlobalSettingsService(), http);
        var item = await service.CreateAsync(new("Managed", "1.20.1", null, [new(LoaderType.Forge, "47.3.0")]));
        await service.SetFavoriteAsync(item.Id, true);
        var file = WriteTestProfile("Managed", """{"clientVersion":"1.21.1","libraries":[{"name":"net.fabricmc:fabric-loader:0.16.0"}]}""");
        var switched = await service.ReadLaunchInstanceAsync(item.Id, default);
        Assert.True(switched.IsFavorite);
        Assert.False(switched.Discovered);
        Assert.Equal("1.21.1", switched.GameVersion);
        Assert.Equal([LoaderType.Vanilla, LoaderType.Fabric], switched.Loaders.Select(l => l.Type));
        await File.WriteAllTextAsync(file, """{"clientVersion":"1.21.1","mainClass":"net.minecraft.client.main.Main","libraries":[]}""");
        var vanilla = await service.ReadLaunchInstanceAsync(item.Id, default);
        Assert.Equal(LoaderType.Vanilla, Assert.Single(vanilla.Loaders).Type);
    }

    [Fact]
    public async Task LaunchPrecheckRefusesBrokenLocalAncestorsButAllowsUninstalledParents()
    {
        using var http = new HttpClient();
        var service = CreateTestInstanceService(new GlobalSettingsService(), http);
        WriteTestProfile("child", """{"inheritsFrom":"parent"}""");
        WriteTestProfile("parent", """{"inheritsFrom":"1.20.1"}""");
        var game = Assert.Single(await service.QueryAsync(new()), i => i.Name == "child");
        Assert.Equal("1.20.1", game.GameVersion);
        var file = WriteTestProfile("1.20.1", "{");
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => service.ReadLaunchInstanceAsync(game.Id, default));
        Assert.Contains("1.20.1", failure.Message);
        Assert.NotNull(Assert.Single(await service.QueryAsync(new()), i => i.Id == game.Id).ProfileError);
        await File.WriteAllTextAsync(file, """{"id":"1.20.1","type":"release"}""");
        Assert.Null((await service.ReadLaunchInstanceAsync(game.Id, default)).ProfileError);
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(file)!, ".nexo-dependency"), "");
        var visible = await service.QueryAsync(new());
        Assert.DoesNotContain(visible, i => i.Name == "1.20.1");
        Assert.Equal("release", Assert.Single(visible, i => i.Name == "child").VersionKind);
    }

    [Fact]
    public async Task LaunchPrecheckRevalidatesProfileAndParentWithoutExplicitListRefresh()
    {
        using var http = new HttpClient();
        var service = CreateTestInstanceService(new GlobalSettingsService(), http);
        var parent = WriteTestProfile("base-game", """{"clientVersion":"1.20.1"}""");
        var child = WriteTestProfile("child", """{"inheritsFrom":"base-game"}""");
        var item = Assert.Single(await service.QueryAsync(new()), i => i.Name == "child");
        Assert.Equal("1.20.1", item.GameVersion);
        await File.WriteAllTextAsync(parent, """{"clientVersion":"1.21.1","type":"release"}""");
        Assert.Equal("1.21.1", (await service.ReadLaunchInstanceAsync(item.Id, default)).GameVersion);
        var marker = Path.Combine(Path.GetDirectoryName(parent)!, ".pclignore");
        await File.WriteAllTextAsync(marker, "");
        await Assert.ThrowsAsync<IOException>(() => service.ReadLaunchInstanceAsync(item.Id, default));
        File.Delete(marker);
        await File.WriteAllTextAsync(child, "{");
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ReadLaunchInstanceAsync(item.Id, default));
        await File.WriteAllTextAsync(child, """{"clientVersion":"1.12.2"}""");
        Assert.Equal("1.12.2", (await service.ReadLaunchInstanceAsync(item.Id, default)).GameVersion);
        File.Delete(child);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ReadLaunchInstanceAsync(item.Id, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ReadLaunchInstanceAsync(item.Id, new(true)));
    }

    [Theory]
    [InlineData("invalid!")]
    [InlineData("semi;colon")]
    public async Task LaunchPrecheckRejectsIncompatiblePathsBeforeWriting(string name)
    {
        using var http = new HttpClient();
        var service = CreateTestInstanceService(new GlobalSettingsService(), http);
        var game = await service.CreateAsync(new("baseline", "1.21.1", null, []));
        var path = Path.Combine(NexoPaths.DefaultMinecraftDirectory, "versions", name);
        Assert.Throws<InvalidDataException>(() => GameInstallWorkspace.Create(NexoPaths.DefaultMinecraftDirectory, name, "1.21.1", []));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CreateAsync(new(name, "1.21.1", path, [])));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.RenameAsync(game.Id, name));
        Assert.False(Directory.Exists(path));
        Assert.True(Directory.Exists(game.Directory));
        var unicode = game with { Directory = Path.Combine(game.Directory, "中文") };
        Assert.True(LaunchCompatibility.NeedsPathWarning(unicode, new()));
        Assert.False(LaunchCompatibility.NeedsPathWarning(unicode, new(SuppressNonAsciiPathWarning: true)));
    }

    [Fact]
    public async Task GameReservationSurvivesTransferAndBlocksRepairOrComponentChanges()
    {
        using var http = new HttpClient();
        var service = CreateTestInstanceService(new GlobalSettingsService(), http);
        var mine = await service.CreateAsync(new("Mine", "1.21.1", null, []));
        using var pending = GameInstallWorkspace.ReservePath(mine.Directory);
        using var running = pending.Transfer();
        pending.Dispose();
        Assert.Throws<IOException>(() => GameInstallWorkspace.Edit(NexoPaths.DefaultMinecraftDirectory, mine));
        await Assert.ThrowsAsync<IOException>(() => service.RepairAsync(mine.Id));
        await Assert.ThrowsAsync<IOException>(() => service.RenameAsync(mine.Id, "Other"));
        running.Dispose();
        using var edit = GameInstallWorkspace.Edit(NexoPaths.DefaultMinecraftDirectory, mine);
        Assert.Equal("Mine", edit.VersionName);
    }
}
