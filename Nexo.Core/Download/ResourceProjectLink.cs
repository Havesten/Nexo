namespace Nexo.Core.Download;

public sealed record ResourceProjectLink(string Source, string Type, string IdOrSlug)
{
    public static ResourceProjectLink? ParseSingle(string? text, bool firstMatch = false)
        => ParseSingle(text, out _, firstMatch);

    internal static ResourceProjectLink? ParseSingle(string? text, out string? release, bool firstMatch = false)
    {
        release = null;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 8192) return null;
        ResourceProjectLink? result = null;
        foreach (var token in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (ParseToken(token, out var requested) is not { } project) continue;
            if (result is not null) { release = null; return null; }
            release = requested;
            if (firstMatch) return project;
            result = project;
        }
        return result;
    }

    private static ResourceProjectLink? ParseToken(string token, out string? release)
    {
        release = null;
        if (!token.Contains("modrinth.com/", StringComparison.OrdinalIgnoreCase)
            && !token.Contains("curseforge.com/", StringComparison.OrdinalIgnoreCase)) return null;
        if (!Uri.TryCreate(token, UriKind.Absolute, out var uri)
            && !Uri.TryCreate("https://" + token, UriKind.Absolute, out uri)) return null;
        if (uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || !uri.IsDefaultPort) return null;
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool On(string domain) => uri.Host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
        if (On("modrinth.com") && parts.Length >= 2 && ValidIdentifier(parts[1]))
        {
            var type = parts[0].ToLowerInvariant();
            if (type is "modpack" or "project" && parts.Length == 4 && parts[2] == "version")
            {
                var value = Uri.UnescapeDataString(parts[3]);
                if (value.Length is < 1 or > 180 || value.Any(c => char.IsControl(c) || c is '/' or '\\')) return null;
                release = value;
            }
            if (type is "mod" or "modpack" or "shader" or "resourcepack" or "datapack" or "project")
                return new("Modrinth", type, parts[1]);
        }
        if (On("curseforge.com") && parts.Length >= 3 && parts[0].Equals("minecraft", StringComparison.OrdinalIgnoreCase)
            && ValidIdentifier(parts[2]))
        {
            var type = parts[1].ToLowerInvariant() switch
            {
                "mc-mods" => "mod", "modpacks" => "modpack", "texture-packs" => "resourcepack",
                "data-packs" => "datapack", "shaders" => "shader", "worlds" => "world", _ => null
            };
            if (type == "modpack" && parts.Length == 5 && parts[3] is "files" or "download" &&
                parts[4].Length <= 20 && parts[4].All(char.IsAsciiDigit)) release = parts[4];
            if (type is not null) return new("CurseForge", type, parts[2]);
        }
        return null;
    }

    internal static bool ValidIdentifier(string id) => id.Length is > 0 and <= 180 && id is not ("." or "..")
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal static int CurseClassId(string type) => type switch
    {
        "modpack" => 4471, "shader" => 6552, "resourcepack" => 12, "datapack" => 6945, "world" => 17, _ => 6
    };
}
