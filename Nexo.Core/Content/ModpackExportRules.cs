using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Core.Content;

public sealed record ExportChoice(string Key, string Title, bool Selected, string Rules, string? Parent = null);

public sealed record ModpackExportConfig(string Name, string Version, string Rules, string ExtraFiles = "",
    bool DontCheckHostedAssets = false, bool ModrinthUploadMode = false, string PackPath = "",
    bool IncludeLauncher = false, bool IncludeLauncherCustom = false, ModpackExportFormat Format = ModpackExportFormat.ModrinthMrpack)
{
    private const string Separator = "==============================================================";

    public static ModpackExportConfig Parse(string input)
    {
        var segments = input.TrimStart('\ufeff').Split(Separator, StringSplitOptions.None);
        if (segments.Length is < 2 or > 3) throw new InvalidDataException("导出配置缺少正确的内容分隔线。");
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in ModpackExportRules.Lines(segments[0]))
        {
            var i = line.IndexOf(':');
            if (i > 0) options[line[..i].Trim()] = line[(i + 1)..].Trim();
        }
        string Get(string key) => options.GetValueOrDefault(key, "");
        bool Flag(string key) => Get(key) == "1" || bool.TryParse(Get(key), out var flag) && flag;
        if (!Enum.TryParse<ModpackExportFormat>(Get("Format"), true, out var format) || !Enum.IsDefined(format))
            format = ModpackExportFormat.ModrinthMrpack;
        return new(Get("Name"), Get("Version"), segments[1].Trim(), segments.ElementAtOrDefault(2)?.Trim() ?? "",
            Flag("DontCheckHostedAssets"), Flag("ModrinthUploadMode"), Get("PackPath"), Flag("IncludeLauncher"),
            Flag("IncludeLauncherCustom"), format);
    }

    public string Serialize()
    {
        static string SingleLine(string text) => text.ReplaceLineEndings(" ").Trim();
        return string.Join("\r\n", $"Name:{SingleLine(Name)}", $"Version:{SingleLine(Version)}", $"Format:{Format}",
            $"IncludeLauncher:{IncludeLauncher}", $"IncludeLauncherCustom:{IncludeLauncherCustom}",
            $"DontCheckHostedAssets:{DontCheckHostedAssets}", $"ModrinthUploadMode:{ModrinthUploadMode}",
            $"PackPath:{SingleLine(PackPath)}", Separator, Rules.Trim(), Separator, ExtraFiles.Trim());
    }
}

public static class ModpackExportRules
{
    // Entries follow the export page's selection order. Later rules can re-include a specific file.
    private static readonly ExportChoice[] Choices =
    [
        new("GameSettings", "游戏设置", true, "options.txt|configureddefaults/"),
        new("GameProfile", "快捷栏与命令历史", false, "hotbar.nbt|command_history.txt"),
        new("OptiFine", "OptiFine 设置", true, "optionsof.txt|optionsshaders.txt"),
        new("Mod", "模组", true, "mods/|!mods/*.disabled|!mods/*.old|!mods/.connector/|coremods/|lib/|!mods/mcef-libraries/|!mods/mcef-cache/"),
        new("DisabledMod", "已禁用和旧版模组", false, "mods/*.disabled|mods/*.old"),
        new("ImportantData", "整合包必要数据", true, "addons/|multiblocked/|modpack-update-checker/|global_packs/|global_resource_packs/|global_data_packs/|optional_data_packs/|maps/|icon.png|mods-resourcepacks/|matmos/|resource_assorts/|resource_assorts.json|patchouli_books/|datapacks/|kubejs*/|!kubejs*/probe/|!kubejs*/exported/|!kubejs*/jsconfig.json|!kubejs*/README.txt|openloader/|worldshape/|resources/|scripts/|structures/|fontfiles/|oresources/|packmenu/|craftpresence/|pointblanks/|template*/|!template*/playerdata/|!template*/stats/"),
        new("ModSettings", "模组配置", true, "config/|!config/accountsx/|!config/jei/world/|!config/worldedit/|config/worldedit/worldedit.properties|!config/spark/|config/spark/config.json|defaultconfigs/|journeymap/config/|journeymap/server/|TrashSlotSaveState.json|customfov.txt|gg.essential.mod/|essential/|!essential/*/|!essential/*.jar*|!essential/screenshot-checksum-caches.json|!essential/microsoft_accounts.json|paragliderSettings.nbt|local/client_config.json|local/ftbl.json|local/client/sidebar_buttons.json|local/client/ftbutilities.cfg|local/client/ftblib.cfg|local/client/xencraft.cfg|liteloader.properties|default_reference.xml|CustomSkinLoader/CustomSkinLoader.json"),
        new("Maps", "小地图与路径点", false, "journeymap/data/|xaero/|XaeroWaypoints/|XaeroWorldMap/"),
        new("Jei", "JEI 世界记录", false, "config/jei/world/"),
        new("Emi", "EMI 设置", false, "emi.json"),
        new("Patchouli", "帕秋莉手册进度", false, "patchouli_data.json"),
        new("ResourcePacks", "资源包", true, "resourcepacks/|texturepacks/"),
        new("ShaderPacks", "光影包", true, "shaderpacks/"),
        new("Screenshots", "截图", false, "screenshots/"),
        new("Structures", "投影与结构文件", false, "schematics/"),
        new("Replay", "录像与回放", false, "replay_recordings/|replay_videos/"),
        new("Saves", "世界存档", false, "saves/"),
        new("Servers", "服务器列表", false, "servers.dat"),
    ];

    private static readonly string[] Exclusions =
        ["!**/*.log", "!**/*.dat_old", "!**/*.BakaCoreInfo", "!hmclversion.cfg", "!log4j2.xml"];

    private static readonly HashSet<string> SkipAlways = new(StringComparer.OrdinalIgnoreCase)
    {
        "structureCacheV1", ".fabric", ".git", "avatar-cache", "cosmetic-cache", "accountsx", ".minecraft", ".ssh", ".aws"
    };

    private static readonly HashSet<string> SkipRoot = new(StringComparer.OrdinalIgnoreCase)
    {
        "assets", "versions", "libraries", "runtime", "runtimes", "natives", "PCL", "Nexo", "Nexo.Open", ".nexo", "NexoInstallBackups", "NexoSnapshots", "PCLInstallBackups", "launcher", "webcache"
    };

    internal static bool SkipFolder(string name, bool root) => SkipAlways.Contains(name) ||
        root && (SkipRoot.Contains(name) || name.EndsWith("-natives", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(".nexo-install-", StringComparison.OrdinalIgnoreCase));

    internal static bool IsPrivateFile(string name) => name.ToLowerInvariant() is
        "accounts.json" or "microsoft_accounts.json" or "launcher_accounts.json" or "launcher_profiles.json" or
        "game-accounts.json" or "relay-session.json" or "usercache.json" or "usernamecache.json" or
        "accounts.dat" or "authlib-injector.json" or "cookies.txt" or "access_token" or "credentials.json" or
        "secrets.json" or ".env" or "id_rsa" or "id_ed25519" or "session.lock" or "config.yaml" or "client-signing-key.dat"
        || name.StartsWith("Nexo.db", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Nexo.Open.db", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".key", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase);

    internal static readonly EnumerationOptions SafeEnumeration = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false, RecurseSubdirectories = false
    };

    public static ImmutableArray<ExportChoice> GetChoices(GameInstance instance, CancellationToken ct = default)
    {
        var root = new DirectoryInfo(instance.GameDirectory);
        if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new DirectoryNotFoundException("无法读取游戏版本目录。");
        var folders = root.EnumerateDirectories("*", SafeEnumeration).Where(d => !SkipFolder(d.Name, true))
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var available = root.EnumerateFiles("*", SafeEnumeration).Select(f => f.Name)
            .Concat(folders.Select(d => d.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = ImmutableArray.CreateBuilder<ExportChoice>();
        foreach (var option in Choices)
        {
            ct.ThrowIfCancellationRequested();
            if (option.Key == "OptiFine" && !instance.Loaders.Any(l => l.Type == LoaderType.OptiFine)) continue;
            var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rule in option.Rules.Split('|').Where(s => !s.StartsWith('!')))
            {
                var key = rule.Split('/')[0];
                if (key.EndsWith('*')) matches.UnionWith(available.Where(s => s.StartsWith(key[..^1], StringComparison.OrdinalIgnoreCase)));
                else if (available.Contains(key)) matches.Add(key);
            }
            covered.UnionWith(matches);
            if (matches.Count == 0) continue;
            if (option.Key is not ("ResourcePacks" or "ShaderPacks" or "Saves"))
            {
                if (option.Key == "DisabledMod" && !folders.Where(d => d.Name.Equals("mods", StringComparison.OrdinalIgnoreCase))
                    .Any(d => d.EnumerateFiles("*", SafeEnumeration).Any(f => f.Extension.ToLowerInvariant() is ".disabled" or ".old"))) continue;
                result.Add(option);
                continue;
            }
            var children = new List<ExportChoice>();
            foreach (var folder in folders.Where(d => matches.Contains(d.Name)))
            {
                foreach (var item in folder.EnumerateFileSystemInfos("*", SafeEnumeration).OrderByDescending(i => i.LastWriteTimeUtc))
                {
                    ct.ThrowIfCancellationRequested();
                    if (item.Name.Contains("Quark Programmer Art.zip") || item.Name.Contains("+ EuphoriaPatches_")) continue;
                    var isDirectory = item is DirectoryInfo;
                    if (isDirectory && !((DirectoryInfo)item).EnumerateFileSystemInfos("*", SafeEnumeration).Any()) continue;
                    if (!isDirectory && (option.Key == "Saves" ||
                        item.Extension.ToLowerInvariant() is not (".zip" or ".rar") &&
                        !(option.Key == "ShaderPacks" && item.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
                            && (File.Exists(item.FullName[..^4]) || Directory.Exists(item.FullName[..^4]))))) continue;
                    var key = folder.Name + "/" + item.Name;
                    children.Add(new(key, item.Name, true, Literal(key) + (isDirectory ? "/" : ""), option.Key));
                }
            }
            if (children.Count == 0) continue;
            result.Add(option with { Rules = "" });
            result.AddRange(children);
        }
        var other = folders.Where(d => !covered.Contains(d.Name) && d.EnumerateFileSystemInfos("*", SafeEnumeration).Any()).ToList();
        if (other.Count > 0) result.Add(new("OtherFolders", "其他文件夹", false, ""));
        foreach (var folder in other) result.Add(new("other/" + folder.Name, folder.Name, false, Literal(folder.Name) + "/", "OtherFolders"));
        return result.ToImmutable();
    }

    private static string Literal(string path) => string.Concat(path.Select(c => c switch
    {
        '[' => "[[]", ']' => "[]]", '#' => "[#]", '!' => "[!]", '=' => "[=]", _ => c.ToString()
    }));

    public static string SelectedRules(IEnumerable<ExportChoice> options)
    {
        var selection = options.Where(o => o.Selected).ToArray();
        var keys = selection.Select(o => o.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lines = new List<string> { "# 每行一条规则，! 开头表示排除。后面的规则优先。" };
        foreach (var option in selection)
        {
            if (option.Rules.Length == 0 || option.Parent is not null && !keys.Contains(option.Parent)) continue;
            lines.Add("# " + option.Title);
            lines.AddRange(option.Rules.Split('|'));
        }
        lines.AddRange(Exclusions);
        return string.Join(Environment.NewLine, lines);
    }

    internal static string DefaultRules(ModpackExportRequest request) => SelectedRules(Choices.Select(o => o with
    {
        Selected = o.Key switch
        {
            "Mod" or "ImportantData" => request.IncludeMods,
            "ModSettings" => request.IncludeConfigs,
            "ShaderPacks" => request.IncludeShaders,
            "ResourcePacks" => request.IncludeResourcePacks,
            _ => o.Selected
        }
    }));

    public static IEnumerable<string> Lines(string content) => content.Split(['\n', '\r'],
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l[0] is not ('#' or '='));

    internal sealed class Matcher
    {
        private readonly record struct Rule(int Order, bool Include, Regex Pattern);
        private readonly List<Rule> _general = [];
        private readonly Dictionary<string, List<Rule>> _groups = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _rootFolders = new(StringComparer.OrdinalIgnoreCase);
        private readonly bool _allFolders;

        internal Matcher(string rules)
        {
            var count = 0;
            foreach (var line in Lines(rules))
            {
                if (++count > 16384 || line.Length > 2048) throw new InvalidDataException("导出规则过多或过长。");
                var include = !line.StartsWith('!');
                var mask = line.TrimStart('!').Replace('\\', '/');
                if (mask.Length == 0 || mask.StartsWith('/') || mask.Contains(':') || mask.Split('/').Contains(".."))
                    throw new InvalidDataException($"无效的导出规则：{line}");
                if (mask.EndsWith('/')) mask += "**";
                var first = mask.Split('/')[0];
                var simple = first.IndexOfAny(['*', '?', '[', '#']) == -1;
                if (include && mask.Contains('/'))
                {
                    if (simple) _rootFolders.Add(first);
                    else _allFolders = true;
                }
                List<Rule> group;
                if (!simple) group = _general;
                else if (!_groups.TryGetValue(first, out group!)) _groups[first] = group = [];
                try
                {
                    var regex = new Regex(ToExpression(mask), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                        TimeSpan.FromMilliseconds(100));
                    group.Add(new(count, include, regex));
                }
                catch (ArgumentException ex) { throw new InvalidDataException($"导出规则有误：{line}", ex); }
            }
        }

        public bool MayContain(string folder) => _allFolders || _rootFolders.Contains(folder);

        public bool Matches(string path)
        {
            path = path.Replace('\\', '/');
            var slash = path.IndexOf('/');
            var root = slash < 0 ? path : path[..slash];
            Rule? match = null;
            if (_groups.TryGetValue(root, out var indexed)) match = Last(indexed, 0);
            return (Last(_general, match?.Order ?? 0) ?? match)?.Include == true;

            Rule? Last(List<Rule> rules, int cutoff)
            {
                for (var i = rules.Count - 1; i >= 0 && rules[i].Order > cutoff; --i)
                    if (rules[i].Pattern.IsMatch(path)) return rules[i];
                return null;
            }
        }

        private static string ToExpression(string mask)
        {
            var s = new StringBuilder(@"\A");
            for (var i = 0; i < mask.Length; ++i)
            {
                var c = mask[i];
                if (c == '*')
                {
                    if (i + 1 == mask.Length || mask[i + 1] != '*') s.Append("[^/]*");
                    else
                    {
                        while (i + 1 < mask.Length && mask[i + 1] == '*') ++i;
                        if (i + 1 < mask.Length && mask[i + 1] == '/') { ++i; s.Append("(?:.*/)?"); }
                        else s.Append(".*");
                    }
                }
                else if (c == '?') s.Append("[^/]");
                else if (c == '#') s.Append("[0-9]");
                else if (c == '[' && i + 2 < mask.Length && mask[i + 2] == ']')
                {
                    s.Append(Regex.Escape(mask[i + 1].ToString()));
                    i += 2;
                }
                else if (c == '[' && mask.IndexOf(']', i + 1) is >= 0 and var close)
                {
                    var range = mask[(i + 1)..close];
                    if (range.StartsWith('!')) range = "^" + range[1..];
                    s.Append('[').Append(range).Append(']');
                    i = close;
                }
                else s.Append(Regex.Escape(c.ToString()));
            }
            return s.Append(@"\z").ToString();
        }
    }
}
