using System.Collections.Immutable;
using System.Text.Json;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Core.Download;

public sealed partial class DownloadCenterService
{
    public async Task<ResourceSearchItem?> GetProjectAsync(ResourceProjectLink project, CancellationToken ct = default)
    {
        if (!ResourceProjectLink.ValidIdentifier(project.IdOrSlug)) return null;
        var mr = project.Source == "Modrinth";
        if (!mr && project.Source != "CurseForge") return null;
        var id = Uri.EscapeDataString(project.IdOrSlug);
        var bySlug = !mr && !int.TryParse(id, out _);
        var url = mr ? $"https://api.modrinth.com/v2/project/{id}"
            : bySlug ? $"https://mod.mcimirror.top/curseforge/v1/mods/search?gameId=432&slug={id}&classId={ResourceProjectLink.CurseClassId(project.Type)}"
            : $"https://mod.mcimirror.top/curseforge/v1/mods/{id}";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
        using var response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(12 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(input, cancellationToken: timeout.Token).ConfigureAwait(false);
        var data = doc.RootElement;
        if (!mr && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("data", out var inner)) data = inner;
        if (bySlug && data.ValueKind == JsonValueKind.Array)
            data = data.EnumerateArray().FirstOrDefault(x => string.Equals(Field(x, "slug"), project.IdOrSlug, StringComparison.OrdinalIgnoreCase)
                && (Field(x, "classId") is not { } classId || classId == ResourceProjectLink.CurseClassId(project.Type).ToString()));
        var chinese = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download.PreferChineseModNames;
        var result = ParseProject(data, project, chinese);
        return result is null ? null : result with { Gallery = ProjectPicture.Parse(data, mr, result.DisplayTitle) };
    }

    private static ResourceSearchItem? ParseProject(JsonElement data, ResourceProjectLink project, bool chinese)
    {
        var mr = project.Source == "Modrinth";
        if (data.ValueKind != JsonValueKind.Object || Field(data, "id") is not { Length: > 0 } projectId) return null;
        var type = mr ? Field(data, "project_type") ?? project.Type : Field(data, "classId") switch
        {
            "6" => "mod", "4471" => "modpack", "12" => "resourcepack", "6552" => "shader",
            "6945" => "datapack", "17" => "world", _ => project.Type
        };
        var loaders = Values(data, "loaders");
        var categories = Values(data, "categories");
        if (mr && type == "mod" && (project.Type == "datapack" || project.Type == "project" && loaders.SequenceEqual(["datapack"]))
            && (categories.Contains("datapack") || loaders.Contains("datapack"))) type = "datapack";
        if (type is not ("mod" or "modpack" or "shader" or "world" or "datapack" or "resourcepack")) return null;
        var name = Field(data, mr ? "title" : "name") ?? projectId;
        var summary = Field(data, mr ? "description" : "summary") ?? "";
        var slug = Field(data, "slug");
        var icon = mr ? Field(data, "icon_url") : data.TryGetProperty("logo", out var logo) ? Field(logo, "thumbnailUrl") ?? Field(logo, "url") : null;
        var author = Field(data, "author");
        if (!mr && data.TryGetProperty("authors", out var authors) && authors.ValueKind == JsonValueKind.Array)
            author = string.Join("、", authors.EnumerateArray().Select(x => Field(x, "name")).Where(x => !string.IsNullOrWhiteSpace(x)));
        _ = long.TryParse(Field(data, mr ? "downloads" : "downloadCount"), out var count);
        var version = Values(data, "game_versions").LastOrDefault() ?? "";
        return new ResourceSearchItem(projectId, name, project.Source, summary, version, type, count, null, icon, null,
            [.. loaders.Concat(categories).Distinct(StringComparer.OrdinalIgnoreCase)], TranslatedTitle: chinese ? GetModTranslation(slug) : null,
            TranslationKey: slug, Author: author)
        {
            ClientSide = Field(data, "client_side"), ServerSide = Field(data, "server_side"),
            SearchVersions = VersionGroups(Values(data, "game_versions"))
        };
    }

    private static string? Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : null;

    private static IEnumerable<string> Values(JsonElement element, string name) =>
        element.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)
            : [];

    public async Task<ImmutableArray<ResourceSearchItem>> ResolveProjectsAsync(IEnumerable<ResourceProjectLink> projects, CancellationToken ct = default)
    {
        var chinese = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download.PreferChineseModNames;
        return await ResolveProjectsAsync(_http, projects, chinese, ct).ConfigureAwait(false);
    }

    internal static async Task<ImmutableArray<ResourceSearchItem>> ResolveProjectsAsync(HttpClient http,
        IEnumerable<ResourceProjectLink> projects, bool chinese, CancellationToken ct)
    {
        var requested = projects.Where(p => p.Source is "Modrinth" or "CurseForge" && ResourceProjectLink.ValidIdentifier(p.IdOrSlug))
            .DistinctBy(p => (p.Source, p.IdOrSlug)).ToArray();
        var result = new Dictionary<(string Source, string Id), ResourceSearchItem>();
        foreach (var group in requested.GroupBy(p => p.Source))
        {
            var mr = group.Key == "Modrinth";
            foreach (var chunk in group.Chunk(50))
            {
                ct.ThrowIfCancellationRequested();
                var byId = chunk.ToDictionary(p => p.IdOrSlug);
                var url = mr ? "https://api.modrinth.com/v2/projects?ids=" + Uri.EscapeDataString(JsonSerializer.Serialize(byId.Keys))
                    : "https://mod.mcimirror.top/curseforge/v1/mods";
                using var req = new HttpRequestMessage(mr ? HttpMethod.Get : HttpMethod.Post, url);
                req.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
                if (!mr)
                {
                    var modIds = byId.Keys.Select(id => int.TryParse(id, out var number) ? number : 0).Where(id => id > 0).ToArray();
                    if (modIds.Length == 0) continue;
                    req.Content = new StringContent(JsonSerializer.Serialize(new { modIds }), System.Text.Encoding.UTF8, "application/json");
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(18));
                try
                {
                    using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) continue;
                    await response.Content.LoadIntoBufferAsync(12 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
                    await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(input, cancellationToken: timeout.Token).ConfigureAwait(false);
                    var data = doc.RootElement;
                    if (!mr && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("data", out var inner)) data = inner;
                    if (data.ValueKind != JsonValueKind.Array) continue;
                    foreach (var element in data.EnumerateArray())
                        if (Field(element, "id") is { } id && byId.TryGetValue(id, out var link)
                            && ParseProject(element, link, chinese) is { } project)
                            result[(group.Key, id)] = project;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or OperationCanceledException
                    or HttpRequestException or JsonException or InvalidOperationException) { }
            }
        }
        ct.ThrowIfCancellationRequested();
        return [.. requested.Select(p => result.GetValueOrDefault((p.Source, p.IdOrSlug))).OfType<ResourceSearchItem>()];
    }
}
