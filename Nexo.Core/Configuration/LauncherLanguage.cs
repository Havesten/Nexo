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
    public static IReadOnlyList<LanguageOption> Supported { get; } = Array.AsReadOnly<LanguageOption>(
    [
        new("zh-CN", "简体中文（中国大陆）"),
        new("zh-TW", "繁體中文（台灣）"),
        new("en-US", "English (US)"),
        new("en-GB", "English (United Kingdom)"),
        new("ja-JP", "日本語（日本）"),
        new("fr-FR", "Français (France)"),
        new("es-ES", "Español (España)")
    ]);

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Auto;
        var code = value.Trim().Replace('_', '-');
        if (code.Equals(Auto, StringComparison.OrdinalIgnoreCase)) return Auto;
        if (code.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase)) return "zh-CN";
        if (code.Equals("zh-Hant", StringComparison.OrdinalIgnoreCase)) return "zh-TW";
        return Supported.FirstOrDefault(x => x.Code.Equals(code, StringComparison.OrdinalIgnoreCase))?.Code
            ?? Supported[0].Code;
    }

    public static LanguageOption Resolve(string? value, CultureInfo? system = null)
    {
        var code = Normalize(value);
        if (code != Auto) return Supported.First(x => x.Code == code);
        system ??= SystemLanguage;
        return Supported.FirstOrDefault(x => x.Code.Equals(system.Name, StringComparison.OrdinalIgnoreCase))
            ?? Supported.FirstOrDefault(x => x.Code.StartsWith(system.TwoLetterISOLanguageName + "-", StringComparison.OrdinalIgnoreCase))
            ?? Supported[0];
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
