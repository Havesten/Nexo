using System.IO.Compression;
using System.Text;
using Nexo.Core.Configuration;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    internal static byte[] ModArchive(string manifest, string json, params (string Path, byte[] Data)[] extra)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            using (var source = zip.CreateEntry(manifest).Open()) source.Write(Encoding.UTF8.GetBytes(json));
            foreach (var (path, data) in extra)
            {
                using var destination = zip.CreateEntry(path).Open();
                destination.Write(data);
            }
        }
        return buffer.ToArray();
    }

    private async Task<(InstanceContentService Content, Guid Id, string Path)> ModTestGame(HttpClient http,
        LoaderType loader = LoaderType.Fabric)
    {
        var settings = new GlobalSettingsService();
        var instances = CreateTestInstanceService(settings, http);
        var game = await instances.CreateAsync(new("ModGraph", "1.21.1", null, [new(loader, "1")]));
        return (new InstanceContentService(instances, settings, http), game.Id,
            Directory.CreateDirectory(Path.Combine(game.GameDirectory, "mods")).FullName);
    }

    [Fact]
    public async Task ModMetadataToleratesEmbeddedLineBreaksButRejectsBrokenStructure()
    {
        using var http = new HttpClient();
        var (content, id, folder) = await ModTestGame(http);
        File.WriteAllBytes(Path.Combine(folder, "one.jar"), ModArchive("fabric.mod.json",
            "{\"id\":\"readable\",\"name\":\"Distant Horizons\",\"description\":\"Line \\\"one\\\"\nline\ttwo\",\"version\":\"1\"}"));
        File.WriteAllBytes(Path.Combine(folder, "bad.jar"), ModArchive("fabric.mod.json", "{\"id\":\"incomplete\""));
        var mods = await content.GetModsAsync(id);
        var recovered = Assert.Single(mods, m => m.FileName == "one.jar");
        Assert.Equal("readable", recovered.Id);
        Assert.Equal("Distant Horizons", recovered.DisplayName);
        Assert.Contains("未能读取", Assert.Single(mods, m => m.FileName == "bad.jar").ConflictReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeJarReadsOnlySelectedEntriesAndPreservesArbitraryReferences(bool comment)
    {
        var child = ModArchive("fabric.mod.json", """{"id":"child","version":"1.0","depends":{"extra":"*"}}""");
        var extras = Enumerable.Range(0, 2048).Select(i => ($"unrelated/{i}.class", new byte[] { 1, 2 }))
            .Append(("自定义/图标", new byte[] { 8, 7 }))
            .Append(("bin/嵌套", child))
            .Append(("pack.png", new byte[] { 6 }))
            .Append(("fabric.mod.json", Encoding.UTF8.GetBytes("""{"id":"duplicate"}"""))).ToArray();
        var bytes = ModArchive("fabric.mod.json",
            """{"id":"host","icon":"/自定义/图标","jars":[{"file":"bin/嵌套"}]}""", extras);
        using var stream = new MemoryStream();
        stream.Write(bytes);
        if (comment)
        {
            using var edit = new ZipArchive(stream, ZipArchiveMode.Update, true);
            edit.Comment = "Keep the standard reader for archive comments";
        }
        using (var index = new ModJarIndex(stream, default))
        {
            Assert.Equal(!comment, index.Filtered);
            using var icons = index.Open(new(StringComparer.Ordinal) { "自定义/图标" });
            Assert.Equal(comment ? extras.Length + 1 : 1, icons.Entries.Count);
            using var read = icons.GetEntry("自定义/图标")!.Open();
            Assert.Equal(8, read.ReadByte());
            Assert.Equal(7, read.ReadByte());
            Assert.Equal(-1, read.ReadByte());
        }
        var file = Path.Combine(_tempRoot, "large.jar");
        File.WriteAllBytes(file, stream.ToArray());
        var mod = ModArchiveReader.Inspect(file, "large", "Fabric", new(), default);
        Assert.Null(mod.Error);
        Assert.Equal("host", mod.Id);
        Assert.Equal("自定义/图标", mod.Icon);
        var nested = Assert.Single(mod.Children);
        Assert.Equal("child", nested.Id);
        Assert.Equal("extra", Assert.Single(nested.Dependencies).Id);
        Assert.Equal(stream.ToArray(), File.ReadAllBytes(file));
    }

    [Fact]
    public void LargeJarWithLegacyNamesUsesStandardDirectoryReader()
    {
        using var data = new MemoryStream();
        using (var writer = new ZipArchive(data, ZipArchiveMode.Create, true, Encoding.Latin1))
        {
            for (int i = 0; i < 128; ++i) writer.CreateEntry($"data/{i}");
            writer.CreateEntry("assets/é.png");
            using var manifest = writer.CreateEntry("fabric.mod.json").Open();
            manifest.Write("""{"id":"legacy"}"""u8);
        }
        using var index = new ModJarIndex(data, default);
        Assert.True(index.Filtered);
        using var jar = index.Open(new(StringComparer.Ordinal) { "fabric.mod.json" });
        Assert.False(index.Filtered);
        Assert.Equal(130, jar.Entries.Count);
        using var reader = new StreamReader(jar.GetEntry("fabric.mod.json")!.Open());
        Assert.Equal("""{"id":"legacy"}""", reader.ReadToEnd());
    }

    [Fact]
    public void LargeJarCancellationAndInvalidDirectoryKeepOriginalFilesIntact()
    {
        var extras = Enumerable.Range(0, 160).Select(i => ($"unrelated/{i}.class", new byte[1])).ToArray();
        var bytes = ModArchive("fabric.mod.json", """{"id":"host"}""", extras);
        using var cancel = new CancellationTokenSource();
        using var source = new MemoryStream(bytes, false);
        using var index = new ModJarIndex(source, cancel.Token);
        Assert.True(index.Filtered);
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => index.Open(new(StringComparer.Ordinal) { "fabric.mod.json" }));
        bytes[BitConverter.ToInt32(bytes, bytes.Length - 6)] = 0;
        var path = Path.Combine(_tempRoot, "damaged.jar");
        File.WriteAllBytes(path, bytes);
        var mod = ModArchiveReader.Inspect(path, "damaged", "Fabric", new(), default);
        Assert.NotNull(mod.Error);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task RealModFixtureRoundTripsAcrossContentServiceRestart()
    {
        if (Environment.GetEnvironmentVariable("NEXO_TEST_MOD_FIXTURE") is not { Length: > 0 } input) return;
        using var http = new HttpClient();
        var (content, id, folder) = await ModTestGame(http);
        foreach (var source in Directory.EnumerateFiles(input, "*.jar").Take(500))
            File.Copy(source, Path.Combine(folder, Path.GetFileName(source)));
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var mods = await content.GetModsAsync(id);
        var cold = timer.Elapsed.TotalMilliseconds;
        Assert.True(mods.Length >= 200);
        timer.Restart();
        var same = await content.GetModsAsync(id);
        var warm = timer.Elapsed.TotalMilliseconds;
        Assert.True(same == mods, string.Join(", ", mods.Where(x => x.ConflictReason?.Contains("读取") == true).Select(x => x.FileName)));
        var settings = new GlobalSettingsService();
        var next = new InstanceContentService(CreateTestInstanceService(settings, http), settings, http);
        timer.Restart();
        var cached = await next.GetModsAsync(id);
        var restart = timer.Elapsed.TotalMilliseconds;
        Console.WriteLine($"Real mods={mods.Length} cold={cold:F0} ms warm={warm:F1} ms restart={restart:F0} ms");
        Assert.Equal(mods.Length, cached.Length);
        foreach (var (first, second) in mods.Zip(cached))
        {
            Assert.Equal(first.Id, second.Id);
            Assert.Equal(first.DisplayName, second.DisplayName);
            Assert.Equal(first.IconEntry, second.IconEntry);
            Assert.Equal(first.ConflictReason, second.ConflictReason);
            Assert.Equal(first.Dependencies.Select(x => (x.Dependency, x.Status)), second.Dependencies.Select(x => (x.Dependency, x.Status)));
            Assert.Equal(first.EmbeddedModCount, second.EmbeddedModCount);
        }
    }

    private sealed class CancelModRead(CancellationTokenSource stop) : IProgress<InstanceContentService.ModScanProgress>
    {
        public void Report(InstanceContentService.ModScanProgress value)
        {
            if (value.Names != null) stop.Cancel();
        }
    }

    [Fact]
    public async Task LargePackCancelWhileReadingKeepsTheLastCompleteSnapshot()
    {
        using var http = new HttpClient();
        var (content, id, folder) = await ModTestGame(http);
        var service = Assert.IsType<InstanceContentService>(content);
        File.WriteAllBytes(Path.Combine(folder, "old.jar"), ModArchive("fabric.mod.json",
            """{"schemaVersion":1,"id":"old","name":"Old","version":"1"}"""));
        var first = await service.GetModsAsync(id);
        var jar = ModArchive("fabric.mod.json", """{"schemaVersion":1,"id":"new","version":"1"}""");
        for (int i = 0; i < 128; i++) File.WriteAllBytes(Path.Combine(folder, $"more{i}.jar"), jar);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetModsAsync(id, new CancelModRead(stop), stop.Token, lowLoad: true));
        foreach (var path in Directory.EnumerateFiles(folder, "more*.jar")) File.Delete(path);
        Assert.True(first == await service.GetModsAsync(id));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(500)]
    [InlineData(1000)]
    public async Task LargePackReadGraphAndInvalidateOneFile(int count)
    {
        using var http = new HttpClient();
        var (content, id, folder) = await ModTestGame(http);
        for (int i = 0; i < count; i++)
        {
            string dependencies = i < 2 ? "{}" : $$"""{"mod0":"*","mod{{i-1}}":"*"}""";
            File.WriteAllBytes(Path.Combine(folder, $"mod{i}.jar"), ModArchive("fabric.mod.json",
                $$$"""{"schemaVersion":1,"id":"mod{{{i}}}","name":"Sample {{{i}}}","version":"1.0","depends":{{{dependencies}}}}"""));
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var entries = await content.GetModsAsync(id);
        var cold = clock.Elapsed.TotalMilliseconds;
        Assert.Equal(count, entries.Length);
        clock.Restart();
        var again = await content.GetModsAsync(id);
        var warm = clock.Elapsed.TotalMilliseconds;
        Assert.True(entries == again);
        clock.Restart();
        var graph = new Nexo.Desktop.ViewModels.ModGraph(entries, default);
        var map = new Nexo.Desktop.ViewModels.ModMapLayout(entries, graph, default);
        var layout = clock.Elapsed.TotalMilliseconds;
        Assert.Equal(count, map.Nodes.Count);
        Assert.Equal(2 * (count - 2), map.Links.Count);
        // Compare cell lookups with a full traversal, including a partially filled
        // last column, gaps, exact borders and a group moved by a fractional drag.
        var group = map.Groups.MaxBy(g => g.Members.Count)!;
        var random = new Random(count);
        foreach (bool dragged in new[] { false, true })
        {
            if (dragged) group.Move(new System.Windows.Vector(13.5, 21.25));
            var all = group.Members.Prepend(group.Head!).ToArray();
            var visible = new List<Nexo.Desktop.ViewModels.ModMapLayout.Node>();
            foreach (var member in all)
            {
                var bounds = member.Bounds;
                Assert.Same(member, group.At(new(bounds.X + 2, bounds.Y + 4)));
                Assert.Null(group.At(new(bounds.Right + 1, bounds.Y + 1)));
            }
            for (var sample = 0; sample < 50; sample++)
            {
                var viewport = sample switch
                {
                    0 => group.Bounds,
                    1 => group.Members[^1].Bounds,
                    2 => new System.Windows.Rect(group.Members[1].Bounds.BottomRight, new System.Windows.Size(0, 0)),
                    _ => new System.Windows.Rect(random.Next(-300, (int)group.Bounds.Right + 200),
                        random.Next(-200, (int)group.Bounds.Bottom + 100), random.Next(5, 950), random.Next(5, 510))
                };
                visible.Clear();
                group.CollectVisible(viewport, visible);
                Assert.Equal(all.Where(n => viewport.IntersectsWith(n.Bounds)), visible);
            }
        }
        map.Arrange();
        var key = InstanceContentService.ModCacheKey(folder, "Fabric");
        var dbPath = Path.Combine(Nexo.Core.Storage.NexoPaths.DataRoot, "mod-index", key);
        Assert.NotNull(Nexo.Core.Storage.LauncherStore.Read(dbPath));
        var settings = new GlobalSettingsService();
        var restarted = new InstanceContentService(CreateTestInstanceService(settings, http), settings, http);
        clock.Restart();
        var disk = await restarted.GetModsAsync(id);
        var restart = clock.Elapsed.TotalMilliseconds;
        Assert.Equal(count, disk.Length);
        Assert.Equal(entries.Select(m => (m.Id, m.DisplayName, m.Version, m.Dependencies.Length)),
            disk.Select(m => (m.Id, m.DisplayName, m.Version, m.Dependencies.Length)));
        Assert.Equal(2 * (count - 2), new Nexo.Desktop.ViewModels.ModMapLayout(disk, new Nexo.Desktop.ViewModels.ModGraph(disk, default), default).Links.Count);
        if (count == 200)
        {
            Nexo.Core.Storage.LauncherStore.Write(dbPath, "invalid");
            Assert.Equal(count, (await new InstanceContentService(CreateTestInstanceService(settings, http), settings, http).GetModsAsync(id)).Length);
        }
        File.Move(Path.Combine(folder,"mod0.jar"), Path.Combine(folder,"mod0.jar.disabled"));
        var updated = await content.GetModsAsync(id);
        Assert.Contains(updated, m => m.Id == "mod0" && !m.IsEnabled);
        Assert.Contains(updated.Single(m => m.Id == "mod2").Dependencies,
            d => d.Dependency.Id == "mod0" && d.Status == ModDependencyStatus.Disabled);
        if (count == 200)
        {
            // All toggles must rebuild the dependency graph, but none should
            // require a large cold archive scan. The progress probe cancels one.
            foreach (var path in Directory.EnumerateFiles(folder, "*.jar").ToArray())
                File.Move(path, path + ".disabled");
            using var stop = new CancellationTokenSource();
            var off = await content.GetModsAsync(id, new CancelModRead(stop), stop.Token);
            Assert.All(off, m => Assert.False(m.IsEnabled));
            var restartedOff = await restarted.GetModsAsync(id, new CancelModRead(stop), stop.Token);
            Assert.All(restartedOff, m => Assert.False(m.IsEnabled));
            foreach (var path in Directory.EnumerateFiles(folder, "*.jar.disabled").ToArray())
                File.Move(path, path[..^9]);
            var on = await content.GetModsAsync(id, new CancelModRead(stop), stop.Token);
            Assert.All(on, m => Assert.True(m.IsEnabled));
            Assert.DoesNotContain(on, m => m.HasMissingDependencies);
            File.WriteAllBytes(Path.Combine(folder, "mod0.jar"), ModArchive("fabric.mod.json",
                """{"id":"replacement","name":"Replaced","version":"2"}"""));
            var replacement = await content.GetModsAsync(id);
            Assert.True(replacement.Single(m => m.Id == "mod2").HasMissingDependencies);
            Assert.Contains(replacement, m => m.Id == "replacement");
        }
        Console.WriteLine($"Mods {count} cold={cold:F1} warm={warm:F1} restart={restart:F1} graph={layout:F1} ms");
    }

    [Theory]
    [InlineData("[1.2,2.0)", "Forge", "1.10", true)]
    [InlineData("[1.2,2.0)", "NeoForge", "2.0-final", false)]
    [InlineData("(,2.0)", "Forge", "3.0", false)]
    [InlineData("(,1.1],[2,)", "Forge", "2.0.0", true)]
    [InlineData("[2.0]", "Forge", "2.0.0-rc1", false)]
    [InlineData("2.0", "Forge", "2.1", true)]
    [InlineData("2.0", "Fabric", "2.1", false)]
    [InlineData("~1.20.1", "Quilt", "1.20.6", true)]
    [InlineData("^0.2.3", "Fabric", "0.3.0", false)]
    [InlineData("1.21.x || >=26.1-", "Fabric", "26.1-pre1", true)]
    [InlineData(">=2.0.0 <3", "Fabric", "v2.1+mc1.20.1", true)]
    [InlineData(">=2.0.0 <3", "Fabric", "2.0.0-alpha", false)]
    public void ModDependencyConstraintsRespectLoaderAndBuildMetadata(string range, string loader, string value, bool expected) =>
        Assert.Equal(expected, McConstraintMatcher.Satisfies(range, loader, value));

    [Fact]
    public async Task ModDependencyNestedDeclarationsRespectVersionsAliasesGameAndDisabledParents()
    {
        using var http = new HttpClient();
        var (content, id, dir) = await ModTestGame(http);
        var deep = ModArchive("quilt.mod.json", """
            {"quilt_loader":{"id":"deep","version":"2.2.0","metadata":{"name":"内部库"},
              "provides":[{"id":"alias","version":"1.0"},"deepapi"],"depends":[{"id":"extra","versions":">=1.5"},{"id":"suggested","optional":true}]}}
            """);
        var nested = ModArchive("fabric.mod.json", """
            {"id":"nested","version":"1.5","jars":[{"file":"bin/deeper.jar"}],"depends":{"minecraft":["1.20.1","1.21.1"]}}
            """, ("bin/deeper.jar", deep));
        var inactive = ModArchive("fabric.mod.json", """
            {"id":"nested","version":"1.9","depends":{"minecraft":"1.20.x","ghost":"*"}}
            """);
        var high = ModArchive("fabric.mod.json", """
            {"id":"nested","version":"2.2","depends":{"unused":"*"}}
            """);
        var parent = ModArchive("fabric.mod.json", """
            {"id":"host","name":"父模组","version":"1.0","depends":{"nested":"<2","deep":"^2","alias":"1.0"},
             "jars":[{"file":"1.jar"},{"file":"2.jar"},{"file":"3.jar"},{"file":"1.jar"}],
             "icon":{"16":"a.png","64":"b.png"},"authors":[{"name":"Someone"}],"description":"描述"}
            """, ("1.jar", nested), ("2.jar", inactive), ("3.jar", high), ("b.png", [1]), ("META-INF/jars/undeclared.jar", deep));
        var path = Path.Combine(dir, "host.jar");
        await File.WriteAllBytesAsync(path, parent);
        var user = ModArchive("fabric.mod.json", """
            {"id":"consumer","version":"1","depends":{"alias":["0.9","1.0"],"deepapi":">=3"}}
            """);
        await File.WriteAllBytesAsync(Path.Combine(dir, "consumer.jar"), user);
        var mods = await content.GetModsAsync(id);
        var host = mods.Single(m => m.Id == "host");
        Assert.Equal("b.png", host.IconEntry);
        Assert.Equal("Someone", host.Authors);
        Assert.Equal(4, host.EmbeddedModCount);
        Assert.Equal(new[] { "nested", "deep" }, host.EmbeddedMods.Where(m => m.IsSelected).Select(m => m.Id));
        Assert.Equal("内部库", host.EmbeddedMods[1].Name);
        Assert.Equal(2, host.EmbeddedMods[1].Depth);
        Assert.Equal("extra", Assert.Single(host.MissingDependencies).Id);
        Assert.Contains(host.Dependencies, r => r.Dependency.Id == "suggested" && !r.IsProblem && !r.Dependency.IsRequired);
        Assert.Contains(host.Dependencies, r => r.Dependency.Id == "deep" && r.Status == ModDependencyStatus.Bundled);
        var consumer = mods.Single(m => m.Id == "consumer");
        Assert.Empty(consumer.MissingDependencies);
        Assert.Contains(consumer.Dependencies, r => r.Dependency.Id == "alias" && r.Status == ModDependencyStatus.Installed);
        Assert.Contains(consumer.Dependencies, r => r.Dependency.Id == "deepapi" && r.Status == ModDependencyStatus.VersionMismatch);
        Assert.True(host.EmbeddedMods == await content.GetEmbeddedModsAsync(path));
        Assert.True(mods == await content.GetModsAsync(id));
        await content.SetModEnabledAsync(id, path, false);
        var changed = await content.GetModsAsync(id);
        Assert.Contains(changed.Single(m => m.Id == "consumer").Dependencies, r => r.Dependency.Id == "alias" &&
            r.Status == ModDependencyStatus.Disabled);
        Assert.All(changed.Single(m => m.Id == "host").EmbeddedMods, m => Assert.False(m.IsSelected));
    }

    [Fact]
    public async Task ModDependencyMutuallyExclusiveRequirementsLeaveNoSelectedFabricCopy()
    {
        using var http = new HttpClient();
        var (content, id, dir) = await ModTestGame(http);
        await File.WriteAllBytesAsync(Path.Combine(dir, "host.jar"), ModArchive("fabric.mod.json",
            """{"id":"host","depends":{"lib":"^2"},"jars":[{"file":"v2.jar"},{"file":"v3.jar"}]}""",
            ("v2.jar", ModArchive("fabric.mod.json", """{"id":"lib","version":"2.2"}""")),
            ("v3.jar", ModArchive("fabric.mod.json", """{"id":"lib","version":"3.1"}"""))));
        await File.WriteAllBytesAsync(Path.Combine(dir, "user.jar"), ModArchive("fabric.mod.json",
            """{"id":"consumer","depends":{"lib":">=3"}}"""));
        var mods = await content.GetModsAsync(id);
        Assert.All(mods.Single(m => m.Id == "host").EmbeddedMods, m => Assert.False(m.IsSelected));
        Assert.All(mods, m => Assert.Equal("lib", Assert.Single(m.MissingDependencies).Id));
    }

    [Fact]
    public async Task ModDependencyForgeCoordinatesUseSharedRangesAndSiblingVersions()
    {
        using var http = new HttpClient();
        var (content, id, dir) = await ModTestGame(http, LoaderType.NeoForge);
        static byte[] Host(string name, string version, string interval)
        {
            var library = ModArchive("META-INF/neoforge.mods.toml", $"""
                [[mods]]
                modId="library"
                version="{version}"
                """);
            var manifest = Encoding.UTF8.GetBytes($$$"""
                {"jars":[{"identifier":{"group":"test","artifact":"lib"},"version":{"range":"{{{interval}}}","artifactVersion":"{{{version}}}"},"path":"lib.jar"}]}
                """);
            return ModArchive("META-INF/neoforge.mods.toml", $"""
                [[mods]]
                modId="{name}"
                version="1.0"
                """, ("META-INF/jarjar/metadata.json", manifest), ("lib.jar", library));
        }
        await File.WriteAllBytesAsync(Path.Combine(dir, "host1.jar"), Host("host1", "2.0", "[1.0,3.0)"));
        await File.WriteAllBytesAsync(Path.Combine(dir, "host2.jar"), Host("host2", "1.5", "[1,2.0)"));
        await File.WriteAllBytesAsync(Path.Combine(dir, "siblings.jar"), ModArchive("META-INF/neoforge.mods.toml", """
            [[mods]]
            modId="owner"
            version="${file.jarVersion}"
            [[mods]]
            modId="sibling"
            version="3.1"
            [[dependencies.owner]]
            modId="extra"
            side="SERVER"
            [[dependencies.other]]
            modId="not_mine"
            [[dependencies.sibling]]
            modId="library"
            versionRange="[1.5]"
            [[dependencies.sibling]]
            modId="host1"
            type="discouraged"
            [[dependencies.sibling]]
            modId="host2"
            type="incompatible"
            versionRange="[2,)"
            """, ("META-INF/MANIFEST.MF", "Implementation-Version: 5.2\r\n"u8.ToArray())));
        await File.WriteAllBytesAsync(Path.Combine(dir, "user.jar"), ModArchive("META-INF/mods.toml", """
            [[mods]]
            modId="user"
            version="1"
            dependencies.user = [
                {modId="sibling", versionRange="[3,4)", mandatory=true},
                {modId="owner", versionRange="[5,6)", mandatory=true},
                {modId="liboptional", mandatory=false}
            ]
            """));
        var mods = await content.GetModsAsync(id);
        var host1 = mods.Single(m => m.Id == "host1");
        Assert.False(Assert.Single(host1.EmbeddedMods).IsSelected);
        Assert.True(Assert.Single(mods.Single(m => m.Id == "host2").EmbeddedMods).IsSelected);
        var owner = mods.Single(m => m.Id == "owner");
        Assert.Equal("5.2", owner.Version);
        Assert.Equal(ModDependencyStatus.Installed, Assert.Single(owner.Dependencies).Status);
        Assert.Equal(new ModConflict("sibling", "host1", false, host1.FilePath), Assert.Single(owner.Conflicts));
        var user = mods.Single(m => m.Id == "user");
        Assert.Equal(3, user.Dependencies.Length);
        Assert.All(user.Dependencies, r => Assert.False(r.IsProblem));
        Assert.False(user.HasConflict);
    }

    [Fact]
    public async Task ModDependencyLastProviderAndTransitiveCascadeIgnoreOptionalCyclesAndRedundantConflicts()
    {
        using var http = new HttpClient();
        var (content, id, dir) = await ModTestGame(http);
        void Add(string name, string fields)
        {
            var raw = "{\"id\":\"" + name + "\",\"version\":\"2.0\"," + fields + "}";
            File.WriteAllBytes(Path.Combine(dir, name + ".jar"), ModArchive("fabric.mod.json", raw));
        }
        Add("one", "\"provides\":[\"lib\"],\"breaks\":{\"two\":\">=2\"}");
        Add("two", "\"provides\":[\"lib\"],\"conflicts\":{\"one\":\"*\"}");
        Add("three", "\"depends\":{\"lib\":\"^2\",\"four\":\"*\"}");
        Add("four", "\"depends\":{\"three\":\"*\"}");
        Add("optional", "\"suggests\":{\"lib\":\"*\"},\"breaks\":{\"two\":\"<2\"}");
        var list = await content.GetModsAsync(id);
        var one = list.Single(m => m.Id == "one");
        var two = list.Single(m => m.Id == "two");
        Assert.True(Assert.Single(one.Conflicts).Hard);
        Assert.True(Assert.Single(two.Conflicts).Hard);
        Assert.Empty(list.Single(m => m.Id == "optional").Conflicts);
        Assert.Empty(ModDependencyIndex.Affected(list, [one]));
        Assert.Equal(["three", "four"], ModDependencyIndex.Affected(list, [one, two]).Select(m => m.Id).ToArray());
        await content.SetModEnabledAsync(id, one.FilePath, false);
        list = await content.GetModsAsync(id);
        Assert.All(list, m => Assert.Empty(m.Conflicts));
        Assert.Equal(2, ModDependencyIndex.Affected(list, [two]).Length);
    }

    [Fact]
    public async Task ModDependencyTreeHasBoundsHandlesCorruptionAndCanCancel()
    {
        using var http = new HttpClient();
        var (content, id, dir) = await ModTestGame(http);
        var child = ModArchive("fabric.mod.json", """{"id":"leaf"}""");
        for (var i = 0; i < 10; i++)
            child = ModArchive("fabric.mod.json", "{\"id\":\"m" + i + "\",\"jars\":[{\"file\":\"next.jar\"}]}",
                ("next.jar", child));
        var host = ModArchive("fabric.mod.json", """
            {"id":"host","jars":[{"file":"invalid.jar"}],"depends":{"invalid":"*"}}
            """, ("META-INF/MANIFEST.MF", "Embedded-Dependencies-Mod: embedded/\r\n lib.jar\r\n"u8.ToArray()),
            ("embedded/lib.jar", child), ("invalid.jar", [3, 5]));
        var path = Path.Combine(dir, "host.jar");
        await File.WriteAllBytesAsync(path, host);
        var mod = Assert.Single(await content.GetModsAsync(id));
        Assert.Equal(5, mod.EmbeddedMods.Max(m => m.Depth));
        Assert.Contains(mod.EmbeddedMods, m => m.Note?.Contains("超出") == true);
        Assert.Contains(mod.EmbeddedMods, m => m.FileName == "invalid.jar" && !m.IsSelected);
        Assert.Equal("invalid", Assert.Single(mod.MissingDependencies).Id);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => content.GetEmbeddedModsAsync(path, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => content.GetModsAsync(id, cts.Token));
        var limited = ModArchiveReader.Inspect(path, "host", "Fabric", new() { Remaining = 2 }, default);
        Assert.NotNull(limited.Error);
        Assert.Empty(limited.Children);
    }
}
