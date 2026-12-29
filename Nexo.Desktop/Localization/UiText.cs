using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using Nexo.Core.Configuration;
using Nexo.Core.Contracts.Settings;

namespace Nexo.Desktop;

/// <summary>Static WPF strings use dynamic resources. One dictionary swap updates existing pages and templates.</summary>
internal static class UiText
{
    private static readonly Lazy<Dictionary<string, string[]>> Catalog = new(() =>
    {
        return Nexo.Core.Storage.EmbeddedCatalog.Json<Dictionary<string, string[]>>(typeof(UiText).Assembly, "Strings.json");
    });

    private static ResourceDictionary? _active;
    private static Dictionary<string, string> _translations = new(StringComparer.Ordinal);
    internal static string LanguageCode { get; private set; } = "zh-CN";
    internal static CultureInfo Format { get; private set; } = LauncherLanguage.SystemFormat;
    internal static string Get(string source) => _translations.GetValueOrDefault(source, source);

    private static readonly Lazy<Dictionary<string, string>> CapeNames = new(() =>
        Catalog.Value.Where(pair => pair.Key.StartsWith("Cape", StringComparison.Ordinal) && pair.Key != "CapeNone")
            .ToDictionary(pair => pair.Key[4..], pair => pair.Value[0], StringComparer.OrdinalIgnoreCase));

    internal static string CapeName(string? alias)
    {
        if (alias is null) return Get("不使用披风");
        var key = alias.Replace("-", "").Replace(" ", "").Replace("'", "");
        return CapeNames.Value.TryGetValue(key, out var name) ? Get(name) : alias;
    }
    internal static string Text(string source, params object?[] args) => string.Format(Format, Get(source), args);

    internal static Dictionary<string, string> Build(string code, ResourceDictionary? resources = null)
    {
        // Strings.json columns follow LauncherLanguage.Supported in display order.
        var language = LauncherLanguage.Resolve(code);
        var index = LauncherLanguage.Supported.IndexOf(language);
        var translations = new Dictionary<string, string>(Catalog.Value.Count, StringComparer.Ordinal);
        foreach (var (key, row) in Catalog.Value)
        {
            if (row.Length != LauncherLanguage.Supported.Count || string.IsNullOrWhiteSpace(row[index]))
                throw new InvalidDataException($"Incomplete translation: {key} ({language.Code})");
            var label = row[index];
            translations.Add(row[0], label);
            if (resources is not null) resources.Add("Ui." + key, label);
        }
        return translations;
    }

    internal static void EnsureInitialized()
    {
        if (_active is null) Apply("zh-CN", LauncherLanguage.Auto);
    }

    internal static void Apply(string language, string format)
    {
        var app = System.Windows.Application.Current;
        if (app == null || !app.Dispatcher.CheckAccess()) return;
        var code = LauncherLanguage.Resolve(language).Code;
        var culture = LauncherLanguage.ResolveFormat(format, code);
        if (_active != null && code == LanguageCode && culture.Name == Format.Name) return;
        var ui = CultureInfo.GetCultureInfo(code);
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = ui;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = culture;
        var resources = new ResourceDictionary();
        _translations = Build(code, resources);
        LanguageCode = code;
        Format = culture;
        resources.Add("Ui.FormatLanguage", XmlLanguage.GetLanguage(culture.IetfLanguageTag));
        resources.Add("Ui.LanguageCode", code);
        var dictionaries = app.Resources.MergedDictionaries;
        var position = _active == null ? -1 : dictionaries.IndexOf(_active);
        _active = resources;
        if (position < 0) dictionaries.Add(resources);
        else dictionaries[position] = resources;
        FormatLabelExtension.Changes.Refresh();
        if (app is App desktop) desktop.RefreshTrayLabels();
    }
}
