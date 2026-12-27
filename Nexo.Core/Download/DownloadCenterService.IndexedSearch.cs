using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Core.Download;

public sealed partial class DownloadCenterService
{
    private sealed record IndexResults(ImmutableArray<ResourceSearchItem> Rows, bool Partial, DateTimeOffset Created);
    private readonly ConcurrentDictionary<(string Text, string? Game, string? Loader, bool Chinese), IndexResults> _index = new();

    // The combined index understands free text, a game version and one loader. All more specific
    // searches, individual project links and actual downloads go directly to the chosen providers.
    internal static bool SupportsIndex(ResourceSearchQuery query) =>
        query.Category is not (ResourceCategory.GameCore or ResourceCategory.World) && string.IsNullOrEmpty(query.ShaderLoader) &&
        query.SourceFilter == DownloadSourceFilter.All && string.IsNullOrEmpty(query.Tag) &&
        query.SortOrder is ResourceSortOrder.Default or ResourceSortOrder.Relevance &&
        query.Keyword.Trim().Length is > 0 and <= 256 && !query.Keyword.Any(char.IsControl) &&
        !query.Keyword.Contains("://") && ResourceProjectLink.ParseSingle(query.Keyword) is null;

    Task<ResourceSearchPage> IDownloadCenterService.SearchIndexedAsync(ResourceSearchQuery query, bool refresh,
        IProgress<SearchStage>? progress, CancellationToken ct) => SearchIndexedAsync(query, refresh, progress, ct);

    internal Task<ResourceSearchPage> SearchIndexedAsync(ResourceSearchQuery query, bool refresh,
        IProgress<SearchStage>? progress, CancellationToken ct)
        => WithAliasesAsync(query, refresh, (q, r) => SearchRawIndexAsync(q, r, progress, ct), ct);

    private async Task<ResourceSearchPage> SearchRawIndexAsync(ResourceSearchQuery query, bool refresh,
        IProgress<SearchStage>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!SupportsIndex(query)) return await SearchRawAsync(query, refresh, ct).ConfigureAwait(false);
        var chinese = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download.PreferChineseModNames;
        var key = (query.Keyword.Trim(), query.MinecraftVersion, query.Loader?.ToLowerInvariant(), chinese);
        if (refresh || !_index.TryGetValue(key, out var saved) || DateTimeOffset.UtcNow - saved.Created > TimeSpan.FromMinutes(3))
        {
            _index.TryRemove(key, out _);
            saved = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(query.Category == ResourceCategory.Aggregate ? 35 : 8));
            try
            {
                var body = new Dictionary<string, string> { ["q"] = key.Item1 };
                if (!string.IsNullOrEmpty(key.Item2)) body["gameVersion"] = key.Item2;
                if (!string.IsNullOrEmpty(key.Item3)) body["loader"] = key.Item3;
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://b-api.cubk.cn/api/v1/search")
                    { Content = JsonContent.Create(body) };
                request.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
                request.Headers.Accept.ParseAdd("text/event-stream");
                using var reply = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (reply.IsSuccessStatusCode)
                {
                    await using var stream = await reply.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    saved = await ReadIndexAsync(stream, chinese, progress, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException
                or OperationCanceledException or InvalidOperationException or InvalidDataException or DecoderFallbackException) { }
            ct.ThrowIfCancellationRequested();
            if (saved == null || saved.Rows.IsEmpty)
            {
                progress?.Report(new("direct"));
                var direct = await SearchRawAsync(query, refresh, ct).ConfigureAwait(false);
                // Keep later pages on the same provider even if the index recovers mid-search.
                saved = new([], false, DateTimeOffset.UtcNow);
                SaveIndex();
                return direct;
            }
            SaveIndex();
        }
        // The index mixes categories. Filter before slicing so switching tabs can reuse
        // the same response without losing matches or displaying unrelated projects.
        var rows = saved.Rows;
        if (query.Category != ResourceCategory.Aggregate)
        {
            var kind = query.Category.ToString();
            rows = rows.Where(item => kind.Equals(item.Loader, StringComparison.OrdinalIgnoreCase))
                .Select(item => item with { AggregateCategory = null }).ToImmutableArray();
        }
        if (rows.IsEmpty) return await SearchRawAsync(query, refresh, ct).ConfigureAwait(false);
        var limit = Math.Clamp(query.Limit, 1, 40);
        var offset = (int)Math.Min(rows.Length, (long)(Math.Max(1, query.Page) - 1) * limit);
        var end = Math.Min(offset + limit, rows.Length);
        return new(rows[offset..end], end < rows.Length, saved.Partial ? "部分平台未响应。" : null);

        void SaveIndex()
        {
            if (_index.Count >= 10) _index.TryRemove(_index.MinBy(e => e.Value.Created).Key, out _);
            _index[key] = saved!;
        }
    }

    // Only completed events count. Bound unfinished lines and the entire stream even for chunked replies.
    private static async Task<IndexResults?> ReadIndexAsync(Stream input, bool chinese, IProgress<SearchStage>? progress, CancellationToken ct)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false, true), true, 8192, leaveOpen:true);
        var buffer = new char[8192];
        var line = new StringBuilder();
        var data = new StringBuilder();
        var kind = "";
        var processed = 0;
        var steps = 0;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (line.Length > 0) ReadLine();
                return Dispatch();
            }
            if ((processed += read) > 4 * 1024 * 1024) return null;
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] != '\n')
                {
                    if (line.Length >= 2 * 1024 * 1024) return null;
                    line.Append(buffer[i]);
                    continue;
                }
                if (!ReadLine()) continue;
                var result = Dispatch();
                if (result != null || kind == "error") return result;
                data.Clear();
                kind = "";
            }
        }

        bool ReadLine()
        {
            var text = line.ToString().TrimEnd('\r');
            line.Clear();
            if (text.Length == 0) return true;
            if (text.StartsWith("event:", StringComparison.Ordinal)) kind = text[6..].Trim();
            else if (text.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(text.AsSpan(5).TrimStart());
            }
            return false;
        }

        IndexResults? Dispatch()
        {
            ct.ThrowIfCancellationRequested();
            if (data.Length == 0 || kind is not ("result" or "search" or "found")) return null;
            using var json = JsonDocument.Parse(data.ToString());
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (kind != "result")
            {
                if (++steps <= 32 && Field(root, "target") is "mcmod" or "modrinth+curseforge" or "modrinth" or "curseforge")
                    progress?.Report(new(Field(root, "target")!, kind == "found" && int.TryParse(Field(root, "count"), out var count)
                        && count >= 0 ? count : null));
                return null;
            }
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return null;
            var rows = ImmutableArray.CreateBuilder<ResourceSearchItem>();
            var seen = new HashSet<(string, string)>();
            foreach (var item in items.EnumerateArray().Take(500))
            {
                ct.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("sources", out var sources) ||
                    sources.ValueKind != JsonValueKind.Array || Field(item, "title") is not { Length: > 0 and < 1024 } title) continue;
                var type = Field(item, "type")?.ToLowerInvariant() switch
                {
                    "resource_pack" or "resource-pack" => "resourcepack",
                    "data_pack" or "data-pack" => "datapack", "shaderpack" => "shader", var value => value ?? ""
                };
                if (CategoryLabel(type) is not { } category) continue;
                var versions = Values(item, "gameVersions").Take(500).ToArray();
                var tags = Values(item, "loaders").Where(l => l.Length < 32).Take(20).ToImmutableArray();
                var zh = chinese ? Field(item, "zh") : null;
                var label = !string.IsNullOrWhiteSpace(zh) && zh != title ? $"{zh} ({title})" : null;
                ResourceSearchItem? primary = null;
                foreach (var link in sources.EnumerateArray().Take(8))
                {
                    var site = Field(link, "source") switch { "modrinth" => "Modrinth", "curseforge" => "CurseForge", _ => null };
                    if (site == null || site == primary?.Source || Field(link, "id") is not { } id || !ResourceProjectLink.ValidIdentifier(id)
                        || site == "CurseForge" && (!int.TryParse(id, out var number) || number <= 0) || !seen.Add((site, id))) continue;
                    var slug = Field(link, "slug") is { } value && ResourceProjectLink.ValidIdentifier(value) ? value : null;
                    long.TryParse(Field(link, "downloads"), out var downloads);
                    var row = new ResourceSearchItem(id, title, site, Field(item, "summary") ?? "", versions.FirstOrDefault() ?? "",
                        type, Math.Max(0, downloads), null, Field(item, "iconUrl") ?? Field(link, "iconUrl"), null, tags,
                        TranslatedTitle: label ?? (chinese ? GetModTranslation(slug) : null), TranslationKey: slug)
                    {
                        AggregateCategory = category, WikiUrl = ValidWikiUrl(Field(item, "mcmodUrl")),
                        Compatibility = FormatCompatibility(versions, tags)
                    };
                    if (primary == null) primary = row;
                    else { primary = primary with { OtherSource = row, IconUrl = primary.IconUrl ?? row.IconUrl }; break; }
                }
                if (primary != null) rows.Add(primary);
            }
            return new(rows.ToImmutable(), root.TryGetProperty("partial", out var partial) && partial.ValueKind == JsonValueKind.True,
                DateTimeOffset.UtcNow);
        }
    }

    internal static string? ValidWikiUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.Host is "www.mcmod.cn" or "mcmod.cn" && uri.UserInfo.Length == 0 && uri.AbsolutePath.StartsWith("/class/", StringComparison.Ordinal) &&
        uri.AbsolutePath.EndsWith(".html", StringComparison.Ordinal) && uri.AbsolutePath.Length is > 12 and < 25 &&
        uri.AbsolutePath[7..^5].All(char.IsAsciiDigit) ? "https://www.mcmod.cn" + uri.AbsolutePath : null;
}
