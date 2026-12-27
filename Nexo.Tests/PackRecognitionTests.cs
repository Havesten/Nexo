using Nexo.Core.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Xunit;

namespace Nexo.Tests;

public sealed class PackRecognitionTests
{
    [Theory]
    [InlineData("All the Mods 9 - 0.3.5", "All the Mods 9")]
    [InlineData("My_Pack-Fabric-1.20.1-v2.0.zip", "My Pack")]
    [InlineData("Fabulously Optimized+Fabric-MC1.20.1", "Fabulously Optimized")]
    [InlineData("SkyFactory 4", "SkyFactory 4")]
    [InlineData("A New World (Forge)", "A New World")]
    [InlineData("Prominence II [RPG]", "Prominence II")]
    [InlineData("A Pack [Classic] [RPG] 1.20.1", "A Pack")]
    [InlineData("[Adventure] A Pack", "[Adventure] A Pack")]
    [InlineData("[RPG]", "[RPG]")]
    [InlineData("C:\\private\\user.mrpack", "")]
    [InlineData("https://example.org/private", "")]
    public void NamesRemoveLoaderAndVersionSuffixesOnly(string raw, string expected)
        => Assert.Equal(expected, PackRecognition.CleanName(raw));

    [Fact]
    public void IdentificationKeepsBothSitesWithoutDuplicateProjects()
    {
        var mr = new ResourceSearchItem("mrid", "Sample", "Modrinth", "", "", "modpack", 0, 0, null, null, []);
        var cf = mr with { Id = "814", Source = "CurseForge" };
        var other = mr with { Id = "more", Title = "Sample Plus" };
        var merged = PackRecognition.Expand([other, mr with { OtherSource = cf }, cf, mr], "Sample");
        Assert.Equal(["mrid", "814", "more"], merged.Select(x => x.Item.Id));
        Assert.All(merged, x => Assert.Null(x.Item.OtherSource));
    }

    [Theory]
    [InlineData("modrinth.index.json", """{"game":"minecraft","name":"Pack","versionId":"2.1","dependencies":{"minecraft":"1.20.1"}}""", null, null)]
    [InlineData("manifest.json", """{"manifestType":"minecraftModpack","version":"2.1","name":"Pack"}""", null, null)]
    [InlineData("minecraftinstance.json", """{"name":"Mine","installedModpack":{"name":"Pack","addonID":123,"fileID":456}}""", "123", "456")]
    [InlineData("profile.json", """{"name":"Pack","linked_data":{"project_id":"fromMR","version_id":"v25"}}""", "fromMR", "v25")]
    [InlineData("profile.json", """{"metadata":{"name":"Pack","linked_data":{"project_id":"fromMR","version_id":"v25"}}}""", "fromMR", "v25")]
    public async Task LocalOriginsUseOnlyPackMetadata(string file, string json, string? project, string? release)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var instance = new GameInstance(Guid.NewGuid(), "Custom", "1.20.1", temp.FullName, null, false, null, default, []);
            File.WriteAllText(Path.Combine(temp.FullName, file), json);
            var result = await PackRecognition.LocalHintAsync(instance, default);
            Assert.Equal("Pack", result.Name);
            Assert.Equal(project, result.Project?.Id);
            Assert.Equal(release, result.FileId);
            if (project == null) Assert.Equal("2.1", result.Version);
            File.WriteAllText(Path.Combine(temp.FullName, file), "{");
            Assert.Equal("Custom", (await PackRecognition.LocalHintAsync(instance, default)).Name);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void ConfigDiffResynchronizesAfterInsertedLinesAndIsBounded()
    {
        var result = InstanceContentService.ConfigDiff(["a","b","c"], ["a","z","b","c"]);
        Assert.Equal("+ 2  z", result);
        var large = InstanceContentService.ConfigDiff([], Enumerable.Repeat(new string('x', 500), 500).ToArray());
        Assert.EndsWith("…", large);
        Assert.True(large.Length < 32000);
    }
}
