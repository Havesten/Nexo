using System.IO.Compression;
using CmlLib.Core;
using CmlLib.Core.Files;
using CmlLib.Core.Version;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Minecraft;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    private static MLibrary CreateNativeArchive(MinecraftPath path, string file, params (string Name, string Contents)[] entries)
    {
        Directory.CreateDirectory(path.Library);
        using var zip = ZipFile.Open(Path.Combine(path.Library, file), ZipArchiveMode.Create);
        foreach (var (name, value) in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.NoCompression).Open());
            writer.Write(value);
        }
        return new MLibrary("example:native:1.0")
        {
            Natives = new Dictionary<string, string> { ["windows"] = "natives-windows" },
            Classifiers = new Dictionary<string, MFileMetadata> { ["natives-windows"] = new() { Path = file } },
            ExtractExcludes = ["META-INF/"]
        };
    }

    [Fact]
    public async Task NativeLibrariesIncrementalRepairPreservesGameFilesAndSkipsExcludedDlls()
    {
        var path = new MinecraftPath(_tempRoot);
        using var owner = new MinecraftLauncherFactory().Create(path, GlobalSettings.CreateDefault());
        var inst = Path.Combine(path.Versions, "Legacy Game");
        var dlls = CreateNativeArchive(path, "natives.jar", ("OpenAL.dll", "good"), ("sub/test.DLL", "test"),
            ("META-INF/skip.dll", "no"), ("other.txt", "no"), ("old.dll", "old"));
        var profile = new MinecraftVersion("loader")
        {
            ParentVersion = new MinecraftVersion("1.12.2") { LibraryList = [dlls] },
            LibraryList = [dlls with { IsClientRequired = false, Classifiers = null }]
        };
        Task<string> Prepare() => GameNativeLibraries.PrepareAsync(owner.Launcher, profile, inst, default);
        var dir = Assert.Single((await Task.WhenAll(Prepare(), Prepare())).Distinct());
        Assert.Equal(Path.Combine(inst, "Legacy Game-natives"), dir);
        var openAl = Path.Combine(dir, "OpenAL.dll");
        var when = DateTime.UtcNow.AddHours(-2);
        File.SetLastWriteTimeUtc(openAl, when);
        when = File.GetLastWriteTimeUtc(openAl);
        Assert.False(File.Exists(Path.Combine(dir, "META-INF", "skip.dll")));
        Assert.False(File.Exists(Path.Combine(dir, "other.txt")));
        Assert.Equal("test", File.ReadAllText(Path.Combine(dir, "sub", "test.DLL")));
        File.WriteAllText(Path.Combine(dir, "mine.dll"), "preserve");
        await Prepare();
        Assert.Equal(when, File.GetLastWriteTimeUtc(openAl));
        File.WriteAllText(openAl, "oops");
        await Prepare();
        Assert.Equal("good", File.ReadAllText(openAl));
        File.WriteAllText(Path.Combine(dir, "old.dll"), "mod");
        profile.ParentVersion = null;
        await Prepare();
        Assert.True(File.Exists(Path.Combine(dir, "mine.dll")));
        Assert.True(File.Exists(Path.Combine(dir, "old.dll")));
        Assert.False(File.Exists(openAl));
        Assert.False(File.Exists(Path.Combine(dir, "sub", "test.DLL")));
        Assert.True(ModpackExportRules.SkipFolder("Legacy Game-natives", true));
        Assert.True(ModpackExportRules.SkipFolder("natives", true));
        Assert.False(ModpackExportRules.SkipFolder("natives", false));
    }

    [Theory]
    [InlineData("../outside.dll")]
    [InlineData(@"nested\..\..\outside.dll")]
    [InlineData("/outside.dll")]
    [InlineData("foo.dll:outside.dll")]
    [InlineData("nul.dll")]
    public async Task NativeLibrariesRejectUnsafePaths(string name)
    {
        var path = new MinecraftPath(_tempRoot);
        using var owner = new MinecraftLauncherFactory().Create(path, GlobalSettings.CreateDefault());
        var profile = new MinecraftVersion("test") { LibraryList = [CreateNativeArchive(path, "unsafe.jar", (name, "no"))] };
        var dir = Path.Combine(path.Versions, "test");
        await Assert.ThrowsAsync<InvalidDataException>(() => GameNativeLibraries.PrepareAsync(owner.Launcher, profile, dir, default));
        Assert.False(File.Exists(Path.Combine(dir, "outside.dll")));
        Assert.Empty(Directory.GetFiles(dir, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task NativeLibrariesNeverReplaceWorkingFilesWithCorruptedEntries()
    {
        var path = new MinecraftPath(_tempRoot);
        using var owner = new MinecraftLauncherFactory().Create(path, GlobalSettings.CreateDefault());
        var profile = new MinecraftVersion("test")
        {
            LibraryList = [CreateNativeArchive(path, "test.jar", ("safe.dll", "SAMPLE_CONTENT"))]
        };
        var file = Path.Combine(path.Library, "test.jar");
        var bytes = File.ReadAllBytes(file);
        var pos = bytes.AsSpan().IndexOf("SAMPLE_CONTENT"u8);
        Assert.True(pos > 0);
        bytes[pos] ^= 32;
        File.WriteAllBytes(file, bytes);
        var inst = Path.Combine(path.Versions, "test");
        var dir = Directory.CreateDirectory(Path.Combine(inst, "test-natives")).FullName;
        var original = Path.Combine(dir, "safe.dll");
        File.WriteAllText(original, "working");
        await Assert.ThrowsAsync<InvalidDataException>(() => GameNativeLibraries.PrepareAsync(owner.Launcher, profile, inst, default));
        Assert.Equal("working", File.ReadAllText(original));
        Assert.Empty(Directory.GetFiles(dir, "*.part", SearchOption.AllDirectories));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GameNativeLibraries.PrepareAsync(owner.Launcher, profile, inst, new CancellationToken(true)));
    }
}
