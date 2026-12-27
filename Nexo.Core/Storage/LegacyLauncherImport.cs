using System.Text.Json;
using System.Text.Json.Nodes;
using Nexo.Core.Configuration;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Accounts;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Storage;

// Detect legacy settings by directory layout, independently of the executable name.
internal sealed partial class LegacyLauncherImport
{
    internal static string Marker => Path.Combine(NexoPaths.DataRoot, "migration/pcl-v1");
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
    private static readonly JsonNodeOptions Nodes = new() { PropertyNameCaseInsensitive = true };
    private static string Local => Path.Combine(NexoPaths.LauncherDirectory, "PCL");
    private static string Data(string name) => Path.Combine(NexoPaths.DataRoot, name);
    private string Val(string key, string fallback = "") => _values.GetValueOrDefault(key, fallback);
    private bool Flag(string key, bool fallback = false) => Val(key).ToLowerInvariant() switch
    {
        "1" or "true" => true, "0" or "false" => false, _ => fallback
    };
    private int Number(string key, int fallback = 0) => int.TryParse(Val(key), out var value) ? value : fallback;

    internal static string? OnStartup()
    {
        if (LauncherStore.Exists(Marker)) return null;
        var appData = NexoPaths.IsIsolated ? NexoPaths.DataRoot : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var roots = new[] { "PCLCE", ".PCLCE", "PCL", "PCL2" }.Select(name => Path.Combine(appData, name)).Append(Local)
            .Distinct(MinecraftFolders.Comparer).Where(r => Directory.Exists(r) && new DirectoryInfo(r).LinkTarget is null).ToArray();
        if (roots.Length == 0) return null;
        try { return new LegacyLauncherImport().Import(roots); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            return "旧版数据暂时无法导入，已保留原文件。";
        }
    }

    private static JsonObject? FirstObject(string[] roots, params string[] names)
    {
        foreach (var root in roots)
        foreach (var name in names)
        {
            var file = new FileInfo(Path.Combine(root, name));
            if (!file.Exists || file.Length is 0 or > 8 * 1024 * 1024 || file.LinkTarget != null) continue;
            try
            {
                if (JsonNode.Parse(File.ReadAllText(file.FullName), Nodes, Options) is JsonObject obj) return obj;
            }
            catch (JsonException) { }
        }
        return null;
    }

    private string? Import(string[] roots)
    {
        var existing = LauncherStore.Read(NexoPaths.SettingsFile);
        var settings = existing is null ? GlobalSettings.CreateDefault(NexoPaths.DefaultMinecraftDirectory) :
            GlobalSettingsService.Normalize(GlobalSettingsService.DeserializeLocal(existing, out _));
        if (!settings.Compatibility.AutoMigrateLegacyOnFirstRun) return null;

        var shared = FirstObject(roots, "config.v1.json", "config.json");
        if (shared != null)
            foreach (var (key, node) in shared)
                if (node != null) _values[key] = node.ToString();
        foreach (var (key, value) in VersionSetupService.ReadFlatOptions(Local)) _values[key] = value;
        var rawProfile = Val("Profile").Trim();
        var profile = rawProfile.StartsWith('{') ? Parse(rawProfile) as JsonObject : null;
        profile ??= FirstObject(roots, "profiles.json");
        if (_values.Count == 0 && profile == null) return null;

        var selectedRoot = Resolve(Val("LaunchFolderSelect"));
        var folders = existing == null ? new List<MinecraftFolder>() : MinecraftFolders.Read(settings.Download);
        void Add(string? path, string? alias = null)
        {
            if (path == null || !Directory.Exists(Path.Combine(path, "versions")) ||
                folders.Any(x => MinecraftFolders.Comparer.Equals(x.Path, path))) return;
            folders.Add(new(path, MinecraftFolders.ValidName(alias) ? alias : null));
        }
        foreach (var item in Val("LaunchFolders").Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var pos = item.IndexOf('>');
            if (pos > 0) Add(Resolve(item[(pos + 1)..]), item[..pos].Trim());
        }
        Add(selectedRoot);
        Add(NexoPaths.DefaultMinecraftDirectory);
        if (existing == null) settings = ConvertSettings(settings);
        if (folders.Count > 0)
        {
            var active = existing != null ? settings.Download.DefaultMinecraftDirectory :
                folders.FirstOrDefault(x => MinecraftFolders.Comparer.Equals(x.Path, selectedRoot))?.Path ??
                folders.FirstOrDefault(x => MinecraftFolders.Comparer.Equals(x.Path, NexoPaths.DefaultMinecraftDirectory))?.Path ?? folders[0].Path;
            settings = settings with { Download = MinecraftFolders.Apply(settings.Download, folders, active) };
        }
        var serialized = GlobalSettingsService.SerializeLocal(GlobalSettingsService.Normalize(settings));
        return LauncherStore.Transaction<string?>(docs =>
        {
            if (docs.Exists(Marker)) return null;
            docs.Write(NexoPaths.SettingsFile, serialized);
            var active = selectedRoot ?? settings.Download.DefaultMinecraftDirectory;
            var version = Val("LaunchInstanceSelect", Val("LaunchVersionSelect")).Trim();
            if (version.Length is > 0 and <= 255 && version.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                version is not "." and not ".." && Directory.Exists(Path.Combine(active, "versions", version)) &&
                !docs.Exists(NexoPaths.SelectionFile(active)))
                docs.Write(NexoPaths.SelectionFile(active), version);
            if (!docs.Exists(Data("window-state.json")) && Number("WindowWidth") > 0 && Number("WindowHeight") > 0)
                docs.Write(Data("window-state.json"), JsonSerializer.Serialize(new { Left = 80, Top = 60,
                    Width = Number("WindowWidth"), Height = Number("WindowHeight"), IsMaximized = false }));
            var downloads = Resolve(Val("CacheDownloadFolder"));
            if (downloads != null && Directory.Exists(downloads) && !docs.Exists(Data("tools.json")))
                docs.Write(Data("tools.json"), JsonSerializer.Serialize(new LauncherToolState(Guid.NewGuid(), 0, downloads)));
            var profiles = ImportProfiles(docs, profile);
            ImportJava(docs);
            ImportFavorites(docs);
            docs.Write(Marker, JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow, folders = folders.Count, profiles }));
            return profiles > 0 || rawProfile.Length > 0
                ? "已导入旧版数据，请重新登录账号。" : "已导入旧版设置。";
        });
    }

    private static string? Resolve(string value)
    {
        var path = value.Trim().Trim('"');
        if (path.StartsWith('$')) path = Path.Combine(NexoPaths.LauncherDirectory, path[1..].TrimStart('\\', '/'));
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//")) return null;
        try { return NexoPaths.NormalizeMinecraftRoot(path); }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return null; }
    }

    private static JsonNode? Parse(string text)
    {
        try { return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text, Nodes, Options); }
        catch (JsonException) { return null; }
    }

    // Only public profile fields. Never replay another client's session or mark an imported account signed in.
    private static int ImportProfiles(LauncherStore.Documents docs, JsonObject? source)
    {
        if (source?["profiles"] is not JsonArray profiles) return 0;
        var existing = docs.Read(NexoPaths.AccountsFile);
        var records = existing == null ? new JsonArray() : Parse(existing) as JsonArray;
        if (records == null) return 0;
        var known = records.OfType<JsonObject>().Select(e => e["Account"] as JsonObject ?? e).ToArray();
        var uuids = known.Select(e => Guid.TryParse(e["Uuid"]?.ToString(), out var id) ? id : Guid.Empty).ToHashSet();
        var ids = known.Select(e => Guid.TryParse(e["Id"]?.ToString(), out var id) ? id : Guid.Empty).ToHashSet();
        var count = 0;
        foreach (var p in profiles.OfType<JsonObject>())
        {
            if (!string.Equals((p["profileType"] ?? p["type"])?.ToString(), "Microsoft", StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParse(p["uuid"]?.ToString(), out var uuid) || uuid == Guid.Empty ||
                p["username"]?.ToString().Trim() is not { Length: > 0 and <= 64 } name ||
                name.Any(char.IsControl) || !uuids.Add(uuid)) continue;
            if (!Guid.TryParse(p["profileId"]?.ToString(), out var id) || id == Guid.Empty || !ids.Add(id)) id = Guid.NewGuid();
            var account = new GameAccount(id, name, uuid.ToString("N"), GameAccountKind.Microsoft, false);
            records.Add(JsonSerializer.SerializeToNode(new { Account = account, ImportedProfile = true }));
            count++;
        }
        if (count > 0) docs.Write(NexoPaths.AccountsFile, records.ToJsonString());
        return count;
    }

    private void ImportJava(LauncherStore.Documents docs)
    {
        if (docs.Exists(NexoPaths.JavaRegistryFile)) return;
        var preferred = Resolve(Val("LaunchArgumentJavaSelect"));
        var java = new Dictionary<string, JavaRuntimeInfo>(MinecraftFolders.Comparer);
        void Add(string? path, bool enabled)
        {
            if (path == null || !(Path.GetFileName(path).Equals("java.exe", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(path).Equals("javaw.exe", StringComparison.OrdinalIgnoreCase)) || !File.Exists(path)) return;
            java.TryAdd(path, new JavaRuntimeInfo(path, "", 0, "", "", enabled && MinecraftFolders.Comparer.Equals(path, preferred))
                { IsEnabled = enabled });
        }
        if (Parse(Val("LaunchArgumentJavaUser")) is JsonArray list)
            foreach (var item in list.OfType<JsonObject>())
                Add(Resolve(item["Path"]?.ToString() ?? ""), !string.Equals(item["IsEnable"]?.ToString(), "false", StringComparison.OrdinalIgnoreCase));
        Add(preferred, true);
        if (java.Count > 0) docs.Write(NexoPaths.JavaRegistryFile, JsonSerializer.Serialize(java.Values));
    }

    private void ImportFavorites(LauncherStore.Documents docs)
    {
        if (Parse(Val("CompFavorites")) is not JsonArray list || list.Count == 0) return;
        var path = Data("download-favorites.json");
        var existing = docs.Read(path);
        var folders = new List<FavoriteFolder>();
        if (existing != null)
        {
            try
            {
                var old = Parse(existing);
                if (old is JsonArray array) folders.Add(new("default", "默认收藏夹", [.. array.Deserialize<ResourceSearchItem[]>() ?? []]));
                else if (old is JsonObject obj && obj["Folders"] is JsonArray saved)
                    folders.AddRange(saved.Deserialize<FavoriteFolder[]>() ?? []);
                else return;
            }
            catch (JsonException) { return; }
        }
        void AddFolder(string name, string? id, JsonArray favs, JsonObject? notes)
        {
            var items = new List<ResourceSearchItem>();
            foreach (var project in favs.OfType<JsonValue>().Select(x => x.ToString()).Distinct().Where(ResourceProjectLink.ValidIdentifier))
                items.Add(new(project, project, project.All(char.IsAsciiDigit) ? "CurseForge" : "Modrinth",
                    "", "", "project", 0, null, null, null, [], [], [], CompanionMods: [], FavoriteNote: notes?[project]?.ToString()));
            var index = folders.FindIndex(x => x.Id == id || x.Name == name);
            if (index >= 0)
            {
                var folder = folders[index];
                folders[index] = folder with { Items = [.. folder.Items.Concat(items).DistinctBy(x => (x.Source, x.Id))] };
            }
            else folders.Add(new(string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id, name, [.. items]));
        }
        if (list[0] is JsonValue) AddFolder("默认收藏夹", "default", list, null);
        else foreach (var folder in list.OfType<JsonObject>())
            if (folder["Favs"] is JsonArray items && folder["Name"]?.ToString().Trim() is { Length: > 0 } name)
                AddFolder(name, folder["Id"]?.ToString(), items, folder["Notes"] as JsonObject);
        if (folders.Count > 0) docs.Write(path, JsonSerializer.Serialize(new
        {
            Folders = folders.Select(f => f with { Items = [.. f.Items.Select(DownloadCenterService.NormalizeFavorite)] })
        }));
    }
}
