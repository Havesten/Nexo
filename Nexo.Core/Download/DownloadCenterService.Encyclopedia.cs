using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Core.Download;

public sealed partial class DownloadCenterService
{
    private sealed record WikiLink(RelatedProject Project, bool Reverse, string? Scope);
    private sealed record WikiLinks(ImmutableArray<WikiLink> Items, bool Partial = false);
    private static readonly WikiLinks EmptyWiki = new([]);
    private readonly ConcurrentDictionary<(string, bool), (long Expiry, WikiLinks Result)> _wikiLinks = new();

    private async Task<WikiLinks> ReadWikiLinksAsync(ResourceSearchItem project, bool chinese, CancellationToken ct)
    {
        var address = ValidWikiUrl(project.WikiUrl);
        var slug = project.TranslationKey;
        if (address == null && (string.IsNullOrEmpty(slug) || !ResourceProjectLink.ValidIdentifier(slug))) return EmptyWiki;
        var key = (address ?? project.Source + ":" + slug, chinese);
        if (_wikiLinks.TryGetValue(key, out var saved) && Environment.TickCount64 < saved.Expiry) return saved.Result;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        try
        {
            string? id = address?.Split('/')[^1][..^5];
            if (id == null)
            {
                var provider = project.Source == "Modrinth" ? "modrinth" : "curseforge";
                using var lookup = await ReadAsync("/lookup?" + provider + "=" + Uri.EscapeDataString(slug!)).ConfigureAwait(false);
                var matches = Array(lookup.RootElement, "items").SelectMany(item => Array(item, "matches"))
                    .Where(m => Field(m, "type") is null or "mod").Select(m => Field(m, "id")).Where(ValidNumber).Distinct().Take(2).ToArray();
                if (matches.Length != 1) return Remember(EmptyWiki);
                id = matches[0];
            }
            if (!ValidNumber(id)) return EmptyWiki;
            using var doc = await ReadAsync("/mods/" + id + "/relations").ConfigureAwait(false);
            var results = ImmutableArray.CreateBuilder<WikiLink>();
            var seen = new HashSet<string> { id! };
            foreach (var item in Array(doc.RootElement, "items"))
            {
                token.ThrowIfCancellationRequested();
                var type = Field(item, "type");
                if (type is not ("integrates" or "required_by") || !item.TryGetProperty("mod", out var mod) ||
                    Field(mod, "type") is not (null or "mod") || Field(mod, "id") is not { } target ||
                    !ValidNumber(target) || !seen.Add(target)) continue;
                if (results.Count == 256) return Remember(new(results.ToImmutable(), true));
                var zh = Field(mod, "zh")?.Trim();
                var en = Field(mod, "en")?.Trim();
                var name = chinese && !string.IsNullOrWhiteSpace(zh) ?
                    (string.IsNullOrWhiteSpace(en) || zh == en ? zh : $"{zh} ({en})") :
                    !string.IsNullOrWhiteSpace(en) ? en : zh;
                if (string.IsNullOrWhiteSpace(name) || name.Length > 500) name = "#" + target;
                var url = "https://www.mcmod.cn/class/" + target + ".html";
                var scope = Field(item, "scope");
                if (scope?.Length > 240) scope = scope[..240];
                results.Add(new(new("mcmod:" + target, name, "MC 百科", target, Description: scope, Wiki: url),
                    type == "required_by", scope));
            }
            return Remember(new(results.ToImmutable()));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && RelationReadError(ex)) { return new([], true); }

        WikiLinks Remember(WikiLinks result)
        {
            if (_wikiLinks.Count >= 16) _wikiLinks.Clear();
            _wikiLinks[key] = (Environment.TickCount64 + 180000, result);
            return result;
        }

        static bool ValidNumber(string? value) => value is { Length: > 0 and <= 12 } && value.All(char.IsAsciiDigit) && value[0] != '0';
        static IEnumerable<JsonElement> Array(JsonElement node, string key) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var values) && values.ValueKind == JsonValueKind.Array
                ? values.EnumerateArray() : [];

        async Task<JsonDocument> ReadAsync(string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://mcmod-api.cubk.cn/v1" + path);
            request.Headers.UserAgent.ParseAdd(LauncherRelease.UserAgent);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, token).ConfigureAwait(false);
            return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        }
    }
}
