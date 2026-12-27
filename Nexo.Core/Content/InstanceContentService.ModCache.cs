using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    // Metadata is a performance hint only. It is never used to authorize a download
    // or replace hash verification. Only a few recent large packs are retained.
    private const int MinCachedMods = 96;
    private const int MaxCacheJson = 8 << 20;
    private static readonly JsonSerializerOptions ModJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 48
    };

    internal static string ModCacheKey(string root, string loader) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("2|" + root.ToUpperInvariant() + "|" + loader)));
    private static string CacheDocument(string id) => Path.Combine(NexoPaths.DataRoot, "mod-index", id);

    private static bool CacheError(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException
        or FormatException or JsonException or NotSupportedException or InvalidOperationException or ArgumentException
        or Microsoft.Data.Sqlite.SqliteException or CryptographicException;

    private static Dictionary<string, ScannedMod>? CachedHeaders(string root, string loader, CancellationToken ct)
    {
        try
        {
            var text = LauncherStore.Read(CacheDocument(ModCacheKey(root, loader)));
            if (text is not { Length: > 0 and <= 2 * 1024 * 1024 }) return null;
            var data = Convert.FromBase64String(text);
            if (data.Length < 5 || BitConverter.ToInt32(data) is not (> 0 and <= MaxCacheJson)) return null;
            var json = new byte[BitConverter.ToInt32(data)];
            if (!BrotliDecoder.TryDecompress(data.AsSpan(4), json, out var count) || count != json.Length) return null;
            ct.ThrowIfCancellationRequested();
            var files = JsonSerializer.Deserialize<ScannedMod[]>(json, ModJson);
            if (files is not { Length: > 0 and <= 4096 }) return null;
            var index = new Dictionary<string, ScannedMod>(files.Length, StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                if (file is not { Stamp.Path.Length: > 0, Metadata: { Id: not null, DisplayName: not null, Version: not null } }) return null;
                index[file.Stamp.Path] = file;
            }
            return index;
        }
        catch (Exception ex) when (CacheError(ex)) { return null; }
    }

    private static void RememberHeaders(string root, string loader, Dictionary<string, ScannedMod> files, CancellationToken ct)
    {
        if (files.Count is < MinCachedMods or > 4096) return;
        try
        {
            var key = ModCacheKey(root, loader);
            using var json = new MemoryStream();
            using (var writer = new Utf8JsonWriter(json))
            {
                writer.WriteStartArray();
                foreach (var file in files.Values)
                {
                    ct.ThrowIfCancellationRequested();
                    JsonSerializer.Serialize(writer, file, ModJson);
                    if (writer.BytesCommitted + writer.BytesPending >= MaxCacheJson) return;
                }
                writer.WriteEndArray();
            }
            if (json.Length > MaxCacheJson) return;
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Min((int)json.Length + 1024, 1536 * 1024));
            string text;
            try
            {
                BitConverter.TryWriteBytes(buffer, (int)json.Length);
                if (!BrotliEncoder.TryCompress(json.GetBuffer().AsSpan(0, (int)json.Length), buffer.AsSpan(4),
                    out var compressed, quality: 1, window: 20) || compressed > 1536 * 1024 - 4) return;
                text = Convert.ToBase64String(buffer, 0, compressed + 4);
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
            ct.ThrowIfCancellationRequested();
            LauncherStore.Transaction(docs =>
            {
                var recent = CacheDocument("recent");
                var previous = (docs.Read(recent) ?? "").Split(',').Where(s => s.Length == 64 && s.All(char.IsAsciiHexDigit) && s != key)
                    .Distinct().ToArray();
                foreach (var stale in previous.Skip(2)) docs.Delete(CacheDocument(stale));
                docs.Write(CacheDocument(key), text);
                docs.Write(recent, string.Join(',', previous.Take(2).Prepend(key)));
                return true;
            });
        }
        catch (Exception ex) when (CacheError(ex)) { }
    }
}
