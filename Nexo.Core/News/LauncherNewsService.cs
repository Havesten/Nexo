using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nexo.Core.Contracts.News;

namespace Nexo.Core.News;

public sealed class LauncherNewsService(HttpClient http) : ILauncherNewsService
{
    private const string SearchUrl = "https://net-secondary.web.minecraft-services.net/api/v1.0/zh-cn/search";
    private const int PageSize = 24;
    private static readonly string[] ArticleHosts = ["minecraft.net", "minecraft-services.net", "microsoft.com"];

    public async Task<ImmutableArray<LauncherNewsItem>> GetLatestAsync(int page = 1, CancellationToken ct = default)
    {
        if (page < 1) throw new ArgumentOutOfRangeException(nameof(page));
        var url = $"{SearchUrl}?pageSize={PageSize}&sortType=Recent&category=News&newsOnly=true&page={page}";
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var payload = await JsonSerializer.DeserializeAsync<NewsApiResponse>(stream, cancellationToken: ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Minecraft 新闻接口返回了空响应。");

        var results = payload.Result?.Results ?? [];
        return results
            .Where(item => !string.IsNullOrWhiteSpace(item.Title))
            .Select(item => new LauncherNewsItem(
                WebUtility.HtmlDecode(item.Title ?? string.Empty) ?? string.Empty,
                item.Url ?? string.Empty,
                WebUtility.HtmlDecode(item.Description ?? string.Empty),
                item.Author,
                item.Image,
                item.ImageAltText,
                ReadPublishedAt(item.Time),
                item.Type,
                item.Locale))
            .ToImmutableArray();
    }

    public bool IsSafeArticleUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http")
            || !string.IsNullOrEmpty(uri.UserInfo))
            return false;

        return ArticleHosts.Any(host => uri.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith($".{host}", StringComparison.OrdinalIgnoreCase));
    }

    private static DateTimeOffset? ReadPublishedAt(long unixSeconds)
    {
        if (unixSeconds <= 0) return null;
        try { return DateTimeOffset.FromUnixTimeSeconds(unixSeconds); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private sealed class NewsApiResponse
    {
        [JsonPropertyName("result")]
        public NewsApiResult? Result { get; init; }
    }

    private sealed class NewsApiResult
    {
        [JsonPropertyName("results")]
        public List<NewsApiItem>? Results { get; init; }
    }

    private sealed class NewsApiItem
    {
        [JsonPropertyName("title")]
        public string? Title { get; init; }

        [JsonPropertyName("url")]
        public string? Url { get; init; }

        [JsonPropertyName("description")]
        public string? Description { get; init; }

        [JsonPropertyName("author")]
        public string? Author { get; init; }

        [JsonPropertyName("image")]
        public string? Image { get; init; }

        [JsonPropertyName("imageAltText")]
        public string? ImageAltText { get; init; }

        [JsonPropertyName("time")]
        public long Time { get; init; }

        [JsonPropertyName("type")]
        public string? Type { get; init; }

        [JsonPropertyName("locale")]
        public string? Locale { get; init; }
    }
}
