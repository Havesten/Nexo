using System.Diagnostics;
using Nexo.Core.Minecraft;
using Xunit;

namespace Nexo.Tests;

public sealed class GamePathGuardTests
{
    [Fact]
    public async Task OtherProcessCannotAccessTheSameVersionDuringTransferAndReleaseIsThreadIndependent()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "NexoLease-" + Guid.NewGuid().ToString("N"));
        var version = Path.Combine(root, "versions", "Pack");
        var location = GamePathGuard.LockFile(version);
        Assert.Equal(location, GamePathGuard.LockFile(Path.Combine(version.ToLowerInvariant(), ".")));
        async Task<bool> Available(string path)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                CreateNoWindow = true, UseShellExecute = false,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                    "try { $s=[IO.File]::Open($env:NEXO_TEST_LOCK, 'Open', 'Read', 'None'); $s.Dispose(); exit 0 } catch [IO.IOException] { exit 3 }" }
            };
            info.Environment["NEXO_TEST_LOCK"] = path;
            using var child = Process.Start(info)!;
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Contains(child.ExitCode, new[] { 0, 3 });
            return child.ExitCode == 0;
        }
        using var lease = GameInstallWorkspace.ReservePath(version);
        using var transferred = lease.Transfer();
        lease.Dispose();
        Assert.False(await Available(location));
        Assert.False(await Available(GamePathGuard.LockFile(root)));
        using (GameInstallWorkspace.ReservePath(Path.Combine(root, "versions", "other"))) { }
        await Task.Run(transferred.Dispose);
        Assert.True(await Available(location));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void StandaloneResourcesShareTheInstanceLockAndKeepUniqueDestinations()
    {
        var root = Path.Combine(Path.GetTempPath(), "NexoLease-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "independent-folder");
        var game = new Nexo.Core.Contracts.Instances.GameInstance(Guid.NewGuid(), "Demo", "1.20.1", folder, null, false, null, default, []);
        var first = Path.Combine(folder, "mods", "one.jar");
        using var one = GameInstallWorkspace.ReservePath(first, game);
        using var owner = GamePathGuard.ForContent(game);
        using var two = GameInstallWorkspace.ReservePath(Path.Combine(folder, "mods", "two.jar"), game);
        Assert.Throws<IOException>(() => GameInstallWorkspace.ReservePath(first.ToUpperInvariant(), game));
        Assert.Throws<IOException>(() => GameInstallWorkspace.ReservePath(Path.Combine(folder, "..", "other.jar"), game));
        Assert.Throws<IOException>(() => GameInstallWorkspace.ReserveRootRemoval(root));
        one.Dispose();
        two.Dispose();
        Assert.Throws<IOException>(() => GameInstallWorkspace.ReserveRootRemoval(folder));
        owner.Dispose();
        using var removal = GameInstallWorkspace.ReserveRootRemoval(root);
        Assert.Throws<IOException>(() => GameInstallWorkspace.ReservePath(first, game));
    }

    [Fact]
    public async Task SharedBindingsRespectTheLaunchLockButAllowAnIsolatedVersionInTheSameBatch()
    {
        var root = Directory.CreateTempSubdirectory("NexoKeys-");
        try
        {
            Nexo.Core.Contracts.Instances.GameInstance MakeGame(string name) =>
                new(Guid.NewGuid(), name, "1.20.1", root.CreateSubdirectory(Path.Combine("versions", name)).FullName,
                    null, false, null, default, []);
            var source = MakeGame("source");
            var shared = MakeGame("shared") with { SharedDirectory = root.FullName };
            var isolated = MakeGame("isolated");
            const string bindings = "key_key.forward:key.keyboard.w\n";
            File.WriteAllText(Path.Combine(source.Directory, "options.txt"), bindings);
            var doc = GameKeyBindings.Open(source.Directory);
            var targets = doc.Targets([shared, isolated]);
            using (GameInstallWorkspace.ReservePath(GamePathGuard.SharedContentPath(root.FullName)))
                await Assert.ThrowsAsync<IOException>(() => doc.CopyToAsync(targets.Reverse(), default));
            Assert.False(File.Exists(Path.Combine(isolated.Directory, "options.txt")));
            Assert.False(File.Exists(Path.Combine(root.FullName, "options.txt")));
            Assert.Equal(2, await doc.CopyToAsync(targets, default));
            Assert.Equal(bindings, File.ReadAllText(Path.Combine(isolated.Directory, "options.txt")));
            Assert.Equal(bindings, File.ReadAllText(Path.Combine(root.FullName, "options.txt")));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ParallelFilesShareOwnershipUntilFinalRelease()
    {
        var root = Path.Combine(Path.GetTempPath(), "NexoLease-" + Guid.NewGuid().ToString("N"));
        var version = Path.Combine(root, "versions", "Test");
        using var a = GameInstallWorkspace.ReservePath(Path.Combine(version, "mods", "a.jar"));
        using var b = GameInstallWorkspace.ReservePath(Path.Combine(version, "mods", "b.jar"));
        a.Dispose();
        Assert.Throws<IOException>(() => GameInstallWorkspace.ReserveRootRemoval(root));
        b.Dispose();
        using var removal = GameInstallWorkspace.ReserveRootRemoval(root);
        Assert.Throws<IOException>(() => GameInstallWorkspace.ReservePath(version));
        Assert.False(Directory.Exists(root));
    }
}
