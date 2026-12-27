using System.Text.Json;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;
using Xunit;

namespace Nexo.Tests;

public sealed class InstallEstimateTests
{
    [Fact]
    public void PreflightCountsOneCopyAndSkipsFilesAlreadyOnDisk()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var jar = Path.Combine(folder.FullName, "version.jar");
            var asset = Path.Combine(folder.FullName, "asset");
            File.WriteAllText(asset, "abc");
            InstallEstimate.CheckFiles([(jar, 12), (asset, 20)], default, _ => 12);
            Assert.Throws<IOException>(() => InstallEstimate.CheckFiles([(jar, 12), (asset, 20)], default, _ => 10));
            InstallEstimate.CheckFiles([(jar, 12), (asset, 20)], default, _ => null);
            InstallEstimate.CheckFiles([(jar, -1)], default, _ => 0);
            Assert.Throws<OperationCanceledException>(() => InstallEstimate.CheckFiles([(jar, 1)], new(true), _ => 100));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void EstimatesUseLocalSizesAndOnlyRelevantLibraries()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(folder.FullName, "libraries"));
            File.WriteAllText(Path.Combine(folder.FullName, "libraries", "lib.jar"), "abc");
            using var doc = JsonDocument.Parse("""
            {"id":"1.20.1","downloads":{"client":{"size":45}},"libraries":[
             {"downloads":{"artifact":{"path":"lib.jar","size":3}}},
             {"downloads":{"artifact":{"path":"lib.jar","size":3}}},
             {"downloads":{"artifact":{"path":"missing.jar","size":12}}},
             {"rules":[{"action":"disallow"}],"downloads":{"artifact":{"path":"unix.jar","size":24}}}
            ],"assetIndex":{"id":"5","size":20,"totalSize":100}}
            """);
            var estimate = InstallEstimate.Parse(folder.FullName, doc.RootElement, default);
            Assert.Equal(3, estimate.Reusable);
            Assert.Equal(180, estimate.Total);
            Assert.Equal(177, estimate.Transfer);
            Assert.Equal(45, estimate.Temporary);
            Assert.True(estimate.Incomplete);
            Assert.Contains("25", InstallEstimate.Java("1.12.2", [new LoaderInfo(LoaderType.Cleanroom, "0.7.21-alpha")]));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void PackDoesNotRedownloadOverridesOrPretendUnknownSizesAreComplete()
    {
        var estimate = InstallEstimate.ForPack([new PackFile("config/a.toml", "随包", 10),
            new PackFile("mods/b.jar", "Modrinth", 40), new PackFile("mods/c.jar", "CurseForge", null)], 1024);
        Assert.True(estimate.Incomplete);
        Assert.Equal(40, estimate.Transfer);
        Assert.Equal(50, estimate.Total);
    }
}
