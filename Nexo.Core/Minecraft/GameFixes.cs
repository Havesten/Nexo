using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CmlLib.Core.Version;
using ICSharpCode.SharpZipLib.Checksum;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

internal static class GameFixes
{
    internal static bool SupportsChineseInput(string version) =>
        MinecraftVersionHelper.TryParseReleaseNumbers(version, out int major, out int minor, out int patch)
        && major == 1 && (minor is >= 6 and <= 8 || minor == 5 && patch >= 2);

    // The game version alone is insufficient for inherited or modded profiles.
    internal static bool NeedsLoggingProtection(string version, IVersion? profile = null)
    {
        if (MinecraftVersionHelper.TryParseReleaseNumbers(version, out int major, out int minor, out int patch)
            && major == 1 && (minor is >= 7 and <= 17 || minor == 18 && patch == 0)) return true;
        const string prefix = "org.apache.logging.log4j:log4j-core:";
        for (var depth = 0; profile is not null && depth < 32; profile = profile.ParentVersion, ++depth)
        foreach (var lib in profile.Libraries)
        {
            if (!lib.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var value = lib.Name[prefix.Length..].Split(':', '@')[0];
            if (!Version.TryParse(value, out var v) || v.Major == 2 && v.Minor < 17) return true;
        }
        return false;
    }

    internal static string? TexturePath(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (id.Length != 64 || !id.All(char.IsAsciiHexDigit)) throw new InvalidDataException("外观文件名无效。");
        return Path.Combine(NexoPaths.DataRoot, "textures", id + ".png");
    }

    internal static void ValidateImage(byte[] png, bool cape)
    {
        var data = png.AsSpan();
        if (data.Length is < 33 or > 4194304 || !data[..8].SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10 })
            || BinaryPrimitives.ReadInt32BigEndian(data[8..]) != 13 || !data.Slice(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidDataException("请选择 4 MB 以内的 PNG 图片。");
        int width = BinaryPrimitives.ReadInt32BigEndian(data[16..]);
        int height = BinaryPrimitives.ReadInt32BigEndian(data[20..]);
        if (width is < 64 or > 2048 || (width & (width - 1)) != 0 ||
            (height != width / 2 && (cape || height != width)))
            throw new InvalidDataException(cape ? "披风尺寸应为 64 × 32 或等比放大。" : "皮肤尺寸应为 64 × 64、64 × 32 或等比放大。");

        var anyImage = false;
        int offset = 8;
        var crc = new Crc32();
        while (offset <= data.Length - 12)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(data[offset..]);
            if (length < 0 || length > data.Length - offset - 12) break;
            var type = data.Slice(offset + 4, 4);
            crc.Reset();
            crc.Update(new ArraySegment<byte>(png, offset + 4, length + 4));
            if ((uint)crc.Value != BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 8 + length)..])) break;
            if (type.SequenceEqual("IHDR"u8) && offset != 8) break;
            if (type.SequenceEqual("IDAT"u8) && length > 0) anyImage = true;
            offset += 12 + length;
            if (type.SequenceEqual("IEND"u8))
            {
                if (length == 0 && anyImage && offset == data.Length) return;
                break;
            }
        }
        throw new InvalidDataException("PNG 图片不完整或已损坏。");
    }

    internal static async Task<string> StoreTextureAsync(byte[] png, bool cape, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateImage(png, cape);
        var id = Convert.ToHexString(SHA256.HashData(png));
        var path = TexturePath(id)!;
        GameTransfer.RequireRegularPath(Path.GetDirectoryName(path)!);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, png, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
            return id;
        }
        finally { File.Delete(temp); }
    }

    private static async Task<string> EncodeAsync(string? id, bool cape, CancellationToken ct)
    {
        if (TexturePath(id) is not { } path) return "";
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 4194304 || file.LinkTarget is not null || file.Directory?.LinkTarget is not null
            || new Uri(path).IsUnc) throw new IOException("请重新选择本地皮肤或披风。");
        var data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        ValidateImage(data, cape);
        if (!Convert.ToHexString(SHA256.HashData(data)).Equals(id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("外观图片已更改，请重新选择。");
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(path)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static async Task<string?> ArgumentAsync(string version, IVersion? profile, GameFixOptions? options,
        int javaMajor, string? player, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Earlier profiles stored false even when the user never opened the fixes panel.
        var input = SupportsChineseInput(version);
        var protect = options?.ProtectLog4j == true || NeedsLoggingProtection(version, profile);
        var textures = options?.Skin is not null || options?.Cape is not null;
        if (!input && !protect && !textures) return null;
        if (javaMajor < 8) throw new InvalidOperationException("游戏修补需要 Java 8 或更高版本。");
        if (textures && (player is not { Length: >= 1 and <= 16 } || player.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')))
            throw new InvalidDataException("请重新登录微软账号。");
        var jar = await LaunchAssets.EnsureAsync(LaunchAssets.GameFix, ct).ConfigureAwait(false);
        if (jar.Contains('=')) throw new InvalidDataException("启动器数据目录不能包含等号。");
        string skin = await EncodeAsync(options?.Skin, false, ct).ConfigureAwait(false);
        string cape = await EncodeAsync(options?.Cape, true, ct).ConfigureAwait(false);
        var mode = textures && options?.OnlyMissing == true ? ",fallback" : "";
        return $"-javaagent:{jar}={(protect ? 1 : 0)},{(input ? 1 : 0)},{(textures ? player : "")},{(options?.Slim == true ? "slim" : "default")},{skin},{cape}{mode}";
    }
}
