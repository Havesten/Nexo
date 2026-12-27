using System.Collections.Immutable;
using System.Text.Json;

namespace Nexo.Core.Contracts.Downloads;

internal sealed record ProjectPicture(string Name, string? Description, Uri Original, Uri Preview)
{
    internal static bool IsAllowed(Uri url) => url is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 }
        && url.AbsoluteUri.Length < 4096 && url.Fragment.Length == 0 &&
        (url.Host == "cdn.modrinth.com" && url.AbsolutePath.StartsWith("/data/", StringComparison.Ordinal) ||
         url.Host is "media.forgecdn.net" or "mediafilez.forgecdn.net" or "edge.forgecdn.net" &&
            (url.AbsolutePath.StartsWith("/attachments/", StringComparison.Ordinal) ||
             url.AbsolutePath.StartsWith("/avatars/", StringComparison.Ordinal)));

    internal static ImmutableArray<ProjectPicture> Parse(JsonElement project, bool modrinth, string fallback)
    {
        if (project.ValueKind != JsonValueKind.Object || !project.TryGetProperty(modrinth ? "gallery" : "screenshots", out var images) ||
            images.ValueKind != JsonValueKind.Array) return [];
        var results = new List<(ProjectPicture Item, bool Featured, int Position)>();
        foreach (var image in images.EnumerateArray().Take(256))
        {
            if (image.ValueKind != JsonValueKind.Object) continue;
            string? Text(string key) => image.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String
                ? item.GetString()?.Trim() : null;
            Uri? Address(string key) => Text(key) is { Length: > 0 and < 4096 } source &&
                Uri.TryCreate(source, UriKind.Absolute, out var url) && IsAllowed(url) &&
                (url.Host == "cdn.modrinth.com") == modrinth ? url : null;
            var small = Address(modrinth ? "url" : "thumbnailUrl");
            var large = Address(modrinth ? "raw_url" : "url") ?? small;
            if (large == null) continue;
            var title = Text("title") is { Length: > 0 and <= 256 } label ? label : fallback;
            var description = Text("description") is { Length: > 0 and <= 2048 } info ? info : null;
            var featured = modrinth && image.TryGetProperty("featured", out var main) && main.ValueKind == JsonValueKind.True;
            var order = modrinth && image.TryGetProperty("ordering", out var position) &&
                position.ValueKind == JsonValueKind.Number && position.TryGetInt32(out var value) ? value : 0;
            results.Add((new(title, description, large, small ?? large), featured, order));
        }
        return [.. results.OrderByDescending(row => row.Featured).ThenBy(row => row.Position)
            .Select(row => row.Item).DistinctBy(row => row.Original).Take(100)];
    }
}
