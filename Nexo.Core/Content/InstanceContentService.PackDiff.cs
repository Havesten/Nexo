using System.Text;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private const int DiffLimit = 128 * 1024;

    internal static bool CanPreviewConfig(PackChanges changes, PackChange item)
    {
        if (changes.LinkOnly) return false;
        var path = item.Path;
        if (!(path.StartsWith("config/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("defaultconfigs/", StringComparison.OrdinalIgnoreCase)) ||
            !ManagedPackPath(path) || !changes.Local.TryGetValue(path, out var local) ||
            local.Fingerprint?.Size > DiffLimit || item.Bytes > DiffLimit ||
            item.Kind != PackChangeKind.Remove && (!changes.Targets.TryGetValue(path, out var target) || target.Downloads != null))
            return false;
        return Path.GetExtension(path).ToLowerInvariant() is ".cfg" or ".toml" or ".txt" or ".ini" or ".conf" or
            ".json" or ".json5" or ".jsonc" or ".yml" or ".yaml" or ".properties" or ".xml";
    }

    // Never download a remote config for a preview or send a local file to a comparison service.
    internal static Task<string> PreviewConfigAsync(PackChanges changes, PackChange item, CancellationToken ct) =>
        Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            if (!CanPreviewConfig(changes, item)) throw new InvalidDataException("无法预览此配置。");
            async Task<string[]> Read(Stream input, long length)
            {
                if (length is < 0 or > DiffLimit) throw new InvalidDataException("配置文件过大。");
                var data = new byte[(int)length];
                await input.ReadExactlyAsync(data, ct).ConfigureAwait(false);
                if (input.ReadByte() != -1 || data.Contains((byte)0)) throw new InvalidDataException("无法读取此配置。");
                return new UTF8Encoding(false, true).GetString(data).TrimStart('\ufeff').ReplaceLineEndings("\n").Split('\n');
            }
            string[] before = [], after = [];
            if (changes.Local[item.Path].Fingerprint is { } current)
            {
                var file = Path.Combine(changes.Instance.Directory, PackPath(item.Path));
                GameTransfer.RequireRegularPath(Path.GetDirectoryName(file)!);
                if (new FileInfo(file) is not { Exists: true, LinkTarget: null, Length: <= DiffLimit })
                    throw new IOException("配置文件已变化。");
                await using var stream = File.OpenRead(file);
                before = await Read(stream, current.Size).ConfigureAwait(false);
            }
            if (item.Kind != PackChangeKind.Remove)
                after = await WithPackAsync(changes.Archive.Path, changes.Origin.Name, async (_, plan) =>
                {
                    var entry = plan.Overrides[item.Path];
                    await using var contents = entry.Open();
                    return await Read(contents, entry.Length).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            return ConfigDiff(before, after);
        }, ct);

    internal static string ConfigDiff(string[] before, string[] after)
    {
        // Small resync window for insertions. Avoid a quadratic matrix on generated files.
        var text = new StringBuilder();
        int left = 0, right = 0, shown = 0;
        void Add(char sign, int line, string value)
        {
            text.Append(sign).Append(' ').Append(line + 1).Append("  ")
                .AppendLine(value.Length <= 240 ? value : value[..240] + "…");
            shown++;
        }
        while (left < before.Length || right < after.Length)
        {
            if (left < before.Length && right < after.Length && before[left] == after[right])
            { left++; right++; continue; }
            if (shown >= 120) { text.Append('…'); break; }
            int skip = 0;
            if (left < before.Length && right < after.Length)
                for (int n = 1; n <= 12; n++)
                {
                    if (right + n < after.Length && before[left] == after[right + n]) { skip = n; break; }
                    if (left + n < before.Length && before[left + n] == after[right]) { skip = -n; break; }
                }
            if (skip <= 0 && left < before.Length) { Add('-', left, before[left]); left++; }
            if (skip >= 0 && right < after.Length) { Add('+', right, after[right]); right++; }
        }
        return text.ToString().TrimEnd();
    }
}
