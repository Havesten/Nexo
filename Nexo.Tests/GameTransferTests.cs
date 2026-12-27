using Nexo.Core.Configuration;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    [Fact]
    public async Task GameTransferDiscoversGamesAndJavaOnlyOnceAcrossOverlappingRoots()
    {
        var root = NexoPaths.DefaultMinecraftDirectory;
        WriteProfileForMove("a", """{"id":"a"}""");
        WriteProfileForMove("b", """{"id":"b"}""");
        Directory.CreateDirectory(Path.Combine(root, "versions", "incomplete"));
        var bin = Directory.CreateDirectory(Path.Combine(root, "runtime", "java21", "bin")).FullName;
        var java = Path.Combine(bin, "java.exe");
        File.WriteAllText(java, "fixture");
        var ignored = Directory.CreateDirectory(Path.Combine(root, "libraries", "bin")).FullName;
        File.WriteAllText(Path.Combine(ignored, "java.exe"), "not a runtime");
        var results = await GameTransfer.ScanAsync([root, _tempRoot, root, bin], null, default);
        Assert.Equal([new GameLocation(root, false, 2), new GameLocation(java, true, 0)], results);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GameTransfer.ScanAsync([root], null, new(true)));
    }

    private sealed class FoundLocations : IProgress<GameLocation>
    {
        internal readonly System.Collections.Concurrent.ConcurrentBag<GameLocation> Items = [];
        public void Report(GameLocation value) => Items.Add(value);
    }

    [Fact]
    public async Task GameTransferReportsRunningResultsAcrossSeparateRootsAndSkipsTransientCopies()
    {
        var roots = new[] { Path.Combine(_tempRoot, "games"), Path.Combine(_tempRoot, "games2") };
        var portable = Directory.CreateDirectory(Path.Combine(roots[0], ".minecraft")).FullName;
        Directory.CreateDirectory(Path.Combine(portable, "versions"));
        var moved = Directory.CreateDirectory(Path.Combine(roots[1], "Moved", "versions", "new")).FullName;
        File.WriteAllText(Path.Combine(moved, "new.json"), "{}");
        Directory.CreateDirectory(Path.Combine(roots[1], "another", "versions"));
        Directory.CreateDirectory(Path.Combine(roots[0], ".nexo-stage-temporary", ".minecraft", "versions"));
        var testJava = Directory.CreateDirectory(Path.Combine(roots[0], "runtime", "bin")).FullName;
        File.WriteAllText(Path.Combine(testJava, "java.exe"), "test");
        var progress = new FoundLocations();
        var result = await GameTransfer.ScanAsync([..roots, portable, moved, roots[1]], null, default, progress);
        Assert.Equal(3, result.Count);
        Assert.Equal(result.OrderBy(x => x.Path), progress.Items.OrderBy(x => x.Path));
        Assert.Contains(new GameLocation(portable, false, 0), result);
        Assert.Contains(new GameLocation(Path.Combine(roots[1], "Moved"), false, 1), result);
        Assert.Single(result, r => r.Java);
    }

    [Fact]
    public async Task GameTransferKeepsSettingsAndSourceWhileExcludingAccountData()
    {
        var source = NexoPaths.DefaultMinecraftDirectory;
        var destination = Path.Combine(_tempRoot, "copied");
        var from = WriteProfileForMove("My game", """{"id":"My game","clientVersion":"1.20.1"}""");
        var save = Directory.CreateDirectory(Path.Combine(from, "saves", "world")).FullName;
        File.WriteAllText(Path.Combine(save, "level.dat"), "world");
        File.WriteAllText(Path.Combine(save, "session.lock"), "busy");
        File.WriteAllText(Path.Combine(source, "launcher_accounts.json"), "private");
        File.WriteAllText(Path.Combine(from, "accounts.json"), "private");
        File.WriteAllText(Path.Combine(source, "options.txt"), "music:0.7");
        using var http = new HttpClient();
        var global = new GlobalSettingsService();
        var service = CreateTestInstanceService(global, http);
        var original = Assert.Single(await service.QueryAsync(new()));
        var setup = new VersionSetup(Isolation: IsolationMode.Enabled, WindowTitle: "hello", GameFixes: new(true, false));
        await new VersionSetupService().SaveAsync(original.Id, setup);
        await service.SetFavoriteAsync(original.Id, true);
        await service.SetSummaryNoteAsync(original.Id, "keep");
        Assert.Equal(destination, await service.MigrateMinecraftDirectoryAsync(source, destination));
        var reloaded = CreateTestInstanceService(global, http);
        var copy = Assert.Single(await reloaded.QueryAsync(new(MinecraftDirectory: destination)));
        Assert.NotEqual(original.Id, copy.Id);
        Assert.Equal(copy.Directory, copy.GameDirectory);
        Assert.True(copy.IsFavorite);
        Assert.Equal("keep", copy.SummaryNote);
        Assert.Equal(setup, await new VersionSetupService().GetAsync(copy.Id));
        Assert.Equal("world", File.ReadAllText(Path.Combine(copy.Directory, "saves", "world", "level.dat")));
        Assert.Equal("music:0.7", File.ReadAllText(Path.Combine(destination, "options.txt")));
        Assert.False(File.Exists(Path.Combine(copy.Directory, "saves", "world", "session.lock")));
        Assert.False(File.Exists(Path.Combine(copy.Directory, "accounts.json")));
        Assert.False(File.Exists(Path.Combine(destination, "launcher_accounts.json")));
        Assert.Equal("private", File.ReadAllText(Path.Combine(from, "accounts.json")));
        Assert.Equal(original.Id, Assert.Single(await reloaded.QueryAsync(new(MinecraftDirectory: source))).Id);
        await Assert.ThrowsAsync<IOException>(() => service.MigrateMinecraftDirectoryAsync(source, destination));
        await Assert.ThrowsAsync<IOException>(() => service.MigrateMinecraftDirectoryAsync(source, Path.Combine(from, "nested")));
    }

    [Fact]
    public async Task GameTransferDoesNotBlockQueriesOrAllowWritesDuringCopyAndCleansUpOnCancellation()
    {
        var source = NexoPaths.DefaultMinecraftDirectory;
        var target = Path.Combine(_tempRoot, "cancel");
        var folder = WriteProfileForMove("sample", """{"id":"sample","clientVersion":"1.21.1"}""");
        using var http = new HttpClient();
        var service = CreateTestInstanceService(new GlobalSettingsService(), http);
        var item = Assert.Single(await service.QueryAsync(new()));
        using (((IInstanceService)service).UseForDownload(item.Id))
            await Assert.ThrowsAsync<IOException>(() => service.MigrateMinecraftDirectoryAsync(source, target));
        using var gate = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = service.MigrateMinecraftDirectoryAsync(source, target,
            new ExportProgress(_ => { started.TrySetResult(); gate.Wait(TimeSpan.FromSeconds(15)); }), cancel.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(item.Id, (await service.GetAsync(item.Id).WaitAsync(TimeSpan.FromSeconds(4)))!.Id);
            Assert.Throws<IOException>(() => ((IInstanceService)service).UseForDownload(item.Id));
            Assert.Throws<IOException>(() => GameInstallWorkspace.ReservePath(folder));
        }
        finally { cancel.Cancel(); gate.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.False(Directory.Exists(target));
        Assert.Empty(Directory.GetDirectories(_tempRoot, ".nexo-stage-*"));
        using var released = ((IInstanceService)service).UseForDownload(item.Id);
    }

    [Fact]
    public async Task GameTransferRollsBackWhenIndexIsLocked()
    {
        var source = NexoPaths.DefaultMinecraftDirectory;
        var target = Path.Combine(_tempRoot, "rolled-back");
        WriteProfileForMove("one", """{"id":"one","clientVersion":"1.21.1"}""");
        using var http = new HttpClient();
        var service = CreateTestInstanceService(new GlobalSettingsService(), http);
        var item = Assert.Single(await service.QueryAsync(new()));
        await new VersionSetupService().SaveAsync(item.Id, new(WindowTitle: "untouched"));
        using (new BlockRecordWrites(NexoPaths.InstancesFile))
        {
            var failure = await Record.ExceptionAsync(() => service.MigrateMinecraftDirectoryAsync(source, target));
            Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
        }
        Assert.Equal(item.Id, Assert.Single(await service.QueryAsync(new())).Id);
        Assert.Equal("untouched", (await new VersionSetupService().GetAsync(item.Id)).WindowTitle);
        Assert.False(Directory.Exists(target));
        Assert.Empty(Directory.GetDirectories(_tempRoot, ".nexo-stage-*"));
    }
}
