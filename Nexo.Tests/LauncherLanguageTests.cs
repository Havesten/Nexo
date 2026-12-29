using System.Globalization;
using Nexo.Core.Configuration;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Nexo.Desktop;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    [Theory]
    [InlineData("auto", "en-GB", "en-US")]
    [InlineData(null, "fr-CA", "zh-CN")]
    [InlineData("AUTO", "de-DE", "zh-CN")]
    [InlineData("zh_TW", "en-US", "zh-TW")]
    [InlineData("en_gb", "fr-FR", "en-US")]
    [InlineData("auto", "zh-HK", "zh-TW")]
    [InlineData("zh-Hant-MO", "en-US", "zh-TW")]
    [InlineData("ko_kr", "en-US", "ko-KR")]
    [InlineData("auto", "ko-KR", "ko-KR")]
    [InlineData("unknown", "ja-JP", "zh-CN")]
    public void LanguageResolvesSystemThenNeutralThenDefault(string? value, string system, string expected)
    {
        Assert.Equal(expected, LauncherLanguage.Resolve(value, CultureInfo.GetCultureInfo(system)).Code);
    }

    [Fact]
    public async Task LanguageFormatPersistsIndependentlyAndResetsOnlyItsOwnCategory()
    {
        var service = new GlobalSettingsService();
        var defaults = await service.GetAsync();
        Assert.Equal("auto", defaults.Language);
        var settings = defaults with { Language = "zh_tw", FormatCulture = "de_DE",
            Download = defaults.Download with { MaxConcurrentThreads = 11 } };
        await service.SaveAsync(settings);
        var loaded = await new GlobalSettingsService().GetAsync();
        Assert.Equal("zh-TW", loaded.Language);
        Assert.Equal("de-DE", loaded.FormatCulture);
        Assert.Equal("de-DE", LauncherLanguage.ResolveFormat(loaded.FormatCulture, loaded.Language).Name);
        Assert.Equal("zh-TW", LauncherLanguage.ResolveFormat("ui-language", loaded.Language).Name);
        Assert.Equal(LauncherLanguage.SystemFormat, LauncherLanguage.ResolveFormat("xx$$", loaded.Language));
        var reset = await service.ResetCategoryAsync("g_lang");
        Assert.Equal("auto", reset.Language);
        Assert.Equal("auto", reset.FormatCulture);
        Assert.Equal(11, reset.Download.MaxConcurrentThreads);
        Assert.Equal(11, (await service.ResetCategoryAsync("g_log")).Download.MaxConcurrentThreads);
    }

    [Fact]
    public void LanguageCatalogCoversAllLauncherPagesAndFormats()
    {
        foreach (var language in LauncherLanguage.Supported)
        {
            var table = UiText.Build(language.Code);
            Assert.NotEmpty(table);
            foreach (var key in new[] { "启动", "下载游戏", "语言", "资讯", "工具", "游戏目录迁移", "启动选项",
                         "微软正版登录", "获取 Minecraft", "Minecraft 官网", "复制代码", "打开验证页" })
                Assert.False(string.IsNullOrWhiteSpace(table[key]));
            foreach (var row in table.Where(row => row.Key.Contains("{0")))
            {
                var count = System.Text.CompositeFormat.Parse(row.Key).MinimumArgumentCount;
                Assert.Equal(count, System.Text.CompositeFormat.Parse(row.Value).MinimumArgumentCount);
                var values = Enumerable.Range(42, count).Cast<object>().ToArray();
                var result = string.Format(CultureInfo.InvariantCulture, row.Value, values);
                foreach (var value in values) Assert.Contains(value.ToString()!, result);
            }
        }
        Assert.Equal("Play", UiText.Build("en-US")["启动"]);
        Assert.Equal("下載遊戲", UiText.Build("zh-TW")["下载游戏"]);
        Assert.Equal("Favorites", UiText.Build("en-US")["收藏"]);
        Assert.Equal("Favorites", UiText.Build("en-GB")["收藏"]);
        Assert.Equal("즐겨찾기", UiText.Build("ko-KR")["收藏"]);
        Assert.Equal("スナップショットを保存", UiText.Build("ja-JP")["保存快照"]);
        Assert.Equal(["zh-CN", "zh-TW", "en-US", "ja-JP", "ko-KR"], LauncherLanguage.Supported.Select(x => x.Code));
    }

    [Fact]
    public void LanguageUsesYosbrOnlyIfRootOptionsAreAbsent()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_tempRoot, "config", "yosbr"));
        var config = Path.Combine(folder.FullName, "options.txt");
        var real = Path.Combine(_tempRoot, "options.txt");
        Directory.CreateDirectory(Path.Combine(_tempRoot, "saves"));
        File.WriteAllLines(config, ["lang:en_us", "music:0.75"]);
        InstanceService.SyncPreLaunchOptionsTxt(_tempRoot, "1.20.1", WindowResolutionMode.Fullscreen, true, "ja_JP");
        Assert.False(File.Exists(real));
        var lines = File.ReadAllLines(config);
        Assert.Contains("lang:ja_jp", lines);
        Assert.Contains("forceUnicodeFont:true", lines);
        Assert.Contains("fullscreen:true", lines);
        Assert.Contains("music:0.75", lines);
        File.WriteAllLines(real, ["lang:es_es"]);
        InstanceService.SyncPreLaunchOptionsTxt(_tempRoot, "1.20.1", WindowResolutionMode.Custom, true, "zh-CN");
        Assert.Equal(["lang:es_es", "fullscreen:false"], File.ReadAllLines(real));
        Assert.Equal(lines, File.ReadAllLines(config));
    }

    [Theory]
    [InlineData("13w10a", "2013-03-07", "en_US")]
    [InlineData("custom", "2011-11-18", "none")]
    [InlineData("custom", "2012-01-12", "en_US")]
    [InlineData("custom", "2016-06-08", "en_US")]
    [InlineData("custom", "2016-06-09", "en_us")]
    public void LanguageUsesBaseReleaseForOldSnapshotsAndCustomNames(string id, string released, string code)
    {
        var file = Path.Combine(_tempRoot, "options.txt");
        File.WriteAllText(file, "lang:none");
        InstanceService.SyncPreLaunchOptionsTxt(_tempRoot, id, WindowResolutionMode.Default, true, "en-US",
            DateTime.Parse(released, CultureInfo.InvariantCulture));
        Assert.Contains("lang:" + code, File.ReadAllLines(file));
    }
}
