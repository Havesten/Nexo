using System.Text;

namespace Nexo.Core.Content;

// Only import simple option assignments from the pack. Never execute a directive
// or modify the shader program. Unsupported or cyclic profiles are left out.
internal sealed record ShaderPreset(string Name, IReadOnlyDictionary<string, string> Options)
{
    private static bool Identifier(string value) => value.Length is > 0 and <= 128 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    internal static ShaderPreset[] Read(string? properties)
    {
        if (string.IsNullOrWhiteSpace(properties) || properties.Length > 524288) return [];
        var profiles = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var raw in properties.TrimStart('\uFEFF').ReplaceLineEndings("\n").Replace("\\\n", " ").Split('\n'))
        {
            var line = raw.TrimStart();
            var equals = line.IndexOf('=');
            if (!line.StartsWith("profile.", StringComparison.Ordinal) || equals <= 8) continue;
            var name = line[8..equals].Trim();
            if (!Identifier(name)) continue;
            if (profiles.Count >= 128) return [];
            var values = line[(equals + 1)..].Split('#', 2)[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (!profiles.TryAdd(name, values)) profiles[name] = [];
        }
        var resolved = new Dictionary<string, ShaderPreset?>(StringComparer.Ordinal);
        int remaining = 65536;
        ShaderPreset? Resolve(string name)
        {
            if (resolved.TryGetValue(name, out var preset)) return preset;
            if (!profiles.TryGetValue(name, out var fields) || fields.Length is 0 or > 2048) return null;
            resolved[name] = null;
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in fields)
            {
                if (--remaining < 0) return null;
                if (field.StartsWith("profile.", StringComparison.Ordinal))
                {
                    if (Resolve(field[8..]) is not { } parent || (remaining -= parent.Options.Count) < 0) return null;
                    foreach (var (key, value) in parent.Options) options[key] = value;
                }
                else
                {
                    var split = field.IndexOfAny([':', '=']);
                    var key = split < 0 ? field.StartsWith('!') ? field[1..] : field : field[..split];
                    var value = split < 0 ? field.StartsWith('!') ? "false" : "true" : field[(split + 1)..];
                    if (!Identifier(key) || value.Length is 0 or > 96 ||
                        !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-' or '+')) return null;
                    options[key] = value;
                }
                if (options.Count > 2048) return null;
            }
            return resolved[name] = new(name, options);
        }
        return profiles.Keys.Select(Resolve).OfType<ShaderPreset>().ToArray();
    }

    internal string Apply(string current)
    {
        var result = new StringBuilder();
        var matched = new HashSet<string>(StringComparer.Ordinal);
        var newline = current.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        foreach (var line in current.ReplaceLineEndings("\n").Split('\n'))
        {
            var split = line.IndexOfAny(['=', ':']);
            if (split > 0 && Options.TryGetValue(line[..split].Trim(), out var value))
            {
                matched.Add(line[..split].Trim());
                result.Append(line, 0, split + 1).Append(value);
            }
            else result.Append(line);
            result.Append(newline);
        }
        result.Length -= newline.Length;
        foreach (var (key, value) in Options)
        {
            if (matched.Contains(key)) continue;
            if (result.Length > 0 && result[^1] != '\n') result.Append(newline);
            result.Append(key).Append('=').Append(value);
        }
        if (result.Length > 524288) throw new InvalidDataException("配置文件过大。");
        return result.ToString();
    }
}
