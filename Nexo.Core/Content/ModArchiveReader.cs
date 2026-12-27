using System.Buffers;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nexo.Core.Contracts.Content;

namespace Nexo.Core.Content;

internal sealed record DeclaredConflict(string Owner, string Target, string Range, bool Hard);

[System.Text.Json.Serialization.JsonObjectCreationHandling(System.Text.Json.Serialization.JsonObjectCreationHandling.Populate)]
internal sealed class InspectedMod(string fallback)
{
    [System.Text.Json.Serialization.JsonConstructor]
    public InspectedMod() : this("") { }
    public string Id { get; set; } = fallback;
    public string DisplayName { get; set; } = fallback;
    public string Version { get; set; } = "未知";
    public bool Identified { get; set; }
    public string Loader { get; set; } = "";
    public string? Icon { get; set; }
    public string? Homepage { get; set; }
    public string? License { get; set; }
    public bool ClientOnly { get; set; }
    public string? Authors { get; set; }
    public string? Description { get; set; }
    public string? Error { get; set; }
    public string? Coordinate { get; set; }
    public string? ArtifactVersion { get; set; }
    public string? ArtifactRange { get; set; }
    public string NestedPath { get; set; } = "";
    public string FileName { get; set; } = fallback;
    public int Depth { get; set; }
    public Dictionary<string, string?> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ModDependencyInfo> Dependencies { get; } = [];
    public List<DeclaredConflict> Conflicts { get; } = [];
    public List<InspectedMod> Children { get; } = [];

    internal void Identify(string? id, string? name, string? version)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            Identified = true;
            Id = id.Trim();
        }
        if (!string.IsNullOrWhiteSpace(name)) DisplayName = name.Trim();
        if (!string.IsNullOrWhiteSpace(version) && !version.Contains('$')) Version = version.Trim();
    }
}

/// <summary>Reads loader declarations and the declared JAR tree without extracting files into the game.</summary>
internal static partial class ModArchiveReader
{
    private sealed record NestedJar(string Path, string? Coordinate = null, string? Range = null, string? Version = null);
    internal sealed class ScanBudget
    {
        private long _remaining = 2L * 1024 * 1024 * 1024;
        internal long Remaining { get => Interlocked.Read(ref _remaining); init => _remaining = value; }
        internal void Consume(int count)
        {
            long available;
            do
            {
                available = Remaining;
                if (available < count) throw new InvalidDataException("内嵌文件总量超限");
            }
            while (Interlocked.CompareExchange(ref _remaining, available - count, available) != available);
        }
    }

    private sealed class JarBudget(ScanBudget scan)
    {
        internal int Nodes = 512;
        internal long Remaining = 512L * 1024 * 1024;
        internal readonly ScanBudget Scan = scan;

        internal void CheckSize(long length, long limit)
        {
            if (length < 0 || length > limit || length > Remaining || length > Scan.Remaining)
                throw new InvalidDataException("内嵌文件超出读取限制");
        }
    }

    internal static InspectedMod Inspect(string path, string name, string preferredLoader, ScanBudget budget, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var file = File.OpenRead(path);
            return ReadArchive(file, name, preferredLoader, new JarBudget(budget), "", 0, ct);
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            return new InspectedMod(name) { Error = "无法读取模组文件" };
        }
    }

    internal static InspectedMod? InspectBundled(ZipArchiveEntry entry, string name, string loader, ScanBudget budget,
        CancellationToken ct)
    {
        if (entry.Length is <= 0 or > 32 * 1024 * 1024 || entry.Length > budget.Remaining) return null;
        try
        {
            var limit = new JarBudget(budget);
            using var data = new MemoryStream((int)entry.Length);
            CopyChecked(entry, data, limit, ct);
            var result = ReadArchive(data, name, loader, limit, "", 0, ct);
            return result.Identified ? result : null;
        }
        catch (Exception ex) when (IsReadError(ex)) { return null; }
    }

    private static bool IsReadError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or InvalidOperationException or ArgumentException or NotSupportedException or RegexMatchTimeoutException;

    private static void CopyChecked(ZipArchiveEntry entry, Stream target, JarBudget budget, CancellationToken ct)
    {
        using var source = entry.Open();
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long left = entry.Length;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var read = source.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                if (read > left) throw new InvalidDataException("压缩包文件长度不符");
                left -= read;
                budget.Remaining -= read;
                budget.Scan.Consume(read);
                target.Write(buffer, 0, read);
            }
            if (left != 0) throw new InvalidDataException("压缩包文件不完整");
            target.Position = 0;
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static string ReadText(ZipArchiveEntry entry, JarBudget budget, CancellationToken ct)
    {
        budget.CheckSize(entry.Length, 4L * 1024 * 1024);
        using var data = new MemoryStream((int)entry.Length);
        CopyChecked(entry, data, budget, ct);
        using var reader = new StreamReader(data, Encoding.UTF8, true);
        return reader.ReadToEnd();
    }

    private static readonly JsonDocumentOptions JsonOptions = new()
        { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
    // Some Fabric releases contain literal line breaks inside the description.
    // Recover only unescaped whitespace in strings, and still use the strict JSON
    // reader for all keys, values, nesting limits and structural validation.
    private static JsonDocument ReadModJson(string raw)
    {
        try { return JsonDocument.Parse(raw, JsonOptions); }
        catch (JsonException)
        {
            StringBuilder? repaired = null;
            bool quoted = false;
            int start = 0;
            for (int i = 0; i < raw.Length; ++i)
            {
                char c = raw[i];
                if (quoted && c == '\\') { ++i; continue; }
                if (c == '"') { quoted = !quoted; continue; }
                if (!quoted || c is not ('\n' or '\r' or '\t')) continue;
                repaired ??= new StringBuilder(raw.Length);
                repaired.Append(raw, start, i - start).Append(c == '\n' ? "\\n" : c == '\r' ? "\\r" : "\\t");
                start = i + 1;
            }
            if (repaired == null) throw;
            return JsonDocument.Parse(repaired.Append(raw, start, raw.Length - start).ToString(), JsonOptions);
        }
    }

    private static readonly (string Loader, string Entry)[] Manifests =
    [
        ("Fabric", "fabric.mod.json"), ("Quilt", "quilt.mod.json"),
        ("NeoForge", "META-INF/neoforge.mods.toml"), ("Forge", "META-INF/mods.toml"), ("Forge", "mcmod.info")
    ];

    internal static InspectedMod InspectHeader(ZipArchive jar, string name, ScanBudget budget, CancellationToken ct) =>
        ReadArchive(jar, name, "", new JarBudget(budget), "", 0, ct, headerOnly: true);

    private static readonly HashSet<string> HeaderNames = new(Manifests.Select(m => m.Entry), StringComparer.Ordinal)
    {
        "META-INF/MANIFEST.MF", "META-INF/fml_cache_annotation.json", "META-INF/jarjar/metadata.json"
    };

    private static InspectedMod ReadArchive(Stream source, string fallback, string preferredLoader, JarBudget budget,
        string path, int depth, CancellationToken ct)
    {
        using var index = new ModJarIndex(source, ct);
        using var zip = index.Open(HeaderNames);
        return ReadArchive(zip, fallback, preferredLoader, budget, path, depth, ct, index: index);
    }

    private static InspectedMod ReadArchive(ZipArchive jar, string fallback, string preferredLoader, JarBudget budget,
        string path, int depth, CancellationToken ct, bool headerOnly = false, ModJarIndex? index = null)
    {
        var node = new InspectedMod(fallback) { Depth = depth, NestedPath = path };
        var jars = new Dictionary<string, NestedJar>(StringComparer.Ordinal);
        void Register(NestedJar nested)
        {
            if (string.IsNullOrWhiteSpace(nested.Path)) return;
            if (jars.Count >= 512 && !jars.ContainsKey(nested.Path)) { node.Error = "内嵌文件数量超限"; return; }
            if (nested.Coordinate is not null) jars[nested.Path] = nested;
            else jars.TryAdd(nested.Path, nested);
        }

        if (jar.GetEntry("META-INF/MANIFEST.MF") is { } manifest)
        {
            try
            {
                var text = ReadText(manifest, budget, ct).Replace("\r\n ", "").Replace("\n ", "");
                foreach (var line in text.Split('\n'))
                {
                    if (line.StartsWith("Implementation-Version:", StringComparison.OrdinalIgnoreCase))
                        node.Identify(null, null, line["Implementation-Version:".Length..]);
                    else if (line.StartsWith("Embedded-Dependencies-Mod:", StringComparison.OrdinalIgnoreCase))
                        Register(new(line["Embedded-Dependencies-Mod:".Length..].Trim()));
                }
            }
            catch (Exception ex) when (IsReadError(ex)) { node.Error = "未能读取 JAR 清单"; }
        }

        foreach (var (loader, file) in Manifests.OrderByDescending(x => x.Loader == preferredLoader))
        {
            ct.ThrowIfCancellationRequested();
            var parse = !node.Identified;
            if (!parse && loader is not ("Fabric" or "Quilt")) continue;
            if (jar.GetEntry(file) is not { } entry) continue;
            try
            {
                var raw = ReadText(entry, budget, ct);
                if (file.EndsWith(".toml")) ReadForgeToml(node, raw);
                else
                {
                    using var document = ReadModJson(raw);
                    var root = document.RootElement;
                    if (file == "mcmod.info") ReadMcModInfo(node, root);
                    else
                    {
                        var obj = loader == "Quilt" ? Property(root, "quilt_loader") : root;
                        foreach (var item in ArrayItems(Property(obj, "jars")))
                            if ((StringValue(item) ?? StringAt(item, "file")) is { Length: > 0 } child)
                                Register(new(child));
                        if (parse)
                        {
                            ReadFabricOrQuilt(node, obj);
                            node.ClientOnly = (loader == "Quilt"
                                ? StringAt(Property(root, "minecraft"), "environment")
                                : StringAt(obj, "environment")) == "client";
                        }
                    }
                }
                if (parse && node.Identified) node.Loader = loader;
            }
            catch (Exception ex) when (IsReadError(ex)) { node.Error = $"未能读取 {file}"; }
        }

        if (node.Loader is "" or "Forge" && jar.GetEntry("META-INF/fml_cache_annotation.json") is { Length: <= 4194304 } annotation)
        {
            try
            {
                using var document = JsonDocument.Parse(ReadText(annotation, budget, ct), JsonOptions);
                ReadForgeAnnotation(node, document.RootElement);
            }
            catch (Exception ex) when (IsReadError(ex)) { node.Error = "未能读取 Forge 注解"; }
        }

        if (headerOnly) return node;
        if (jar.GetEntry("META-INF/jarjar/metadata.json") is { } jarJar)
        {
            try
            {
                using var document = JsonDocument.Parse(ReadText(jarJar, budget, ct), JsonOptions);
                foreach (var item in ArrayItems(Property(document.RootElement, "jars")))
                {
                    if (StringAt(item, "path") is not { Length: > 0 } child) continue;
                    var identifier = Property(item, "identifier");
                    var group = StringAt(identifier, "group");
                    var artifact = StringAt(identifier, "artifact");
                    var version = Property(item, "version");
                    Register(new(child, string.IsNullOrWhiteSpace(group) || string.IsNullOrWhiteSpace(artifact)
                        ? null : group + ":" + artifact, StringAt(version, "range"), StringAt(version, "artifactVersion")));
                }
            }
            catch (Exception ex) when (IsReadError(ex)) { node.Error = "未能读取内嵌模组清单"; }
        }

        node.Icon = node.Icon?.TrimStart('/');
        if (depth != 0) node.Icon = null;
        // Metadata can declare arbitrary relative names, including paths without
        // a .jar or .png suffix. Resolve those names exactly on the second pass.
        ZipArchive? References()
        {
            if (index?.Filtered != true || depth > 0 && jars.Count == 0) return null;
            var names = new HashSet<string>(jars.Keys, StringComparer.Ordinal);
            if (depth == 0) names.Add("pack.png");
            if (node.Icon != null) names.Add(node.Icon);
            return index.Open(names);
        }
        using var references = References();
        index?.Dispose();
        var resources = references ?? jar;
        if (depth == 0 && (string.IsNullOrWhiteSpace(node.Icon) || resources.GetEntry(node.Icon) is not { Length: > 0 and <= 2097152 }))
            node.Icon = resources.GetEntry("pack.png") is { Length: > 0 and <= 2097152 } ? "pack.png" : null;

        foreach (var nested in jars.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (depth >= 5 || budget.Nodes <= 0) { node.Error = "内嵌模组超出扫描范围"; break; }
            if (resources.GetEntry(nested.Path) is not { } entry || string.IsNullOrWhiteSpace(entry.Name)) continue;
            budget.Nodes--;
            var childPath = path.Length == 0 ? nested.Path : path + "!/" + nested.Path;
            var childName = Path.GetFileNameWithoutExtension(entry.Name);
            InspectedMod child;
            byte[]? rented = null;
            try
            {
                budget.CheckSize(entry.Length, 256L * 1024 * 1024);
                using Stream stream = entry.Length <= 4L * 1024 * 1024
                    ? new MemoryStream(rented = ArrayPool<byte>.Shared.Rent((int)entry.Length), 0, (int)entry.Length, writable: true)
                    : new FileStream(Path.Combine(Path.GetTempPath(), $"Nexo-{Guid.NewGuid():N}.tmp"),
                        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
                CopyChecked(entry, stream, budget, ct);
                child = ReadArchive(stream, childName, preferredLoader, budget, childPath, depth + 1, ct);
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                child = new InspectedMod(childName) { Depth = depth + 1, NestedPath = childPath, Error = "无法读取内嵌文件" };
            }
            finally
            {
                if (rented != null) ArrayPool<byte>.Shared.Return(rented);
            }
            child.FileName = entry.Name;
            child.Coordinate = nested.Coordinate;
            child.ArtifactRange = nested.Range;
            child.ArtifactVersion = nested.Version;
            if (child.Version == "未知" && !string.IsNullOrWhiteSpace(nested.Version)) child.Version = nested.Version;
            node.Children.Add(child);
        }
        return node;
    }

    private static JsonElement Property(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var item) ? item : default;
    private static string? StringValue(JsonElement item) =>
        item.ValueKind == JsonValueKind.String ? item.GetString() : null;
    private static string? StringAt(JsonElement obj, string name) => StringValue(Property(obj, name));
    private static IEnumerable<JsonElement> ArrayItems(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];

    private static string Range(JsonElement item)
    {
        var version = item.ValueKind == JsonValueKind.Array
            ? string.Join(" || ", item.EnumerateArray().Select(StringValue).Where(v => !string.IsNullOrWhiteSpace(v)))
            : StringValue(item);
        return string.IsNullOrWhiteSpace(version) ? "*" : version.Trim();
    }

    private static string? Icon(JsonElement obj)
    {
        var icon = Property(obj, "icon");
        return icon.ValueKind == JsonValueKind.Object
            ? icon.EnumerateObject().OrderBy(x => int.TryParse(x.Name, out var size) ? Math.Abs((long)size - 64) : long.MaxValue)
                .Select(p => StringValue(p.Value)).FirstOrDefault(s => !string.IsNullOrEmpty(s))
            : StringValue(icon);
    }

    private static string? ReadLicense(JsonElement item)
    {
        static string? Label(JsonElement element) =>
            StringValue(element) ?? StringAt(element, "id") ?? StringAt(element, "name");
        var text = item.ValueKind == JsonValueKind.Array
            ? string.Join(", ", item.EnumerateArray().Select(Label).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Take(12))
            : Label(item);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static void ReadFabricOrQuilt(InspectedMod node, JsonElement obj)
    {
        var info = Property(obj, "metadata");
        if (info.ValueKind != JsonValueKind.Object) info = obj;
        node.Identify(StringAt(obj, "id"), StringAt(info, "name"), StringAt(obj, "version"));
        node.Description = StringAt(info, "description");
        node.License = ReadLicense(Property(info, "license"));
        node.Homepage = StringAt(Property(info, "contact"), "homepage");
        node.Icon = Icon(info) ?? Icon(obj);
        node.Authors = string.Join(", ", ArrayItems(Property(obj, "authors"))
            .Select(author => StringValue(author) ?? StringAt(author, "name")).Where(s => !string.IsNullOrWhiteSpace(s)));
        if (node.Authors.Length == 0 && Property(info, "contributors") is { ValueKind: JsonValueKind.Object } authors)
            node.Authors = string.Join(", ", authors.EnumerateObject().Select(a => a.Name));
        foreach (var alias in ArrayItems(Property(obj, "provides")))
            if ((StringValue(alias) ?? StringAt(alias, "id")) is { Length: > 0 } id)
                node.Aliases.TryAdd(id, StringAt(alias, "version"));

        foreach (var property in new[] { "depends", "recommends", "suggests", "breaks", "conflicts" })
        {
            var entries = Property(obj, property);
            if (entries.ValueKind == JsonValueKind.Object)
                foreach (var pair in entries.EnumerateObject()) Add(pair.Name, Range(pair.Value), false);
            else foreach (var dep in ArrayItems(entries))
                Add(StringValue(dep) ?? StringAt(dep, "id"), Range(Property(dep, "versions")),
                    Property(dep, "optional").ValueKind == JsonValueKind.True);

            void Add(string? id, string range, bool optional)
            {
                if (string.IsNullOrWhiteSpace(id)) return;
                if (property is "breaks" or "conflicts")
                    node.Conflicts.Add(new(node.Id, id, range, property == "breaks"));
                else node.Dependencies.Add(new(id, range, property == "depends" && !optional));
            }
        }
    }

    private static void ReadMcModInfo(InspectedMod node, JsonElement root)
    {
        var mods = root.ValueKind == JsonValueKind.Array ? root : Property(root, "modList");
        if (mods.ValueKind != JsonValueKind.Array || mods.GetArrayLength() == 0) return;
        var mod = mods[0];
        node.Identify(StringAt(mod, "modid"), StringAt(mod, "name"), StringAt(mod, "version"));
        node.Description = StringAt(mod, "description");
        node.License = ReadLicense(Property(mod, "license"));
        node.Homepage = StringAt(mod, "url");
        node.Authors = string.Join(", ", ArrayItems(Property(mod, "authorList")).Select(StringValue));
        node.Icon = StringAt(mod, "logoFile");
        foreach (var sibling in mods.EnumerateArray().Skip(1))
            if (StringAt(sibling, "modid") is { Length: > 0 } id) node.Aliases.TryAdd(id, StringAt(sibling, "version"));
        foreach (var field in new[] { "requiredMods", "dependencies" })
        foreach (var item in ArrayItems(Property(mod, field)))
        {
            if (StringValue(item) is not { Length: > 0 } token) continue;
            var parts = token[(token.IndexOf(':') + 1)..].Split('@', 2);
            if (!string.IsNullOrWhiteSpace(parts[0]))
                node.Dependencies.Add(new(parts[0].Trim(), parts.Length == 2 ? parts[1] : "*"));
        }
    }
}
