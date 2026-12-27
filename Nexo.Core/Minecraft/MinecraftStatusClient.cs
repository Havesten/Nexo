using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Nexo.Core.Minecraft;

internal sealed record MinecraftServerStatus(
    string Name,
    string Version,
    int? PlayersOnline,
    int? PlayersMaximum,
    ImmutableArray<string> PlayerSamples,
    string? FaviconDataUri,
    JsonElement StatusDescription,
    int? RoundTripMs);

/// <summary>Queries the Minecraft Java Edition Server List Ping protocol.</summary>
internal static class MinecraftStatusClient
{
    // The status response contains one protocol String (at most 32767 UTF-16 code units).
    private const int MaxStatusFrame = 3 * 32767 + 6;
    private const string FaviconPrefix = "data:image/png;base64,";
    private static readonly Encoding LegacyEncoding = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);

    internal static async Task<MinecraftServerStatus?> ProbeStatusAsync(string host, int port, string virtualHost,
        TimeSpan timeout, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (port is < 1 or > 65535 || timeout <= TimeSpan.Zero || string.IsNullOrEmpty(virtualHost) || virtualHost.Length > 255)
            return null;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var modernDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        modernDeadline.CancelAfter(timeout / 1.5);
        // DNS SRV may direct the socket to another host. Send the original host in the handshake.
        var status = await QueryAsync(host, port, virtualHost, modernDeadline.Token).ConfigureAwait(false);
        if (status is null && !deadline.IsCancellationRequested)
            status = await QueryAsync(host, port, null, deadline.Token).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return status;
    }

    private static async Task<MinecraftServerStatus?> QueryAsync(string host, int port, string? virtualHost, CancellationToken ct)
    {
        try
        {
            using var connection = new TcpClient { NoDelay = true };
            await connection.ConnectAsync(host, port, ct).ConfigureAwait(false);
            using var stream = connection.GetStream();
            return virtualHost is null
                ? await ReadLegacyStatusAsync(stream, ct).ConfigureAwait(false)
                : await ReadStatusAsync(stream, virtualHost, port, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or JsonException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static byte[] CreateStatusRequest(string host, int port)
    {
        Span<byte> handshake = stackalloc byte[3 * 255 + 10];
        handshake[0] = 0;
        var offset = 1 + WriteVarInt(handshake[1..], uint.MaxValue);
        offset += WriteVarInt(handshake[offset..], (uint)Encoding.UTF8.GetByteCount(host));
        offset += Encoding.UTF8.GetBytes(host, handshake[offset..]);
        BinaryPrimitives.WriteUInt16BigEndian(handshake[offset..], (ushort)port);
        offset += sizeof(ushort);
        handshake[offset++] = 1;

        Span<byte> request = stackalloc byte[handshake.Length + 4];
        var headerLength = WriteVarInt(request, (uint)offset);
        handshake[..offset].CopyTo(request[headerLength..]);
        request[headerLength + offset] = 1;
        request[headerLength + offset + 1] = 0;
        return request[..(headerLength + offset + 2)].ToArray();
    }

    private static async Task<MinecraftServerStatus?> ReadStatusAsync(NetworkStream stream, string host, int port, CancellationToken ct)
    {
        await stream.WriteAsync(CreateStatusRequest(host, port), ct).ConfigureAwait(false);
        var reply = await ReadFrameAsync(stream, MaxStatusFrame, ct).ConfigureAwait(false);
        var offset = 0;
        if (ReadVarInt(reply, ref offset) != 0 || ReadVarInt(reply, ref offset) != reply.Length - offset)
            return null;

        using var json = JsonDocument.Parse(reply.AsMemory(offset), new JsonDocumentOptions { MaxDepth = 32 });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Object ||
            !version.TryGetProperty("protocol", out var protocol) || protocol.ValueKind != JsonValueKind.Number ||
            !protocol.TryGetInt32(out _) ||
            !version.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(name.GetString()) ||
            !root.TryGetProperty("description", out var motd) ||
            motd.ValueKind is not (JsonValueKind.String or JsonValueKind.Object or JsonValueKind.Array))
            return null;

        // Measure the separate Ping/Pong exchange so DNS, connection setup and MOTD parsing are excluded.
        var ping = new byte[10];
        ping[0] = 9;
        ping[1] = 1;
        var sentAt = Stopwatch.GetTimestamp();
        BinaryPrimitives.WriteInt64BigEndian(ping.AsSpan(2), sentAt);
        await stream.WriteAsync(ping, ct).ConfigureAwait(false);
        var pong = await ReadFrameAsync(stream, 9, ct).ConfigureAwait(false);
        var roundTrip = (int)Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds;
        if (!pong.AsSpan().SequenceEqual(ping.AsSpan(1))) return null;

        int? online = null, capacity = null;
        ImmutableArray<string> samples = [];
        if (root.TryGetProperty("players", out var players) && players.ValueKind == JsonValueKind.Object)
        {
            online = ReadPlayerCount(players, "online");
            capacity = ReadPlayerCount(players, "max");
            samples = ReadSamples(players);
        }

        return new MinecraftServerStatus(
            MotdTitle(motd), DisplayText(name.GetString(), 40, "Minecraft"), online, capacity,
            samples, ReadFavicon(root), motd.Clone(), roundTrip);
    }

    private static async Task<MinecraftServerStatus?> ReadLegacyStatusAsync(NetworkStream stream, CancellationToken ct)
    {
        await stream.WriteAsync(new byte[] { 0xfe, 0x01 }, ct).ConfigureAwait(false);
        var header = new byte[3];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1));
        if (header[0] != 0xff || length is 0 or > 8192) return null;

        var payload = new byte[length * sizeof(char)];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        var fields = LegacyEncoding.GetString(payload).Split('\0');
        if (fields.Length != 6 || fields[0] != "§1" || string.IsNullOrWhiteSpace(fields[2]) ||
            !ParseCount(fields[1], out _) || !ParseCount(fields[4], out var online) || !ParseCount(fields[5], out var capacity))
            return null;

        var motd = JsonSerializer.SerializeToElement(fields[3]);
        return new MinecraftServerStatus(
            MotdTitle(motd), DisplayText(fields[2], 40, "Minecraft"), online, capacity, [], null, motd, null);
    }

    private static bool ParseCount(string text, out int count) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out count);

    private static int? ReadPlayerCount(JsonElement players, string property) =>
        players.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var count) && count >= 0 ? count : null;

    private static ImmutableArray<string> ReadSamples(JsonElement players)
    {
        if (!players.TryGetProperty("sample", out var sample) || sample.ValueKind != JsonValueKind.Array)
            return [];
        var names = ImmutableArray.CreateBuilder<string>();
        foreach (var entry in sample.EnumerateArray().Take(12))
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("name", out var name) ||
                name.ValueKind != JsonValueKind.String)
                continue;
            var text = DisplayText(name.GetString(), 32, "");
            if (text.Length != 0) names.Add(text);
        }
        return names.ToImmutable();
    }

    private static string? ReadFavicon(JsonElement root)
    {
        if (!root.TryGetProperty("favicon", out var icon) || icon.ValueKind != JsonValueKind.String ||
            icon.GetString() is not { } uri || uri.Length > FaviconPrefix.Length + 87384 ||
            !uri.StartsWith(FaviconPrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var encoded = uri.AsSpan(FaviconPrefix.Length);
        var png = new byte[encoded.Length / 4 * 3];
        ReadOnlySpan<byte> pngHeader = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82];
        if (!Convert.TryFromBase64Chars(encoded, png, out var size) || size is < 33 or > 65536 ||
            !png.AsSpan().StartsWith(pngHeader))
            return null;

        var width = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16));
        var height = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20));
        return width is > 0 and <= 128 && height is > 0 and <= 128 ? uri : null;
    }

    private static string MotdTitle(JsonElement motd) =>
        DisplayText(string.Concat(MinecraftMotd.Read(motd).Select(run => run.Text)), 80, "Minecraft 服务器");

    private static string DisplayText(string? value, int maxLength, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var text = new StringBuilder(maxLength);
        var skip = false;
        foreach (var rune in value.EnumerateRunes())
        {
            if (skip)
            {
                skip = false;
                continue;
            }
            if (rune.Value == '§')
            {
                skip = true;
                continue;
            }
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format || rune.Value is '[' or ']')
                continue;
            if (text.Length + rune.Utf16SequenceLength > maxLength) break;
            text.Append(rune.ToString());
        }
        var result = text.ToString().Trim();
        return result.Length == 0 ? fallback : result;
    }

    private static int WriteVarInt(Span<byte> destination, uint value)
    {
        var count = 0;
        for (; value >= 128; value >>= 7)
            destination[count++] = (byte)(value | 128);
        destination[count++] = (byte)value;
        return count;
    }

    private static int ReadVarInt(ReadOnlySpan<byte> bytes, ref int offset)
    {
        var value = 0;
        for (var shift = 0; shift <= 28 && offset < bytes.Length; shift += 7)
        {
            var next = bytes[offset++];
            if (shift == 28 && next > 7) break;
            value |= (next & 127) << shift;
            if (next < 128) return value;
        }
        throw new IOException("Invalid Minecraft status VarInt.");
    }

    private static async Task<byte[]> ReadFrameAsync(Stream stream, int maxLength, CancellationToken ct)
    {
        // The largest permitted frame length fits in three bytes.
        var length = 0;
        var octet = new byte[1];
        for (var shift = 0; shift <= 14; shift += 7)
        {
            await stream.ReadExactlyAsync(octet, ct).ConfigureAwait(false);
            length |= (octet[0] & 127) << shift;
            if (octet[0] >= 128) continue;
            if (length is 0 || length > maxLength) break;
            var frame = new byte[length];
            await stream.ReadExactlyAsync(frame, ct).ConfigureAwait(false);
            return frame;
        }
        throw new IOException("Invalid Minecraft status frame length.");
    }
}
