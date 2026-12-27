using System.Net;
using Nexo.Core.Configuration;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;
using Nexo.Desktop.ViewModels;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.OK, "[broken")]
    [InlineData(HttpStatusCode.OK, "[{}]")]
    [InlineData(HttpStatusCode.OK, "[]")]
    public async Task LoaderCataloguesTryTheSecondSourceWhenTheFirstHasNoUsableVersion(HttpStatusCode status, string data)
    {
        var handler = new RecordingHttpHandler((req, _) =>
        {
            var primary = DownloadNetworkPolicy.IsMirror(req.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(primary ? status : HttpStatusCode.OK)
            {
                Content = new StringContent(primary ? data : """[{"loader":{"version":"0.18.4","stable":true}}]""")
            });
        });
        using var client = new HttpClient(handler);
        var service = new InstanceContentService(null!, new GlobalSettingsService(), client);
        var version = Assert.Single(await service.GetDetailedLoaderVersionsAsync(LoaderType.Fabric, "1.20.1"));
        Assert.True(version.IsRecommended);
        Assert.Equal("0.18.4", version.Version);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("meta.fabricmc.net", handler.Requests.Last()!.Host);
    }

    [Theory]
    [InlineData(LoaderType.Fabric)]
    [InlineData(LoaderType.Forge)]
    [InlineData(LoaderType.NeoForge)]
    [InlineData(LoaderType.OptiFine)]
    [InlineData(LoaderType.LabyMod)]
    [InlineData(LoaderType.Quilt)]
    [InlineData(LoaderType.LegacyFabric)]
    public async Task LoaderCatalogueOutageAllowsRetryAndDoesNotCacheFailure(LoaderType type)
    {
        var unavailable = true;
        using var client = new HttpClient(new RecordingHttpHandler((req, _) =>
        {
            var body = req.RequestUri!.Host.Contains("labymod", StringComparison.Ordinal)
                ? """{"labyModVersion":"4.0","commitReference":"abc","minecraftVersions":[]}"""
                : "[]";
            return Task.FromResult(new HttpResponseMessage(unavailable ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                { Content = new StringContent(body) });
        }));
        var service = new InstanceContentService(null!, new GlobalSettingsService(), client);
        await Assert.ThrowsAnyAsync<IOException>(() => service.GetDetailedLoaderVersionsAsync(type, "1.20.1"));
        unavailable = false;
        Assert.Empty(await service.GetDetailedLoaderVersionsAsync(type, "1.20.1"));
    }

    [Fact]
    public async Task LoaderCataloguesPreserveUserCancellation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancel = new CancellationTokenSource();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new RecordingHttpHandler(async (_, ct) =>
        {
            start.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }));
        var service = new InstanceContentService(null!, new GlobalSettingsService(), client);
        var pending = service.GetDetailedLoaderVersionsAsync(LoaderType.Fabric, "1.20.1", ct: cancel.Token);
        await start.Task.WaitAsync(timeout.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(timeout.Token));
    }

    [Theory]
    [InlineData("1.20.1", "47.1.106", "1.20.1-47.1.106")]
    [InlineData("1.21.1", "21.1.172", "21.1.172")]
    [InlineData("26.1", "26.1.0.1-beta", "26.1.0.1-beta")]
    [InlineData("26.1-snapshot-1", "26.1.0.0-alpha.4+snapshot-1", "26.1.0.0-alpha.4+snapshot-1")]
    public async Task NeoForgeCatalogueSkipsWrongTargetsAndKeepsSnapshotSuffix(string game, string display, string raw)
    {
        using var client = new HttpClient(new RecordingHttpHandler((req, _) =>
        {
            var json = req.RequestUri!.AbsolutePath.Contains("/list/", StringComparison.Ordinal)
                ? """[{"version":"26.1.2.70"},{"version":"47.1.82"},{"version":"21.2.8"}]"""
                : $$"""{"versions":["1.20.1-47.1.82","26.1.0.0-alpha.5+snapshot-2","{{raw}}","26.1.2.139"]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }));
        var service = new InstanceContentService(null!, new GlobalSettingsService(), client);
        var item = Assert.Single(await service.GetDetailedLoaderVersionsAsync(LoaderType.NeoForge, game));
        Assert.Equal(display, item.DisplayVersion);
    }

    [Fact]
    public void LoaderFiltersDoNotChangeCompatibilityOrPublishOneEventPerVersion()
    {
        var slot = new GameInstallLoaderSlot(LoaderType.OptiFine, "OptiFine", "", false);
        var changed = 0;
        slot.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(slot.Versions)) changed++; };
        slot.SetLoadedOptions(Enumerable.Range(1, 2000).Select(n => new LoaderVersionOption($"U{n}", $"U{n}",
            IsStable: n % 2 == 0, HasForgeMetadata: true, RequiredForgeVersion: n == 3 ? "47.3.5" : "47.1.2")));
        Assert.Equal(1, changed);
        slot.ApplyCrossLoaderFilter("47.3.5", null);
        var current = Assert.Single(slot.Versions);
        Assert.True(slot.CanChoose(current));
        slot.SearchKeyword = "do-not-match";
        Assert.Equal(1, slot.CompatibleCount);
        Assert.Equal(3, changed);
        Assert.True(slot.ShowEmptyState && slot.ShowFilterBar && slot.CanInteract);
        Assert.False(slot.CanChoose(current));
        Assert.Null(slot.RecommendedChoice);
        slot.SearchKeyword = "";
        slot.OnlyStable = true;
        Assert.True(slot.ShowEmptyState);
        slot.OnlyStable = false;
        Assert.Equal("U3", Assert.Single(slot.Versions).Version);
        slot.ApplyCrossLoaderFilter("47.2.3", null);
        Assert.Equal(0, slot.CompatibleCount);
        var revision = slot.BeginRequest();
        Assert.True(slot.IsCurrentRequest(revision));
        slot.BeginRequest();
        Assert.False(slot.IsCurrentRequest(revision));
    }

    [Fact]
    public void LoaderCardBoundariesRespectOlderGamesAndWeeklySnapshots()
    {
        static List<GameInstallLoaderSlot> Slots(string game) => MainWindowViewModel.CreatePclLoaderSlotsForMcVersion(game);
        Assert.DoesNotContain(Slots("1.0"), s => s.Type == LoaderType.Forge);
        Assert.False(Assert.Single(Slots("1.5.1"), s => s.Type == LoaderType.Forge).CanInteract);
        Assert.True(Assert.Single(Slots("1.5.2"), s => s.Type == LoaderType.Forge).CanInteract);
        Assert.DoesNotContain(Slots("18w43a"), s => s.Type == LoaderType.Fabric);
        Assert.Contains(Slots("18w43b"), s => s.Type == LoaderType.Fabric);
        Assert.DoesNotContain(Slots("b1.7.3"), s => s.Type is LoaderType.Fabric or LoaderType.NeoForge or LoaderType.LabyMod);
        Assert.DoesNotContain(Slots("1.20"), s => s.Type == LoaderType.NeoForge);
        Assert.Contains(Slots("1.20.1"), s => s.Type == LoaderType.NeoForge);
        Assert.Contains(Slots("1.12.2"), s => s.Type == LoaderType.Cleanroom);
        Assert.DoesNotContain(Slots("1.12.1"), s => s.Type == LoaderType.Cleanroom);
    }

    [Fact]
    public async Task GameInstallReservationsUseFullTargetPathAndReleaseOnCancel()
    {
        var settings = new GlobalSettingsService();
        var first = await settings.GetAsync();
        var root = first.Download.DefaultMinecraftDirectory;
        var other = Path.Combine(_tempRoot, "other");
        var mainPath = Path.Combine(root, "versions", "Test");
        var otherPath = Path.Combine(other, "versions", "Test");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient();
        var instances = CreateTestInstanceService(settings, http);
        var downloads = new DownloadCenterService(http, settings, instances, new InstanceContentService(instances, settings, http),
            gameCoreInstallService: new BlockingGameCoreInstallService(started));
        var item = new ResourceSearchItem("1.20.1", "Test", "", "", "1.20.1", "gamecore", 0,
            null, null, null, [], CustomInstanceName: "Test");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var one = await downloads.EnqueueInstallAsync(item, ct: timeout.Token);
        Assert.True(GameInstallWorkspace.IsReserved(mainPath));
        await started.Task.WaitAsync(timeout.Token);
        await Assert.ThrowsAsync<IOException>(() => downloads.EnqueueInstallAsync(item with
            { SelectedLoader = "Forge", CustomInstanceName = "TEST" }, ct: timeout.Token));
        await settings.SaveAsync(first with { Download = first.Download with
            { DefaultMinecraftDirectory = other, AlternateMinecraftDirectories = [root] } });
        var two = await downloads.EnqueueInstallAsync(item, ct: timeout.Token);
        Assert.True(GameInstallWorkspace.IsReserved(otherPath));
        Assert.True(await downloads.CancelTaskAsync(one));
        Assert.True(await downloads.CancelTaskAsync(two));
        var pending = new HashSet<Guid> { one, two };
        await foreach (var update in downloads.WatchQueueAsync(timeout.Token))
        {
            if (!update.IsCancelled || !pending.Remove(update.TaskId)) continue;
            Assert.False(GameInstallWorkspace.IsReserved(update.TaskId == one ? mainPath : otherPath));
            if (pending.Count == 0) break;
        }
        Assert.Empty(pending);
        using var unlocked = GameInstallWorkspace.ReservePath(mainPath);
        Assert.False(Directory.Exists(mainPath));
        Assert.False(Directory.Exists(otherPath));
    }
}
