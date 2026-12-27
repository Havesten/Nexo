using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Nexo.Core.Configuration;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.DependencyInjection;
using Nexo.Core.Download;
using Nexo.Core.Storage;
using Nexo.Desktop.ViewModels;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    [Fact]
    public async Task DesktopResolvesWithLocalServicesAndPublicSources()
    {
        await using var container = new ServiceCollection().AddNexoCore().AddSingleton<MainWindowViewModel>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var vm = container.GetRequiredService<MainWindowViewModel>();
        Assert.True(vm.ShowLaunchMainPage);
        var downloads = container.GetRequiredService<IDownloadCenterService>();
        var sources = await downloads.GetSourcesAsync();
        Assert.Equal(["bmclapi", "official", "modrinth"], sources.Select(x => x.Id));
        Assert.All(sources, x => Assert.Equal("https", new Uri(x.BaseUrl).Scheme));
        await Assert.ThrowsAsync<ArgumentException>(() => downloads.SetPinnedSourceAsync("unregistered"));
        var settings = container.GetRequiredService<IGlobalSettingsService>();
        var loaded = await settings.UpdateAsync(x => x with
        {
            Download = x.Download with { PinnedSourceId = "unregistered" },
            Appearance = x.Appearance with { HiddenHomeModules = (HomeModule)255 }
        });
        Assert.Null(loaded.Download.PinnedSourceId);
        Assert.Equal(HomeModule.All & (HomeModule)255, loaded.Appearance.HiddenHomeModules);
        Assert.Equal(127, (int)HomeModule.All & 255);
    }

    [Fact]
    public async Task PublicProjectLookupUsesOnlyTheCommunityCatalogue()
    {
        using var http = new HttpClient(new RecordingHttpHandler((request, _) =>
        {
            Assert.Equal(new Uri("https://mod.mcimirror.top/curseforge/v1/mods/123"), request.RequestUri);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("X-Api-Key"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"id":123,"name":"Sample","classId":6}}""")
            });
        }));
        var downloads = new DownloadCenterService(http, new GlobalSettingsService(), null!, null!);
        var project = await downloads.GetProjectAsync(new("CurseForge", "mod", "123"));
        Assert.Equal("Sample", project?.Title);
    }

    [Fact]
    public async Task DatabaseNamesAndPrivateFilesAreIsolated()
    {
        var other = Path.Combine(_tempRoot, "Nexo.db");
        await File.WriteAllTextAsync(other, "unrelated");
        await new GlobalSettingsService().GetAsync();
        Assert.Equal("unrelated", await File.ReadAllTextAsync(other));
        Assert.Equal(Path.Combine(_tempRoot, "Nexo.Open.db"), NexoPaths.DatabaseFile);
        Assert.True(File.Exists(NexoPaths.DatabaseKeyFile));
        foreach (var prefix in new[] { "Nexo.db", "NEXO.OPEN.DB" })
        foreach (var suffix in new[] { "", ".key", "-wal", "-journal", "-shm" })
            Assert.True(ModpackExportRules.IsPrivateFile(prefix + suffix));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LocalShaderSettingsEditAndRestoreOnlySelectedFiles(bool directory)
    {
        var game = new GameInstance(Guid.NewGuid(), "demo", "1.21.1", _tempRoot, null, false, null, default, []);
        var root = Directory.CreateDirectory(Path.Combine(_tempRoot, "shaderpacks")).FullName;
        var path = Path.Combine(root, directory ? "Sample" : "Sample.zip");
        const string properties = "shaders/shaders.properties";
        const string original = "screen=SKY";
        if (directory)
        {
            Directory.CreateDirectory(Path.Combine(path, "shaders"));
            File.WriteAllText(Path.Combine(path, properties), original);
        }
        else
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            using var stream = zip.CreateEntry(properties).Open();
            stream.Write(Encoding.UTF8.GetBytes(original));
        }
        var item = new InstanceResourceEntry(Path.GetFileName(path), path, InstanceResourceKind.ShaderPack, 0, default)
            { IsDirectory = directory };
        ShaderPackFiles Read() => new(game, item);
        var pack = Read();
        Assert.Equal(2, pack.ConfigurationFiles.Count);
        var file = pack.ConfigurationFiles.Single(x => x.DisplayName == properties).Path;
        Assert.Throws<InvalidDataException>(() => pack.SaveConfiguration("../outside", "", default));
        pack.SaveConfiguration(file, "screen=COLOR", default);
        Assert.Throws<IOException>(() => pack.SaveConfiguration(file, "stale", default));
        var changed = Read();
        Assert.Equal("screen=COLOR", changed.ConfigurationText(file));
        Assert.True(changed.CanRestoreConfiguration(file));
        changed.RestoreConfiguration(file, default);
        Assert.Equal(original, Read().ConfigurationText(file));
    }
}
