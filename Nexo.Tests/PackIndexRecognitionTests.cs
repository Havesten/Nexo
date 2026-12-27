using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nexo.Core.Configuration;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Download;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    private (IInstanceContentService, IInstanceService, DownloadCenterService) PackIndexEditor(HttpClient http)
    {
        var settings = new GlobalSettingsService();
        var instances = CreateTestInstanceService(settings, http);
        IInstanceContentService content = new InstanceContentService(instances, settings, http, prepareImportedRuntime:
            async (staged, _, _, ct) =>
            {
                var path = Path.Combine(staged.Directory, Path.GetFileName(staged.Directory));
                await File.WriteAllTextAsync(path + ".json", JsonSerializer.Serialize(new
                {
                    id = staged.Name, clientVersion = staged.GameVersion, type = "release", mainClass = "Main",
                    libraries = Array.Empty<object>(), releaseTime = "2024-01-23T00:00:00Z"
                }), ct);
                await File.WriteAllTextAsync(path + ".jar", "test", ct);
            });
        var downloads = new DownloadCenterService(http, settings, instances, content);
        return (content, instances, downloads);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public async Task PackIndexFindsOlderReleaseWithoutSendingLocalDataOrDownloadingArchives(bool mr, bool known, bool indexed)
    {
        var source = mr ? "Modrinth" : "CurseForge";
        var project = mr ? "mr123" : "450";
        var release = mr ? "first" : "352";
        const string title = "Example Pack";
        var data = ModArchive(mr ? "modrinth.index.json" : "manifest.json", mr
            ? """{"game":"minecraft","name":"Example Pack","versionId":"1.0","dependencies":{"minecraft":"1.20.1","fabric-loader":"0.16.0"}}"""
            : """{"name":"Example Pack","version":"1.0","manifestType":"minecraftModpack","manifestVersion":1,"minecraft":{"version":"1.20.1","modLoaders":[{"id":"fabric-0.16.0","primary":true}]},"files":[],"overrides":"overrides"}""",
            ("overrides/mods/one.jar", Encoding.UTF8.GetBytes("one")), ("overrides/mods/two.jar", Encoding.UTF8.GetBytes("two")));
        var archive = Path.Combine(_tempRoot, mr ? "import.mrpack" : "import.zip");
        File.WriteAllBytes(archive, data);
        var sha1 = Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();
        var lookups = 0;
        var searches = 0;
        using var http = new HttpClient(new GameTransport((req, _) =>
        {
            var uri = req.RequestUri!;
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.DoesNotContain("private-instance", uri.AbsoluteUri);
            Assert.DoesNotContain(sha1, uri.AbsoluteUri);
            Assert.DoesNotContain("one.jar", uri.AbsoluteUri);
            Assert.DoesNotContain("pack.zip", uri.AbsolutePath);
            Assert.DoesNotContain("pack.mrpack", uri.AbsolutePath);
            if (uri.AbsolutePath.EndsWith("/search", StringComparison.Ordinal))
            {
                Assert.False(known);
                if (indexed) Assert.Equal(mr, uri.Host == "api.modrinth.com");
                Assert.Contains(title, Uri.UnescapeDataString(uri.Query), StringComparison.OrdinalIgnoreCase);
                Assert.Contains("1.20.1", Uri.UnescapeDataString(uri.Query));
                Interlocked.Increment(ref searches);
                var body = uri.Host == "api.modrinth.com"
                    ? """{"hits":[{"project_id":"mr123","title":"Example Pack","slug":"example-pack"}]}"""
                    : """{"data":[{"name":"Example Pack","id":450,"slug":"example-pack"}]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
            }
            Interlocked.Increment(ref lookups);
            Assert.Contains(project, uri.Segments.Select(segment => segment.Trim('/')));
            string json;
            if (uri.AbsolutePath.EndsWith("/" + project))
                json = mr ? """{"project_type":"modpack","title":"Example Pack","id":"mr123"}"""
                    : """{"data":{"name":"Example Pack","classId":4471,"id":450}}""";
            else if (mr)
                json = JsonSerializer.Serialize(Enumerable.Range(0, 6).Select(i => new
                {
                    id = i == 5 ? release : "latest" + i, project_id = i == 0 ? "wrongOwner" : project, version_number = "v" + i,
                    game_versions = new[] { "1.20.1" }, loaders = new[] { "fabric" },
                    files = new[] { new { filename = "pack.mrpack", url = "https://cdn.modrinth.com/pack.mrpack",
                        size = data.Length, hashes = new { sha1 = i is 0 or 5 ? sha1 : new string('a', 40) } } }
                }));
            else
                json = JsonSerializer.Serialize(new { data = Enumerable.Range(0, 6).Select(i => new
                {
                    id = i == 5 ? 352 : 420 + i, modId = 450, displayName = "v" + i,
                    gameVersions = new[] { "1.20.1", "Fabric" }, fileName = "pack.zip", fileLength = data.Length,
                    downloadUrl = "https://edge.forgecdn.net/pack.zip",
                    hashes = new[] { new { algo = 1, value = i == 5 ? sha1 : new string('a', 40) } }
                }) });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }));
        var (content, instances, downloads) = PackIndexEditor(http);
        var game = await content.InstallModpackAsync(archive, "private-instance");
        var origin = Assert.IsType<PackOrigin>(await content.GetPackOriginAsync(game.Id, default));
        Assert.Equal(sha1, origin.ArchiveSha1?.ToLowerInvariant());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), origin.ArchiveSha256);
        Assert.Equal((long)data.Length, origin.ArchiveSize);
        Assert.False(origin.MatchesCatalogue(source, sha1, data.Length + 1));
        Assert.False(origin.MatchesCatalogue(mr ? "CurseForge" : "Modrinth", sha1, data.Length));
        var modified = Path.Combine(game.Directory, "mods", "two.jar");
        File.WriteAllText(modified, "edited");
        var projects = await PackRecognition.ProjectsAsync(downloads, known ? game.Name : origin.Name, game.GameVersion,
            default, known ? new(source, project, title) : null, indexed ? origin : null);
        Assert.Equal(known ? 0 : indexed ? 1 : 2, searches);
        Assert.Equal(known || indexed ? 1 : 2, projects.Length);
        var catalogue = new PackRecognition.ReleaseCache(downloads);
        var found = await PackRecognition.IdentifyAsync(content, downloads, game, projects, origin, null, default,
            releases: catalogue);
        Assert.NotNull(found);
        using var match = found.Changes;
        Assert.True(found.Exact);
        Assert.True(match.LinkOnly);
        Assert.Equal(.5, found.Ratio);
        Assert.Equal(release, found.Selected.File.Id);
        var same = new PackRecognition.Project(found.Project.Item with { Title = "Alternate title" });
        Assert.Same(found.Choices, await catalogue.GetAsync(same, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalogue.GetAsync(same, new(true)));
        Assert.Equal(known ? 2 : 1, lookups);
        Assert.Null((await instances.GetAsync(game.Id))!.Modpack);
        await Assert.ThrowsAsync<InvalidOperationException>(() => content.ApplyPackAsync(match, new HashSet<string>(), false, null, default));
        await content.ApplyPackAsync(match, new HashSet<string>(), true, null, default);
        Assert.Equal(project, (await instances.GetAsync(game.Id))!.Modpack?.Id);
        Assert.Equal(release, (await content.GetPackOriginAsync(game.Id, default))!.FileId);
        Assert.Equal("edited", File.ReadAllText(modified));
        Assert.Equal(known ? 2 : 1, lookups);
    }

    [Fact]
    public async Task PackLinksSelectAnOlderReleaseAndNeverSubstituteAnotherFile()
    {
        using var http = new HttpClient(new GameTransport((request, _) =>
        {
            Assert.DoesNotContain("private-tag", request.RequestUri!.AbsoluteUri);
            var data = request.RequestUri.AbsolutePath switch
            {
                "/v2/project/demo" => """{"project_type":"modpack","id":"mr","title":"Demo"}""",
                "/v2/project/mr/version" => """
                    [{"id":"latest","game_versions":["1.21.1"],"loaders":["fabric"],"files":[{"filename":"a.mrpack","url":"https://cdn.modrinth.com/a"}]},
                     {"id":"forge","game_versions":["1.20.1"],"loaders":["forge"],"files":[{"filename":"b.mrpack","url":"https://cdn.modrinth.com/b"}]},
                     {"id":"compatible","game_versions":["1.20.1"],"loaders":["fabric"],"files":[{"filename":"c.mrpack","url":"https://cdn.modrinth.com/c"}]},
                     {"id":"oldMR","version_number":"1.0+mc","game_versions":["1.20.1"],"loaders":["fabric"],"files":[{"filename":"d.mrpack","url":"https://cdn.modrinth.com/d"}]}]
                    """,
                var path when path.EndsWith("/mods/123") => """{"data":{"classId":4471,"id":123,"name":"Demo"}}""",
                var path when path.EndsWith("/mods/123/files") => """
                    {"data":[{"id":234,"modId":123,"gameVersions":["1.20.1","Fabric"],"fileName":"new.zip"},
                             {"id":135,"modId":123,"gameVersions":["1.20.1","Fabric"],"fileName":"old.zip"}]}
                    """,
                _ => throw new InvalidOperationException("Unexpected request " + request.RequestUri.AbsolutePath)
            };
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(data) });
        }));
        var (_, _, downloads) = PackIndexEditor(http);
        var game = new GameInstance(Guid.NewGuid(), "Demo", "1.20.1", _tempRoot, null, false, null, default, [new(LoaderType.Fabric, "0.16")]);
        var catalogue = new PackRecognition.ReleaseCache(downloads);
        const string mr = "https://modrinth.com/modpack/demo";
        const string cf = "https://www.curseforge.com/minecraft/modpacks/123";
        foreach (var (link, file) in new (string, string?)[] {
            (mr, "compatible"), (mr + "/version/1.0%2Bmc?private-tag=123", "oldMR"),
            (mr + "/version/oldMR", "oldMR"), (mr + "/version/oldmr", null),
            (cf, "234"), (cf + "/files/135#private-tag", "135"), (cf + "/download/135", "135"), (cf + "/files/951", null)
        })
        {
            var project = Assert.Single(await PackRecognition.ProjectsAsync(downloads, link, null, default));
            var releases = await catalogue.GetAsync(project, default);
            Assert.Equal(file, project.Preferred(releases, game)?.File.Id);
            if (project.RequestedRelease == null)
            {
                Assert.Null(project.Preferred(releases, game with { GameVersion = "1.8.9" }));
                Assert.Equal(releases, project.Candidates(releases, game));
            }
            else if (file == null) Assert.Empty(project.Candidates(releases, game));
            else Assert.Equal(file, Assert.Single(project.Candidates(releases, game)).File.Id);
        }
        Assert.Empty(await PackRecognition.ProjectsAsync(downloads, mr + "/version/a%2Fb", null, default));
        Assert.Empty(await PackRecognition.ProjectsAsync(downloads, mr + " " + cf, null, default));
    }

    [Fact]
    public async Task PackCatalogueDropsOnlyRelationDataAndResourceDetailsKeepIt()
    {
        using var http = new HttpClient(new GameTransport((request, _) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent(request.RequestUri!.Host == "api.modrinth.com"
                ? """
                    [{"id":"abc","project_id":"123","files":[{"filename":"pack.mrpack","url":"https://cdn.modrinth.com/pack.mrpack"}],
                      "dependencies":[{"project_id":"test","dependency_type":"required"},{"project_id":"addon","dependency_type":"embedded"}]}]
                    """
                : """
                    {"data":[{"id":345,"modId":123,"fileName":"pack.zip","downloadUrl":"https://edge.forgecdn.net/pack.zip",
                      "dependencies":[{"modId":234,"relationType":3},{"modId":456,"relationType":1}]}]}
                    """) })));
        var (_, _, downloads) = PackIndexEditor(http);
        var catalogue = new PackRecognition.ReleaseCache(downloads);
        foreach (string source in new[] { "Modrinth", "CurseForge" })
        {
            var project = new PackRecognition.Project(new("123", "Title", source, "", "", "modpack", 0, 0, null, null, []));
            var release = Assert.Single(await catalogue.GetAsync(project, default)).File;
            Assert.Empty(release.Dependencies);
            Assert.Empty(release.AdditionalRelations);
            var details = Assert.Single(await downloads.GetFilesAsync(project.Item));
            Assert.Single(details.Dependencies);
            Assert.Single(details.AdditionalRelations);
            Assert.Equal(details.Id, release.Id);
            Assert.Equal(details.DownloadUrl, release.DownloadUrl);
        }
    }

    [Fact]
    public async Task PackRecognitionStopsSlowNamesakeAfterLocalVerification()
    {
        var data = ModArchive("modrinth.index.json",
            """{"game":"minecraft","name":"Project","versionId":"1.0","dependencies":{"minecraft":"1.20.1","fabric-loader":"0.16.0"}}""",
            ("overrides/mods/test.jar", Encoding.UTF8.GetBytes("test")));
        var path = Path.Combine(_tempRoot, "project.mrpack");
        File.WriteAllBytes(path, data);
        var sha1 = Convert.ToHexString(SHA1.HashData(data));
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new GameTransport(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/slow/"))
            {
                using var registration = ct.Register(() => stopped.TrySetResult());
                await Task.Delay(Timeout.Infinite, ct);
            }
            Assert.EndsWith("/project/exact/version", request.RequestUri.AbsolutePath);
            return new HttpResponseMessage { Content = new StringContent($$$"""
                [{"id":"correct","project_id":"exact","game_versions":["1.20.1"],"loaders":["fabric"],
                  "files":[{"filename":"test.mrpack","size":{{{data.Length}}},"url":"https://cdn.modrinth.com/test.mrpack",
                            "hashes":{"sha1":"{{{sha1}}}"}}]}]
                """) };
        }));
        var (content, _, downloads) = PackIndexEditor(http);
        var game = await content.InstallModpackAsync(path);
        var origin = await content.GetPackOriginAsync(game.Id, default);
        var slow = new PackRecognition.Project(new("slow", "Project", "Modrinth", "", "", "modpack", 0, 0, null, null, []));
        var exact = new PackRecognition.Project(slow.Item with { Id = "exact" });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var found = await PackRecognition.IdentifyAsync(content, downloads, game, [slow, exact], origin, null, timeout.Token);
        Assert.NotNull(found);
        using var match = found.Changes;
        Assert.True(found.Exact);
        Assert.Same(exact, found.Project);
        Assert.True(match.LinkOnly);
        Assert.True(stopped.Task.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PackSearchKeepsWorkingSiteAndRetriesFailedCatalogue(bool mr)
    {
        int requests = 0;
        using var http = new HttpClient(new GameTransport((request, _) =>
        {
            var uri = request.RequestUri!;
            var fromMr = uri.Host == "api.modrinth.com";
            if (fromMr != mr) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (uri.AbsolutePath.EndsWith("/search"))
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent(mr
                    ? """{"hits":[{"project_id":"123","title":"Test","slug":"test"}]}"""
                    : """{"data":[{"name":"Test","id":123,"slug":"test"}]}""") });
            if (++requests == 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(mr
                ? """[{"id":"abc","project_id":"123","files":[{"filename":"pack.mrpack","url":"https://cdn.modrinth.com/pack.mrpack"}]}]"""
                : """{"data":[{"id":345,"modId":123,"fileName":"pack.zip","downloadUrl":"https://edge.forgecdn.net/pack.zip"}]}""") });
        }));
        var (_, _, downloads) = PackIndexEditor(http);
        var project = Assert.Single(await PackRecognition.ProjectsAsync(downloads, "Test", "1.20.1", default));
        Assert.Equal(mr ? "Modrinth" : "CurseForge", project.Item.Source);
        var catalogue = new PackRecognition.ReleaseCache(downloads);
        await Assert.ThrowsAsync<HttpRequestException>(() => catalogue.GetAsync(project, default));
        var choices = await catalogue.GetAsync(project, default);
        Assert.Single(choices);
        Assert.Same(choices, await catalogue.GetAsync(project, default));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task LargeIndexedPackKeepsDisabledFilesAndNeverProposesACrossSiteRepack()
    {
        using var http = new HttpClient(new GameTransport((_, _) => throw new InvalidOperationException("No downloads expected")));
        var (content, instances, downloads) = PackIndexEditor(http);
        var extras = Enumerable.Range(0, 320).Select(i => ($"overrides/mods/sample-{i}.jar", BitConverter.GetBytes(i))).ToArray();
        var archive = Path.Combine(_tempRoot, "large.mrpack");
        File.WriteAllBytes(archive, ModArchive("modrinth.index.json",
            """{"game":"minecraft","name":"Sample","versionId":"1.0","dependencies":{"minecraft":"1.20.1","fabric-loader":"0.16.0"}}""", extras));
        var game = await content.InstallModpackAsync(archive);
        var origin = Assert.IsType<PackOrigin>(await content.GetPackOriginAsync(game.Id, default));
        var other = new PackRecognition.Project(new("12345", "Sample", "CurseForge", "", "", "modpack", 0, 0, null, null, []));
        Assert.Null(await PackRecognition.IdentifyAsync(content, downloads, game, [other], origin, null, default));
        var disabled = Path.Combine(game.Directory, "mods", "sample-10.jar");
        File.Move(disabled, disabled + ".disabled");
        var legacy = Path.Combine(game.Directory, "mods", "sample-11.jar");
        File.Move(legacy, legacy + ".old");
        File.WriteAllText(Path.Combine(game.Directory, "mods", "sample-100.jar"), "edited");
        var session = new PackReadSession(game.Id);
        var item = other.Item with { Source = "Modrinth", Id = "abc", Sha1 = origin.ArchiveSha1, SizeBytes = origin.ArchiveSize!.Value,
            SelectedFileId = "release" };
        using var changes = await content.MatchPackIndexAsync(game.Id, origin, item, session, null, default);
        Assert.NotNull(changes);
        Assert.True(changes.LinkOnly);
        Assert.Equal(319, changes.Matched);
        Assert.Equal(320, session.Files.Count);
        await content.ApplyPackAsync(changes, new HashSet<string>(), true, null, default);
        Assert.True(File.Exists(disabled + ".disabled"));
        Assert.True(File.Exists(legacy + ".old"));
        Assert.False(File.Exists(legacy));
        Assert.Equal("edited", File.ReadAllText(Path.Combine(game.Directory, "mods", "sample-100.jar")));
        Assert.Equal("abc", (await instances.GetAsync(game.Id))!.Modpack?.Id);
    }
}
