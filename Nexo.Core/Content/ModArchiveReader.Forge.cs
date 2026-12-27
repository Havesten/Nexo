using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nexo.Core.Content;

internal static partial class ModArchiveReader
{
    private sealed record Section(string Header)
    {
        internal readonly Dictionary<string, string> Fields = new(StringComparer.OrdinalIgnoreCase);
        public string? this[string key] => Fields.GetValueOrDefault(key);
    }

    private static void ReadForgeToml(InspectedMod node, string raw)
    {
        List<Section> sections = [new("")];
        using var reader = new StringReader(raw);
        while (reader.ReadLine() is { } line)
        {
            line = WithoutComment(line);
            if (line.Length == 0) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                sections.Add(new Section(line.Trim('[', ']').Trim().ToLowerInvariant()));
                continue;
            }
            var equals = line.IndexOf('=');
            if (equals < 1) continue;
            var key = line[..equals].Trim();
            var value = line[(equals + 1)..].Trim();
            if (value.StartsWith("'''") || value.StartsWith("\"\"\""))
            {
                var delimiter = value[..3];
                var text = new StringBuilder();
                value = value[3..];
                while (true)
                {
                    var end = value.IndexOf(delimiter, StringComparison.Ordinal);
                    if (end >= 0) { text.Append(value, 0, end); break; }
                    text.AppendLine(value);
                    if (reader.ReadLine() is not { } next) break;
                    value = next;
                }
                value = text.ToString().Trim();
            }
            else if (value.StartsWith('[') && (key.StartsWith("dependencies", StringComparison.OrdinalIgnoreCase)
                || sections[^1].Header == "dependencies"))
            {
                var declaration = key.StartsWith("dependencies", StringComparison.OrdinalIgnoreCase)
                    ? key : "dependencies." + key;
                var text = new StringBuilder(value);
                while (!value.EndsWith(']') && reader.ReadLine() is { } tail)
                {
                    value = WithoutComment(tail);
                    text.Append(' ').Append(value);
                }
                foreach (Match group in Regex.Matches(text.ToString(), @"\{([^{}]*)\}", RegexOptions.NonBacktracking))
                {
                    var dependency = new Section(declaration.ToLowerInvariant());
                    foreach (Match field in Regex.Matches(group.Groups[1].Value,
                                 """(\w+)\s*=\s*("[^"]*"|'[^']*'|[^,\s]+)""", RegexOptions.NonBacktracking))
                        dependency.Fields[field.Groups[1].Value] = field.Groups[2].Value.Trim('"', '\'');
                    sections.Insert(sections.Count - 1, dependency);
                }
                continue;
            }
            else value = value.Trim('"', '\'');
            sections[^1].Fields[key] = value;
        }

        var mods = sections.Where(s => s.Header == "mods" && !string.IsNullOrEmpty(s["modId"])).ToList();
        if (mods.Count == 0) return;
        var main = mods[0];
        var header = sections.First(s => s.Header == "");
        var manifestVersion = node.Version;
        node.Identify(main["modId"], main["displayName"], main["version"]);
        node.Icon = main["logoFile"] ?? header["logoFile"];
        node.Description = main["description"];
        node.License = main["license"] ?? header["license"];
        node.Homepage = main["displayURL"] ?? header["displayURL"];
        node.Authors = main["authors"] ?? header["authors"];
        foreach (var sibling in mods.Skip(1))
        {
            var version = sibling["version"];
            node.Aliases.TryAdd(sibling["modId"]!, version?.Contains('$') == true ? manifestVersion : version);
        }

        bool InJar(string id) => node.Id.Equals(id, StringComparison.OrdinalIgnoreCase) || node.Aliases.ContainsKey(id);
        foreach (var section in sections)
        {
            if (section.Header != "dependencies" && !section.Header.StartsWith("dependencies.")) continue;
            var owner = section.Header == "dependencies" ? node.Id : section.Header["dependencies.".Length..].Trim('"', '\'');
            if (!InJar(owner) || section["modId"] is not { Length: > 0 } target ||
                string.Equals(section["side"], "SERVER", StringComparison.OrdinalIgnoreCase)) continue;
            var range = section["versionRange"] is { Length: > 0 } constraint ? constraint : "*";
            var type = section["type"]?.ToLowerInvariant();
            if (type is "incompatible" or "discouraged")
                node.Conflicts.Add(new(owner, target, range, type == "incompatible"));
            else if (!InJar(target))
                node.Dependencies.Add(new(target, range, type != "optional" &&
                    !string.Equals(section["mandatory"], "false", StringComparison.OrdinalIgnoreCase)));
        }
    }

    private static string WithoutComment(string line)
    {
        var quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '\\' && quote == '"') { i++; continue; }
            if (quote == '\0' && ch == '#') return line[..i].Trim();
            if (ch == quote) quote = '\0';
            else if (quote == '\0' && ch is '"' or '\'') quote = ch;
        }
        return line.Trim();
    }

    private static void ReadForgeAnnotation(InspectedMod node, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        foreach (var file in root.EnumerateObject())
        foreach (var annotation in ArrayItems(Property(file.Value, "annotations")))
        {
            if (StringAt(annotation, "name") != "Lnet/minecraftforge/fml/common/Mod;") continue;
            var values = Property(annotation, "values");
            string? Field(string key) => Property(Property(values, key), "value").ToString();
            if (!string.Equals(Field("useMetadata"), "true", StringComparison.OrdinalIgnoreCase) || !node.Identified)
                node.Identify(Field("modid"), Field("name"), Field("version"));
            if (node.Identified) node.Loader = "Forge";
            if (string.Equals(Field("serverSideOnly"), "true", StringComparison.OrdinalIgnoreCase)) return;
            if (Field("acceptedMinecraftVersions") is { Length: > 0 } mc) node.Dependencies.Add(new("minecraft", mc));
            foreach (var token in (Field("dependencies") ?? "").Split(';', StringSplitOptions.TrimEntries))
            {
                if (!token.StartsWith("required-")) continue;
                var parts = token[(token.IndexOf(':') + 1)..].Split('@', 2);
                if (parts[0].Length > 0) node.Dependencies.Add(new(parts[0], parts.Length == 2 ? parts[1] : "*"));
            }
            return;
        }
    }
}
