using System.Collections.Immutable;

namespace Nexo.Core.Contracts.News;

public sealed record LauncherNewsItem(
    string Title,
    string Url,
    string Description,
    string? Author,
    string? ImageUrl,
    string? ImageAltText,
    DateTimeOffset? PublishedAt,
    string? Type,
    string? Locale);

public interface ILauncherNewsService
{
    Task<ImmutableArray<LauncherNewsItem>> GetLatestAsync(int page = 1, CancellationToken ct = default);
    bool IsSafeArticleUrl(string? url);
}
