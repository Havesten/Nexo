using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Nexo.Core.Content;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

internal sealed partial class GameKeyBindings
{
    internal sealed record KeyNames(Dictionary<string, string> Actions, Dictionary<string, string> Groups);

    internal Task<KeyNames> ReadNamesAsync(string locale, CancellationToken ct) => Task.Run(() =>
    {
        var wanted = _bindings.Where(x => x.Group != "Minecraft").Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var directory = Path.Combine(Path.GetDirectoryName(_file)!, "mods");
        var names = new KeyNames(new(StringComparer.Ordinal), new(StringComparer.OrdinalIgnoreCase));
        if (wanted.Count == 0 || !Directory.Exists(directory)) return names;
        GameTransfer.RequireRegularPath(directory);
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        var languages = locale.Replace('-', '_').ToLowerInvariant() switch
        {
            "zh_tw" => new[] { "zh_tw", "zh_hk", "zh_cn", "en_us" },
            "en_us" => ["en_us"],
            var local => [local, "en_us"]
        };
        var headers = new ModArchiveReader.ScanBudget { Remaining = 32 * 1024 * 1024 };
        var remaining = 64 * 1024 * 1024;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(directory, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            if (remaining <= 0) break;
            if (!file.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var jar = ZipFile.OpenRead(file);
                if (jar.Entries.Count > 65536) continue;
                bool found = false;
                foreach (var entry in jar.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var path = entry.FullName;
                    if (entry.Length is <= 0 or > 2097152 || entry.Length > remaining ||
                        !path.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) ||
                        !path.Contains("/lang/", StringComparison.OrdinalIgnoreCase)) continue;
                    bool json = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
                    if (!json && !path.EndsWith(".lang", StringComparison.OrdinalIgnoreCase)) continue;
                    var rank = Array.IndexOf(languages, Path.GetFileNameWithoutExtension(path).ToLowerInvariant());
                    if (rank == -1) continue;
                    remaining -= (int)entry.Length;
                    try
                    {
                        using var stream = entry.Open();
                        var data = new byte[(int)entry.Length];
                        stream.ReadExactly(data);
                        if (stream.ReadByte() != -1) continue;
                        var source = Encoding.UTF8.GetString(data).TrimStart('\uFEFF');
                        if (json)
                        {
                            using var doc = JsonDocument.Parse(source, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                            if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                            foreach (var property in doc.RootElement.EnumerateObject())
                                if (property.Value.ValueKind == JsonValueKind.String && wanted.Contains(property.Name))
                                    Remember(property.Name, property.Value.GetString()!);
                        }
                        else
                        {
                            using var reader = new StringReader(source);
                            while (reader.ReadLine() is { } line)
                            {
                                int split = line.IndexOf('=');
                                if (split > 0) Remember(line[..split], line[(split + 1)..]);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { }

                    void Remember(string id, string label)
                    {
                        if (!wanted.Contains(id) || label.Length is 0 or > 512) return;
                        found = true;
                        if (ranks.TryGetValue(id, out var current) && current <= rank) return;
                        var title = CleanTitle(label);
                        if (title.Length == 0) return;
                        names.Actions[id] = title;
                        ranks[id] = rank;
                    }
                }
                if (!found || headers.Remaining <= 0) continue;
                var info = ModArchiveReader.InspectHeader(jar, Path.GetFileNameWithoutExtension(file), headers, ct);
                if (info.Identified && CleanTitle(info.DisplayName) is { Length: > 0 } title)
                    names.Groups.TryAdd(info.Id, title);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                or ArgumentException or NotSupportedException or InvalidOperationException) { }
        }
        return names;
    }, ct);

    private static string CleanTitle(string text)
    {
        var output = new StringBuilder(Math.Min(text.Length, 180));
        for (int i = 0; i < text.Length && output.Length < 180; ++i)
        {
            var c = text[i];
            if (c == '§' && i + 1 < text.Length) { ++i; continue; }
            if (!char.IsControl(c)) output.Append(c);
        }
        return output.ToString().Trim();
    }

    internal void ApplyNames(KeyNames names)
    {
        foreach (var binding in _bindings)
        {
            if (binding.Group == "Minecraft") continue;
            binding.CustomTitle = names.Actions.GetValueOrDefault(binding.Id);
            binding.CustomGroup = names.Groups.GetValueOrDefault(binding.Group);
        }
    }
}
