namespace Nexo.Core.Download;

/// <summary>A user-entered address and explicit destination. Ordinary resource installs remain HTTPS only.</summary>
public static class CustomDownload
{
    public static bool TrySource(string address, out Uri source)
    {
        source = null!;
        var value = address.Trim();
        if (value.Length is 0 or > 8192 || value.Any(char.IsControl) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            string.IsNullOrEmpty(uri.Host)) return false;
        if (uri.Scheme is not ("http" or "https") &&
            !(uri.IsUnc && value.StartsWith(@"\\", StringComparison.Ordinal) &&
              !value.StartsWith(@"\\?\", StringComparison.Ordinal) && !value.StartsWith(@"\\.\", StringComparison.Ordinal)
              && uri.Segments.Length >= 3 && !uri.AbsolutePath.EndsWith('/'))) return false;
        source = uri;
        return true;
    }

    public static string SuggestedName(string address)
    {
        if (!TrySource(address, out var uri)) return "";
        var file = Uri.UnescapeDataString(uri.Segments.LastOrDefault() ?? "");
        return IsValidName(file) ? file : "";
    }

    public static bool IsValidName(string name)
    {
        if (name.Length is 0 or > 255 || name.Trim() != name || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("" or "CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
              (char.IsAsciiDigit(stem[3]) || "¹²³".Contains(stem[3])));
    }

    public static string Destination(string folder, string name)
    {
        var path = folder.Trim();
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("请选择完整的保存目录。");
        if (!IsValidName(name)) throw new ArgumentException("文件名不能包含路径、保留字或无效字符。");
        return Path.Combine(Path.GetFullPath(path), name);
    }
}
