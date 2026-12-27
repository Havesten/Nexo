using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Nexo.Core.Minecraft;

internal sealed partial record VersionProfile
{
    internal const int MaxInheritance = 32;
    private const int MaxProfileBytes = 32 * 1024 * 1024;
    private static readonly JsonDocumentOptions LocalOptions = new()
    {
        AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
    };

    internal static async Task<JsonDocument> ReadLocalAsync(string file, string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new FileInfo(file);
        if (info.LinkTarget is not null || info.Directory?.LinkTarget is not null)
            throw new InvalidDataException("版本配置指向了链接文件或目录。");
        if (File.Exists(Path.Combine(info.DirectoryName!, ".pclignore")))
            throw new IOException($"版本「{name}」正在安装或维护，请稍后再试。");
        await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length > MaxProfileBytes) throw new InvalidDataException("版本配置文件过大。");
        var doc = await JsonDocument.ParseAsync(input, LocalOptions, ct).ConfigureAwait(false);
        try
        {
            var merged = MergeLocalPatches(doc.RootElement, name);
            if (merged is null) return doc;
            doc.Dispose();
            return merged;
        }
        catch { doc.Dispose(); throw; }
    }

    // HMCL stores a base game and its loader patches together. Reconstruct the launch
    // profile in memory so scanning, Java selection and file checks see the same inputs.
    private static JsonDocument? MergeLocalPatches(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("time", out _) ||
            !root.TryGetProperty("patches", out var patches)) return null;
        if (patches.ValueKind != JsonValueKind.Array || patches.GetArrayLength() is 0 or > 512)
            throw new InvalidDataException("HMCL 版本配置的补丁列表无效。");
        static double Priority(JsonElement patch) =>
            patch.ValueKind == JsonValueKind.Object && patch.TryGetProperty("priority", out var key) &&
            double.TryParse(key.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
            double.IsFinite(value) ? value : 0;

        static void Merge(JsonObject target, JsonObject patch)
        {
            foreach (var (key, value) in patch)
            {
                if (target[key] is JsonObject child && value is JsonObject nested) Merge(child, nested);
                else if (target[key] is JsonArray existing && value is JsonArray additions)
                    foreach (var entry in additions) existing.Add(entry?.DeepClone());
                else target[key] = value?.DeepClone();
            }
        }

        try
        {
            var combined = new JsonObject();
            string? game = null;
            foreach (var patch in patches.EnumerateArray().OrderBy(Priority))
            {
                if (Text(patch, "id") is not { } id) continue;
                if (id == "game") game = Text(patch, "version") ?? game;
                Merge(combined, JsonObject.Create(patch)!);
            }
            if (combined.Count == 0) throw new InvalidDataException("HMCL 版本配置缺少有效的游戏信息。");
            combined["id"] = name;
            combined.Remove("inheritsFrom");
            if (game is not null) combined["clientVersion"] = RequireName(game);
            return JsonSerializer.SerializeToDocument(combined);
        }
        catch (ArgumentException ex) { throw new InvalidDataException("HMCL 版本配置含有重复或无效的字段。", ex); }
    }

    private static string? DownloadVersion(JsonElement root)
    {
        if (!root.TryGetProperty("downloads", out var downloads) || downloads.ValueKind != JsonValueKind.Object) return null;
        foreach (var entry in downloads.EnumerateObject())
        {
            if (!Uri.TryCreate(Text(entry.Value, "url"), UriKind.Absolute, out var url) ||
                url.Host != "launcher.mojang.com" || !url.AbsolutePath.StartsWith("/mc/game/", StringComparison.Ordinal)) continue;
            var id = Uri.UnescapeDataString(url.AbsolutePath[9..].Split('/', 2)[0]);
            if (id.Length > 0) return id;
        }
        return null;
    }

    [GeneratedRegex(@"(?<![\d.])(?:3D Shareware v1\.34|1\.RV-Pre1|\d\dw\d\d(?:[a-z]+(?:_or_b)?|~)|(?:inf|rd)-\d{6,8}|[abc][01]\.\d+(?:\.\d+)?[ab]?(?:_\d+[a-z]?)?|(?:1|2[0-9])\.\d+(?:\.\d+)?(?:-(?:pre|rc|snapshot)-?\d+| Pre-Release \d+)?)(?![\d.])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex LocalGameName();

    // Only profiles which fell back to the client jar depend on its timestamp.
    private (DateTime Timestamp, long Length)? ClientStamp { get; init; }

    internal bool IsClientCurrent(string jsonFile) =>
        ClientStamp is not { } expected || expected == ReadClientStamp(jsonFile);

    private static (DateTime, long) ReadClientStamp(string jsonFile)
    {
        var file = new FileInfo(Path.ChangeExtension(jsonFile, ".jar"));
        return file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint)
            ? (file.LastWriteTimeUtc, file.Length) : default;
    }

    internal readonly record struct ClientMetadata(string? Version, int? JavaMajor);
    private static readonly Dictionary<string, ((DateTime, long) Stamp, ClientMetadata Metadata)> ClientCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<string> ClientCacheOrder = new();

    // A modded client can contain tens of thousands of entries. Share the tiny version.json
    // result across discovery and Java selection, never an open file or the archive index.
    internal static ClientMetadata ReadClientMetadata(string jsonFile, (DateTime, long)? knownStamp = null)
    {
        var stamp = knownStamp ?? ReadClientStamp(jsonFile);
        if (stamp.Item2 is < 22 or > 128 * 1024 * 1024) return default;
        var path = Path.ChangeExtension(jsonFile, ".jar");
        lock (ClientCache)
            if (ClientCache.TryGetValue(path, out var cached) && cached.Stamp == stamp)
                return cached.Metadata;
        try
        {
            using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            ClientMetadata result = default;
            if (zip.GetEntry("version.json") is { Length: > 0 and <= 65536 } version)
            {
                using var entry = version.Open();
                var bytes = new byte[version.Length];
                entry.ReadExactly(bytes);
                using var doc = JsonDocument.Parse(bytes);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return default;
                var id = Text(root, "name") ?? Text(root, "id");
                result = new(id is { Length: > 0 and < 32 } ? RequireName(id) : null,
                    root.TryGetProperty("java_version", out var java) && int.TryParse(java.ToString(), out var major)
                        && major is > 0 and < 1000 ? major : null);
            }
            lock (ClientCache)
            {
                if (!ClientCache.ContainsKey(path))
                {
                    if (ClientCacheOrder.Count >= 128) ClientCache.Remove(ClientCacheOrder.Dequeue());
                    ClientCacheOrder.Enqueue(path);
                }
                ClientCache[path] = (stamp, result);
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return default;
        }
    }
}
