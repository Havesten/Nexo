using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Download;
using Nexo.Desktop.ViewModels;
using Xunit;
using System.Diagnostics;
using Xunit.Abstractions;

namespace Nexo.Tests;

public sealed class LargeModTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("Distant Horizons", "dh")]
    [InlineData("DistantHorizons", "dh")]
    [InlineData("Just Enough Items (JEI)", "jei")]
    [InlineData("Applied Energistics 2", "ae2")]
    [InlineData("Roughly-Enough_Items", "rei")]
    public void InitialsSupportSpacesCamelCaseAndDigits(string text, string expected)
        => Assert.Equal(expected, ModNames.Initials(text));

    [Fact]
    public void LocalFilterPrioritizesExactMatchesAndReusesRows()
    {
        ModEntry[] entries = [new("dist", "Distant Horizons", "a.jar", "a", "1", true),
            new("dh", "Other", "b.jar", "b", "1", false), new("sodium", "Sodium", "s.jar", "s", "1", true)];
        var index = new LocalModIndex();
        var all = index.Filter(entries, "", "", "name", 0);
        var results = index.Filter(entries, " DH ", "all", "name", 0);
        Assert.Equal(["dh", "dist"], results.Select(x => x.Id));
        Assert.Same(all.First(x => x.Id == "dist"), Assert.Single(index.Filter(entries, "dh", "enabled", "name", 0)));
        Assert.Equal("sodium", Assert.Single(index.Filter(entries, "钠", "", "name", 0)).Id);
        Assert.Equal("a.jar", Assert.Single(index.Filter(entries, "a.jar", "", "time", 1)).ListTitle);
        Assert.Equal("Distant Horizons", DownloadCenterService.ExpandedName("DH"));
        Assert.Null(DownloadCenterService.ExpandedName("1.20.1"));
    }

    [Fact]
    public void GraphSearchReusesRowsAndOrdersExactAndAcronymBeforePartialMatches()
    {
        ModEntry[] entries = [new("foo", "Another", "adhoc.jar", "a", "1", true),
            new("dist", "Distant Horizons", "b.jar", "b", "1", true),
            new("dh", "Other", "c.jar", "c", "1", true),
            new("four", "Fourth", "d.jar", "d", "1", true) { Authors = "Example Author" }];
        var graph = new ModGraph(entries, default);
        Assert.Equal(["dh", "dist", "foo"], graph.Search(" DH ", false, default).Select(m => m.Id));
        Assert.Same(entries[3], Assert.Single(graph.Search("author", false, default)));
        Assert.Empty(graph.Search("DH", true, default));
        Assert.ThrowsAny<OperationCanceledException>(() => graph.Search("dh", false, new(true)));
    }

    [Fact]
    public void RepeatedFiltersUseCachedTitles()
    {
        var entries = Enumerable.Range(0, 1000).Select(i => new ModEntry("sample" + i, "Distant Horizons " + i,
            i + ".jar", i.ToString(), "1", true)).ToArray();
        var index = new LocalModIndex();
        index.Filter(entries, "", "all", "name", 0);
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < 100; i++)
            Assert.Equal(1000, index.Filter(entries, i % 2 == 0 ? "dh" : "horizon", "all", "name", 0).Length);
        output.WriteLine($"100 filters (1000 mods): {timer.Elapsed.TotalMilliseconds:F1} ms");
    }
}
