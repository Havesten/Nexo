using System.Globalization;

namespace Nexo.Core.Configuration;

public sealed record LanguageOption(string Code, string DisplayName);

/// <summary>Keep the original OS cultures independent of subsequent UI changes.</summary>
public static class LauncherLanguage
{
    public const string Auto = "auto";
    public const string FollowLanguage = "ui-language";

    public static readonly CultureInfo SystemLanguage = CultureInfo.CurrentUICulture;
    public static readonly CultureInfo SystemFormat = CultureInfo.CurrentCulture;
    public static System.Collections.ObjectModel.ReadOnlyCollection<LanguageOption> Supported { get; } = Array.AsReadOnly<LanguageOption>(
    [
        new("zh-CN", "简体中文"),
        new("zh-TW", "繁體中文"),
        new("en-US", "English"),
        new("ja-JP", "日本語"),
        new("ko-KR", "한국어")
    ]);

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Auto;
        var parts = value.Trim().Replace('_', '-').ToLowerInvariant().Split('-');
        return parts[0] switch
        {
            Auto => Auto,
            "zh" when parts.Length > 1 && parts[1] is "hant" or "tw" or "hk" or "mo" or "cht" => "zh-TW",
            "en" => "en-US",
            "ja" => "ja-JP",
            "ko" => "ko-KR",
            _ => "zh-CN"
        };
    }

    public static LanguageOption Resolve(string? value, CultureInfo? system = null)
    {
        var code = Normalize(value);
        if (code == Auto) code = Normalize((system ?? SystemLanguage).Name);
        return Supported.FirstOrDefault(x => x.Code == code) ?? Supported[0];
    }

    public static string NormalizeFormat(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Auto;
        var code = value.Trim().Replace('_', '-');
        if (string.Equals(code, Auto, StringComparison.OrdinalIgnoreCase)) return Auto;
        if (string.Equals(code, FollowLanguage, StringComparison.OrdinalIgnoreCase)) return FollowLanguage;
        try
        {
            var culture = CultureInfo.GetCultureInfo(code, predefinedOnly: true);
            return culture.Name.Length > 0 ? culture.Name : Auto;
        }
        catch (CultureNotFoundException) { return Auto; }
    }

    public static CultureInfo ResolveFormat(string? value, string language) => NormalizeFormat(value) switch
    {
        Auto => SystemFormat,
        FollowLanguage => CultureInfo.GetCultureInfo(Resolve(language).Code),
        var code => CultureInfo.GetCultureInfo(code)
    };
}
