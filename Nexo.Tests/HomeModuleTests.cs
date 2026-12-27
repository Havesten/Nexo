using System.Text.Json.Nodes;
using Nexo.Core.Configuration;
using Nexo.Core.Contracts.Settings;
using Nexo.Desktop.ViewModels;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    [Fact]
    public async Task HomeLayoutAndShortcutsStayScopedToTheirVersion()
    {
        var settings = new GlobalSettingsService();
        var setup = new Nexo.Core.Minecraft.VersionSetupService();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var local = new HomePreferences(HomeModule.Worlds, "SDTR");
        await setup.UpdateAsync(a, s => s with { Home = local });
        Assert.Equal(local, (await setup.GetAsync(a)).Home);
        Assert.Null((await setup.GetAsync(b)).Home);
        await settings.UpdateAsync(s => s with { Appearance = s.Appearance with { HomeOrder = "DDDS" } });
        Assert.Equal(HomePreferences.DefaultOrder, (await settings.GetAsync()).Appearance.HomeOrder);
        await settings.UpdateAsync(s => s with { Appearance = s.Appearance with { HomeOrder = "DSRT" } });
        Assert.Equal("DSRT", (await new GlobalSettingsService().GetAsync()).Appearance.HomeOrder);
        var servers = new[] { "other.test", "fav.test", "recent.test" }
            .Select(h => new Core.Contracts.Content.ServerEntry(h, h, false)).ToArray();
        HomeHistory.Record(a, null, "fav.test");
        HomeHistory.Record(a, null, "fav.test");
        HomeHistory.Record(a, null, "recent.test");
        Assert.Empty(HomeHistory.Read(b));
        Assert.DoesNotContain(HomeHistory.Read(a), x => x.Contains("test"));
        var result = HomeHistory.Select(a, [], servers, HomeHistory.Read(a));
        Assert.True(result[0].Continue);
        Assert.Equal("recent.test", result[0].Server);
        Assert.Equal("fav.test", result[1].Server);
        Assert.DoesNotContain(HomeHistory.Select(a, [], servers[..2], HomeHistory.Read(a)), x => x.Continue);
        HomeHistory.Record(a, "live", null);
        var withWorld = HomeHistory.Select(a, [new("Live", Path.Combine(_tempRoot, "live"), "", 0, default, 0)], servers, HomeHistory.Read(a));
        Assert.Equal("live", withWorld[0].World);
        Assert.True(withWorld[0].Continue);
        Assert.Equal("fav.test", withWorld[1].Server);
        Assert.Empty(HomeHistory.Select(a, [], [], HomeHistory.Read(a)));
    }

    [Fact]
    public void RetiredPreferencesDoNotHideModulesOrTravelWithSettings()
    {
        var settings = GlobalSettings.CreateDefault(_tempRoot);
        var json = JsonNode.Parse(GlobalSettingsService.SerializeLocal(settings))!;
        var appearance = json["Appearance"]!;
        appearance["Hidden"] = 33554431;
        appearance["MusicVolume"] = 730;
        appearance["HomepageMode"] = 2;
        appearance["HomepageUrl"] = "https://example.test/retired";
        appearance["LowLoadMode"] = true;
        var loaded = GlobalSettingsService.DeserializeLocal(json.ToJsonString(), out var migrate);
        Assert.True(migrate);
        Assert.True(loaded.Appearance.LowLoadMode);
        Assert.Equal(HomeModule.None, loaded.Appearance.HiddenHomeModules);
        var serialized = GlobalSettingsService.SerializeLocal(loaded);
        foreach (var value in new[] { serialized, GlobalSettingsService.ExportPortable(loaded) })
        {
            var result = JsonNode.Parse(value)!["Appearance"]!.AsObject();
            foreach (var key in new[] { "Hidden", "MusicVolume", "HomepageMode", "HomepageUrl" })
                Assert.False(result.ContainsKey(key));
        }
        GlobalSettingsService.DeserializeLocal(serialized, out migrate);
        Assert.False(migrate);
    }

    [Fact]
    public async Task ModuleChoicesSurviveRestartAndPortableTransferAndResetIndependently()
    {
        var service = new GlobalSettingsService();
        var initial = await service.GetAsync();
        var hidden = HomeModule.Tools | HomeModule.Memory | HomeModule.Details;
        await service.UpdateAsync(s => s with { Appearance = s.Appearance with { HiddenHomeModules = hidden } });
        var saved = await new GlobalSettingsService().GetAsync();
        Assert.Equal(hidden, saved.Appearance.HiddenHomeModules);
        var copy = GlobalSettingsService.ImportPortable(GlobalSettingsService.ExportPortable(saved), initial);
        Assert.Equal(hidden, copy.Appearance.HiddenHomeModules);
        var layout = new HomeLayout(hidden);
        Assert.True(layout.Actions && layout.Mods && layout.Saves && layout.Folders && layout.AnyStats);
        Assert.False(layout.Memory || layout.Tools || layout.Details);
        var minimal = new HomeLayout(HomeModule.All);
        Assert.False(minimal.AnyStats || minimal.ShowSideCard || minimal.Actions || minimal.Tools || minimal.Details);
        await service.ResetCategoryAsync("g_ui");
        Assert.Equal(HomeModule.None, (await service.GetAsync()).Appearance.HiddenHomeModules);
    }
}
